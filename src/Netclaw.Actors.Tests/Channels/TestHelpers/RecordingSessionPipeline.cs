// -----------------------------------------------------------------------
// <copyright file="RecordingSessionPipeline.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Collections.Concurrent;
using System.Threading.Channels;
using Akka;
using Akka.Streams;
using Akka.Streams.Dsl;
using Netclaw.Actors.Channels;
using Netclaw.Actors.Protocol;
using Netclaw.Configuration;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Tests.Channels.TestHelpers;

public sealed class RecordingSessionPipeline : ISessionPipeline
{
    private readonly object _feedbackLock = new();
    private readonly List<IWithSessionId> _recordedFeedback = [];
    private readonly Func<SessionId, IReadOnlyList<SessionOutput>> _outputFactory;
    private readonly bool _reactive;
    private readonly TaskCompletionSource<SessionPipelineOptions> _created = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    private SharedKillSwitch? _killSwitch;
    private Channel<SessionOutput>? _laterOutputs;
    private TaskCompletionSource? _creationGate;
    private SessionOutput? _drainOutput;
    private readonly TaskCompletionSource _drainStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _releaseDrainOutput = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Creates a recording pipeline.
    /// </summary>
    /// <param name="outputFactory">Factory that produces the output for a given session.</param>
    /// <param name="reactive">
    /// When <c>true</c>, the output stream waits for the first input to arrive
    /// before emitting any outputs. This models real pipeline behavior where the
    /// LLM only produces output in response to input, and is required for tests
    /// that depend on the actor processing the inbound message (and setting
    /// <c>_pendingCursorSnowflake</c>) before <c>TurnCompleted</c> is delivered.
    /// <para>
    /// When <c>false</c> (default), outputs are emitted immediately on stream
    /// materialization — suitable for tests that don't send an inbound message
    /// and rely on output appearing as soon as the pipeline initializes.
    /// </para>
    /// </param>
    public RecordingSessionPipeline(
        Func<SessionId, IReadOnlyList<SessionOutput>> outputFactory,
        bool reactive = false)
    {
        _outputFactory = outputFactory;
        _reactive = reactive;
    }

    public Task<SessionPipelineOptions> Created => _created.Task;

    public void InstallCreationGate() =>
        _creationGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void ReleaseCreationGate() =>
        (_creationGate ?? throw new InvalidOperationException("No creation gate exists.")).SetResult();

    public Task DrainStarted => _drainStarted.Task;

    // The output tail remains after shutdown until the test releases it.
    public void InstallDrainOutput(SessionOutput output) => _drainOutput = output;

    public void ReleaseDrainOutput() => _releaseDrainOutput.SetResult();

    public IReadOnlyList<IWithSessionId> RecordedFeedback
    {
        get { lock (_feedbackLock) return _recordedFeedback.ToList(); }
    }

    public ConcurrentQueue<ChannelInput> CapturedInputs { get; } = new();
    public Func<IWithSessionId, CancellationToken, Task<ISessionResponse>>? ResponseFactory { get; set; }

    /// <summary>
    /// Number of <see cref="CreateAsync"/> calls. A supervised actor restart
    /// re-creates the pipeline, so tests observe a restart as a second call.
    /// </summary>
    public int CreateCount => Volatile.Read(ref _createCount);
    private int _createCount;

    /// <summary>Number of <see cref="MaterializedSession.Rejoin"/> calls.</summary>
    public int RejoinCount => Volatile.Read(ref _rejoinCount);
    private int _rejoinCount;

    /// <summary>Number of <see cref="MaterializedSession.RejoinNewSession"/> calls.</summary>
    public int ActivationCount => Volatile.Read(ref _activationCount);
    private int _activationCount;

    /// <summary>When set, each <see cref="CreateAsync"/> call checks this gate, as the real pipeline does.</summary>
    public SessionIngressGate? IngressGate { get; set; }

    /// <summary>
    /// When set, <see cref="SendFeedbackAsync"/> throws this exception and
    /// does not record the feedback. This models a dead session feedback pipe.
    /// </summary>
    public Exception? FeedbackException { get; set; }

    /// <summary>
    /// Completes the output stream of the most recent <see cref="CreateAsync"/>
    /// call. The binding actor observes the completion as
    /// <c>OutputStreamTerminated</c> and answers it with a pipeline
    /// reinitialize, so a test drives the reinitialize path without a
    /// channel-private message type.
    /// </summary>
    public void TerminateOutputStream()
    {
        var killSwitch = Volatile.Read(ref _killSwitch)
            ?? throw new InvalidOperationException("The pipeline is not created yet.");
        killSwitch.Shutdown();
    }

    /// <summary>
    /// Sends <paramref name="output"/> on the output stream of the most recent
    /// <see cref="CreateAsync"/> call, after the outputs of the factory. A test
    /// uses it to send a live output after the binding handled an earlier step.
    /// Only a pipeline with <c>reactive: false</c> supports it.
    /// </summary>
    public void EmitOutput(SessionOutput output)
    {
        var laterOutputs = Volatile.Read(ref _laterOutputs)
            ?? throw new InvalidOperationException("The pipeline is not created yet, or it is reactive.");
        if (!laterOutputs.Writer.TryWrite(output))
            throw new InvalidOperationException("The output stream did not accept the output.");
    }

    public async Task<MaterializedSession> CreateAsync(
        SessionId sessionId,
        SessionPipelineOptions options,
        IMaterializer? materializer = null,
        CancellationToken cancellationToken = default)
    {
        IngressGate?.ThrowIfClosed();
        var generation = Interlocked.Increment(ref _createCount);
        _created.TrySetResult(options);
        if (_creationGate is { } creationGate)
            await creationGate.Task.WaitAsync(cancellationToken);

        var killSwitch = KillSwitches.Shared($"recording-{sessionId.Value}");
        Volatile.Write(ref _killSwitch, killSwitch);
        var outputs = _outputFactory(sessionId).ToList();

        Source<SessionOutput, NotUsed> output;
        Sink<ChannelInput, NotUsed> input;

        if (_reactive)
        {
            // Gate output emission on first input arrival. The channel bridges
            // the input sink (Akka.Streams) to the output source so that the
            // actor processes HandleInboundAsync (setting _pendingCursorSnowflake)
            // before OutputReceived(TurnCompleted) arrives.
            var gate = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
            {
                SingleReader = true,
                SingleWriter = true
            });
            var gateOpened = false;

            input = Sink.ForEach<ChannelInput>(ci =>
                {
                    CapturedInputs.Enqueue(ci);
                    if (!gateOpened)
                    {
                        gateOpened = true;
                        gate.Writer.TryWrite(true);
                    }
                })
                .ObservingFault();

            // Wait for gate signal, then emit all outputs.
            output = Source.UnfoldAsync<int, SessionOutput>(0, async state =>
                {
                    if (state == 0)
                    {
                        // Wait for the first input to arrive before emitting anything.
                        await gate.Reader.ReadAsync(cancellationToken);
                    }

                    if (state < outputs.Count)
                        return (state + 1, outputs[state]);

                    // All outputs emitted; keep stream alive.
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                    return default; // unreachable
                })
                .Via(killSwitch.Flow<SessionOutput>());
        }
        else
        {
            input = Sink.ForEach<ChannelInput>(ci => CapturedInputs.Enqueue(ci))
                .ObservingFault();

            // The later-output channel never completes, so the stream stays open as Source.Never did.
            var laterOutputs = Channel.CreateUnbounded<SessionOutput>();
            Volatile.Write(ref _laterOutputs, laterOutputs);
            output = Source.From(outputs)
                .Concat(ChannelSource.FromReader(laterOutputs.Reader))
                .Via(killSwitch.Flow<SessionOutput>());
        }

        if (generation == 1 && _drainOutput is { } drainOutput)
        {
            output = output.WatchTermination((materialized, completion) =>
            {
                _ = ObserveDrainAsync(completion);
                return materialized;
            }).Concat(Source.UnfoldAsync<int, SessionOutput>(0, async state =>
            {
                if (state != 0)
                    return default;
                await _drainStarted.Task.WaitAsync(cancellationToken);
                await _releaseDrainOutput.Task.WaitAsync(cancellationToken);
                return (1, drainOutput);
            }));
        }

        return new MaterializedSession(input, output, killSwitch, rejoin: () => Interlocked.Increment(ref _rejoinCount),
            reportActivated: () => Interlocked.Increment(ref _activationCount));
    }

    private async Task ObserveDrainAsync(Task completion)
    {
        try
        {
            await completion;
            _drainStarted.TrySetResult();
        }
        catch (Exception exception)
        {
            _drainStarted.TrySetException(exception);
        }
    }

    public Task SendFeedbackAsync(IWithSessionId feedback, CancellationToken ct = default)
    {
        if (FeedbackException is { } feedbackException)
            throw feedbackException;
        lock (_feedbackLock) _recordedFeedback.Add(feedback);
        return Task.CompletedTask;
    }

    public Task<ISessionResponse> SendFeedbackAndWaitAsync(IWithSessionId feedback, CancellationToken ct = default)
    {
        lock (_feedbackLock) _recordedFeedback.Add(feedback);
        var response = ResponseFactory?.Invoke(feedback, ct)
            ?? Task.FromResult<ISessionResponse>(CommandAck.For(feedback.SessionId));
        return response;
    }
}

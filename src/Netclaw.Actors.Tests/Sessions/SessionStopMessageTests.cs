// -----------------------------------------------------------------------
// <copyright file="SessionStopMessageTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Collections.Concurrent;
using Akka.Actor;
using Akka.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Netclaw.Actors.Channels;
using Netclaw.Actors.Hosting;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Sessions;
using Netclaw.Configuration;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Tests.Sessions;

/// <summary>
/// A message can arrive while an idle session stops. The session must answer it, or a new session actor must.
/// A channel sends its input with no sender, so a lost message gives no error and no reply.
/// </summary>
public sealed class SessionStopMessageTests : LlmSessionTestBase
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly SessionId Id = new("test-channel/stop-race");
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private readonly FakeChatClient _chatClient = new();
    private readonly SessionStopHook _hook = new();

    public SessionStopMessageTests(ITestOutputHelper output) : base(output) { }

    protected override void ConfigureSessionServices(IServiceCollection services)
    {
        services.AddSingleton<IChatClientProvider>(new SingleClientProvider(_chatClient));
        services.AddSingleton(new ModelCapabilities { ModelId = "fake-model", ContextWindowTokens = 128_000 });
        services.AddSingleton(new SessionConfig
        {
            // Each test sends ReceiveTimeout itself. A timer would race the test.
            IdleTimeout = TimeSpan.Zero,
            Tuning = new SessionTuning { SnapshotInterval = 0, TitleGenerationInterval = 0 }
        });
        services.AddSingleton<ISystemPromptProvider>(new StaticSystemPromptProvider("You are a test assistant."));
        services.AddSingleton<ISessionLifecycleObserver>(_hook);
    }

    [Fact]
    public async Task A_message_that_arrives_when_the_session_commits_to_stop_gets_a_reply()
    {
        var subscriber = CreateTestProbe();
        await JoinAsync(subscriber, Id, OutputFilter.TextOnly);
        _hook.OnStop = () => SendAsChannel(subscriber);

        (await SessionAsync()).Tell(ReceiveTimeout.Instance);

        await ExpectReplyAsync(subscriber);
    }

    [Fact]
    public async Task A_message_that_arrives_while_the_old_session_still_stops_gets_a_reply()
    {
        var subscriber = CreateTestProbe();
        await JoinAsync(subscriber, Id, OutputFilter.TextOnly);
        var session = await SessionAsync();
        using var release = new ManualResetEventSlim();
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await session.Ask<IActorRef>(
            new SpawnChildActorRequest(Props.Create(() => new SlowToStop(stopping, release)), "slow-to-stop"),
            Deadline, Cancellation);

        session.Tell(ReceiveTimeout.Instance);
        await stopping.Task.WaitAsync(Deadline, Cancellation);
        SendAsChannel(subscriber);
        release.Set();

        await ExpectReplyAsync(subscriber);
    }

    /// <summary>
    /// A channel sends a join and then its message. A stop between the two would give the message to a new session with
    /// no subscriber. The session stops later when no message follows.
    /// </summary>
    [Fact]
    public async Task A_join_between_the_stop_request_and_the_grant_keeps_the_session_for_one_more_grace_window()
    {
        var (parent, session, subscriber) = await RequestStopAsync();

        session.Tell(Join(subscriber));
        session.Tell(StopGranted.Instance);

        await parent.ExpectMsgAsync(StopWithdrawn.Instance, Deadline, cancellationToken: Cancellation);
        await parent.ExpectMsgAsync(StopRequest.Instance, Deadline, cancellationToken: Cancellation);
        parent.Watch(session);
        session.Tell(StopGranted.Instance);
        await parent.ExpectTerminatedAsync(session, Deadline, cancellationToken: Cancellation);
    }

    [Fact]
    public async Task A_message_between_the_stop_request_and_the_grant_gets_a_reply_from_the_same_session()
    {
        var (parent, session, subscriber) = await RequestStopAsync();

        session.Tell(new SendUserMessage { SessionId = Id, Content = "Are you there?" });
        session.Tell(StopGranted.Instance);

        await parent.ExpectMsgAsync(StopWithdrawn.Instance, Deadline, cancellationToken: Cancellation);
        await ExpectReplyAsync(subscriber);
    }

    // The test takes the place of the session manager, so it decides what arrives before the grant.
    private async Task<(Akka.TestKit.TestProbe Parent, IActorRef Session, Akka.TestKit.TestProbe Subscriber)> RequestStopAsync()
    {
        var parent = CreateTestProbe();
        var subscriber = CreateTestProbe();
        var session = parent.ChildActorOf(DependencyResolver.For(Sys).Props<LlmSessionActor>(Id.Value));
        session.Tell(Join(subscriber));
        await subscriber.ExpectMsgAsync<SessionJoined>(Deadline, cancellationToken: Cancellation);
        session.Tell(ReceiveTimeout.Instance);
        await parent.ExpectMsgAsync(StopRequest.Instance, Deadline, cancellationToken: Cancellation);
        return (parent, session, subscriber);
    }

    private static JoinSession Join(IActorRef subscriber)
        => new(subscriber) { SessionId = Id, Filter = OutputFilter.TextOnly };

    // SessionPipeline sends these two messages for each channel input, both with no sender. The query after them has
    // an answer only when the manager routed both.
    private void SendAsChannel(IActorRef subscriber)
    {
        SessionManager.Tell(Join(subscriber), ActorRefs.NoSender);
        SessionManager.Tell(new SendUserMessage { SessionId = Id, Content = "Are you there?" }, ActorRefs.NoSender);
        SessionManager.Ask<ActiveEntityIds>(GetActiveEntityIds.Instance, Deadline).GetAwaiter().GetResult();
    }

    private async Task ExpectReplyAsync(Akka.TestKit.TestProbe subscriber)
    {
        await subscriber.FishForMessageAsync(message => message is TurnCompleted { Outcome: TurnOutcome.Completed },
            Deadline, cancellationToken: Cancellation);
        Assert.Equal(1, _chatClient.CallCount);
    }

    private Task<IActorRef> SessionAsync()
        => Sys.ActorSelection($"/user/session-manager/{Uri.EscapeDataString(Id.Value)}")
            .ResolveOne(Deadline, Cancellation);

    /// <summary>A child that holds the stop of its session until the test releases it.</summary>
    private sealed class SlowToStop(TaskCompletionSource stopping, ManualResetEventSlim release) : ReceiveActor
    {
        protected override void PostStop()
        {
            stopping.TrySetResult();
            release.Wait(Deadline);
        }
    }
}

/// <summary>Runs a step inside the session actor, after it commits to stop and before it stops.</summary>
internal sealed class SessionStopHook : ISessionLifecycleObserver
{
    private readonly ConcurrentQueue<bool> _reports = new();

    public Action? OnStop { get; set; }

    /// <summary>One entry for each report, in order. True is an active session.</summary>
    public IReadOnlyList<bool> Reports => [.. _reports];

    public void OnSessionActivated(SessionId sessionId, ChannelType channelType) => _reports.Enqueue(true);

    public void OnOutput(SessionOutput output) { }

    public void OnSessionDeactivated(SessionId sessionId)
    {
        _reports.Enqueue(false);
        var step = OnStop;
        OnStop = null;
        step?.Invoke();
    }
}

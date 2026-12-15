// -----------------------------------------------------------------------
// <copyright file="HeadlessNoticeTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Sessions;
using Netclaw.Cli.Daemon;
using Netclaw.Tests.Utilities;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Cli.Tests.Cli;

/// <summary>
/// The check-in fallback line is Netclaw text. A script reads <c>response</c> and stdout as the model reply, so the
/// fallback line must stay out of both. The outputs go through the wire mapper, so the tests also cover the
/// <c>notice</c> field.
/// </summary>
[Collection(HeadlessProcessStateCollection.Name)]
public sealed class HeadlessNoticeTests : IAsyncDisposable
{
    private const string Session = "fake/session";
    private const string Fallback =
        "I stopped after 20 min without an update, and I did not write a summary. Reply in this thread to continue the work.";

    private readonly DisposableTempDir _directory = new();
    private readonly FakeDaemonHubTransport _transport = new();
    private readonly TaskCompletionSource _promptSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DaemonClient _client;

    public HeadlessNoticeTests()
    {
        _client = new("http://127.0.0.1:1", _transport, reconnectDelays: [TimeSpan.Zero]);
        _transport.VoidInvokeHook = (method, _, _) =>
        {
            if (method == "SendMessage")
                _promptSent.TrySetResult();
            return Task.CompletedTask;
        };
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
        _directory.Dispose();
    }

    [Fact]
    public async Task Json_response_holds_only_model_text()
    {
        var run = await RunTurnWithFallbackLineAsync(json: true);

        Assert.Equal(0, run.ExitCode);
        var envelope = run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(static line => line.Trim())
            .Single(static line => line.StartsWith('{') && line.Contains("\"sessionId\"", StringComparison.Ordinal));
        using var document = JsonDocument.Parse(envelope);
        Assert.Equal("Done.", document.RootElement.GetProperty("response").GetString());
        Assert.DoesNotContain("I stopped after", run.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Text_mode_prints_the_fallback_line_on_stderr_only()
    {
        var run = await RunTurnWithFallbackLineAsync(json: false);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("Done.", run.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("I stopped after", run.Stdout, StringComparison.Ordinal);
        Assert.Contains($"[netclaw] {Fallback}", run.Stderr, StringComparison.Ordinal);
    }

    private Task<HeadlessRun> RunTurnWithFallbackLineAsync(bool json)
        => HeadlessRunHarness.RunAsync(
            _client, _directory, json, TestContext.Current.CancellationToken,
            drive: async _ =>
            {
                await _promptSent.Task;
                var sessionId = new SessionId(Session);
                Push(SessionOutputDtoMapper.ToDto(new TextOutput(Fallback) { SessionId = sessionId, Notice = true }));
                Push(SessionOutputDtoMapper.ToDto(new TextOutput("Done.") { SessionId = sessionId }));
                Push(SessionOutputDtoMapper.ToDto(new TurnCompleted
                {
                    SessionId = sessionId,
                    TurnNumber = new TurnNumber(1),
                    Outcome = TurnOutcome.Completed,
                    OpenChildRunIds = []
                }));
            });

    private void Push(SessionOutputDto output) => _transport.PushOutput(output);
}

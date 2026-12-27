// -----------------------------------------------------------------------
// <copyright file="SlackSessionBindingContractTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Actor;
using Akka.Hosting;
using Akka.Hosting.TestKit;
using Akka.Persistence.Hosting;
using Microsoft.Extensions.AI;
using Netclaw.Actors.Hosting;
using Netclaw.Actors.Channels;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Tests.Channels.TestHelpers;
using Netclaw.Actors.Tests.Hosting;
using Netclaw.Channels;
using Netclaw.Channels.Slack;
using Netclaw.Configuration;
using Netclaw.Security;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Tests.Channels.Contracts;

public sealed class SlackSessionBindingContractTests(ITestOutputHelper output)
    : SessionBindingContractTests(output), IAsyncDisposable
{
    private RecordingSlackReplyClient _replyClient = new();
    private int _actorCounter;
    private readonly List<Netclaw.Tests.Utilities.TestSessionTempDirectory> _testTempDirs = [];

    protected override SessionIngressGate IngressGate { get; } = new();

    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
    {
        builder.WithInMemoryJournal().WithInMemorySnapshotStore().WithNetclawSerialization().WithSerializationVerification();
        builder.AddHocon(
            $"""akka.persistence.journal.inmem.class = "{typeof(CursorGateJournal).AssemblyQualifiedName}" """,
            HoconAddMode.Prepend);
    }

    protected override IActorRef CreateBindingActor(
        SessionId sessionId,
        RecordingSessionPipeline pipeline,
        ConfigurablePromptInjectionDetector detector)
    {
        ResetReplyClient();
        return CreateActorCore(sessionId, pipeline, detector);
    }

    protected override IActorRef CreateBindingActorWithPipeline(
        SessionId sessionId,
        ISessionPipeline pipeline,
        ConfigurablePromptInjectionDetector detector)
    {
        ResetReplyClient();
        return CreateActorCore(sessionId, pipeline, detector, nameSuffix: "fail");
    }

    protected override object CreateInboundMessage(string text, string senderId)
        => new SlackThreadInbound(
            SessionId: new SessionId("ignored"),
            EventId: new SlackEventId($"evt-{Guid.NewGuid():N}"),
            TurnId: new Netclaw.Actors.Protocol.TurnId(Guid.NewGuid().ToString("N")),
            SenderId: new SenderId(senderId),
            Audience: TrustAudience.Team,
            Principal: PrincipalClassification.UntrustedExternal,
            Provenance: new SourceProvenance(TransportAuthenticity.Verified, PayloadTaint.Public)
            {
                SourceKind = new Netclaw.Actors.Channels.SourceKind("slack")
            },
            Text: text,
            ReceivedAt: TimeProvider.System.GetUtcNow());

    protected override object CreateInboundWithAttachment(string text, string senderId)
        => ((SlackThreadInbound)CreateInboundMessage(text, senderId)) with
        {
            Files = [new SlackFileReference("file-gate", "gate.txt", "text/plain", 1, "https://files.slack.com/gate")]
        };

    protected override object CreateApprovalResponse(string callId, string selectedKey, string senderId)
        => new SlackApprovalResponse(
            ChannelId: new SlackChannelId("C-test"),
            ThreadTs: new SlackThreadTs("1000.1"),
            CallId: new Netclaw.Tools.ToolCallId(callId),
            SelectedKey: selectedKey,
            SenderId: new SenderId(senderId));

    protected override IReadOnlyList<string> GetPostedTexts()
        => _replyClient.Posts.Select(p => p.Text).ToList();

    protected override void ClearPostedTexts()
        => _replyClient.Clear();

    protected override void SetReplyClientThrows(Exception ex)
        => _replyClient.ThrowOnPost = ex;

    protected override void SetReplyClientThrowsOnce(Exception ex)
        => _replyClient.ThrowOnceOnPost = ex;

    protected override void SetReplyClientThrowsInOrder(params Exception[] exceptions)
    {
        foreach (var exception in exceptions)
            _replyClient.ThrowInOrderOnPosts.Enqueue(exception);
    }

    protected override void ClearReplyClientThrows()
        => _replyClient.ThrowOnPost = null;

    protected override ChannelType ExpectedChannelType => ChannelType.Slack;

    protected override Task<ApprovalClickPath> OpenApprovalClickPathAsync(ISessionPipeline pipeline, CancellationToken ct)
        => SlackApprovalClickPath.OpenAsync(Sys, pipeline, ct);

    protected override IReadOnlyList<RenderedPrompt> GetPromptRedraws()
        => _replyClient.Updates.Select(update => new RenderedPrompt(
            string.Join("\n", new[] { update.Text }.Concat((update.Blocks ?? [])
                .OfType<SlackNet.Blocks.SectionBlock>()
                .Select(block => block.Text is SlackNet.Blocks.Markdown markdown ? markdown.Text : string.Empty))),
            (update.Blocks ?? []).Any(block => block is SlackNet.Blocks.ActionsBlock))).ToList();

    protected override string GetCursorPersistenceId(SessionId sessionId)
        => $"slack-thread-cursor-{Uri.EscapeDataString(sessionId.Value)}";

    private int _hydrationEventCounter;

    protected override object CreateHydrationTriggerInboundMessage(string text, string senderId)
        => ((SlackThreadInbound)CreateInboundMessage(text, senderId)) with
        {
            EventId = new SlackEventId($"C-test:{1000 + Interlocked.Increment(ref _hydrationEventCounter)}.1")
        };

    protected override IActorRef CreateBindingActorWithHydration(
        SessionId sessionId,
        RecordingSessionPipeline pipeline,
        ConfigurablePromptInjectionDetector detector,
        IThreadHistoryFetcher historyFetcher)
    {
        ResetReplyClient();
        return CreateActorCore(sessionId, pipeline, detector, historyFetcher: historyFetcher);
    }

    protected override IReadOnlyList<ChannelInput> CreateHistoryItems(int count)
    {
        var items = new List<ChannelInput>();
        for (var i = 0; i < count; i++)
        {
            items.Add(new ChannelInput
            {
                SenderId = new SenderId($"user-history-{i}"),
                ChannelId = "C-test",
                MessageId = $"C-test:{900 + i}.1",
                Contents = [new TextContent($"history message {i}")],
                ReceivedAt = TimeProvider.System.GetUtcNow().AddMinutes(-(count - i)),
                Audience = TrustAudience.Team,
                Boundary = TrustBoundary.TrustedInstance,
                Principal = PrincipalClassification.UntrustedExternal,
                Provenance = new SourceProvenance(TransportAuthenticity.Verified, PayloadTaint.Public)
            });
        }
        return items;
    }

    private void CarryOver(IEnumerable<Exception> pendingOrdered)
    {
        foreach (var exception in pendingOrdered)
            _replyClient.ThrowInOrderOnPosts.Enqueue(exception);
    }

    private void ResetReplyClient()
    {
        // Keep both armed failures. Dropping the one-shot failure made every "fail one post" contract test
        // pass on Slack without a failed post.
        var pendingThrow = _replyClient.ThrowOnPost;
        var pendingThrowOnce = _replyClient.ThrowOnceOnPost;
        var pendingOrdered = _replyClient.ThrowInOrderOnPosts.ToArray();
        _replyClient = new RecordingSlackReplyClient { ThrowOnPost = pendingThrow, ThrowOnceOnPost = pendingThrowOnce };
        CarryOver(pendingOrdered);
    }

    private IActorRef CreateActorCore(
        SessionId sessionId,
        ISessionPipeline pipeline,
        ConfigurablePromptInjectionDetector detector,
        string nameSuffix = "",
        IThreadHistoryFetcher? historyFetcher = null,
        IChannelRegistry? channelRegistry = null)
    {
        var deps = CreateDependencies(pipeline, detector,
            historyFetcher ?? EmptyThreadHistoryFetcher.Instance,
            channelRegistry ?? TestChannelRegistries.SlackWithProcessingRenderer(_replyClient));

        var suffix = string.IsNullOrEmpty(nameSuffix) ? "" : $"-{nameSuffix}";
        var name = $"slack-thread-contract{suffix}-{Interlocked.Increment(ref _actorCounter)}";
        return Sys.ActorOf(SlackThreadBindingActor.CreateProps(
            sessionId,
            new SlackChannelId("C-test"),
            new SlackThreadTs("1000.1"),
            deps), name);
    }

    private SlackGatewayDependencies CreateDependencies(
        ISessionPipeline pipeline,
        ConfigurablePromptInjectionDetector detector,
        IThreadHistoryFetcher historyFetcher,
        IChannelRegistry channelRegistry)
    {
        var testTemp = TestSlackGatewayDeps.NewTestPaths();
        _testTempDirs.Add(testTemp);
        var paths = testTemp.Paths;
        return new SlackGatewayDependencies(
            Pipeline: pipeline,
            IngressGate: IngressGate,
            TimeProvider: Clock,
            Options: new SlackChannelOptions
            {
                Enabled = true,
                AllowDirectMessages = true,
                BotToken = new SensitiveString("xoxb-fake")
            },
            BotUserId: new SlackUserId("UBOT"),
            DefaultChannelId: null,
            ChannelRegistry: channelRegistry,
            ReplyClient: _replyClient,
            ContentScanner: new NullContentScanner(),
            ThreadHistoryFetcher: historyFetcher,
            AudienceProfiles: TestSlackGatewayDeps.DefaultAudienceProfiles,
            ModelCapabilities: TestSlackGatewayDeps.DefaultTextOnlyModel,
            StorageResolver: new Netclaw.Actors.Protocol.TestSessionStorageResolver(paths),
            PromptInjectionDetector: detector);
    }

    [Fact]
    public async Task Missing_required_history_fetcher_reports_the_guard_and_valid_history_initializes()
    {
        var pipeline = new RecordingSessionPipeline(_ => []);
        var detector = new ConfigurablePromptInjectionDetector(PromptInjectionResult.Safe());
        var dependencies = CreateDependencies(pipeline, detector,
            null!, TestChannelRegistries.SlackWithProcessingRenderer(_replyClient));

        var exception = Assert.Throws<InvalidOperationException>(() => new SlackThreadBindingActor(
            new SessionId("missing-history-fetcher"), new SlackChannelId("C-test"),
            new SlackThreadTs("1000.1"), dependencies));
        Assert.Equal("SlackGatewayDependencies.ThreadHistoryFetcher is not wired; "
            + "Slack thread history hydration cannot be silently disabled.", exception.Message);
        Assert.Equal(0, pipeline.CreateCount);

        var actor = CreateActorCore(new SessionId("valid-history-fetcher"), pipeline, detector,
            historyFetcher: EmptyThreadHistoryFetcher.Instance);
        await pipeline.Created.WaitAsync(TestContext.Current.CancellationToken);
        actor.Tell(CreateInboundMessage("valid history sentinel", "user-1"), TestActor);
        await AwaitAssertAsync(() =>
            Assert.Equal("valid history sentinel", Assert.Single(pipeline.CapturedInputs).ExecutableText),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, pipeline.CreateCount);
    }

    /// <summary>
    /// Slack can deliver an older event after a newer event. The turn end clears the pending cursor, and the journal
    /// write of the new cursor takes time. An older event that arrives between the two must stay stale.
    /// Slack is the only channel that drops an older live event, so this is not a contract test for every channel.
    /// </summary>
    [Fact]
    public async Task Older_event_stays_stale_while_the_journal_writes_the_cursor()
    {
        var ct = TestContext.Current.CancellationToken;
        var sid = new SessionId("session-slack-stale-during-cursor-write");
        var pipeline = CompletedTurnPipeline(sid);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cursorWrites = await HoldCursorWritesAsync(release.Task);
        var actor = CreateActorCore(sid, pipeline,
            new ConfigurablePromptInjectionDetector(PromptInjectionResult.Safe()));

        try
        {
            actor.Tell(CreateInboundAt("1005.1", "newest event"), TestActor);
            var cursor = await cursorWrites.ExpectMsgAsync<CursorAdvanced>(cancellationToken: ct);
            Assert.Equal("1005.1", cursor.Cursor);

            // The journal holds the write, so both events reach the mailbox before the journal reply.
            actor.Tell(CreateInboundAt("1004.1", "older event"), TestActor);
            actor.Tell(CreateInboundAt("1006.1", "sentinel event"), TestActor);
        }
        finally
        {
            release.TrySetResult();
        }

        // The binding keeps the event order, so the sentinel proves that it handled the older event.
        await AwaitAssertAsync(() =>
            Assert.Contains(pipeline.CapturedInputs, input => input.ExecutableText == "sentinel event"),
            cancellationToken: ct);
        Assert.Equal(["newest event", "sentinel event"], pipeline.CapturedInputs.Select(input => input.ExecutableText));
    }

    /// <summary>
    /// A mention in an idle thread adopts the thread gap above the cursor. A mention that arrives while the journal
    /// writes the cursor must read the new cursor. With the old cursor, it adopts messages that the session has.
    /// </summary>
    [Fact]
    public async Task Mention_during_the_cursor_write_does_not_adopt_history_that_the_session_has()
    {
        var ct = TestContext.Current.CancellationToken;
        var sid = new SessionId("session-slack-mention-during-cursor-write");
        var pipeline = CompletedTurnPipeline(sid);
        var history = new RecordingThreadHistoryFetcher();
        history.SetHistory(CreateHistoryItems(1));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cursorWrites = await HoldCursorWritesAsync(release.Task);
        var dependencies = CreateDependencies(pipeline,
            new ConfigurablePromptInjectionDetector(PromptInjectionResult.Safe()), history,
            TestChannelRegistries.SlackWithProcessingRenderer(_replyClient)) with
        {
            Options = new SlackChannelOptions
            {
                Enabled = true,
                BotToken = new SensitiveString("xoxb-fake"),
                MentionRequiredInThreadByChannel = new(StringComparer.Ordinal) { ["C-test"] = true }
            }
        };

        try
        {
            // The hydration turn delivers the history message, and its end starts the cursor write.
            var actor = Sys.ActorOf(SlackThreadBindingActor.CreateProps(
                sid, new SlackChannelId("C-test"), new SlackThreadTs("1000.1"), dependencies));
            await cursorWrites.ExpectMsgAsync<CursorAdvanced>(cancellationToken: ct);
            actor.Tell(CreateInboundAt("1006.1", "idle mention"), TestActor);
        }
        finally
        {
            release.TrySetResult();
        }

        await AwaitAssertAsync(() => Assert.Equal(2, pipeline.CapturedInputs.Count), cancellationToken: ct);
        var mention = pipeline.CapturedInputs.Last();
        Assert.Equal("idle mention", mention.ExecutableText);
        Assert.False(mention.HasAdoptedContext);
    }

    private static RecordingSessionPipeline CompletedTurnPipeline(SessionId sessionId) => new(_ =>
    [
        new TurnCompleted { SessionId = sessionId, TurnNumber = new TurnNumber(1), Outcome = TurnOutcome.Completed, OpenChildRunIds = [] }
    ], reactive: true);

    private SlackThreadInbound CreateInboundAt(string eventTs, string text)
        => ((SlackThreadInbound)CreateInboundMessage(text, "user-1")) with { EventId = new SlackEventId($"C-test:{eventTs}") };

    // The returned probe receives each cursor write that the journal holds.
    private async Task<Akka.TestKit.TestProbe> HoldCursorWritesAsync(Task release)
    {
        var observer = CreateTestProbe();
        await Akka.Persistence.Persistence.Instance.Apply(Sys).JournalFor(null).Ask<Akka.Done>(
            new CursorGateJournal.Hold(observer, release), TestContext.Current.CancellationToken);
        return observer;
    }

    [Fact]
    public async Task Subscribes_to_processing_state_outputs()
    {
        var ct = TestContext.Current.CancellationToken;
        var detector = new ConfigurablePromptInjectionDetector(PromptInjectionResult.Safe());
        var sid = new SessionId("session-slack-processing-filter");
        var pipeline = new RecordingSessionPipeline(_ => []);

        CreateActorCore(sid, pipeline, detector);

        var options = await pipeline.Created.WaitAsync(ct);
        Assert.Equal(OutputFilter.ProcessingState, options.Filter & OutputFilter.ProcessingState);
    }

    [Fact]
    public async Task Processing_state_output_sets_and_clears_thread_status()
    {
        var ct = TestContext.Current.CancellationToken;
        var detector = new ConfigurablePromptInjectionDetector(PromptInjectionResult.Safe());
        var sid = new SessionId("session-slack-processing-status");
        var pipeline = new RecordingSessionPipeline(_ =>
        [
            new ProcessingStateOutput(true) { SessionId = sid },
            new ProcessingStateOutput(false) { SessionId = sid },
            new TurnCompleted { SessionId = sid, TurnNumber = new TurnNumber(1), OpenChildRunIds = [] }
        ]);

        CreateActorCore(sid, pipeline, detector);

        await AwaitAssertAsync(() =>
        {
            Assert.Collection(
                _replyClient.Statuses,
                status =>
                {
                    Assert.Equal("C-test", status.ChannelId.Value);
                    Assert.Equal("1000.1", status.ThreadTs.Value);
                    Assert.Equal("is thinking...", status.Status);
                },
                status =>
                {
                    Assert.Equal("C-test", status.ChannelId.Value);
                    Assert.Equal("1000.1", status.ThreadTs.Value);
                    Assert.Equal(string.Empty, status.Status);
                });
        }, cancellationToken: ct);
    }

    [Fact]
    public async Task Processing_state_renders_are_serialized_in_output_order()
    {
        var ct = TestContext.Current.CancellationToken;
        var detector = new ConfigurablePromptInjectionDetector(PromptInjectionResult.Safe());
        var sid = new SessionId("session-slack-processing-ordered");
        var renderer = new OrderedProcessingRenderer();
        var registry = TestChannelRegistries.SlackWithProcessingRenderer(renderer);
        var pipeline = new RecordingSessionPipeline(_ =>
        [
            new ProcessingStateOutput(true) { SessionId = sid },
            new ProcessingStateOutput(false) { SessionId = sid },
            new TurnCompleted { SessionId = sid, TurnNumber = new TurnNumber(1), OpenChildRunIds = [] }
        ]);

        CreateActorCore(sid, pipeline, detector, channelRegistry: registry);

        await renderer.FirstStarted.WaitAsync(ct);
        await AwaitAssertAsync(
            () => Assert.NotEmpty(_replyClient.Posts),
            cancellationToken: ct);
        Assert.False(renderer.SecondStarted.IsCompleted);

        renderer.ReleaseFirst();
        await renderer.SecondStarted.WaitAsync(ct);

        Assert.Collection(
            renderer.States,
            state => Assert.True(state),
            state => Assert.False(state));
    }

    [Fact]
    public async Task Turn_completion_does_not_clear_status_while_session_remains_processing()
    {
        var ct = TestContext.Current.CancellationToken;
        var detector = new ConfigurablePromptInjectionDetector(PromptInjectionResult.Safe());
        var sid = new SessionId("session-slack-processing-buffered-turn");
        var pipeline = new RecordingSessionPipeline(_ =>
        [
            new ProcessingStateOutput(true) { SessionId = sid },
            new TextOutput("First turn completed; continuing with buffered input.") { SessionId = sid },
            new TurnCompleted { SessionId = sid, TurnNumber = new TurnNumber(1), OpenChildRunIds = [] }
        ]);

        CreateActorCore(sid, pipeline, detector);

        await AwaitAssertAsync(() =>
        {
            Assert.Contains(_replyClient.Posts, p => p.Text == "First turn completed; continuing with buffered input.");
            Assert.NotEmpty(_replyClient.Statuses);
            Assert.All(_replyClient.Statuses, status => Assert.Equal("is thinking...", status.Status));
        }, cancellationToken: ct);
    }

    [Fact]
    public async Task Inbound_message_refreshes_active_processing_status()
    {
        var ct = TestContext.Current.CancellationToken;
        var detector = new ConfigurablePromptInjectionDetector(PromptInjectionResult.Safe());
        var sid = new SessionId("session-slack-processing-inbound-refresh");
        var pipeline = new RecordingSessionPipeline(_ =>
        [
            new ProcessingStateOutput(true) { SessionId = sid }
        ]);
        var actor = CreateActorCore(sid, pipeline, detector);

        await AwaitAssertAsync(() =>
        {
            var status = Assert.Single(_replyClient.Statuses);
            Assert.Equal("is thinking...", status.Status);
        }, cancellationToken: ct);

        actor.Tell(CreateInboundMessage("new context while you are working", "user-1"));

        await AwaitAssertAsync(() =>
        {
            Assert.NotEmpty(pipeline.CapturedInputs);
            Assert.Collection(
                _replyClient.Statuses,
                status => Assert.Equal("is thinking...", status.Status),
                status => Assert.Equal("is thinking...", status.Status));
        }, cancellationToken: ct);
    }

    [Fact]
    public async Task Slack_reply_refreshes_active_processing_status()
    {
        var ct = TestContext.Current.CancellationToken;
        var detector = new ConfigurablePromptInjectionDetector(PromptInjectionResult.Safe());
        var sid = new SessionId("session-slack-processing-post-refresh");
        var pipeline = new RecordingSessionPipeline(_ =>
        [
            new ProcessingStateOutput(true) { SessionId = sid },
            new TextOutput("I found the first result and am still working.") { SessionId = sid }
        ]);

        CreateActorCore(sid, pipeline, detector);

        await AwaitAssertAsync(() =>
        {
            Assert.Contains(_replyClient.Posts, p => p.Text == "I found the first result and am still working.");
            Assert.Collection(
                _replyClient.Statuses,
                status => Assert.Equal("is thinking...", status.Status),
                status => Assert.Equal("is thinking...", status.Status));
        }, cancellationToken: ct);
    }

    [Fact]
    public async Task Processing_state_output_does_not_block_text_when_renderer_stalls()
    {
        var ct = TestContext.Current.CancellationToken;
        var detector = new ConfigurablePromptInjectionDetector(PromptInjectionResult.Safe());
        var sid = new SessionId("session-slack-processing-timeout");
        var renderer = new BlockingProcessingRenderer();
        var registry = TestChannelRegistries.SlackWithProcessingRenderer(renderer);
        var pipeline = new RecordingSessionPipeline(_ =>
        [
            new ProcessingStateOutput(true) { SessionId = sid },
            new TextOutput("visible after status failure") { SessionId = sid },
            new TurnCompleted { SessionId = sid, TurnNumber = new TurnNumber(1), OpenChildRunIds = [] }
        ]);

        CreateActorCore(sid, pipeline, detector, channelRegistry: registry);

        await AwaitAssertAsync(() =>
        {
            Assert.Contains(_replyClient.Posts, p => p.Text == "visible after status failure");
        }, cancellationToken: ct);
    }

    [Fact]
    public async Task Active_processing_status_is_cleared_when_actor_stops()
    {
        var ct = TestContext.Current.CancellationToken;
        var detector = new ConfigurablePromptInjectionDetector(PromptInjectionResult.Safe());
        var sid = new SessionId("session-slack-processing-stop-clear");
        var pipeline = new RecordingSessionPipeline(_ =>
        [
            new ProcessingStateOutput(true) { SessionId = sid }
        ]);
        var actor = CreateActorCore(sid, pipeline, detector);

        await AwaitAssertAsync(() =>
        {
            var status = Assert.Single(_replyClient.Statuses);
            Assert.Equal("is thinking...", status.Status);
        }, cancellationToken: ct);

        var stopProbe = CreateTestProbe("slack-processing-stop-clear");
        stopProbe.Watch(actor);
        Sys.Stop(actor);
        await stopProbe.ExpectTerminatedAsync(actor, cancellationToken: ct);

        await AwaitAssertAsync(() =>
        {
            Assert.Collection(
                _replyClient.Statuses,
                status => Assert.Equal("is thinking...", status.Status),
                status => Assert.Equal(string.Empty, status.Status));
        }, cancellationToken: ct);
    }

    // Regression for #939: when the binding has no in-memory pending approval
    // (passivation between prompt and click) the Slack button payload still
    // carries the prompt's message TS. The binding must use it to redraw the
    // original message — otherwise the buttons stay live forever.
    [Fact]
    public async Task Cold_button_approval_response_redraws_prompt_via_payload_messageTs()
    {
        var ct = TestContext.Current.CancellationToken;
        var detector = new ConfigurablePromptInjectionDetector(PromptInjectionResult.Safe());
        var sid = new SessionId("session-cold-redraw-via-payload");

        // No ToolInteractionRequest emitted, so _pendingApprovalRequests stays empty.
        var pipeline = new RecordingSessionPipeline(_ => []);
        var actor = CreateBindingActor(sid, pipeline, detector);

        var payloadTs = new SlackEventTs("1234567890.000111");
        actor.Tell(new SlackApprovalResponse(
            ChannelId: new SlackChannelId("C-test"),
            ThreadTs: new SlackThreadTs("1000.1"),
            CallId: new Netclaw.Tools.ToolCallId("call-cold-redraw"),
            SelectedKey: ApprovalOptionKeys.Deny,
            SenderId: new SenderId("user-1"),
            RequesterSenderId: null,
            PromptMessageTs: payloadTs));

        await AwaitAssertAsync(() =>
        {
            // Approval routed to session.
            var feedback = pipeline.RecordedFeedback.OfType<ToolInteractionResponse>().ToList();
            Assert.Single(feedback);
            Assert.Equal("call-cold-redraw", feedback[0].CallId.Value);
            Assert.Equal(ApprovalOptionKeys.Deny, feedback[0].SelectedKey.Value);

            // Prompt redrawn using the payload-provided TS, with no action buttons.
            var update = Assert.Single(_replyClient.Updates);
            Assert.Equal(payloadTs, update.MessageTs);
            Assert.Contains("resolved", update.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Denied", update.Text, StringComparison.Ordinal);
            Assert.NotNull(update.Blocks);
            Assert.DoesNotContain(update.Blocks!, b => b is SlackNet.Blocks.ActionsBlock);
        }, cancellationToken: ct);
    }

    // Hot-path regression: when the binding still holds the original request,
    // the redraw uses the captured PromptMessageTs (not the payload), and the
    // resolved block includes verb/location detail from the request.
    [Fact]
    public async Task Hot_button_approval_response_redraws_prompt_via_pending_state()
    {
        var ct = TestContext.Current.CancellationToken;
        var detector = new ConfigurablePromptInjectionDetector(PromptInjectionResult.Safe());
        var sid = new SessionId("session-hot-redraw");
        var pipeline = new RecordingSessionPipeline(_ =>
        [
            new ToolInteractionRequest
            {
                SessionId = sid,
                Kind = "approval",
                CallId = new Netclaw.Tools.ToolCallId("call-hot-redraw"),
                ToolName = new Netclaw.Tools.ToolName("shell_execute"),
                DisplayText = "git status",
                RequesterSenderId = new SenderId("user-1"),
                Options =
                [
                    new ToolInteractionOption(ApprovalOptionKeys.ApproveOnceKey, ApprovalOptionKeys.ApproveOnceLabel),
                    new ToolInteractionOption(ApprovalOptionKeys.DenyKey, ApprovalOptionKeys.DenyLabel)
                ]
            }
        ]);
        var actor = CreateBindingActor(sid, pipeline, detector);

        // Wait until the prompt has been posted (and PromptMessageTs is captured).
        await AwaitAssertAsync(() => Assert.Single(_replyClient.Posts), cancellationToken: ct);

        // Send a button click WITHOUT a payload TS — must still redraw because the
        // binding has captured the TS in _pendingApprovalRequests.
        actor.Tell(new SlackApprovalResponse(
            ChannelId: new SlackChannelId("C-test"),
            ThreadTs: new SlackThreadTs("1000.1"),
            CallId: new Netclaw.Tools.ToolCallId("call-hot-redraw"),
            SelectedKey: ApprovalOptionKeys.ApproveOnce,
            SenderId: new SenderId("user-1"),
            RequesterSenderId: null,
            PromptMessageTs: null));

        await AwaitAssertAsync(() =>
        {
            var update = Assert.Single(_replyClient.Updates);
            // RecordingSlackReplyClient's PostThreadReplyWithTsAsync returns "fake.ts".
            Assert.Equal(new SlackEventTs("fake.ts"), update.MessageTs);
            // Full resolved block: includes the verb and tool name from the request.
            Assert.Contains("shell_execute", update.Text, StringComparison.Ordinal);
            Assert.Contains("git status", update.Text, StringComparison.Ordinal);
        }, cancellationToken: ct);
    }

    [Fact]
    public async Task Recovered_text_approval_response_redraws_prompt_via_persisted_messageTs()
    {
        var ct = TestContext.Current.CancellationToken;
        var detector = new ConfigurablePromptInjectionDetector(PromptInjectionResult.Safe());
        var sid = new SessionId("session-recovered-text-redraw");

        var initialPipeline = new RecordingSessionPipeline(_ =>
        [
            new ToolInteractionRequest
            {
                SessionId = sid,
                Kind = "approval",
                CallId = new Netclaw.Tools.ToolCallId("call-recovered-text-redraw"),
                ToolName = new Netclaw.Tools.ToolName("shell_execute"),
                DisplayText = "git status",
                RequesterSenderId = new SenderId("user-1"),
                Options =
                [
                    new ToolInteractionOption(ApprovalOptionKeys.ApproveOnceKey, ApprovalOptionKeys.ApproveOnceLabel),
                    new ToolInteractionOption(ApprovalOptionKeys.DenyKey, ApprovalOptionKeys.DenyLabel)
                ]
            }
        ]);

        var firstActor = CreateBindingActor(sid, initialPipeline, detector);
        await AwaitAssertAsync(() => Assert.Single(_replyClient.Posts), cancellationToken: ct);

        var stopProbe = CreateTestProbe("slack-recovered-text-stop");
        stopProbe.Watch(firstActor);
        Sys.Stop(firstActor);
        await stopProbe.ExpectTerminatedAsync(firstActor, cancellationToken: ct);

        var recoveryPipeline = new RecordingSessionPipeline(_ => []);
        var recoveredActor = CreateBindingActor(sid, recoveryPipeline, detector);
        recoveredActor.Tell(CreateInboundMessage("A", "user-1"), TestActor);

        await AwaitAssertAsync(() =>
        {
            var feedback = recoveryPipeline.RecordedFeedback.OfType<ToolInteractionResponse>().ToList();
            Assert.Single(feedback);
            Assert.Equal("call-recovered-text-redraw", feedback[0].CallId.Value);
            Assert.Equal(ApprovalOptionKeys.ApproveOnce, feedback[0].SelectedKey.Value);

            var update = Assert.Single(_replyClient.Updates);
            Assert.Equal(new SlackEventTs("fake.ts"), update.MessageTs);
            Assert.Contains("resolved", update.Text, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(update.Blocks);
            Assert.DoesNotContain(update.Blocks!, block => block is SlackNet.Blocks.ActionsBlock);

            // The cold-spawn redraw now pulls the tool name + display text out of
            // the persisted PendingApprovalPromptTracked record, so the resolved
            // banner regains the Tool/Request detail the hot path renders. This
            // pins the wire-level guarantee end-to-end: the binding cold-recovers
            // those fields from its journal and threads them into the builder.
            Assert.Contains("shell_execute", update.Text, StringComparison.Ordinal);
            Assert.Contains("git status", update.Text, StringComparison.Ordinal);
        }, cancellationToken: ct);
    }

    // Code-review regression (#939): on the cold-spawn path, a non-requester
    // click MUST NOT redraw the prompt. The session is the authority on whether
    // the sender is allowed; the binding awaits the result before touching the
    // UI. A CommandNack with WrongRequester surfaces the warning text but the
    // buttons stay live for the legitimate requester.
    [Fact]
    public async Task Cold_button_approval_response_skips_redraw_on_wrong_requester_nack()
    {
        var ct = TestContext.Current.CancellationToken;
        var detector = new ConfigurablePromptInjectionDetector(PromptInjectionResult.Safe());
        var sid = new SessionId("session-cold-wrong-requester");

        var pipeline = new RecordingSessionPipeline(_ => [])
        {
            ResponseFactory = (_, _) =>
                Task.FromResult<ISessionResponse>(CommandNack.For(sid, ApprovalNackReasons.WrongRequester))
        };
        var actor = CreateBindingActor(sid, pipeline, detector);

        actor.Tell(new SlackApprovalResponse(
            ChannelId: new SlackChannelId("C-test"),
            ThreadTs: new SlackThreadTs("1000.1"),
            CallId: new Netclaw.Tools.ToolCallId("call-cold-wrong-requester"),
            SelectedKey: ApprovalOptionKeys.ApproveOnce,
            SenderId: new SenderId("attacker"),
            RequesterSenderId: null,
            PromptMessageTs: new SlackEventTs("1234567890.000222")));

        // Wait for the session interaction + the local wrong-requester warning post.
        await AwaitAssertAsync(() =>
        {
            Assert.Single(pipeline.RecordedFeedback.OfType<ToolInteractionResponse>());
            // The wrong-requester warning is posted as a new thread reply.
            Assert.Contains(_replyClient.Posts, p => p.Text.Contains("Only the requesting user", StringComparison.Ordinal));
        }, cancellationToken: ct);

        // Crucially: no UpdateThreadMessageAsync — the original prompt is untouched.
        Assert.Empty(_replyClient.Updates);
    }

    // Code-review regression (#939): a stale re-click on an already-resolved
    // prompt MUST NOT overwrite the resolution banner with a new (rejected)
    // decision. Session Nack on any reason (not just WrongRequester) skips the
    // redraw.
    [Fact]
    public async Task Cold_button_approval_response_skips_redraw_on_stale_call_nack()
    {
        var ct = TestContext.Current.CancellationToken;
        var detector = new ConfigurablePromptInjectionDetector(PromptInjectionResult.Safe());
        var sid = new SessionId("session-cold-stale-click");

        var pipeline = new RecordingSessionPipeline(_ => [])
        {
            ResponseFactory = (_, _) =>
                Task.FromResult<ISessionResponse>(CommandNack.For(sid, "no_pending_call"))
        };
        var actor = CreateBindingActor(sid, pipeline, detector);

        actor.Tell(new SlackApprovalResponse(
            ChannelId: new SlackChannelId("C-test"),
            ThreadTs: new SlackThreadTs("1000.1"),
            CallId: new Netclaw.Tools.ToolCallId("call-stale"),
            SelectedKey: ApprovalOptionKeys.Deny,
            SenderId: new SenderId("user-1"),
            RequesterSenderId: null,
            PromptMessageTs: new SlackEventTs("1234567890.000333")));

        await AwaitAssertAsync(
            () => Assert.Single(pipeline.RecordedFeedback.OfType<ToolInteractionResponse>()),
            cancellationToken: ct);

        Assert.Empty(_replyClient.Updates);
    }

    private sealed class BlockingProcessingRenderer : IChannelOutputRenderer
    {
        private readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ChannelDescriptorKey Key => ChannelDescriptorKey.FromChannelType(ChannelType.Slack);

        public ValueTask RenderAsync(
            ChannelOutputRenderRequest request,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask(_blocked.Task);
        }
    }

    private sealed class OrderedProcessingRenderer : IChannelOutputRenderer
    {
        private readonly object _lock = new();
        private readonly TaskCompletionSource _firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _secondStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<bool> _states = [];

        public ChannelDescriptorKey Key => ChannelDescriptorKey.FromChannelType(ChannelType.Slack);
        public Task FirstStarted => _firstStarted.Task;
        public Task SecondStarted => _secondStarted.Task;
        public IReadOnlyList<bool> States
        {
            get { lock (_lock) return _states.ToList(); }
        }

        public void ReleaseFirst() => _releaseFirst.TrySetResult();

        public ValueTask RenderAsync(
            ChannelOutputRenderRequest request,
            CancellationToken cancellationToken = default)
        {
            var state = Assert.IsType<ProcessingStateOutput>(request.Output).IsProcessing;
            int invocation;
            lock (_lock)
            {
                _states.Add(state);
                invocation = _states.Count;
            }

            if (invocation == 1)
            {
                _firstStarted.TrySetResult();
                return new ValueTask(_releaseFirst.Task);
            }

            _secondStarted.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    // TestKit stops the actor system only after AfterAllAsync returns, and it fails
    // the test when AfterAllAsync takes more than 5 seconds. Delete the directories
    // after TestKit has disposed, and not in AfterAllAsync.
    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        try
        {
            await base.DisposeAsync();
        }
        finally
        {
            foreach (var dir in _testTempDirs)
                await dir.DisposeAsync();
            _testTempDirs.Clear();
        }
    }
}

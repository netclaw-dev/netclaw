// -----------------------------------------------------------------------
// <copyright file="ChannelStopHandshakeTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Actor;
using Akka.Hosting;
using Akka.Hosting.TestKit;
using Akka.Persistence.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Netclaw.Actors.Channels;
using Netclaw.Actors.Hosting;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Tests.Channels.TestHelpers;
using Netclaw.Channels.Discord;
using Netclaw.Channels.Mattermost;
using Netclaw.Channels.Slack;
using Netclaw.Configuration;
using Netclaw.Security;
using Netclaw.Tests.Utilities;
using Netclaw.Tools;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Tests.Channels;

/// <summary>
/// A binding stops with its session, and a conversation stops with its last binding. Each asks its parent first, so a
/// test takes the place of the parent and decides what arrives between the request and the grant.
/// </summary>
public sealed class ChannelStopHandshakeTests(ITestOutputHelper output) : TestKit(output: output), IAsyncDisposable
{
    private static readonly SlackChannelId Channel = new("C-TEST");
    private static readonly SlackThreadTs Thread = new("1000.1");
    private static readonly SessionId Session = new("C-TEST/1000.1");

    private readonly TestSessionTempDirectory _tempDir = TestSlackGatewayDeps.NewTestPaths();
    private readonly RecordingSlackReplyClient _replies = new();
    private readonly SessionIngressGate _ingressGate = new();

    protected override void ConfigureServices(HostBuilderContext context, IServiceCollection services) { }

    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        => builder.WithInMemoryJournal().WithInMemorySnapshotStore();

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        try
        {
            await base.DisposeAsync();
        }
        finally
        {
            await _tempDir.DisposeAsync();
        }
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    /// <summary>
    /// The message arrives between the request and the grant. The binding stays for its reply, but only until the next
    /// session stops. A binding that waits without end would stay in memory when no reply comes.
    /// </summary>
    [Fact]
    public async Task A_binding_stays_for_a_late_message_until_the_next_session_stops()
    {
        var pipeline = new RecordingSessionPipeline(_ => []);
        var (parent, binding) = await StartBindingAsync(pipeline);
        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);

        binding.Tell(Inbound("Are you there?"));
        binding.Tell(StopGranted.Instance);

        await parent.ExpectMsgAsync(StopWithdrawn.Instance, cancellationToken: Cancellation);
        // The join starts a session when none exists, so a later SessionDeactivated is certain.
        await AwaitAssertAsync(() => Assert.Equal((1, 1, 1),
                (pipeline.CapturedInputs.Count, pipeline.RejoinCount, pipeline.ActivationCount)),
            cancellationToken: Cancellation);

        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);
        await AssertStopsAsync(binding);
    }

    [Fact]
    public async Task A_binding_stays_when_a_new_session_already_speaks()
    {
        var pipeline = new RecordingSessionPipeline(_ => []);
        var (parent, binding) = await StartBindingAsync(pipeline);
        binding.Tell(Inbound("Are you there?"));
        await AwaitAssertAsync(() => Assert.Single(pipeline.CapturedInputs), cancellationToken: Cancellation);
        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);

        pipeline.EmitOutput(new TextOutput("first part") { SessionId = Session });
        await AwaitAssertAsync(() => Assert.Contains(_replies.Posts, post => post.Text == "first part"),
            cancellationToken: Cancellation);
        binding.Tell(StopGranted.Instance);

        await parent.ExpectMsgAsync(StopWithdrawn.Instance, cancellationToken: Cancellation);
        await AssertPostsReplyAsync(pipeline);
    }

    /// <summary>The binding prepares slowly, for example because of a large file, while the last turn ends.</summary>
    [Fact]
    public async Task An_output_that_is_older_than_the_message_does_not_count_as_its_reply()
    {
        var pipeline = new RecordingSessionPipeline(_ => []);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (parent, binding) = await StartBindingAsync(pipeline, new ConfigurablePromptInjectionDetector(async (_, _, _) =>
        {
            started.SetResult();
            await release.Task;
            return PromptInjectionResult.Safe();
        }), EmptyThreadHistoryFetcher.Instance);
        binding.Tell(Inbound("Are you there?"));
        await started.Task.WaitAsync(Cancellation);
        pipeline.EmitOutput(new TurnCompleted { SessionId = Session, TurnNumber = new TurnNumber(1), OpenChildRunIds = [] });
        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await AwaitAssertAsync(() => Assert.Equal(2, ((ActorRefWithCell)binding).Underlying.NumberOfMessages),
            cancellationToken: Cancellation);

        release.SetResult();
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);
        binding.Tell(StopGranted.Instance);

        await parent.ExpectMsgAsync(StopWithdrawn.Instance, cancellationToken: Cancellation);
        await AssertPostsReplyAsync(pipeline);
    }

    /// <summary>The session can act on an answer after the wait for its verdict ends.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_binding_joins_the_session_before_an_approval_answer_and_stays_for_its_result(bool verdictArrives)
    {
        var joinsBeforeAnswer = -1;
        var pipeline = new RecordingSessionPipeline(_ => []);
        pipeline.ResponseFactory = (answer, _) =>
        {
            joinsBeforeAnswer = pipeline.RejoinCount;
            return verdictArrives
                ? Task.FromResult<ISessionResponse>(CommandAck.For(answer.SessionId))
                : Task.FromException<ISessionResponse>(new TimeoutException("no verdict"));
        };
        var (parent, binding) = await StartBindingAsync(pipeline);

        binding.Tell(ApprovalClick);
        await AwaitAssertAsync(() => Assert.Single(pipeline.RecordedFeedback), cancellationToken: Cancellation);
        await AssertStaysAsync(pipeline, parent, binding);
        Assert.Equal(1, joinsBeforeAnswer);
        await AssertPostsReplyAsync(pipeline);
    }

    /// <summary>A refused answer starts no work. It must not hide other work that still waits for its reply.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_binding_does_not_stay_for_a_refused_approval_answer(bool otherWorkWaits)
    {
        var pipeline = new RecordingSessionPipeline(_ => [])
        {
            ResponseFactory = (answer, _) => Task.FromResult<ISessionResponse>(
                CommandNack.For(answer.SessionId, ApprovalNackReasons.AlreadyAnswered))
        };
        var (parent, binding) = await StartBindingAsync(pipeline);
        if (otherWorkWaits)
            binding.Tell(Inbound("Are you there?"));
        binding.Tell(ApprovalClick);
        await AwaitAssertAsync(() => Assert.Single(pipeline.RecordedFeedback), cancellationToken: Cancellation);

        if (otherWorkWaits)
        {
            await AssertStaysAsync(pipeline, parent, binding);
            return;
        }

        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);
        await AssertStopsAsync(binding);
    }

    [Fact]
    public async Task A_binding_stays_for_the_reply_to_a_reminder()
    {
        var pipeline = new RecordingSessionPipeline(_ => []);
        var (parent, binding) = await StartBindingAsync(pipeline);
        binding.Tell(new DeliverTrustedSessionTurn(Session, "Send the report", new MessageSource
        {
            ChannelType = ChannelType.Slack,
            SenderId = new SenderId("reminder"),
            ChannelId = Channel.Value,
            Audience = TrustAudience.Team,
            Boundary = TrustBoundary.Team,
            Principal = PrincipalClassification.Operator,
            Provenance = new SourceProvenance(TransportAuthenticity.Verified, PayloadTaint.Trusted),
            ReceivedAt = TimeProvider.System.GetUtcNow()
        }));
        await AwaitAssertAsync(() => Assert.Single(pipeline.CapturedInputs), cancellationToken: Cancellation);

        await AssertStaysAsync(pipeline, parent, binding);
    }

    /// <summary>A binding that starts late gives the newest message of its thread to the session by itself.</summary>
    [Fact]
    public async Task A_binding_stays_for_the_reply_to_a_message_from_the_thread_history()
    {
        var pipeline = new RecordingSessionPipeline(_ => []);
        var history = new RecordingThreadHistoryFetcher();
        history.SetHistory([
            new ChannelInput
            {
                SenderId = new SenderId("U-USER"),
                ChannelId = Channel.Value,
                MessageId = $"{Channel.Value}:1000.2",
                Audience = TrustAudience.Team,
                Boundary = TrustBoundary.Team,
                Principal = PrincipalClassification.UntrustedExternal,
                Provenance = new SourceProvenance(TransportAuthenticity.Verified, PayloadTaint.Public),
                Contents = [new Microsoft.Extensions.AI.TextContent("Are you there?")],
                ReceivedAt = TimeProvider.System.GetUtcNow()
            }
        ]);
        var (parent, binding) = await StartBindingAsync(pipeline, SafePromptInjectionDetector.Instance, history);
        await AwaitAssertAsync(() => Assert.Single(pipeline.CapturedInputs), cancellationToken: Cancellation);

        await AssertStaysAsync(pipeline, parent, binding);
        await AssertPostsReplyAsync(pipeline);
    }

    /// <summary>No session starts while the daemon stops, so a wait for its reply would hold the binding for nothing.</summary>
    [Fact]
    public async Task A_binding_stops_during_a_daemon_restart_even_when_a_reply_is_missing()
    {
        var pipeline = new RecordingSessionPipeline(_ => []);
        var (parent, binding) = await StartBindingAsync(pipeline);
        binding.Tell(Inbound("Are you there?"));
        await AwaitAssertAsync(() => Assert.Single(pipeline.CapturedInputs), cancellationToken: Cancellation);
        Assert.True(_ingressGate.TryClose(SessionIngressGate.RestartInProgressMessage));

        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);

        await AssertStopsAsync(binding);
    }

    /// <summary>
    /// The parent creates the binding first and forwards its message after that. A null text is a click on Approve, and
    /// "A" is an approval as text. A new session gets no drain request, so an answer would start its tool.
    /// </summary>
    [Theory]
    [InlineData("Are you there?")]
    [InlineData("A")]
    [InlineData(null)]
    public async Task A_binding_that_starts_during_a_daemon_restart_answers_only_with_the_notice(string? text)
    {
        Assert.True(_ingressGate.TryClose(SessionIngressGate.RestartInProgressMessage));
        var parent = CreateTestProbe();
        var pipeline = new RecordingSessionPipeline(_ => []) { IngressGate = _ingressGate };
        var binding = parent.ChildActorOf(
            SlackThreadBindingActor.CreateProps(Session, Channel, Thread, Dependencies(pipeline)),
            cancellationToken: Cancellation);
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);

        binding.Tell(text is null ? ApprovalClick : Inbound(text));
        await AssertStopsAsync(binding);

        AssertOnlyRestartNotice(pipeline);
    }

    /// <summary>The session of this binding stopped, so an answer would go to a new session.</summary>
    [Fact]
    public async Task A_binding_sends_no_approval_answer_after_its_session_stopped_for_a_daemon_restart()
    {
        var pipeline = new RecordingSessionPipeline(_ => []);
        var (parent, binding) = await StartBindingAsync(pipeline);
        Assert.True(_ingressGate.TryClose(SessionIngressGate.RestartInProgressMessage));
        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);

        binding.Tell(ApprovalClick);
        await AssertStopsAsync(binding);

        AssertOnlyRestartNotice(pipeline);
    }

    [Theory]
    [InlineData(ChannelType.Slack)]
    [InlineData(ChannelType.Discord)]
    [InlineData(ChannelType.Mattermost)]
    public async Task A_conversation_stays_for_a_late_message_and_stops_after_its_last_binding(ChannelType channelType)
    {
        var parent = CreateTestProbe();
        var bindings = CreateTestProbe();
        var conversation = parent.ChildActorOf(
            ConversationProps(channelType, Props.Create(() => new ReportingChild(bindings.Ref))),
            cancellationToken: Cancellation);
        conversation.Tell(MessageFor(channelType, "first"), TestActor);
        await StopBindingAsync();

        conversation.Tell(MessageFor(channelType, "second"), TestActor);
        conversation.Tell(StopGranted.Instance);

        await parent.ExpectMsgAsync(StopWithdrawn.Instance, cancellationToken: Cancellation);
        await StopBindingAsync();
        await AssertStopsAsync(conversation);

        async Task StopBindingAsync()
        {
            Sys.Stop((await bindings.ExpectMsgAsync<ChildMessage>(cancellationToken: Cancellation)).Child);
            await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);
        }
    }

    /// <summary>Each parent holds a message for a child that stops, and gives it to the child that lives after that.</summary>
    [Theory]
    [InlineData(ChannelType.Slack, true)]
    [InlineData(ChannelType.Slack, false)]
    [InlineData(ChannelType.Discord, true)]
    [InlineData(ChannelType.Discord, false)]
    [InlineData(ChannelType.Mattermost, true)]
    [InlineData(ChannelType.Mattermost, false)]
    public async Task A_parent_gives_a_held_message_to_the_child_that_lives(ChannelType channelType, bool isGateway)
    {
        var children = CreateTestProbe();
        var parent = StartParent(channelType, isGateway, Props.Create(() => new ReportingChild(children.Ref)));
        parent.Tell(MessageFor(channelType, "first"), TestActor);
        var first = (await children.ExpectMsgAsync<ChildMessage>(cancellationToken: Cancellation)).Child;

        await HoldAsync("second", first);
        Sys.Stop(first);
        var second = await children.ExpectMsgAsync<ChildMessage>(cancellationToken: Cancellation);
        Assert.NotEqual(first, second.Child);
        Assert.IsNotType<StopGranted>(second.Message);

        await HoldAsync("third message", second.Child);
        parent.Tell(StopWithdrawn.Instance, second.Child);
        var third = await children.ExpectMsgAsync<ChildMessage>(cancellationToken: Cancellation);
        Assert.Equal(second.Child, third.Child);
        Assert.IsNotType<StopGranted>(third.Message);

        async Task HoldAsync(string text, IActorRef child)
        {
            parent.Tell(StopRequest.Instance, child);
            Assert.IsType<StopGranted>((await children.ExpectMsgAsync<ChildMessage>(cancellationToken: Cancellation)).Message);
            parent.Tell(MessageFor(channelType, text), TestActor);
            parent.Tell(new Identify(text), TestActor);
            await ExpectMsgAsync<ActorIdentity>(cancellationToken: Cancellation);
        }
    }

    /// <summary>
    /// A restart drops the stop grant that failed, and then nothing ends the hold. Each parent stops a child that fails
    /// during a hold, so the held message goes to a new child.
    /// </summary>
    [Theory]
    [InlineData(ChannelType.Slack, true)]
    [InlineData(ChannelType.Slack, false)]
    [InlineData(ChannelType.Discord, true)]
    [InlineData(ChannelType.Discord, false)]
    [InlineData(ChannelType.Mattermost, true)]
    [InlineData(ChannelType.Mattermost, false)]
    public async Task A_parent_stops_a_child_that_fails_on_its_stop_grant(ChannelType channelType, bool isGateway)
    {
        var children = CreateTestProbe();
        var parent = StartParent(channelType, isGateway, Props.Create(() => new FailsOnStopGrant(children.Ref)));
        parent.Tell(MessageFor(channelType, "first"), TestActor);
        var first = (await children.ExpectMsgAsync<ChildMessage>(cancellationToken: Cancellation)).Child;

        parent.Tell(StopRequest.Instance, first);
        parent.Tell(MessageFor(channelType, "second"), TestActor);

        var second = await children.ExpectMsgAsync<ChildMessage>(cancellationToken: Cancellation);
        Assert.NotEqual(first, second.Child);
    }

    private IActorRef StartParent(ChannelType channelType, bool isGateway, Props child)
    {
        return Sys.ActorOf(isGateway ? GatewayProps(channelType, child) : ConversationProps(channelType, child));
    }

    private Props GatewayProps(ChannelType channelType, Props conversation)
    {
        var pipeline = new RecordingSessionPipeline(_ => []);
        return channelType switch
        {
            ChannelType.Slack => SlackGatewayActor.CreateProps(
                Dependencies(pipeline) with { ConversationPropsFactory = (_, _) => conversation }),
            ChannelType.Discord => DiscordGatewayActor.CreateProps(
                DiscordDependencies(pipeline) with { ConversationPropsFactory = (_, _) => conversation }),
            _ => MattermostGatewayActor.CreateProps(
                MattermostDependencies(pipeline) with { ConversationPropsFactory = (_, _) => conversation })
        };
    }

    private Props ConversationProps(ChannelType channelType, Props binding)
    {
        var pipeline = new RecordingSessionPipeline(_ => []);
        return channelType switch
        {
            ChannelType.Slack => SlackConversationActor.CreateProps(Channel,
                Dependencies(pipeline) with { ThreadPropsFactory = (_, _, _, _) => binding }),
            ChannelType.Discord => DiscordConversationActor.CreateProps(new DiscordChannelId(Channel.Value),
                DiscordDependencies(pipeline) with { SessionPropsFactory = (_, _, _, _, _, _) => binding }),
            _ => MattermostConversationActor.CreateProps(new MattermostChannelId(Channel.Value),
                MattermostDependencies(pipeline) with { SessionPropsFactory = (_, _, _, _) => binding })
        };
    }

    private Task<(Akka.TestKit.TestProbe Parent, IActorRef Binding)> StartBindingAsync(RecordingSessionPipeline pipeline)
        => StartBindingAsync(pipeline, SafePromptInjectionDetector.Instance, EmptyThreadHistoryFetcher.Instance);

    private async Task<(Akka.TestKit.TestProbe Parent, IActorRef Binding)> StartBindingAsync(
        RecordingSessionPipeline pipeline, IPromptInjectionDetector detector, IThreadHistoryFetcher history)
    {
        var parent = CreateTestProbe();
        var binding = parent.ChildActorOf(SlackThreadBindingActor.CreateProps(
            Session, Channel, Thread,
            Dependencies(pipeline) with { PromptInjectionDetector = detector, ThreadHistoryFetcher = history }));
        await pipeline.Created.WaitAsync(Cancellation);
        // The binding answers only after it holds the created pipeline.
        binding.Tell(new Identify("pipeline ready"), TestActor);
        await ExpectMsgAsync<ActorIdentity>(cancellationToken: Cancellation);
        return (parent, binding);
    }

    private async Task AssertStaysAsync(RecordingSessionPipeline pipeline, Akka.TestKit.TestProbe parent, IActorRef binding)
    {
        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);
        binding.Tell(StopGranted.Instance);
        await parent.ExpectMsgAsync(StopWithdrawn.Instance, cancellationToken: Cancellation);
    }

    private void AssertOnlyRestartNotice(RecordingSessionPipeline pipeline)
    {
        Assert.Equal(SessionIngressGate.RestartInProgressMessage, Assert.Single(_replies.Posts).Text);
        Assert.Empty(pipeline.RecordedFeedback);
        Assert.Empty(pipeline.CapturedInputs);
    }

    private async Task AssertStopsAsync(IActorRef child)
    {
        var watcher = CreateTestProbe();
        watcher.Watch(child);
        child.Tell(StopGranted.Instance);
        await watcher.ExpectTerminatedAsync(child, TimeSpan.FromSeconds(10), cancellationToken: Cancellation);
    }

    private async Task AssertPostsReplyAsync(RecordingSessionPipeline pipeline)
    {
        pipeline.EmitOutput(new TextOutput("the reply") { SessionId = Session });
        await AwaitAssertAsync(() => Assert.Contains(_replies.Posts, post => post.Text == "the reply"),
            cancellationToken: Cancellation);
        Assert.Equal(1, pipeline.CreateCount);
    }

    private SlackGatewayDependencies Dependencies(ISessionPipeline pipeline) => TestSlackGatewayDeps.Create(
        _tempDir.Paths,
        _replies,
        pipeline,
        new SlackChannelOptions
        {
            Enabled = true,
            MentionOnly = false,
            AllowedChannelIds = [Channel.Value],
            BotToken = new SensitiveString("xoxb-test")
        },
        _ingressGate,
        defaultChannelId: null,
        TestSlackGatewayDeps.DefaultAudienceProfiles,
        new NullContentScanner(),
        SafePromptInjectionDetector.Instance,
        EmptyThreadHistoryFetcher.Instance,
        httpClient: null);

    private DiscordGatewayDependencies DiscordDependencies(ISessionPipeline pipeline)
    {
        var replies = new RecordingDiscordReplyClient();
        return new DiscordGatewayDependencies(
            Pipeline: pipeline,
            IngressGate: _ingressGate,
            TimeProvider: TimeProvider.System,
            Options: new DiscordChannelOptions
            {
                Enabled = true,
                MentionOnly = false,
                AllowedChannelIds = [Channel.Value]
            },
            DefaultChannelId: null,
            ChannelRegistry: TestChannelRegistries.DiscordWithProcessingRenderer(replies),
            ReplyClient: replies,
            ContentScanner: new NullContentScanner(),
            AudienceProfiles: TestDiscordGatewayDeps.DefaultAudienceProfiles,
            ModelCapabilities: TestDiscordGatewayDeps.DefaultVisionCapableModel,
            StorageResolver: new TestSessionStorageResolver(_tempDir.Paths),
            PromptInjectionDetector: SafePromptInjectionDetector.Instance);
    }

    private MattermostGatewayDependencies MattermostDependencies(ISessionPipeline pipeline)
    {
        var replies = new RecordingMattermostReplyClient();
        return new MattermostGatewayDependencies(
            Pipeline: pipeline,
            IngressGate: _ingressGate,
            TimeProvider: TimeProvider.System,
            Options: new MattermostChannelOptions
            {
                Enabled = true,
                MentionOnly = false,
                AllowedChannelIds = [Channel.Value]
            },
            DefaultChannelId: null,
            ChannelRegistry: TestChannelRegistries.MattermostWithProcessingRenderer(replies),
            ReplyClient: replies,
            ContentScanner: new NullContentScanner(),
            AudienceProfiles: TestMattermostGatewayDeps.DefaultAudienceProfiles,
            ModelCapabilities: TestMattermostGatewayDeps.DefaultVisionCapableModel,
            StorageResolver: new TestSessionStorageResolver(_tempDir.Paths),
            PromptInjectionDetector: SafePromptInjectionDetector.Instance,
            BotUsername: null);
    }

    private static object MessageFor(ChannelType channelType, string text) => channelType switch
    {
        ChannelType.Slack => GatewayMessage($"1000.{text.Length}", text),
        ChannelType.Discord => new DiscordGatewayMessage(
            EventId: new DiscordEventId($"event-{text}"),
            ChannelId: new DiscordChannelId(Channel.Value),
            ReplyChannelId: new DiscordReplyChannelId("REPLY-TEST"),
            MessageId: new DiscordMessageId($"message-{text}"),
            ThreadOrMessageId: new DiscordThreadOrMessageId("THREAD-TEST"),
            RootMessageId: null,
            SenderId: new DiscordUserId("U-USER"),
            IsBotMessage: false,
            IsDirectMessage: false,
            ContainsBotMention: false,
            Text: text,
            ReceivedAt: TimeProvider.System.GetUtcNow()),
        _ => new MattermostGatewayMessage(
            EventId: new MattermostEventId($"event-{text}"),
            ChannelId: new MattermostChannelId(Channel.Value),
            PostId: new MattermostPostId($"post-{text}"),
            RootPostId: new MattermostRootPostId("root-1"),
            SenderId: new MattermostUserId("U-USER"),
            IsBotMessage: false,
            IsDirectMessage: false,
            ContainsBotMention: false,
            Text: text,
            ReceivedAt: TimeProvider.System.GetUtcNow())
    };

    private static SlackInboundMessage GatewayMessage(string eventTs, string text) => new(
        Kind: SlackInboundKind.Message,
        EventId: new SlackEventId($"event-{eventTs}"),
        ChannelId: Channel,
        ThreadTs: Thread,
        EventTs: new SlackEventTs(eventTs),
        UserId: new SlackUserId("U-USER"),
        BotId: null,
        Text: text,
        Subtype: null,
        Hidden: false,
        IsDirectMessage: false);

    private static SlackApprovalResponse ApprovalClick => new(
        Channel, Thread, new ToolCallId("call-1"), ApprovalOptionKeys.ApproveOnce, new SenderId("U-USER"));

    private static SlackThreadInbound Inbound(string text) => new(
        SessionId: Session,
        EventId: new SlackEventId("event-1"),
        TurnId: new Netclaw.Actors.Protocol.TurnId("turn-1"),
        SenderId: new SenderId("U-USER"),
        Audience: TrustAudience.Team,
        Principal: PrincipalClassification.UntrustedExternal,
        Provenance: new SourceProvenance(TransportAuthenticity.Verified, PayloadTaint.Public)
        {
            SourceKind = new SourceKind("slack")
        },
        Text: text,
        ReceivedAt: TimeProvider.System.GetUtcNow());

    private sealed record ChildMessage(IActorRef Child, object Message);

    private sealed class ReportingChild : ReceiveActor
    {
        public ReportingChild(IActorRef report)
            => ReceiveAny(message => report.Tell(new ChildMessage(Self, message)));
    }

    private sealed class FailsOnStopGrant : ReceiveActor
    {
        public FailsOnStopGrant(IActorRef report)
        {
            Receive<StopGranted>(_ => throw new InvalidOperationException("The child failed on its stop grant."));
            ReceiveAny(message => report.Tell(new ChildMessage(Self, message)));
        }
    }
}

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

    [Fact]
    public async Task An_idle_binding_stops_after_its_parent_grants_the_stop()
    {
        var pipeline = new RecordingSessionPipeline(_ => []);
        var (parent, binding) = await StartBindingAsync(pipeline);

        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);

        await AssertStopsAsync(binding);
    }

    [Fact]
    public async Task A_binding_stays_for_the_reply_to_a_message_that_the_old_session_did_not_read()
    {
        var pipeline = new RecordingSessionPipeline(_ => []);
        var (parent, binding) = await StartBindingAsync(pipeline);
        binding.Tell(Inbound("Are you there?"));
        await AwaitAssertAsync(() => Assert.Single(pipeline.CapturedInputs), cancellationToken: Cancellation);

        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);
        binding.Tell(StopGranted.Instance);

        await parent.ExpectMsgAsync(StopWithdrawn.Instance, cancellationToken: Cancellation);
        await AssertPostsReplyAsync(pipeline);
    }

    /// <summary>A binding that waits for one more output would stay in memory when the new session sends none.</summary>
    [Fact]
    public async Task A_binding_that_stayed_stops_with_the_next_session_when_that_session_sent_no_output()
    {
        var pipeline = new RecordingSessionPipeline(_ => []);
        var (parent, binding) = await StartBindingAsync(pipeline);
        binding.Tell(Inbound("Are you there?"));
        await AwaitAssertAsync(() => Assert.Single(pipeline.CapturedInputs), cancellationToken: Cancellation);
        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);
        binding.Tell(StopGranted.Instance);
        await parent.ExpectMsgAsync(StopWithdrawn.Instance, cancellationToken: Cancellation);
        // The join starts a session when none exists, so a later SessionDeactivated is certain.
        await AwaitAssertAsync(() => Assert.Equal((1, 1), (pipeline.RejoinCount, pipeline.ActivationCount)),
            cancellationToken: Cancellation);

        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);

        await AssertStopsAsync(binding);
    }

    [Fact]
    public async Task A_binding_stays_when_a_message_arrives_between_the_stop_request_and_the_grant()
    {
        var pipeline = new RecordingSessionPipeline(_ => []);
        var (parent, binding) = await StartBindingAsync(pipeline);
        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);

        binding.Tell(Inbound("Are you there?"));
        binding.Tell(StopGranted.Instance);

        await parent.ExpectMsgAsync(StopWithdrawn.Instance, cancellationToken: Cancellation);
        await AwaitAssertAsync(() => Assert.Single(pipeline.CapturedInputs), cancellationToken: Cancellation);
        await AssertPostsReplyAsync(pipeline);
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

    /// <summary>A session can finish its work before the binding sees that it took the work.</summary>
    [Fact]
    public async Task A_result_that_arrives_before_the_verdict_counts_as_the_reply()
    {
        var pipeline = new RecordingSessionPipeline(_ => []);
        var (parent, binding) = await StartBindingAsync(pipeline);
        pipeline.ResponseFactory = async (answer, _) =>
        {
            pipeline.EmitOutput(new TextOutput("the result") { SessionId = Session });
            pipeline.EmitOutput(new TurnCompleted { SessionId = Session, TurnNumber = new TurnNumber(1), OpenChildRunIds = [] });
            await AwaitAssertAsync(() => Assert.True(((ActorRefWithCell)binding).Underlying.NumberOfMessages >= 2),
                cancellationToken: Cancellation);
            return CommandAck.For(answer.SessionId);
        };
        binding.Tell(new SlackApprovalResponse(Channel, Thread, new ToolCallId("call-1"),
            ApprovalOptionKeys.ApproveOnce, new SenderId("U-USER")));
        await AwaitAssertAsync(() => Assert.Contains(_replies.Posts, post => post.Text == "the result"),
            cancellationToken: Cancellation);

        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);

        await AssertStopsAsync(binding);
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

        binding.Tell(new SlackApprovalResponse(Channel, Thread, new ToolCallId("call-1"),
            ApprovalOptionKeys.ApproveOnce, new SenderId("U-USER")));
        await AwaitAssertAsync(() => Assert.Single(pipeline.RecordedFeedback), cancellationToken: Cancellation);
        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);
        binding.Tell(StopGranted.Instance);

        await parent.ExpectMsgAsync(StopWithdrawn.Instance, cancellationToken: Cancellation);
        Assert.Equal(1, joinsBeforeAnswer);
        await AssertPostsReplyAsync(pipeline);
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

        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);
        binding.Tell(StopGranted.Instance);

        await parent.ExpectMsgAsync(StopWithdrawn.Instance, cancellationToken: Cancellation);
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

        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);
        binding.Tell(StopGranted.Instance);

        await parent.ExpectMsgAsync(StopWithdrawn.Instance, cancellationToken: Cancellation);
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

    /// <summary>The binding waits for its streams before it stops. A message in that time used to disappear.</summary>
    [Fact]
    public async Task A_message_for_a_binding_that_drains_goes_to_the_next_binding()
    {
        var pipeline = new RecordingSessionPipeline(_ => []);
        pipeline.InstallDrainOutput(new TextOutput("tail") { SessionId = Session });
        var gateway = Sys.ActorOf(SlackGatewayActor.CreateProps(Dependencies(pipeline)));
        gateway.Tell(GatewayMessage("1000.2", "first"), TestActor);
        await AwaitAssertAsync(() => Assert.Single(pipeline.CapturedInputs), cancellationToken: Cancellation);
        pipeline.EmitOutput(new TurnCompleted { SessionId = Session, TurnNumber = new TurnNumber(1), OpenChildRunIds = [] });

        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await pipeline.DrainStarted.WaitAsync(Cancellation);
        await RouteAsync(gateway, GatewayMessage("1000.3", "second"), GatewayMessage("1000.4", "third"));
        pipeline.ReleaseDrainOutput();

        await AwaitAssertAsync(() => Assert.Equal(["first", "second", "third"],
                pipeline.CapturedInputs.Select(input => input.ExecutableText)),
            TimeSpan.FromSeconds(10), cancellationToken: Cancellation);
        Assert.Equal(2, pipeline.CreateCount);
    }

    [Fact]
    public async Task A_held_message_gets_the_restart_notice_when_the_daemon_starts_to_restart()
    {
        var pipeline = new RecordingSessionPipeline(_ => []) { IngressGate = _ingressGate };
        pipeline.InstallDrainOutput(new TextOutput("tail") { SessionId = Session });
        var gateway = Sys.ActorOf(SlackGatewayActor.CreateProps(Dependencies(pipeline)));
        gateway.Tell(GatewayMessage("1000.2", "first"), TestActor);
        await AwaitAssertAsync(() => Assert.Single(pipeline.CapturedInputs), cancellationToken: Cancellation);
        pipeline.EmitOutput(new TurnCompleted { SessionId = Session, TurnNumber = new TurnNumber(1), OpenChildRunIds = [] });
        pipeline.EmitOutput(new SessionDeactivated { SessionId = Session });
        await pipeline.DrainStarted.WaitAsync(Cancellation);
        var conversation = await RouteAsync(gateway, GatewayMessage("1000.3", "second"));

        Assert.True(_ingressGate.TryClose(SessionIngressGate.RestartInProgressMessage));
        Watch(conversation);
        pipeline.ReleaseDrainOutput();

        await ExpectTerminatedAsync(conversation, TimeSpan.FromSeconds(10), cancellationToken: Cancellation);
        Assert.Single(_replies.Posts, post => post.Text == SessionIngressGate.RestartInProgressMessage);
        Assert.Single(pipeline.CapturedInputs);
    }

    /// <summary>The parent creates the binding first and forwards the held message after that.</summary>
    [Fact]
    public async Task A_binding_that_cannot_start_during_a_restart_waits_for_the_message_that_created_it()
    {
        Assert.True(_ingressGate.TryClose(SessionIngressGate.RestartInProgressMessage));
        var parent = CreateTestProbe();
        var pipeline = new RecordingSessionPipeline(_ => []) { IngressGate = _ingressGate };
        var binding = parent.ChildActorOf(
            SlackThreadBindingActor.CreateProps(Session, Channel, Thread, Dependencies(pipeline)),
            cancellationToken: Cancellation);
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);

        binding.Tell(Inbound("Are you there?"));
        await AssertStopsAsync(binding);

        Assert.Single(_replies.Posts, post => post.Text == SessionIngressGate.RestartInProgressMessage);
    }

    [Theory]
    [InlineData(ChannelType.Slack)]
    [InlineData(ChannelType.Discord)]
    [InlineData(ChannelType.Mattermost)]
    public async Task A_conversation_stops_after_its_last_binding_when_its_parent_grants_the_stop(ChannelType channelType)
    {
        var (parent, conversation, _) = await StartConversationAsync(channelType);
        await StopFirstBindingAsync(parent, conversation);

        await AssertStopsAsync(conversation);
    }

    [Theory]
    [InlineData(ChannelType.Slack)]
    [InlineData(ChannelType.Discord)]
    [InlineData(ChannelType.Mattermost)]
    public async Task A_conversation_stays_when_a_message_arrives_between_the_stop_request_and_the_grant(
        ChannelType channelType)
    {
        var (parent, conversation, bindings) = await StartConversationAsync(channelType);
        await StopFirstBindingAsync(parent, conversation);

        conversation.Tell(MessageFor(channelType, "second"), TestActor);
        conversation.Tell(StopGranted.Instance);

        await parent.ExpectMsgAsync(StopWithdrawn.Instance, cancellationToken: Cancellation);
        await bindings.ExpectMsgAsync<ChildMessage>(cancellationToken: Cancellation);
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

    // The conversation routed each message when it answers the last query.
    private async Task<IActorRef> RouteAsync(IActorRef gateway, params SlackInboundMessage[] messages)
    {
        foreach (var message in messages)
            gateway.Tell(message, TestActor);
        gateway.Tell(new Identify("gateway"), TestActor);
        await ExpectMsgAsync<ActorIdentity>(cancellationToken: Cancellation);
        var conversation = await Sys.ActorSelection($"{gateway.Path}/{Channel.Value}")
            .ResolveOne(TimeSpan.FromSeconds(5), Cancellation);
        conversation.Tell(new Identify("conversation"), TestActor);
        await ExpectMsgAsync<ActorIdentity>(cancellationToken: Cancellation);
        return conversation;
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

    private async Task<(Akka.TestKit.TestProbe Parent, IActorRef Conversation, Akka.TestKit.TestProbe Bindings)>
        StartConversationAsync(ChannelType channelType)
    {
        var parent = CreateTestProbe();
        var bindings = CreateTestProbe();
        var conversation = parent.ChildActorOf(
            ConversationProps(channelType, Props.Create(() => new ReportingChild(bindings.Ref))));
        conversation.Tell(MessageFor(channelType, "first"), TestActor);
        await bindings.ExpectMsgAsync<ChildMessage>(cancellationToken: Cancellation);
        return (parent, conversation, bindings);
    }

    private async Task StopFirstBindingAsync(Akka.TestKit.TestProbe parent, IActorRef conversation)
    {
        Sys.ActorSelection(conversation.Path / "*").Tell(PoisonPill.Instance);
        await parent.ExpectMsgAsync(StopRequest.Instance, cancellationToken: Cancellation);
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
}

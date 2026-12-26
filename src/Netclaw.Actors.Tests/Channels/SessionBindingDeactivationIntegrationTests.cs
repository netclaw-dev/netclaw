// -----------------------------------------------------------------------
// <copyright file="SessionBindingDeactivationIntegrationTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Actor;
using Akka.Streams;
using Akka.Streams.Dsl;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Netclaw.Actors.Channels;
using Netclaw.Actors.Hosting;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Sessions;
using Netclaw.Actors.Tests.Channels.TestHelpers;
using Netclaw.Actors.Tests.Sessions;
using Netclaw.Channels;
using Netclaw.Channels.Discord;
using Netclaw.Channels.Slack;
using Netclaw.Configuration;
using Netclaw.Security;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Tests.Channels;

public sealed class SessionBindingDeactivationIntegrationTests : LlmSessionTestBase
{
    private readonly FakeChatClient _chatClient = new();
    private readonly SessionStopHook _stopHook = new();

    public SessionBindingDeactivationIntegrationTests(ITestOutputHelper output) : base(output)
    {
    }

    protected override void ConfigureSessionServices(IServiceCollection services)
    {
        services.AddSingleton<IChatClientProvider>(new TestChatClientProvider(_chatClient));
        services.AddSingleton(new ModelCapabilities
        {
            ModelId = "fake-model",
            ContextWindowTokens = 128_000
        });
        services.AddSingleton(new SessionConfig
        {
            IdleTimeout = TimeSpan.FromHours(1),
            Tuning = new SessionTuning
            {
                SnapshotInterval = 5,
                TitleGenerationInterval = 0
            }
        });
        services.AddSingleton<ISystemPromptProvider>(new StaticSystemPromptProvider(
            "You are a test assistant."));
        services.AddSingleton<ISessionLifecycleObserver>(_stopHook);
    }

    /// <summary>
    /// The message enters the gateway after the session commits to stop. The session, the binding, and the conversation
    /// all stop at that time, and each of them can drop the message.
    /// </summary>
    [Fact]
    public async Task Slack_message_that_arrives_while_its_session_stops_gets_a_posted_reply()
    {
        var channelId = new SlackChannelId("C-TEST");
        var replyClient = new RecordingSlackReplyClient();
        var gateway = Sys.ActorOf(SlackGatewayActor.CreateProps(SlackDependencies(channelId, replyClient)));
        gateway.Tell(SlackMessage(channelId, "1000.2", "Reply before session shutdown"), TestActor);
        await AwaitAssertAsync(() => Assert.Contains(replyClient.Posts, post => post.Text.Contains(
                "Response #1", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(15), cancellationToken: TestContext.Current.CancellationToken);
        _stopHook.OnStop = () => gateway.Tell(SlackMessage(channelId, "1000.3", "Are you there?"), TestActor);

        await StopWhenIdleAsync(SessionIdFormat.Build(channelId.Value, "1000.1"));

        await AwaitAssertAsync(() => Assert.Contains(replyClient.Posts, post => post.Text.Contains(
                "Response #2", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(15), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, _chatClient.CallCount);
        Assert.True(_stopHook.Reports[^1], "The session that replied is reported as inactive.");
    }

    [Fact]
    public async Task Discord_message_that_arrives_while_its_session_stops_gets_a_posted_reply()
    {
        var channelId = new DiscordChannelId("CH-TEST");
        var replyClient = new RecordingDiscordReplyClient();
        var gateway = Sys.ActorOf(DiscordGatewayActor.CreateProps(DiscordDependencies(channelId, replyClient)));
        gateway.Tell(DiscordMessage(channelId, "message-1", "Reply before session shutdown"), TestActor);
        await AwaitAssertAsync(() => Assert.Contains(replyClient.Posts, post => post.Text.Contains(
                "Response #1", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(15), cancellationToken: TestContext.Current.CancellationToken);
        _stopHook.OnStop = () => gateway.Tell(DiscordMessage(channelId, "message-2", "Are you there?"), TestActor);

        await StopWhenIdleAsync(SessionIdFormat.Build(channelId.Value, "THREAD-TEST"));

        await AwaitAssertAsync(() => Assert.Contains(replyClient.Posts, post => post.Text.Contains(
                "Response #2", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(15), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, _chatClient.CallCount);
        Assert.True(_stopHook.Reports[^1], "The session that replied is reported as inactive.");
    }

    /// <summary>
    /// The streams of a binding outlive a session actor. An approval answer has no join of its own, so the binding uses
    /// this one, and the next session then has a subscriber.
    /// </summary>
    [Fact]
    public async Task A_live_pipeline_can_join_the_session_actor_that_follows()
    {
        var sessionId = new SessionId("C-TEST/rejoin");
        var outputs = CreateTestProbe();
        await using var pipeline = await Host.Services.GetRequiredService<ISessionPipeline>().CreateAsync(
            sessionId, new SessionPipelineOptions { ChannelType = ChannelType.Slack }, Sys.Materializer(),
            TestContext.Current.CancellationToken);
        _ = pipeline.Output.RunForeach(output => outputs.Tell(output), Sys.Materializer());
        await outputs.ExpectMsgAsync<SessionJoined>(TimeSpan.FromSeconds(10),
            cancellationToken: TestContext.Current.CancellationToken);

        await StopSessionAsync(sessionId);
        pipeline.Rejoin();
        await outputs.ExpectMsgAsync<SessionJoined>(TimeSpan.FromSeconds(10),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal([true, false], _stopHook.Reports);

        await StopSessionAsync(sessionId);
        pipeline.RejoinNewSession();
        await outputs.ExpectMsgAsync<SessionJoined>(TimeSpan.FromSeconds(10),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal([true, false, false, true], _stopHook.Reports);
    }

    // The observer joins the session, so the idle signal goes only to a session that finished its turn.
    private async Task StopWhenIdleAsync(SessionId sessionId)
    {
        var observer = CreateTestProbe();
        await JoinAsync(observer, sessionId, OutputFilter.Full);
        var session = await ResolveSessionAsync(sessionId);
        await AwaitAssertAsync(async () =>
        {
            session.Tell(ReceiveTimeout.Instance);
            await observer.ExpectMsgAsync<SessionDeactivated>(TimeSpan.FromSeconds(1),
                cancellationToken: TestContext.Current.CancellationToken);
        }, TimeSpan.FromSeconds(15), cancellationToken: TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Slack_binding_stops_after_its_real_session_passivates()
    {
        var channelId = new SlackChannelId("C-TEST");
        var threadTs = new SlackThreadTs("1000.1");
        var sessionId = SessionIdFormat.Build(channelId.Value, threadTs.Value);
        var replyClient = new RecordingSlackReplyClient();
        var sessionObserver = CreateTestProbe("slack-session-output");
        await JoinSessionAsync(
            ActorRegistry.Get<SessionManagerActorKey>(),
            sessionObserver,
            sessionId,
            OutputFilter.Full);
        var gateway = Sys.ActorOf(SlackGatewayActor.CreateProps(SlackDependencies(channelId, replyClient)));
        var bindingName = Uri.EscapeDataString(threadTs.Value);
        gateway.Tell(SlackMessage(channelId, "1000.2", "Reply before session shutdown"), TestActor);

        await AwaitAssertAsync(() =>
        {
            Assert.Contains(replyClient.Posts, post => post.Text.Contains(
                "Response #1", StringComparison.Ordinal));
        }, TimeSpan.FromSeconds(15), cancellationToken: TestContext.Current.CancellationToken);
        await sessionObserver.FishForMessageAsync<TurnCompleted>(
            _ => true,
            TimeSpan.FromSeconds(15),
            cancellationToken: TestContext.Current.CancellationToken);
        var parent = await Sys.ActorSelection($"{gateway.Path}/{channelId.Value}")
            .ResolveOne(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        var binding = await Sys.ActorSelection($"{parent.Path}/{bindingName}")
            .ResolveOne(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        var bindingWatcher = CreateTestProbe("slack-binding-watch");
        bindingWatcher.Watch(binding);
        await AssertBindingSurvivesReceiveTimeoutAsync(binding);

        var parentWatcher = CreateTestProbe("slack-parent-watch");
        parentWatcher.Watch(parent);
        parent.Tell(ReceiveTimeout.Instance);
        parent.Tell(SlackMessage(channelId, "1000.3", "Reply after parent timeout"), TestActor);
        await sessionObserver.FishForMessageAsync<TurnCompleted>(
            _ => true,
            TimeSpan.FromSeconds(15),
            cancellationToken: TestContext.Current.CancellationToken);

        var session = await ResolveSessionAsync(sessionId);
        var sessionWatcher = CreateTestProbe("slack-session-watch");
        sessionWatcher.Watch(session);
        session.Tell(ReceiveTimeout.Instance);

        await sessionObserver.ExpectMsgAsync<SessionDeactivated>(
            TimeSpan.FromSeconds(15),
            cancellationToken: TestContext.Current.CancellationToken);
        await sessionWatcher.ExpectTerminatedAsync(
            session,
            TimeSpan.FromSeconds(15),
            cancellationToken: TestContext.Current.CancellationToken);
        await bindingWatcher.ExpectTerminatedAsync(
            binding,
            TimeSpan.FromSeconds(15),
            cancellationToken: TestContext.Current.CancellationToken);
        await parentWatcher.ExpectTerminatedAsync(
            parent,
            TimeSpan.FromSeconds(15),
            cancellationToken: TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Discord_binding_stops_after_its_real_session_passivates()
    {
        var channelId = new DiscordChannelId("CH-TEST");
        var threadId = new DiscordThreadOrMessageId("THREAD-TEST");
        var sessionId = SessionIdFormat.Build(channelId.Value, threadId.Value);
        var replyClient = new SignalDiscordReplyClient();
        var sessionObserver = CreateTestProbe("discord-session-output");
        await JoinSessionAsync(
            ActorRegistry.Get<SessionManagerActorKey>(),
            sessionObserver,
            sessionId,
            OutputFilter.Full);
        var gateway = Sys.ActorOf(DiscordGatewayActor.CreateProps(DiscordDependencies(channelId, replyClient)));
        var bindingName = Uri.EscapeDataString($"{channelId.Value}:{threadId.Value}");
        gateway.Tell(DiscordMessage(channelId, "message-1", "Reply before session shutdown"), TestActor);

        var postedReply = await replyClient.FirstPost.Task.WaitAsync(
            TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.Contains("Response #1", postedReply.Text, StringComparison.Ordinal);
        await sessionObserver.FishForMessageAsync<TurnCompleted>(
            _ => true,
            TimeSpan.FromSeconds(15),
            cancellationToken: TestContext.Current.CancellationToken);
        var parent = await Sys.ActorSelection($"{gateway.Path}/{channelId.Value}")
            .ResolveOne(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        var binding = await Sys.ActorSelection($"{parent.Path}/{bindingName}")
            .ResolveOne(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        var bindingWatcher = CreateTestProbe("discord-binding-watch");
        bindingWatcher.Watch(binding);
        await AssertBindingSurvivesReceiveTimeoutAsync(binding);

        var parentWatcher = CreateTestProbe("discord-parent-watch");
        parentWatcher.Watch(parent);
        parent.Tell(ReceiveTimeout.Instance);
        parent.Tell(DiscordMessage(channelId, "message-2", "Reply after parent timeout"), TestActor);
        await sessionObserver.FishForMessageAsync<TurnCompleted>(
            _ => true,
            TimeSpan.FromSeconds(15),
            cancellationToken: TestContext.Current.CancellationToken);

        var session = await ResolveSessionAsync(sessionId);
        var sessionWatcher = CreateTestProbe("discord-session-watch");
        sessionWatcher.Watch(session);
        session.Tell(ReceiveTimeout.Instance);

        await sessionObserver.ExpectMsgAsync<SessionDeactivated>(
            TimeSpan.FromSeconds(15),
            cancellationToken: TestContext.Current.CancellationToken);
        await sessionWatcher.ExpectTerminatedAsync(
            session,
            TimeSpan.FromSeconds(15),
            cancellationToken: TestContext.Current.CancellationToken);
        await bindingWatcher.ExpectTerminatedAsync(
            binding,
            TimeSpan.FromSeconds(15),
            cancellationToken: TestContext.Current.CancellationToken);
        await parentWatcher.ExpectTerminatedAsync(
            parent,
            TimeSpan.FromSeconds(15),
            cancellationToken: TestContext.Current.CancellationToken);
    }

    private SlackGatewayDependencies SlackDependencies(SlackChannelId channelId, ISlackReplyClient replyClient) => new(
        Pipeline: Host.Services.GetRequiredService<ISessionPipeline>(),
        IngressGate: null,
        TimeProvider: TimeProvider.System,
        Options: new SlackChannelOptions
        {
            Enabled = true,
            MentionOnly = false,
            AllowedChannelIds = [channelId.Value],
            AllowDirectMessages = true,
            BotToken = new SensitiveString("xoxb-test")
        },
        BotUserId: new SlackUserId("U-BOT"),
        DefaultChannelId: null,
        ChannelRegistry: TestChannelRegistries.SlackWithProcessingRenderer(replyClient),
        ReplyClient: replyClient,
        ContentScanner: new NullContentScanner(),
        ThreadHistoryFetcher: EmptyThreadHistoryFetcher.Instance,
        AudienceProfiles: TestSlackGatewayDeps.DefaultAudienceProfiles,
        ModelCapabilities: TestSlackGatewayDeps.DefaultTextOnlyModel,
        StorageResolver: new TestSessionStorageResolver(TestPaths),
        PromptInjectionDetector: SafePromptInjectionDetector.Instance);

    private static SlackInboundMessage SlackMessage(SlackChannelId channelId, string eventTs, string text) => new(
        Kind: SlackInboundKind.Message,
        EventId: new SlackEventId($"event-{eventTs}"),
        ChannelId: channelId,
        ThreadTs: new SlackThreadTs("1000.1"),
        EventTs: new SlackEventTs(eventTs),
        UserId: new SlackUserId("U-USER"),
        BotId: null,
        Text: text,
        Subtype: null,
        Hidden: false,
        IsDirectMessage: false);

    private DiscordGatewayDependencies DiscordDependencies(DiscordChannelId channelId, IDiscordReplyClient replyClient) => new(
        Pipeline: Host.Services.GetRequiredService<ISessionPipeline>(),
        IngressGate: null,
        TimeProvider: TimeProvider.System,
        Options: new DiscordChannelOptions
        {
            Enabled = true,
            MentionOnly = false,
            AllowedChannelIds = [channelId.Value]
        },
        DefaultChannelId: null,
        ChannelRegistry: TestChannelRegistries.DiscordWithProcessingRenderer(replyClient),
        ReplyClient: replyClient,
        ContentScanner: new NullContentScanner(),
        AudienceProfiles: TestDiscordGatewayDeps.DefaultAudienceProfiles,
        ModelCapabilities: TestDiscordGatewayDeps.DefaultVisionCapableModel,
        StorageResolver: new TestSessionStorageResolver(TestPaths),
        PromptInjectionDetector: SafePromptInjectionDetector.Instance);

    private static DiscordGatewayMessage DiscordMessage(DiscordChannelId channelId, string messageId, string text) => new(
        EventId: new DiscordEventId($"event-{messageId}"),
        ChannelId: channelId,
        ReplyChannelId: new DiscordReplyChannelId("REPLY-TEST"),
        MessageId: new DiscordMessageId(messageId),
        ThreadOrMessageId: new DiscordThreadOrMessageId("THREAD-TEST"),
        RootMessageId: null,
        SenderId: new DiscordUserId("USER-TEST"),
        IsBotMessage: false,
        IsDirectMessage: false,
        ContainsBotMention: false,
        Text: text,
        ReceivedAt: TimeProvider.System.GetUtcNow());

    private async Task<IActorRef> ResolveSessionAsync(SessionId sessionId)
    {
        var escapedId = Uri.EscapeDataString(sessionId.Value);
        return await Sys.ActorSelection($"/user/session-manager/{escapedId}")
            .ResolveOne(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
    }

    private async Task AssertBindingSurvivesReceiveTimeoutAsync(IActorRef binding)
    {
        var timeoutProbe = CreateTestProbe("binding-timeout-probe");
        binding.Tell(ReceiveTimeout.Instance, timeoutProbe.Ref);
        binding.Tell(new Identify("binding-survives-timeout"), timeoutProbe.Ref);
        var identity = await timeoutProbe.ExpectMsgAsync<ActorIdentity>(
            TimeSpan.FromSeconds(15), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(binding, identity.Subject);
    }

    private sealed class TestChatClientProvider(IChatClient client) : IChatClientProvider
    {
        public IChatClient GetClient(ModelRole role) => client;
    }

    private sealed class SignalDiscordReplyClient : IDiscordReplyClient
    {
        public TaskCompletionSource<DiscordPostMessage> FirstPost { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<DiscordPostResult> PostReplyAsync(
            DiscordPostMessage message,
            CancellationToken cancellationToken = default)
        {
            FirstPost.TrySetResult(message);
            return Task.FromResult(new DiscordPostResult(MessageId: new DiscordMessageId("message-test")));
        }

        public Task SetThreadNameAsync(
            DiscordReplyChannelId threadChannelId,
            string name,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task UpdateMessageAsync(
            DiscordReplyChannelId channelId,
            DiscordMessageId messageId,
            string text,
            bool removeComponents = false,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task TriggerTypingAsync(
            DiscordReplyChannelId channelId,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<DiscordMessageId?> UploadFileAsync(
            DiscordFileUpload upload,
            CancellationToken cancellationToken = default)
            => Task.FromResult<DiscordMessageId?>(null);
    }
}

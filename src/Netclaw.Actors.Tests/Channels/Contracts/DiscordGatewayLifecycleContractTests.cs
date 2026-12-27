// -----------------------------------------------------------------------
// <copyright file="DiscordGatewayLifecycleContractTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Collections.Concurrent;
using Akka.Actor;
using Discord;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Netclaw.Channels.Discord;
using Netclaw.Channels.Discord.Transport;
using Xunit;

namespace Netclaw.Actors.Tests.Channels.Contracts;

public sealed class DiscordGatewayLifecycleContractTests(ITestOutputHelper output)
    : GatewayLifecycleContractTests(output)
{
    private FakeDiscordGatewayTransport _transport = null!;
    private RecordingGatewayEventSink _sink = null!;
    private FakeTimeProvider _timeProvider = null!;

    protected override IActorRef CreateLifecycleActor()
    {
        _transport = new FakeDiscordGatewayTransport { CurrentUserId = 42 };
        _sink = new RecordingGatewayEventSink();
        _timeProvider = new FakeTimeProvider();
        return Sys.ActorOf(DiscordNetGatewayLifecycleActor.CreateProps(
            _transport,
            _timeProvider,
            _sink,
            NullLogger.Instance));
    }

    protected override void AdvanceTimeProvider(TimeSpan offset) => _timeProvider.Advance(offset);

    protected override async Task<LifecycleSnapshotView> GetSnapshotAsync(IActorRef actor)
    {
        var snapshot = await actor.Ask<DiscordGatewaySnapshot>(
            DiscordNetGatewayLifecycleActor.GetSnapshot.Instance,
            TimeSpan.FromSeconds(3));
        return ToView(snapshot);
    }

    protected override async Task<LifecycleSnapshotView> ConnectAsync(IActorRef actor)
    {
        var snapshot = await actor.Ask<DiscordGatewaySnapshot>(
            new DiscordNetGatewayLifecycleActor.Connect("test-token"),
            TimeSpan.FromSeconds(3));
        return ToView(snapshot);
    }

    protected override Task DisconnectAsync(IActorRef actor) =>
        actor.Ask<DiscordGatewaySnapshot>(
            DiscordNetGatewayLifecycleActor.Disconnect.Instance,
            TimeSpan.FromSeconds(3));

    protected override async Task RaiseRuntimeDisconnectAsync(IActorRef actor, string reason)
    {
        // Discord.Net reconnects on its own after a transport drop, so the
        // lifecycle actor first re-enters Connecting and waits up to 30s for a
        // fresh READY before forcing the clean reconnect the contract expects.
        // Advance virtual time past that ready timeout to drive the decision.
        await _transport.RaiseDisconnectedAsync(new InvalidOperationException(reason));
        await GetSnapshotAsync(actor); // barrier: ready-timeout timer registered
        AdvanceScheduler(TimeSpan.FromSeconds(31));
    }

    protected override Task RaiseSpuriousReadySignalAsync()
    {
        _transport.ConnectionState = ConnectionState.Connected;
        return _transport.RaiseReadyAsync();
    }

    protected override Task RaiseIngressEventAsync() =>
        _transport.RaiseMessageReceivedAsync(CreateThreadMessage("hello", isUserMessage: true));

    protected override int ForwardedIngressCount => _sink.Messages.Count;

    protected override int CleanReconnectCount => _sink.CleanReconnectCount;

    protected override int ConnectionRestoredCount => _sink.ConnectionRestoredCount;

    protected override int TransportStartCount => _transport.StartCount;

    protected override string DisconnectedHealthDetail => "Discord gateway disconnected.";

    protected override void AssertSingleTransportSubscription()
    {
        Assert.Equal(1, _transport.LogSubscriberCount);
        Assert.Equal(1, _transport.ConnectedSubscriberCount);
        Assert.Equal(1, _transport.ReadySubscriberCount);
        Assert.Equal(1, _transport.DisconnectedSubscriberCount);
        Assert.Equal(1, _transport.MessageSubscriberCount);
        Assert.Equal(1, _transport.ButtonSubscriberCount);
    }

    protected override void AssertNoTransportSubscriptions()
    {
        Assert.Equal(0, _transport.LogSubscriberCount);
        Assert.Equal(0, _transport.ConnectedSubscriberCount);
        Assert.Equal(0, _transport.ReadySubscriberCount);
        Assert.Equal(0, _transport.DisconnectedSubscriberCount);
        Assert.Equal(0, _transport.MessageSubscriberCount);
        Assert.Equal(0, _transport.ButtonSubscriberCount);
    }

    protected override void DeferTransportStop() => _transport.DeferStop();

    protected override void ReleaseTransportStop() => _transport.ReleaseStop();

    [Fact]
    public async Task Spurious_connected_event_while_ready_triggers_clean_reconnect()
    {
        var actor = CreateLifecycleActor();
        var ready = await ConnectAsync(actor);
        Assert.True(ready.IsReady);

        // Discord.Net raising Connected outside a clean startup cycle (e.g. an
        // internally resumed session) must force a clean reconnect. Mattermost
        // treats Connected-while-Ready as benign, so this stays Discord-specific.
        await _transport.RaiseConnectedAsync();

        await AwaitAssertAsync(async () =>
        {
            var snapshot = await GetSnapshotAsync(actor);
            Assert.False(snapshot.IsReady);
            Assert.False(snapshot.IsConnected);
            Assert.Equal(1, CleanReconnectCount);
        }, cancellationToken: TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_ready_gateway_publishes_a_user_message_and_ignores_a_system_message()
    {
        var actor = CreateLifecycleActor();
        await ConnectAsync(actor);

        await _transport.RaiseMessageReceivedAsync(CreateThreadMessage("a person joined", isUserMessage: false));
        await _transport.RaiseMessageReceivedAsync(CreateThreadMessage("<@42> hello", isUserMessage: true));
        await GetSnapshotAsync(actor); // barrier: the actor handled both messages

        Assert.Equal(
            new DiscordGatewayMessage(
                EventId: new DiscordEventId("900"),
                ChannelId: new DiscordChannelId("444"),
                ReplyChannelId: new DiscordReplyChannelId("333"),
                MessageId: new DiscordMessageId("900"),
                ThreadOrMessageId: new DiscordThreadOrMessageId("333"),
                RootMessageId: null,
                SenderId: new DiscordUserId("700"),
                IsBotMessage: false,
                IsDirectMessage: false,
                ContainsBotMention: true,
                Text: "<@42> hello",
                ReceivedAt: _timeProvider.GetUtcNow(),
                Attachments: null,
                IsInThread: true),
            Assert.Single(_sink.Messages));
    }

    [Fact]
    public async Task A_click_reaches_the_channel_only_after_discord_accepts_the_defer()
    {
        var actor = CreateLifecycleActor();
        await ConnectAsync(actor);
        var defer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await _transport.RaiseButtonExecutedAsync(CreateClick("call-1", () => defer.Task));
        await GetSnapshotAsync(actor); // barrier: the actor started the defer
        Assert.Empty(_sink.Interactions);

        defer.SetResult();
        await AwaitAssertAsync(
            () => Assert.Equal("call-1", Assert.Single(_sink.Interactions).CallId),
            cancellationToken: TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_click_with_a_failed_defer_does_not_reach_the_channel(bool throwsBeforeTheTask)
    {
        var actor = CreateLifecycleActor();
        await ConnectAsync(actor);
        var failure = new TimeoutException("Cannot defer an interaction after 3 seconds.");

        await _transport.RaiseButtonExecutedAsync(CreateClick(
            "call-failed", throwsBeforeTheTask ? () => throw failure : () => Task.FromException(failure)));
        await _transport.RaiseButtonExecutedAsync(CreateClick("call-accepted", static () => Task.CompletedTask));

        // The actor handles the clicks in order, so the second answer proves the end of the first click.
        await AwaitAssertAsync(() => Assert.NotEmpty(_sink.Interactions), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("call-accepted", Assert.Single(_sink.Interactions).CallId);
    }

    private static DiscordChannelFacts Thread { get; } =
        new(new DiscordReplyChannelId("333"), new DiscordChannelId("444"), IsDirectMessage: false);

    private static DiscordReceivedMessage CreateThreadMessage(string text, bool isUserMessage) => new(
        MessageId: new DiscordMessageId("900"),
        Channel: Thread,
        SenderId: new DiscordUserId("700"),
        IsUserMessage: isUserMessage,
        IsBotMessage: false,
        Text: text,
        Attachments: []);

    private static DiscordButtonClick CreateClick(string callId, Func<Task> deferAsync) => new(
        InteractionId: 1,
        CustomId: $"{callId}|deny|",
        SenderId: new DiscordUserId("700"),
        PromptMessageId: new DiscordMessageId("900"),
        Channel: Thread,
        DeferAsync: deferAsync);

    private static LifecycleSnapshotView ToView(DiscordGatewaySnapshot snapshot) =>
        new(snapshot.IsConnected, snapshot.IsReady, snapshot.HealthDetail);

    private sealed class RecordingGatewayEventSink : IDiscordGatewayEventSink
    {
        public ConcurrentQueue<DiscordGatewayMessage> Messages { get; } = new();

        public ConcurrentQueue<DiscordGatewayInteraction> Interactions { get; } = new();

        public int CleanReconnectCount { get; private set; }

        public int ConnectionRestoredCount { get; private set; }

        public Task PublishMessageAsync(DiscordGatewayMessage message)
        {
            Messages.Enqueue(message);
            return Task.CompletedTask;
        }

        public Task PublishInteractionAsync(DiscordGatewayInteraction interaction)
        {
            Interactions.Enqueue(interaction);
            return Task.CompletedTask;
        }

        public Task PublishCleanReconnectRequiredAsync(string reason)
        {
            CleanReconnectCount++;
            return Task.CompletedTask;
        }

        public Task PublishConnectionRestoredAsync(DiscordGatewaySnapshot snapshot)
        {
            ConnectionRestoredCount++;
            return Task.CompletedTask;
        }
    }

    internal sealed class FakeDiscordGatewayTransport : IDiscordGatewayTransport
    {
        private Func<Task>? _connected;
        private Func<Task>? _ready;
        private Func<Exception, Task>? _disconnected;
        private Func<LogMessage, Task>? _log;
        private Func<DiscordReceivedMessage, Task>? _messageReceived;
        private Func<DiscordButtonClick, Task>? _buttonExecuted;
        private TaskCompletionSource? _pendingStop;

        public event Func<LogMessage, Task> Log
        {
            add
            {
                _log += value;
                LogSubscriberCount++;
            }
            remove
            {
                _log -= value;
                LogSubscriberCount--;
            }
        }

        public event Func<Task> Connected
        {
            add
            {
                _connected += value;
                ConnectedSubscriberCount++;
            }
            remove
            {
                _connected -= value;
                ConnectedSubscriberCount--;
            }
        }

        public event Func<Task> Ready
        {
            add
            {
                _ready += value;
                ReadySubscriberCount++;
            }
            remove
            {
                _ready -= value;
                ReadySubscriberCount--;
            }
        }

        public event Func<Exception, Task> Disconnected
        {
            add
            {
                _disconnected += value;
                DisconnectedSubscriberCount++;
            }
            remove
            {
                _disconnected -= value;
                DisconnectedSubscriberCount--;
            }
        }

        public event Func<DiscordReceivedMessage, Task>? MessageReceived
        {
            add
            {
                _messageReceived += value;
                MessageSubscriberCount++;
            }
            remove
            {
                _messageReceived -= value;
                MessageSubscriberCount--;
            }
        }

        public event Func<DiscordButtonClick, Task>? ButtonExecuted
        {
            add
            {
                _buttonExecuted += value;
                ButtonSubscriberCount++;
            }
            remove
            {
                _buttonExecuted -= value;
                ButtonSubscriberCount--;
            }
        }

        public ConnectionState ConnectionState { get; set; }

        public ulong? CurrentUserId { get; set; }

        public int StartCount { get; private set; }

        public int LogSubscriberCount { get; private set; }

        public int ConnectedSubscriberCount { get; private set; }

        public int ReadySubscriberCount { get; private set; }

        public int DisconnectedSubscriberCount { get; private set; }

        public int MessageSubscriberCount { get; private set; }

        public int ButtonSubscriberCount { get; private set; }

        public Task LoginAsync(string botToken) => Task.CompletedTask;

        public Task StartAsync()
        {
            // Mirror a successful gateway handshake: Discord.Net connects and
            // raises READY shortly after StartAsync.
            StartCount++;
            ConnectionState = ConnectionState.Connected;
            return RaiseReadyAsync();
        }

        public Task StopAsync()
        {
            if (_pendingStop is not null)
                return _pendingStop.Task;

            ConnectionState = ConnectionState.Disconnected;
            return Task.CompletedTask;
        }

        public Task LogoutAsync() => Task.CompletedTask;

        public void DeferStop() =>
            _pendingStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseStop()
        {
            ConnectionState = ConnectionState.Disconnected;
            var pending = _pendingStop;
            _pendingStop = null;
            pending?.TrySetResult();
        }

        public Task RaiseConnectedAsync() => _connected?.Invoke() ?? Task.CompletedTask;

        public Task RaiseReadyAsync() => _ready?.Invoke() ?? Task.CompletedTask;

        public Task RaiseDisconnectedAsync(Exception exception)
        {
            ConnectionState = ConnectionState.Disconnected;
            return _disconnected?.Invoke(exception) ?? Task.CompletedTask;
        }

        public Task RaiseMessageReceivedAsync(DiscordReceivedMessage message) =>
            _messageReceived?.Invoke(message) ?? Task.CompletedTask;

        public Task RaiseButtonExecutedAsync(DiscordButtonClick click) =>
            _buttonExecuted?.Invoke(click) ?? Task.CompletedTask;
    }
}

// -----------------------------------------------------------------------
// <copyright file="DiscordNetGatewayLifecycleActor.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Actor;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;
using Netclaw.Actors.Protocol;

namespace Netclaw.Channels.Discord.Transport;

internal interface IDiscordGatewayEventSink
{
    Task PublishMessageAsync(DiscordGatewayMessage message);

    Task PublishInteractionAsync(DiscordGatewayInteraction interaction);

    Task PublishCleanReconnectRequiredAsync(string reason);

    Task PublishConnectionRestoredAsync(DiscordGatewaySnapshot snapshot);
}

/// <summary>
/// The Discord socket. A message and a click cross this interface as plain records, so the lifecycle actor and its
/// tests need no Discord.Net socket entity.
/// </summary>
internal interface IDiscordGatewayTransport
{
    event Func<LogMessage, Task> Log;

    event Func<Task> Connected;

    event Func<Task> Ready;

    event Func<Exception, Task> Disconnected;

    event Func<DiscordReceivedMessage, Task>? MessageReceived;

    event Func<DiscordButtonClick, Task>? ButtonExecuted;

    ConnectionState ConnectionState { get; }

    ulong? CurrentUserId { get; }

    Task LoginAsync(string botToken);

    Task StartAsync();

    Task StopAsync();

    Task LogoutAsync();
}

internal sealed class DiscordSocketGatewayTransport : IDiscordGatewayTransport
{
    private readonly DiscordSocketClient _client;

    public DiscordSocketGatewayTransport(DiscordSocketClient client)
    {
        _client = client;
        _client.MessageReceived += message =>
            MessageReceived?.Invoke(ToReceivedMessage(message)) ?? Task.CompletedTask;
        _client.ButtonExecuted += component =>
            ButtonExecuted?.Invoke(ToButtonClick(component)) ?? Task.CompletedTask;
    }

    public event Func<LogMessage, Task> Log
    {
        add => _client.Log += value;
        remove => _client.Log -= value;
    }

    public event Func<Task> Connected
    {
        add => _client.Connected += value;
        remove => _client.Connected -= value;
    }

    public event Func<Task> Ready
    {
        add => _client.Ready += value;
        remove => _client.Ready -= value;
    }

    public event Func<Exception, Task> Disconnected
    {
        add => _client.Disconnected += value;
        remove => _client.Disconnected -= value;
    }

    public event Func<DiscordReceivedMessage, Task>? MessageReceived;

    public event Func<DiscordButtonClick, Task>? ButtonExecuted;

    public ConnectionState ConnectionState => _client.ConnectionState;

    public ulong? CurrentUserId => _client.CurrentUser?.Id;

    public Task LoginAsync(string botToken) => _client.LoginAsync(TokenType.Bot, botToken);

    public Task StartAsync() => _client.StartAsync();

    public Task StopAsync() => _client.StopAsync();

    public Task LogoutAsync() => _client.LogoutAsync();

    // Discord.Net gives no public constructor for a socket entity, so no unit test covers the three functions below.
    // Do not put a decision here. Return the raw facts, and decide in the lifecycle actor.

    private static DiscordReceivedMessage ToReceivedMessage(SocketMessage message) => new(
        MessageId: new DiscordMessageId(message.Id.ToString()),
        Channel: ToChannelFacts(message.Channel),
        SenderId: new DiscordUserId(message.Author.Id.ToString()),
        IsUserMessage: message is SocketUserMessage,
        IsBotMessage: message.Author.IsBot,
        Text: message.Content,
        Attachments: [.. message.Attachments.Select(static attachment => new DiscordFileReference(
            Name: attachment.Filename,
            MimeType: attachment.ContentType ?? "application/octet-stream",
            Size: attachment.Size,
            Url: attachment.Url))]);

    private static DiscordButtonClick ToButtonClick(SocketMessageComponent component) => new(
        InteractionId: component.Id,
        CustomId: component.Data.CustomId,
        SenderId: new DiscordUserId(component.User.Id.ToString()),
        PromptMessageId: new DiscordMessageId(component.Message.Id.ToString()),
        Channel: ToChannelFacts(component.Channel),
        DeferAsync: () => component.DeferAsync());

    // Discord.Net can give a null channel, or a thread with a null parent, when its cache does not hold the channel.
    // This function then throws, and Discord.Net logs the exception. A thread without its parent must not look like a
    // guild channel: the access check and the session address use the parent.
    private static DiscordChannelFacts ToChannelFacts(ISocketMessageChannel channel) => new(
        ChannelId: new DiscordReplyChannelId(channel.Id.ToString()),
        ThreadParentChannelId: channel is SocketThreadChannel thread
            ? new DiscordChannelId(thread.ParentChannel.Id.ToString())
            : null,
        IsDirectMessage: channel is IDMChannel);
}

/// <summary>
/// Discord gateway lifecycle: the shared state machine lives in
/// <see cref="ChannelLifecycleActor{TSnapshot,TConnectCommand}"/>. Discord's
/// start (login + StartAsync) does not imply readiness — the actor stays in
/// Connecting until Discord.Net raises an explicit READY event, guarded by a
/// 30-second ready timeout. Fatal gateway closes (bad token, missing intents)
/// disable auto-reconnect and stop the socket client.
/// </summary>
internal sealed class DiscordNetGatewayLifecycleActor :
    ChannelLifecycleActor<DiscordGatewaySnapshot, DiscordNetGatewayLifecycleActor.Connect>
{
    private readonly IDiscordGatewayTransport _client;
    private readonly IDiscordGatewayEventSink _eventSink;

    private DiscordUserId? _botUserId;
    private string? _botMentionTag;

    // Set only by HandleFatalClose, which lands in Disconnected with
    // auto-reconnect cancelled; the only way back out is an operator connect,
    // which resets it via ResetIdentityState. So it is always false on any
    // transition to Ready.
    private bool _fatalCloseHandled;

    public DiscordNetGatewayLifecycleActor(
        IDiscordGatewayTransport client,
        TimeProvider timeProvider,
        IDiscordGatewayEventSink eventSink,
        ILogger logger)
        : base("Discord", timeProvider, logger)
    {
        _client = client;
        _eventSink = eventSink;
    }

    public static Props CreateProps(
        IDiscordGatewayTransport client,
        TimeProvider timeProvider,
        IDiscordGatewayEventSink eventSink,
        ILogger logger) =>
        Props.Create(() => new DiscordNetGatewayLifecycleActor(client, timeProvider, eventSink, logger));

    /// <summary>Discord's start does not imply readiness; wait up to 30s for Discord.Net's READY event.</summary>
    protected override TimeSpan? ReadySignalTimeout => TimeSpan.FromSeconds(30);

    /// <summary>
    /// Discord.Net's <c>StopAsync</c> awaits a WebSocket close handshake. After
    /// a socket-exhaustion event the handshake can never complete, and the
    /// actor would otherwise sit in Disconnecting forever with no retry armed.
    /// </summary>
    protected override TimeSpan? StopTimeout => TimeSpan.FromSeconds(30);

    protected override bool IsTransportConnected => _client.ConnectionState == ConnectionState.Connected;

    protected override bool HasBotIdentity => _botUserId is not null && _botMentionTag is not null;

    protected override void SubscribeTransportEvents()
    {
        _client.Log += OnDiscordLogAsync;
        _client.Connected += OnConnectedAsync;
        _client.Ready += OnReadyAsync;
        _client.Disconnected += OnDisconnectedAsync;
        _client.MessageReceived += OnMessageReceivedAsync;
        _client.ButtonExecuted += OnButtonExecutedAsync;
    }

    protected override void UnsubscribeTransportEvents()
    {
        _client.Log -= OnDiscordLogAsync;
        _client.Connected -= OnConnectedAsync;
        _client.Ready -= OnReadyAsync;
        _client.Disconnected -= OnDisconnectedAsync;
        _client.MessageReceived -= OnMessageReceivedAsync;
        _client.ButtonExecuted -= OnButtonExecutedAsync;
    }

    protected override void RegisterCommonChannelHandlers()
    {
        Receive<DiscordLogReceived>(HandleLogReceived);
        Receive<DiscordButtonDeferFailed>(HandleButtonDeferFailed);
    }

    protected override void RegisterNotReadyIngressHandlers() =>
        Receive<IGatewayIngressMessage>(DropIngress);

    protected override void RegisterDisconnectedChannelHandlers()
    {
        Receive<DiscordConnected>(_ => RequestCleanReconnect(
            "Discord gateway reconnected outside a clean startup cycle; forcing a clean reconnect."));
        Receive<DiscordReady>(_ => RequestCleanReconnect(
            "Discord gateway received READY outside a clean startup cycle; forcing a clean reconnect."));
        Receive<DiscordDisconnected>(HandleDisconnectedWhileNotReady);
    }

    protected override void RegisterConnectingChannelHandlers()
    {
        Receive<DiscordConnected>(_ => HealthDetail = "Discord gateway connected; waiting for READY.");
        Receive<DiscordReady>(_ => HandleReadyWhileConnecting());
        Receive<DiscordDisconnected>(HandleDisconnectedWhileConnecting);
    }

    protected override void RegisterReadyChannelHandlers()
    {
        Receive<DiscordConnected>(_ => RequestCleanReconnect(
            "Discord gateway reconnected outside a clean startup cycle; forcing a clean reconnect."));
        Receive<DiscordReady>(_ => HandleReadyRefresh());
        Receive<DiscordDisconnected>(HandleDisconnectedWhileReady);
        Receive<DiscordMessageReceived>(HandleMessageReceived);
        Receive<DiscordButtonExecuted>(HandleButtonExecuted);
        Receive<DiscordButtonDeferred>(HandleButtonDeferred);
    }

    protected override void RegisterDisconnectingChannelHandlers()
    {
        Receive<DiscordConnected>(_ => { });
        Receive<DiscordReady>(_ => { });
        Receive<DiscordDisconnected>(_ => { });
    }

    private Task OnDiscordLogAsync(LogMessage logMessage)
    {
        SelfRef.Tell(new DiscordLogReceived(logMessage));
        return Task.CompletedTask;
    }

    private Task OnConnectedAsync()
    {
        SelfRef.Tell(DiscordConnected.Instance);
        return Task.CompletedTask;
    }

    private Task OnReadyAsync()
    {
        SelfRef.Tell(DiscordReady.Instance);
        return Task.CompletedTask;
    }

    private Task OnDisconnectedAsync(Exception exception)
    {
        SelfRef.Tell(new DiscordDisconnected(exception));
        return Task.CompletedTask;
    }

    private Task OnMessageReceivedAsync(DiscordReceivedMessage message)
    {
        SelfRef.Tell(new DiscordMessageReceived(message));
        return Task.CompletedTask;
    }

    private Task OnButtonExecutedAsync(DiscordButtonClick click)
    {
        SelfRef.Tell(new DiscordButtonExecuted(click));
        return Task.CompletedTask;
    }

    protected override async Task<object?> StartTransportAsync(Connect command)
    {
        await _client.LoginAsync(command.BotToken);
        await _client.StartAsync();
        return null;
    }

    protected override async Task StopTransportAsync()
    {
        await _client.StopAsync();
        await _client.LogoutAsync();
    }

    protected override ChannelConnectException ClassifyStartFailure(Exception exception) =>
        DiscordConnectFailureClassifier.Classify(exception);

    protected override void OnTransportStartSucceeded(object? startResult)
    {
        HealthDetail = _client.ConnectionState == ConnectionState.Connected
            ? "Discord gateway connected; waiting for READY."
            : "Discord gateway started; waiting for READY.";
    }

    protected override void ResetIdentityState()
    {
        _botUserId = null;
        _botMentionTag = null;
        _fatalCloseHandled = false;
    }

    protected override DiscordGatewaySnapshot CreateSnapshot(bool isConnected, bool isReady, string? healthDetail) =>
        new(
            IsConnected: isConnected,
            IsReady: isReady,
            HealthDetail: healthDetail,
            BotUserId: _botUserId);

    protected override Task PublishCleanReconnectRequiredAsync(string reason) =>
        _eventSink.PublishCleanReconnectRequiredAsync(reason);

    protected override Task PublishConnectionRestoredAsync(DiscordGatewaySnapshot snapshot) =>
        _eventSink.PublishConnectionRestoredAsync(snapshot);

    private void HandleReadyWhileConnecting()
    {
        if (!TryRefreshBotIdentity("READY"))
        {
            // Canonical transient-fail path for both operator-driven and
            // auto-retry connects: fail any pending ask, publish
            // CleanReconnectRequired, stop the transport, and land in
            // Disconnected with the auto-retry scheduled.
            RequestCleanReconnect(
                "Discord gateway reached READY, but Discord.Net did not expose the current bot identity.");
            return;
        }

        CompleteConnectToReady();
    }

    private void HandleReadyRefresh()
    {
        if (TryRefreshBotIdentity("READY"))
        {
            HealthDetail = null;
            return;
        }

        RequestCleanReconnect(
            "Discord gateway reached READY, but Discord.Net did not expose the current bot identity.");
    }

    private void HandleDisconnectedWhileReady(DiscordDisconnected disconnected)
    {
        var classified = DiscordConnectFailureClassifier.Classify(disconnected.Exception);
        if (classified.IsFatal)
        {
            HandleFatalClose(classified);
            return;
        }

        WaitForReadyAfterTransportDrop();
    }

    private void HandleDisconnectedWhileConnecting(DiscordDisconnected disconnected)
    {
        var classified = DiscordConnectFailureClassifier.Classify(disconnected.Exception);
        if (classified.IsFatal)
        {
            HandleFatalClose(classified);
            return;
        }

        HealthDetail = DisconnectedDetail;
    }

    private void HandleDisconnectedWhileNotReady(DiscordDisconnected disconnected)
    {
        var classified = DiscordConnectFailureClassifier.Classify(disconnected.Exception);
        if (classified.IsFatal)
        {
            HandleFatalClose(classified);
            return;
        }

        HealthDetail = DisconnectedDetail;
    }

    /// <summary>
    /// Discord.Net reconnects on its own after a transport drop, so re-enter
    /// Connecting (with a fresh attempt stamp and ready timeout) and wait for
    /// its READY instead of tearing the client down.
    /// </summary>
    private void WaitForReadyAfterTransportDrop()
    {
        HealthDetail = DisconnectedDetail;
        WaitForReadySignal();
    }

    private void HandleFatalClose(ChannelConnectException classified)
    {
        HealthDetail = classified.Message;
        CancelReadySignalTimer();
        CancelAutoReconnect();
        FailPendingConnect(classified);
        BecomeDisconnectedBehavior();

        if (_fatalCloseHandled)
            return;

        _fatalCloseHandled = true;
        Logger.LogError(classified, "Gateway closed fatally: {Reason}", classified.Message);
        BeginStopAfterFatalClose();
    }

    private void BeginStopAfterFatalClose()
    {
        var self = Self;
        Task stopTask;
        try
        {
            stopTask = StopTransportAsync();
        }
        catch (Exception ex)
        {
            self.Tell(new DispatchFailed("Discord fatal-close stop", ex));
            return;
        }

        stopTask.ContinueWith(
            task =>
            {
                if (!task.IsCompletedSuccessfully)
                    self.Tell(new DispatchFailed("Discord fatal-close stop", UnwrapTaskException(task)));
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void HandleLogReceived(DiscordLogReceived received)
    {
        var logMessage = received.LogMessage;
        var level = logMessage.Severity switch
        {
            LogSeverity.Critical => LogLevel.Critical,
            LogSeverity.Error => LogLevel.Error,
            LogSeverity.Warning => LogLevel.Warning,
            LogSeverity.Info => LogLevel.Information,
            LogSeverity.Verbose => LogLevel.Debug,
            LogSeverity.Debug => LogLevel.Trace,
            _ => LogLevel.Information
        };

        Logger.Log(level, logMessage.Exception, "[Discord.Net] {Source}: {Message}",
            logMessage.Source, logMessage.Message);

        if (string.Equals(logMessage.Source, "Gateway", StringComparison.Ordinal)
            && logMessage.Message?.Contains("Resumed previous session", StringComparison.OrdinalIgnoreCase) == true)
        {
            RequestCleanReconnect(
                "Discord.Net resumed a previous gateway session; forcing a clean reconnect to avoid stale resumed state.");
        }
    }

    private void HandleMessageReceived(DiscordMessageReceived received)
    {
        var message = received.Message;
        if (!message.IsUserMessage)
            return;

        if (!IsReadyCore())
        {
            DropMessageReceived(received);
            return;
        }

        var (channelId, replyChannelId, threadOrMessageId) = ResolveChannelContext(message.Channel, message.MessageId);

        var isThread = message.Channel.ThreadParentChannelId is not null;
        var isDm = message.Channel.IsDirectMessage;

        var containsMention = _botMentionTag is not null
            && message.Text.Contains(_botMentionTag, StringComparison.Ordinal);

        var gatewayMessage = new DiscordGatewayMessage(
            EventId: new DiscordEventId(message.MessageId.Value),
            ChannelId: channelId,
            ReplyChannelId: replyChannelId,
            MessageId: message.MessageId,
            ThreadOrMessageId: threadOrMessageId,
            RootMessageId: isThread || isDm ? null : message.MessageId,
            SenderId: message.SenderId,
            IsBotMessage: message.IsBotMessage,
            IsDirectMessage: isDm,
            ContainsBotMention: containsMention,
            Text: message.Text,
            ReceivedAt: TimeProvider.GetUtcNow(),
            Attachments: message.Attachments.Count > 0 ? message.Attachments : null,
            IsInThread: isThread);

        Dispatch("Discord message " + message.MessageId.Value, () => _eventSink.PublishMessageAsync(gatewayMessage));
    }

    private void HandleButtonExecuted(DiscordButtonExecuted executed)
    {
        if (!IsReadyCore())
        {
            DropButtonExecuted(executed);
            return;
        }

        BeginButtonDefer(executed.Click);
    }

    private void BeginButtonDefer(DiscordButtonClick click)
    {
        Task deferTask;
        try
        {
            deferTask = click.DeferAsync();
        }
        catch (Exception ex)
        {
            Self.Tell(new DiscordButtonDeferFailed(click.InteractionId, ex));
            return;
        }

        if (deferTask.IsCompletedSuccessfully)
        {
            Self.Tell(new DiscordButtonDeferred(click));
            return;
        }

        var self = Self;
        deferTask.ContinueWith(
            task => self.Tell(task.IsCompletedSuccessfully
                ? new DiscordButtonDeferred(click)
                : new DiscordButtonDeferFailed(click.InteractionId, UnwrapTaskException(task))),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void HandleButtonDeferred(DiscordButtonDeferred deferred)
    {
        if (!IsReadyCore())
        {
            DropDeferredButton(deferred);
            return;
        }

        var click = deferred.Click;
        Action handle = DecodeButton(click) switch
        {
            DiscordButtonDecode.ApprovalAnswer answer => () => Dispatch(
                "Discord button interaction " + click.InteractionId,
                () => _eventSink.PublishInteractionAsync(answer.Interaction)),
            DiscordButtonDecode.UnreadableCustomId => () =>
                Logger.LogWarning("Failed to parse button custom ID: {CustomId}", click.CustomId)
        };
        handle();
    }

    internal static DiscordButtonDecode DecodeButton(DiscordButtonClick click)
    {
        // The value of an older daemon also holds the requester ID. That ID is information only: the binding and the
        // session check the click against the requester that they stored with the prompt.
        if (!ApprovalButtonValueCodec.TryDecode(click.CustomId, out var callId, out var selectedKey, out _))
            return new DiscordButtonDecode.UnreadableCustomId();

        var (channelId, replyChannelId, threadOrMessageId) = ResolveChannelContext(click.Channel, click.PromptMessageId);

        return new DiscordButtonDecode.ApprovalAnswer(new DiscordGatewayInteraction(
            ChannelId: channelId,
            ThreadOrMessageId: threadOrMessageId,
            CallId: callId!,
            SelectedKey: selectedKey!,
            SenderId: click.SenderId,
            PromptMessageId: click.PromptMessageId,
            ReplyChannelId: replyChannelId));
    }

    private void DropMessageReceived(DiscordMessageReceived received)
    {
        Logger.LogWarning(
            "Dropping Discord message {MessageId} while gateway is not ready: {Reason}",
            received.Message.MessageId.Value,
            CurrentSnapshot().HealthDetail);
    }

    private void DropButtonExecuted(DiscordButtonExecuted executed)
    {
        Logger.LogWarning(
            "Dropping Discord interaction {InteractionId} while gateway is not ready: {Reason}",
            executed.Click.InteractionId,
            CurrentSnapshot().HealthDetail);
    }

    private void DropDeferredButton(DiscordButtonDeferred deferred)
    {
        Logger.LogWarning(
            "Dropping deferred Discord interaction {InteractionId} while gateway is not ready: {Reason}",
            deferred.Click.InteractionId,
            CurrentSnapshot().HealthDetail);
    }

    private void DropIngress(IGatewayIngressMessage message)
    {
        switch (message)
        {
            case DiscordMessageReceived received:
                DropMessageReceived(received);
                break;
            case DiscordButtonExecuted executed:
                DropButtonExecuted(executed);
                break;
            case DiscordButtonDeferred deferred:
                DropDeferredButton(deferred);
                break;
            default:
                Logger.LogWarning(
                    "Dropping Discord ingress message {MessageType} while gateway is not ready: {Reason}",
                    message.GetType().Name,
                    CurrentSnapshot().HealthDetail);
                break;
        }
    }

    private void HandleButtonDeferFailed(DiscordButtonDeferFailed failed) =>
        Logger.LogWarning(failed.Exception, "Failed to defer Discord button interaction {InteractionId}", failed.InteractionId);

    private bool TryRefreshBotIdentity(string source)
    {
        if (_client.CurrentUserId is not { } currentUserId)
        {
            HealthDetail = "Discord gateway is connected but the current bot identity is unavailable.";
            return false;
        }

        var botUserId = new DiscordUserId(currentUserId.ToString());
        var previousBotUserId = _botUserId;
        _botUserId = botUserId;
        _botMentionTag = $"<@{currentUserId}>";

        if (previousBotUserId == botUserId)
        {
            Logger.LogDebug("Bot identity refreshed from {Source}: {BotUserId}", source, currentUserId);
        }
        else if (string.Equals(source, "READY", StringComparison.Ordinal))
        {
            Logger.LogInformation("Bot identity resolved: {BotUserId}", currentUserId);
        }
        else
        {
            Logger.LogInformation("Bot identity resolved from {Source}: {BotUserId}", source, currentUserId);
        }

        return true;
    }

    internal static (DiscordChannelId ChannelId, DiscordReplyChannelId ReplyChannelId, DiscordThreadOrMessageId ThreadOrMessageId)
        ResolveChannelContext(DiscordChannelFacts channel, DiscordMessageId messageId)
    {
        var id = channel.ChannelId.Value;

        return channel switch
        {
            { ThreadParentChannelId: { } parentChannelId } =>
                (parentChannelId, channel.ChannelId, new DiscordThreadOrMessageId(id)),
            { IsDirectMessage: true } =>
                (new DiscordChannelId(id), channel.ChannelId, new DiscordThreadOrMessageId(id)),
            _ =>
                (new DiscordChannelId(id), channel.ChannelId, new DiscordThreadOrMessageId(messageId.Value)),
        };
    }

    internal sealed record Connect(string BotToken);

    private sealed record DiscordConnected : IGatewayInternalMessage
    {
        public static readonly DiscordConnected Instance = new();
    }

    private sealed record DiscordReady : IGatewayInternalMessage
    {
        public static readonly DiscordReady Instance = new();
    }

    private sealed record DiscordDisconnected(Exception Exception) : IGatewayInternalMessage;

    private sealed record DiscordLogReceived(LogMessage LogMessage) : IGatewayInternalMessage;

    private sealed record DiscordMessageReceived(DiscordReceivedMessage Message) : IGatewayIngressMessage;

    private sealed record DiscordButtonExecuted(DiscordButtonClick Click) : IGatewayIngressMessage;

    private sealed record DiscordButtonDeferred(DiscordButtonClick Click) : IGatewayIngressMessage;

    private sealed record DiscordButtonDeferFailed(ulong InteractionId, Exception Exception) : IGatewayInternalMessage;
}

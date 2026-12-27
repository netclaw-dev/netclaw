// -----------------------------------------------------------------------
// <copyright file="DiscordApprovalClickPath.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Reflection;
using System.Runtime.CompilerServices;
using Akka.Actor;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging.Abstractions;
using Netclaw.Actors.Channels;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Tests.Channels.TestHelpers;
using Netclaw.Channels;
using Netclaw.Channels.Discord;
using Netclaw.Channels.Discord.Transport;
using Netclaw.Configuration;
using Netclaw.Security;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Tests.Channels.Contracts;

/// <summary>
/// The click enters at the <c>DiscordButtonDeferred</c> message of <see cref="DiscordNetGatewayLifecycleActor"/>, the
/// step that decodes the <c>custom_id</c>. The step before it calls <c>DeferAsync</c>, and that call needs the REST
/// service of Discord. The fake parts are that call, the socket of Discord.Net, and the JSON of the interaction.
/// </summary>
internal sealed class DiscordApprovalClickPath : ApprovalClickPath
{
    // In a direct message, the channel, the reply channel, and the thread have one ID.
    private const ulong ChannelId = 900_000_000_000_000_001;
    private const ulong PromptMessageId = 900_000_000_000_000_002;
    private const ulong Person = 900_000_000_000_000_003;

    private readonly RecordingDiscordReplyClient _replyClient = new();
    private readonly LifecycleGatewayClient _gatewayClient;
    private readonly DiscordChannel _channel;

    private DiscordApprovalClickPath(ActorSystem system, ISessionPipeline pipeline)
    {
        _gatewayClient = new LifecycleGatewayClient(system);
        _channel = new DiscordChannel(
            system,
            pipeline,
            new SessionIngressGate(),
            _gatewayClient,
            _replyClient,
            TestChannelRegistries.DiscordWithProcessingRenderer(_replyClient),
            new NullContentScanner(),
            SafePromptInjectionDetector.Instance,
            new FakeHttpClientFactory(),
            null,
            NullNotificationSink.Instance,
            TimeProvider.System,
            new DiscordChannelOptions
            {
                Enabled = true,
                BotToken = new SensitiveString("test-token"),
                AllowDirectMessages = true,
                AllowedUserIds = [PersonId]
            },
            NullLogger<DiscordChannel>.Instance,
            new ToolConfig { AudienceProfiles = TestDiscordGatewayDeps.DefaultAudienceProfiles },
            TestDiscordGatewayDeps.DefaultVisionCapableModel,
            TestSessionStorageResolver.Instance);
    }

    public static async Task<ApprovalClickPath> OpenAsync(ActorSystem system, ISessionPipeline pipeline, CancellationToken ct)
    {
        var path = new DiscordApprovalClickPath(system, pipeline);
        await path._channel.StartAsync(ct);
        var id = ChannelId.ToString();
        await path._channel.Gateway!.Ask<ProactiveThreadAck>(
            new StartProactiveThread(
                new DiscordChannelId(id),
                new DiscordReplyChannelId(id),
                new DiscordThreadOrMessageId(id),
                path.SessionId,
                DirectMessageUserId: new DiscordUserId(path.PersonId)),
            ct);
        return path;
    }

    public override SessionId SessionId { get; } = new($"{ChannelId}/{ChannelId}");

    public override string PersonId => Person.ToString();

    private DiscordPostMessage? Prompt => _replyClient.Posts.FirstOrDefault(static post => post.Buttons is { Count: > 0 });

    public override IReadOnlyList<PostedApprovalButton> GetPostedButtons()
        => [.. (Prompt?.Buttons ?? []).Select(static button => new PostedApprovalButton(button.CustomId))];

    // The limits are constants of Discord.Net. DiscordNetReplyClient puts five buttons in each row.
    public override void AssertPlatformLimits()
    {
        var prompt = Prompt!;
        Assert.InRange(prompt.Text.Length, 1, DiscordConfig.MaxMessageSize);
        Assert.InRange(prompt.Buttons!.Count, 1, ComponentBuilder.MaxActionRowCount * ActionRowBuilder.MaxChildCount);
        Assert.All(prompt.Buttons, static button =>
        {
            Assert.InRange(button.CustomId.Length, 1, ComponentBuilder.MaxCustomIdLength);
            Assert.InRange(button.Label.Length, 1, ButtonBuilder.MaxButtonLabelLength);
        });
        // Discord refuses a message that has one custom_id two times.
        Assert.Distinct(prompt.Buttons.Select(static button => button.CustomId));
    }

    public override Task ClickAsync(PostedApprovalButton button, CancellationToken ct)
    {
        _gatewayClient.Lifecycle.Tell(CreateDeferredClick(button.Payload), ActorRefs.NoSender);
        return Task.CompletedTask;
    }

    public override async ValueTask DisposeAsync() => await _channel.StopAsync(CancellationToken.None);

    // Discord.Net gives no public constructor for a received click, and the actor message is private. This method sets
    // the properties that the production code reads, and no other property.
    private static object CreateDeferredClick(string customId)
    {
        var data = Uninitialized<SocketMessageComponentData>();
        SetProperty(data, nameof(SocketMessageComponentData.CustomId), customId);
        var component = Uninitialized<SocketMessageComponent>();
        SetProperty(component, nameof(SocketMessageComponent.Data), data);
        SetProperty(component, nameof(SocketMessageComponent.Channel), WithId<SocketDMChannel>(ChannelId));
        SetProperty(component, nameof(SocketMessageComponent.Message), WithId<SocketUserMessage>(PromptMessageId));
        SetProperty(component, nameof(SocketMessageComponent.User), WithId<SocketGuildUser>(Person));

        var messageType = typeof(DiscordNetGatewayLifecycleActor).GetNestedType("DiscordButtonDeferred", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("The lifecycle actor has no DiscordButtonDeferred message.");
        return Activator.CreateInstance(messageType, component)!;
    }

    private static T Uninitialized<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static T WithId<T>(ulong id) where T : class
    {
        var entity = Uninitialized<T>();
        SetProperty(entity, "Id", id);
        return entity;
    }

    private static void SetProperty(object target, string name, object value)
    {
        for (var type = target.GetType(); type is not null; type = type.BaseType)
        {
            var field = type.GetField(
                $"<{name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (field is null)
                continue;
            field.SetValue(target, value);
            return;
        }

        throw new InvalidOperationException($"{target.GetType().Name} has no automatic property {name}.");
    }

    /// <summary>
    /// The role of <c>DiscordNetGatewayClient</c> over the real lifecycle actor. The production client needs a
    /// connected <c>DiscordSocketClient</c>.
    /// </summary>
    private sealed class LifecycleGatewayClient : IDiscordGatewayClient, IDiscordGatewayEventSink
    {
        public LifecycleGatewayClient(ActorSystem system)
        {
            Lifecycle = system.ActorOf(DiscordNetGatewayLifecycleActor.CreateProps(
                new DiscordGatewayLifecycleContractTests.FakeDiscordGatewayTransport { CurrentUserId = 42 },
                TimeProvider.System,
                this,
                NullLogger.Instance));
        }

        public IActorRef Lifecycle { get; }

        public event Func<DiscordGatewayMessage, Task>? MessageReceived;
        public event Func<DiscordGatewayInteraction, Task>? InteractionReceived;
        public event Func<string, Task>? CleanReconnectRequired;
        public event Func<DiscordGatewaySnapshot, Task>? ConnectionRestored;

        public Task<DiscordGatewaySnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
            => Lifecycle.Ask<DiscordGatewaySnapshot>(DiscordNetGatewayLifecycleActor.GetSnapshot.Instance, cancellationToken);

        public Task<DiscordGatewaySnapshot> ConnectAsync(string botToken, CancellationToken cancellationToken = default)
            => Lifecycle.Ask<DiscordGatewaySnapshot>(new DiscordNetGatewayLifecycleActor.Connect(botToken), cancellationToken);

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
            => Lifecycle.Ask<DiscordGatewaySnapshot>(DiscordNetGatewayLifecycleActor.Disconnect.Instance, cancellationToken);

        public Task PublishMessageAsync(DiscordGatewayMessage message)
            => MessageReceived?.Invoke(message) ?? Task.CompletedTask;

        public Task PublishInteractionAsync(DiscordGatewayInteraction interaction)
            => InteractionReceived?.Invoke(interaction) ?? Task.CompletedTask;

        public Task PublishCleanReconnectRequiredAsync(string reason)
            => CleanReconnectRequired?.Invoke(reason) ?? Task.CompletedTask;

        public Task PublishConnectionRestoredAsync(DiscordGatewaySnapshot snapshot)
            => ConnectionRestored?.Invoke(snapshot) ?? Task.CompletedTask;
    }
}

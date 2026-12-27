// -----------------------------------------------------------------------
// <copyright file="ActorRegistryKeys.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Actor;
using Akka.Hosting;
using Netclaw.Actors.Channels;

namespace Netclaw.Actors.Hosting;

/// <summary>
/// Selects the gateway that delivers a trusted session turn to a session of a channel.
/// All automated deliveries use this one selection.
/// </summary>
internal static class ChannelGatewayResolver
{
    // The switch has no discard arm. A new ChannelType member then fails the build (CS8509).
    // CS8524 reports only values that have no name, and such a value throws at runtime.
#pragma warning disable CS8524
    /// <returns>
    /// <c>null</c> when the channel type has no gateway, or when its gateway is not registered.
    /// </returns>
    public static IActorRef? ResolveChannelGateway(this IReadOnlyActorRegistry registry, ChannelType channelType)
        => channelType switch
        {
            ChannelType.Slack => registry.TryGet<SlackGatewayActorKey>(out var slack) ? slack : null,
            ChannelType.Discord => registry.TryGet<DiscordGatewayActorKey>(out var discord) ? discord : null,
            ChannelType.Mattermost => registry.TryGet<MattermostGatewayActorKey>(out var mattermost) ? mattermost : null,
            // The TUI and SignalR sessions share the SignalR gateway.
            ChannelType.Tui or ChannelType.SignalR =>
                registry.TryGet<SignalRGatewayActorKey>(out var signalr) ? signalr : null,
            // A headless run has no gateway that can receive a later turn.
            ChannelType.Headless => null,
            // Reminder and Webhook name an automation source. No transport owns a session of these types.
            ChannelType.Reminder or ChannelType.Webhook => null
        };
#pragma warning restore CS8524
}

/// <summary>
/// Marker type for ActorRegistry lookup of the session manager
/// (GenericChildPerEntityParent routing to LlmSessionActors).
/// </summary>
public sealed class SessionManagerActorKey;

/// <summary>
/// Marker type for ActorRegistry lookup of the model capability cache actor.
/// </summary>
public sealed class ModelCapabilityActorKey;

/// <summary>
/// Marker type for ActorRegistry lookup of the reminder manager actor.
/// </summary>
public sealed class ReminderManagerActorKey;

/// <summary>
/// Marker type for ActorRegistry lookup of the daily stats buffering actor.
/// </summary>
public sealed class DailyStatsActorKey;

/// <summary>
/// Marker type for ActorRegistry lookup of the tool approval actor.
/// </summary>
public sealed class ToolApprovalActorKey;

/// <summary>
/// Marker type for <see cref="Akka.Hosting.IActorRegistry"/> lookup of the
/// SignalR gateway parent actor (GenericChildPerEntityParent routing to
/// SignalRSessionActors). Resolved by the reminder dispatcher to deliver
/// Mode B reminder turns back through the SignalR channel's existing
/// routing hierarchy.
/// </summary>
public sealed class SignalRGatewayActorKey;

/// <summary>
/// Marker type for <see cref="Akka.Hosting.IActorRegistry"/> lookup of the
/// Slack gateway parent actor (SlackGatewayActor → SlackConversationActor →
/// SlackThreadBindingActor). Resolved by the reminder dispatcher to deliver
/// Mode B reminder turns back through the Slack channel's existing
/// routing hierarchy.
/// </summary>
public sealed class SlackGatewayActorKey;

/// <summary>
/// Marker type for <see cref="Akka.Hosting.IActorRegistry"/> lookup of the
/// background job manager singleton actor.
/// </summary>
public sealed class BackgroundJobManagerActorKey;

/// <summary>
/// Marker type for <see cref="Akka.Hosting.IActorRegistry"/> lookup of the
/// session log dispatcher. The dispatcher owns one <c>SessionLogActor</c>
/// child per resolved log path and is the single writer for that file. MEL
/// diagnostic providers and <c>LlmSessionActor</c> route audit
/// and diagnostic lines through it.
/// </summary>
public sealed class SessionLogDispatcherActorKey;

/// <summary>
/// Marker type for <see cref="Akka.Hosting.IActorRegistry"/> lookup of the
/// webhook route actor. The actor is the single mutation authority for
/// webhook route files; the <c>set_webhook</c> and <c>delete_webhook</c> tools
/// and the <c>/api/webhooks</c> resource resolve it to ask for a mutation.
/// </summary>
public sealed class WebhookRouteActorKey;

/// <summary>
/// Marker type for <see cref="Akka.Hosting.IActorRegistry"/> lookup of the
/// Discord gateway parent actor (DiscordGatewayActor -> DiscordSessionBindingActor).
/// Resolved by the reminder dispatcher to deliver Mode B reminder turns through
/// the Discord channel's existing routing hierarchy.
/// </summary>
public sealed class DiscordGatewayActorKey;

/// <summary>
/// Marker type for <see cref="Akka.Hosting.IActorRegistry"/> lookup of the
/// Mattermost gateway parent actor (MattermostGatewayActor → MattermostConversationActor →
/// MattermostSessionBindingActor). Resolved by the reminder dispatcher to deliver
/// Mode B reminder turns through the Mattermost channel's existing routing hierarchy.
/// </summary>
public sealed class MattermostGatewayActorKey;

// -----------------------------------------------------------------------
// <copyright file="DiscordRoutingPolicy.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
namespace Netclaw.Channels.Discord;

internal static class DiscordRoutingPolicy
{
    public static DiscordRoutingDecision Evaluate(
        DiscordGatewayMessage message,
        bool mentionOnly,
        bool allowDirectMessages,
        bool mentionRequiredInDm,
        bool mentionRequiredInThread,
        bool threadExists,
        bool containsBotMention)
    {
        var hasAttachments = message.Attachments is { Count: > 0 };
        if (string.IsNullOrWhiteSpace(message.Text) && !hasAttachments)
            return new DiscordRoutingDecision.Ignore(DiscordRoutingIgnoreReason.NoContent);

        if (message.IsDirectMessage)
        {
            if (!allowDirectMessages)
                return new DiscordRoutingDecision.Ignore(DiscordRoutingIgnoreReason.DmNotAllowed);
            if (mentionRequiredInDm && !containsBotMention)
                return new DiscordRoutingDecision.Ignore(DiscordRoutingIgnoreReason.DmMentionRequired);
            return new DiscordRoutingDecision.StartOrContinue();
        }

        if (threadExists)
        {
            if (mentionRequiredInThread && !containsBotMention)
                return new DiscordRoutingDecision.Ignore(DiscordRoutingIgnoreReason.ThreadMentionRequired);
            return new DiscordRoutingDecision.ContinueOnly();
        }

        // Thread reply where the actor was lost (e.g. daemon restart):
        // the message is in a Discord thread, so re-create the session
        // binding and continue the persisted session.
        if (message.IsInThread)
        {
            if (mentionRequiredInThread && !containsBotMention)
                return new DiscordRoutingDecision.Ignore(DiscordRoutingIgnoreReason.ThreadMentionRequired);
            return new DiscordRoutingDecision.StartOrContinue();
        }

        if (!mentionOnly)
            return new DiscordRoutingDecision.StartOrContinue();

        return containsBotMention
            ? new DiscordRoutingDecision.StartOrContinue()
            : new DiscordRoutingDecision.Ignore(DiscordRoutingIgnoreReason.ChannelMentionRequired);
    }
}

internal enum DiscordRoutingIgnoreReason
{
    NoContent,
    DmNotAllowed,
    DmMentionRequired,
    ThreadMentionRequired,
    ChannelMentionRequired
}

internal closed record DiscordRoutingDecision
{
    /// <summary>The policy drops the message. Only this case carries a reason.</summary>
    public sealed record Ignore(DiscordRoutingIgnoreReason Reason) : DiscordRoutingDecision;

    /// <summary>The message continues an existing thread and does not start one.</summary>
    public sealed record ContinueOnly : DiscordRoutingDecision;

    /// <summary>The message starts a session binding or continues one.</summary>
    public sealed record StartOrContinue : DiscordRoutingDecision;

    /// <summary>
    /// Pre-computed telemetry labels keyed by <see cref="DiscordRoutingIgnoreReason"/>
    /// so the drop path does not allocate a new string per dropped event.
    /// </summary>
    public static string TelemetryLabelFor(DiscordRoutingIgnoreReason reason) =>
        reason switch
        {
            DiscordRoutingIgnoreReason.NoContent => "routing_policy_ignore:NoContent",
            DiscordRoutingIgnoreReason.DmNotAllowed => "routing_policy_ignore:DmNotAllowed",
            DiscordRoutingIgnoreReason.DmMentionRequired => "routing_policy_ignore:DmMentionRequired",
            DiscordRoutingIgnoreReason.ThreadMentionRequired => "routing_policy_ignore:ThreadMentionRequired",
            DiscordRoutingIgnoreReason.ChannelMentionRequired => "routing_policy_ignore:ChannelMentionRequired",
            _ => "routing_policy_ignore",
        };
}

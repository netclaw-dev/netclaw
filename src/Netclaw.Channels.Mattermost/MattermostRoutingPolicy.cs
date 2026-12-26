// -----------------------------------------------------------------------
// <copyright file="MattermostRoutingPolicy.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
namespace Netclaw.Channels.Mattermost;

internal static class MattermostRoutingPolicy
{
    public static MattermostRoutingDecision Evaluate(
        MattermostGatewayMessage message,
        bool mentionOnly,
        bool allowDirectMessages,
        bool mentionRequiredInDm,
        bool mentionRequiredInThread,
        bool threadExists,
        bool containsBotMention)
    {
        var hasAttachments = message.Attachments is { Count: > 0 };
        if (string.IsNullOrWhiteSpace(message.Text) && !hasAttachments)
            return new MattermostRoutingDecision.Ignore(MattermostRoutingIgnoreReason.NoContent);

        if (message.IsDirectMessage)
        {
            if (!allowDirectMessages)
                return new MattermostRoutingDecision.Ignore(MattermostRoutingIgnoreReason.DmNotAllowed);
            if (mentionRequiredInDm && !containsBotMention)
                return new MattermostRoutingDecision.Ignore(MattermostRoutingIgnoreReason.DmMentionRequired);
            return new MattermostRoutingDecision.StartOrContinue();
        }

        if (threadExists)
        {
            if (mentionRequiredInThread && !containsBotMention)
                return new MattermostRoutingDecision.Ignore(MattermostRoutingIgnoreReason.ThreadMentionRequired);
            return new MattermostRoutingDecision.ContinueOnly();
        }

        // Thread reply where the actor was lost (e.g. daemon restart):
        // the message has a root_id, so re-create the session binding
        // and continue the persisted session.
        if (!message.RootPostId.IsEmpty)
        {
            if (mentionRequiredInThread && !containsBotMention)
                return new MattermostRoutingDecision.Ignore(MattermostRoutingIgnoreReason.ThreadMentionRequired);
            return new MattermostRoutingDecision.StartOrContinue();
        }

        if (!mentionOnly)
            return new MattermostRoutingDecision.StartOrContinue();

        return containsBotMention
            ? new MattermostRoutingDecision.StartOrContinue()
            : new MattermostRoutingDecision.Ignore(MattermostRoutingIgnoreReason.ChannelMentionRequired);
    }
}

internal enum MattermostRoutingIgnoreReason
{
    NoContent,
    DmNotAllowed,
    DmMentionRequired,
    ThreadMentionRequired,
    ChannelMentionRequired
}

internal closed record MattermostRoutingDecision
{
    /// <summary>The policy drops the message. Only this case carries a reason.</summary>
    public sealed record Ignore(MattermostRoutingIgnoreReason Reason) : MattermostRoutingDecision;

    /// <summary>The message continues an existing thread and does not start one.</summary>
    public sealed record ContinueOnly : MattermostRoutingDecision;

    /// <summary>The message starts a session binding or continues one.</summary>
    public sealed record StartOrContinue : MattermostRoutingDecision;

    public static string TelemetryLabelFor(MattermostRoutingIgnoreReason reason) =>
        reason switch
        {
            MattermostRoutingIgnoreReason.NoContent => "routing_policy_ignore:NoContent",
            MattermostRoutingIgnoreReason.DmNotAllowed => "routing_policy_ignore:DmNotAllowed",
            MattermostRoutingIgnoreReason.DmMentionRequired => "routing_policy_ignore:DmMentionRequired",
            MattermostRoutingIgnoreReason.ThreadMentionRequired => "routing_policy_ignore:ThreadMentionRequired",
            MattermostRoutingIgnoreReason.ChannelMentionRequired => "routing_policy_ignore:ChannelMentionRequired",
            _ => "routing_policy_ignore",
        };
}

// -----------------------------------------------------------------------
// <copyright file="MattermostRoutingPolicyContractTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Channels.Mattermost;

namespace Netclaw.Actors.Tests.Channels.Contracts;

public sealed class MattermostRoutingPolicyContractTests : RoutingPolicyContractTests
{
    protected override RoutingVerdict Evaluate(
        bool mentionOnly,
        bool allowDm,
        bool mentionRequiredInDm,
        bool mentionRequiredInThread,
        bool isDm,
        bool containsMention,
        bool threadExists,
        bool isThreadReply,
        string text)
    {
        // Mattermost recognizes thread replies via a non-empty RootPostId;
        // an empty RootPostId means a top-level channel post.
        var message = new MattermostGatewayMessage(
            EventId: new MattermostEventId("ev-1"),
            ChannelId: new MattermostChannelId(isDm ? "dm-ch-1" : "ch-1"),
            PostId: new MattermostPostId("post-1"),
            RootPostId: new MattermostRootPostId(isThreadReply ? "rootpost123456789012345678" : string.Empty),
            SenderId: new MattermostUserId("u-1"),
            IsBotMessage: false,
            IsDirectMessage: isDm,
            ContainsBotMention: containsMention,
            Text: text,
            ReceivedAt: TimeProvider.System.GetUtcNow());

        var decision = MattermostRoutingPolicy.Evaluate(
            message, mentionOnly, allowDm, mentionRequiredInDm, mentionRequiredInThread, threadExists, containsMention);

        return decision switch
        {
            MattermostRoutingDecision.StartOrContinue => RoutingVerdict.Route,
            MattermostRoutingDecision.ContinueOnly => RoutingVerdict.ContinueOnly,
            MattermostRoutingDecision.Ignore ignore => RoutingVerdict.Ignore(ignore.Reason switch
            {
                MattermostRoutingIgnoreReason.NoContent => RoutingIgnoreReason.NoContent,
                MattermostRoutingIgnoreReason.DmNotAllowed => RoutingIgnoreReason.DmNotAllowed,
                MattermostRoutingIgnoreReason.DmMentionRequired => RoutingIgnoreReason.DmMentionRequired,
                MattermostRoutingIgnoreReason.ThreadMentionRequired => RoutingIgnoreReason.ThreadMentionRequired,
                MattermostRoutingIgnoreReason.ChannelMentionRequired => RoutingIgnoreReason.ChannelMentionRequired,
                _ => throw new ArgumentOutOfRangeException(
                    nameof(decision), ignore.Reason, "Unmapped Mattermost routing ignore reason.")
            })
        };
    }
}

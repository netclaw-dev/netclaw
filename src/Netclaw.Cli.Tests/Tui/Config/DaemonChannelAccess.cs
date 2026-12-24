// -----------------------------------------------------------------------
// <copyright file="DaemonChannelAccess.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Microsoft.Extensions.Configuration;
using Netclaw.Actors.Channels;
using Netclaw.Channels;
using Netclaw.Channels.Discord;
using Netclaw.Channels.Discord.Transport;
using Netclaw.Channels.Mattermost;
using Netclaw.Channels.Mattermost.Transport;
using Netclaw.Channels.Slack;
using Netclaw.Configuration;
using Netclaw.Daemon.Configuration;
using Xunit;

namespace Netclaw.Cli.Tests.Tui.Config;

/// <summary>
/// The channel access that the daemon derives from the saved files: its configuration sources, its
/// options types, and its channel ACL policies.
/// </summary>
internal sealed record DaemonChannelAccess(
    SlackChannelOptions Slack,
    DiscordChannelOptions Discord,
    MattermostChannelOptions Mattermost)
{
    public static DaemonChannelAccess Load(NetclawPaths paths)
    {
        var configuration = new ConfigurationBuilder().AddNetclawDaemonSources(paths).Build();
        return new DaemonChannelAccess(
            configuration.GetSection("Slack").Get<SlackChannelOptions>() ?? new SlackChannelOptions(),
            configuration.GetSection("Discord").Get<DiscordChannelOptions>() ?? new DiscordChannelOptions(),
            configuration.GetSection("Mattermost").Get<MattermostChannelOptions>() ?? new MattermostChannelOptions());
    }

    public bool Allows(ChannelType type, string channelId)
    {
        if (type == ChannelType.Slack)
        {
            return SlackAclPolicy.IsAllowedChannel(
                new SlackChannelId(channelId),
                Slack,
                Slack.DefaultChannelId is { } slackDefault ? new SlackChannelId(slackDefault) : null);
        }

        if (type == ChannelType.Discord)
        {
            return DiscordAclPolicy.IsAllowedChannel(
                new DiscordChannelId(channelId),
                Discord,
                Discord.DefaultChannelId is { } discordDefault ? new DiscordChannelId(discordDefault) : null);
        }

        if (type == ChannelType.Mattermost)
        {
            return MattermostAclPolicy.IsAllowedChannel(
                new MattermostChannelId(channelId),
                Mattermost,
                Mattermost.DefaultChannelId is { } mattermostDefault ? new MattermostChannelId(mattermostDefault) : null);
        }

        throw new ArgumentOutOfRangeException(nameof(type), type, null);
    }

    /// <summary>The audience of an accepted message, from the inbound ACL policy of the daemon.</summary>
    public TrustAudience AudienceOf(ChannelType type, string channelId, string senderId, bool isDirectMessage)
    {
        var decision = Evaluate(type, channelId, senderId, isDirectMessage);
        Assert.True(decision.IsAllowed, $"The daemon denied the message: {decision.DenyReason}");
        return decision.Audience;
    }

    /// <summary>
    /// The audience of an older message in an accepted channel thread, when its sender is not an allowed
    /// user. The thread history fetchers of the daemon decide.
    /// </summary>
    public TrustAudience HistoryAudienceOfOtherSender(ChannelType type, string channelId)
    {
        const string otherSender = "another-sender";
        return type switch
        {
            ChannelType.Slack => SlackThreadHistoryFetcher.ResolveHistoricalAudience(Slack, new SlackChannelId(channelId), otherSender).Audience,
            ChannelType.Discord => DiscordThreadHistoryFetcher.ResolveHistoricalAudience(
                Discord, new DiscordChannelId(channelId), new DiscordThreadOrMessageId("m1"), otherSender).Audience,
            ChannelType.Mattermost => MattermostThreadHistoryFetcher.ResolveHistoricalAudience(Mattermost, new MattermostChannelId(channelId)).Audience,
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null)
        };
    }

    private ChannelAclDecision Evaluate(ChannelType type, string channelId, string senderId, bool isDirectMessage)
    {
        if (type == ChannelType.Slack)
        {
            return SlackAclPolicy.EvaluateInbound(
                new SlackInboundMessage(
                    SlackInboundKind.Message, new SlackEventId("e1"), new SlackChannelId(channelId), null, new SlackEventTs("1.0"),
                    new SlackUserId(senderId), null, "hello", null, false, isDirectMessage),
                Slack,
                Slack.DefaultChannelId is { } slackDefault ? new SlackChannelId(slackDefault) : null);
        }

        if (type == ChannelType.Discord)
        {
            return DiscordAclPolicy.EvaluateInbound(
                new DiscordGatewayMessage(
                    new DiscordEventId("e1"), new DiscordChannelId(channelId), new DiscordReplyChannelId(channelId), new DiscordMessageId("m1"),
                    new DiscordThreadOrMessageId("m1"), null, new DiscordUserId(senderId), false, isDirectMessage, false, "hello",
                    DateTimeOffset.UnixEpoch),
                Discord,
                Discord.DefaultChannelId is { } discordDefault ? new DiscordChannelId(discordDefault) : null);
        }

        if (type == ChannelType.Mattermost)
        {
            return MattermostAclPolicy.EvaluateInbound(
                new MattermostGatewayMessage(
                    new MattermostEventId("e1"), new MattermostChannelId(channelId), new MattermostPostId("p1"), new MattermostRootPostId("p1"),
                    new MattermostUserId(senderId), false, isDirectMessage, false, "hello", DateTimeOffset.UnixEpoch),
                Mattermost,
                Mattermost.DefaultChannelId is { } mattermostDefault ? new MattermostChannelId(mattermostDefault) : null);
        }

        throw new ArgumentOutOfRangeException(nameof(type), type, null);
    }
}

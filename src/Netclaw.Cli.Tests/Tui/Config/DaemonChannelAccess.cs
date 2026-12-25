// -----------------------------------------------------------------------
// <copyright file="DaemonChannelAccess.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Microsoft.Extensions.Configuration;
using Netclaw.Actors.Channels;
using Netclaw.Channels.Discord;
using Netclaw.Channels.Mattermost;
using Netclaw.Channels.Slack;
using Netclaw.Configuration;
using Netclaw.Daemon.Configuration;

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
}

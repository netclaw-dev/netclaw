// -----------------------------------------------------------------------
// <copyright file="RemoteChatChannelConfigKeys.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
namespace Netclaw.Configuration;

/// <summary>
/// Configuration key names of the remote chat channel sections (Slack,
/// Discord, Mattermost). The runtime binder and the configVersion 1 → 2
/// migration both read these names, so the two cannot drift.
/// </summary>
public static class RemoteChatChannelConfigKeys
{
    public static readonly IReadOnlyList<string> SectionNames = ["Slack", "Discord", "Mattermost"];

    public const string AllowedChannelIds = "AllowedChannelIds";
    public const string ChannelAudiences = "ChannelAudiences";
    public const string MentionRequiredInThreadByChannel = "MentionRequiredInThreadByChannel";
    public const string DefaultChannelId = "DefaultChannelId";
    public const string AllowedUserIds = "AllowedUserIds";
    public const string DefaultChannelName = "DefaultChannelName";

    public const string Channels = "Channels";
    public const string DirectMessages = "DirectMessages";
    public const string Conversations = "Conversations";
    public const string Audience = "Audience";
    public const string MentionRequiredInThread = "MentionRequiredInThread";

    /// <summary>
    /// The <see cref="ChannelAudiences"/> key that holds the audience of every
    /// direct message. The runtime compares it with <see cref="StringComparer.Ordinal"/>.
    /// </summary>
    public const string DirectMessageAudienceKey = "dm";

    /// <summary>configVersion 1 keys that admit a channel or set a per-channel rule.</summary>
    public static readonly IReadOnlyList<string> Version1ChannelKeys =
        [AllowedChannelIds, ChannelAudiences, MentionRequiredInThreadByChannel, DefaultChannelId];

    /// <summary>configVersion 2 keys that replace <see cref="Version1ChannelKeys"/>.</summary>
    public static readonly IReadOnlyList<string> Version2ChannelKeys = [Channels, DirectMessages];
}

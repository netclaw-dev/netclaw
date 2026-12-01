// -----------------------------------------------------------------------
// <copyright file="RemoteChatChannelOptionsBinder.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Microsoft.Extensions.Configuration;
using Netclaw.Configuration;
using K = Netclaw.Configuration.RemoteChatChannelConfigKeys;

namespace Netclaw.Channels;

/// <summary>
/// configVersion 2 entry of a remote chat channel: one admitted channel.
/// </summary>
public sealed class RemoteChatChannelEntry
{
    /// <summary>Required. <c>personal</c>, <c>team</c>, or <c>public</c>.</summary>
    public string? Audience { get; init; }

    /// <summary>Optional. When true, a thread reply in this channel requires a bot mention.</summary>
    public bool? MentionRequiredInThread { get; init; }
}

/// <summary>
/// configVersion 2 audience override for one direct-message conversation.
/// It never admits a channel.
/// </summary>
public sealed class RemoteChatConversationEntry
{
    /// <summary>Required. <c>personal</c>, <c>team</c>, or <c>public</c>.</summary>
    public string? Audience { get; init; }
}

/// <summary>configVersion 2 direct-message settings of a remote chat channel.</summary>
public sealed class RemoteChatDirectMessagesOptions
{
    /// <summary>Optional audience of every direct message (the version 1 <c>dm</c> key).</summary>
    public string? Audience { get; init; }

    public Dictionary<string, RemoteChatConversationEntry> Conversations { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>A remote chat channel section is not valid. The daemon must not start with it.</summary>
public sealed class RemoteChatChannelConfigurationException(string message) : InvalidOperationException(message);

/// <summary>
/// The one point that binds a Slack, Discord, or Mattermost options type from
/// configuration. It accepts the configVersion 1 shape and the configVersion 2
/// shape, from any configuration layer.
/// </summary>
/// <remarks>
/// <para>
/// Runtime code reads only the effective version 1 properties
/// (<c>AllowedChannelIds</c>, <c>ChannelAudiences</c>,
/// <c>MentionRequiredInThreadByChannel</c>, <c>DefaultChannelId</c>). For a
/// version 2 section, the binder writes those properties from
/// <c>Channels</c> and <c>DirectMessages</c>, then binds the options type with
/// the same .NET binder as version 1. ACL, routing, and audience code does
/// not change.
/// </para>
/// <para>
/// Schematic flow:
/// <code>
/// v1 = present(AllowedChannelIds, ChannelAudiences, MentionRequiredInThreadByChannel, DefaultChannelId)
/// v2 = present(Channels, DirectMessages)
/// if v1 and v2: throw                      // no silent precedence
/// if not v2:    return section.Get&lt;T&gt;()    // version 1: unchanged behavior
/// validate audiences, IDs, case variants   // throw on error
/// keys = section keys
///      + AllowedChannelIds[i]               = each Channels key
///      + ChannelAudiences[id]               = each Channels / Conversations audience
///      + ChannelAudiences["dm"]             = DirectMessages.Audience
///      + MentionRequiredInThreadByChannel[id] = each Channels mention rule
/// return bind(keys)
/// </code>
/// </para>
/// </remarks>
public static class RemoteChatChannelOptionsBinder
{
    public static TOptions Bind<TOptions>(IConfigurationSection section)
        where TOptions : class, IRemoteChatChannelOptions, new()
    {
        ArgumentNullException.ThrowIfNull(section);

        var v1Keys = K.Version1ChannelKeys.Where(key => section.GetSection(key).Exists()).ToArray();
        var v2Keys = K.Version2ChannelKeys.Where(key => section.GetSection(key).Exists()).ToArray();
        if (v1Keys.Length > 0 && v2Keys.Length > 0)
        {
            throw new RemoteChatChannelConfigurationException(
                $"Configuration section '{section.Path}' mixes version 1 channel keys ({string.Join(", ", v1Keys)}) "
                + $"with version 2 channel keys ({string.Join(", ", v2Keys)}). A configuration file, secrets.json, or "
                + "an environment variable can set these keys. Use one shape for the whole section.");
        }

        if (v2Keys.Length == 0)
            return section.Get<TOptions>() ?? new TOptions();

        return BindVersion2<TOptions>(section);
    }

    private static TOptions BindVersion2<TOptions>(IConfigurationSection section)
        where TOptions : class, IRemoteChatChannelOptions, new()
    {
        var path = section.Path;
        var channels = new List<(string Id, string Audience, bool? MentionRequired)>();
        foreach (var child in section.GetSection(K.Channels).GetChildren())
        {
            var entryPath = $"{path}:{K.Channels}:{child.Key}";
            RejectBlankId(child.Key, entryPath);
            channels.Add((child.Key, RequireAudience(child, entryPath), ReadOptionalBool(child, K.MentionRequiredInThread, entryPath)));
        }

        var directMessages = section.GetSection(K.DirectMessages);
        string? dmAudience = null;
        if (directMessages[K.Audience] is { } dmAudienceText)
            dmAudience = ValidateAudience(dmAudienceText, $"{path}:{K.DirectMessages}:{K.Audience}");

        var conversations = new List<(string Id, string Audience)>();
        foreach (var child in directMessages.GetSection(K.Conversations).GetChildren())
        {
            var entryPath = $"{path}:{K.DirectMessages}:{K.Conversations}:{child.Key}";
            RejectBlankId(child.Key, entryPath);
            conversations.Add((child.Key, RequireAudience(child, entryPath)));
        }

        RejectCollisions(path, channels.Select(c => c.Id).ToArray(), conversations.Select(c => c.Id).ToArray());

        // Copy every key of the section, then add the effective version 1
        // keys. The case-variant check above guarantees that no two generated
        // keys merge in this case-insensitive dictionary.
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in section.AsEnumerable(makePathsRelative: true))
        {
            if (value is not null)
                data[key] = value;
        }

        for (var i = 0; i < channels.Count; i++)
        {
            var (id, audience, mentionRequired) = channels[i];
            data[$"{K.AllowedChannelIds}:{i}"] = id;
            data[$"{K.ChannelAudiences}:{id}"] = audience;
            if (mentionRequired is { } required)
                data[$"{K.MentionRequiredInThreadByChannel}:{id}"] = required ? "true" : "false";
        }

        if (dmAudience is not null)
            data[$"{K.ChannelAudiences}:{K.DirectMessageAudienceKey}"] = dmAudience;

        foreach (var (id, audience) in conversations)
            data[$"{K.ChannelAudiences}:{id}"] = audience;

        return new ConfigurationBuilder()
            .AddInMemoryCollection(data)
            .Build()
            .Get<TOptions>() ?? new TOptions();
    }

    private static string RequireAudience(IConfigurationSection entry, string entryPath)
    {
        var text = entry[K.Audience];
        if (text is null)
        {
            throw new RemoteChatChannelConfigurationException(
                $"Configuration entry '{entryPath}' has no {K.Audience}. Set it to personal, team, or public.");
        }

        return ValidateAudience(text, $"{entryPath}:{K.Audience}");
    }

    private static string ValidateAudience(string text, string keyPath)
    {
        if (!SecurityPolicyDefaults.TryParseAudience(text, out var audience))
        {
            throw new RemoteChatChannelConfigurationException(
                $"Configuration key '{keyPath}' is '{text}'. Set it to personal, team, or public.");
        }

        return audience.ToWireValue();
    }

    private static bool? ReadOptionalBool(IConfigurationSection entry, string key, string entryPath)
    {
        var text = entry[key];
        if (text is null)
            return null;

        return bool.TryParse(text, out var value)
            ? value
            : throw new RemoteChatChannelConfigurationException(
                $"Configuration key '{entryPath}:{key}' is '{text}'. Set it to true or false.");
    }

    private static void RejectBlankId(string id, string entryPath)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new RemoteChatChannelConfigurationException($"Configuration entry '{entryPath}' has a blank channel ID.");
    }

    /// <summary>
    /// The runtime compares IDs with <see cref="StringComparer.Ordinal"/>, but
    /// configuration keys ignore letter case. Two IDs that differ only in letter
    /// case, an ID in both <c>Channels</c> and <c>Conversations</c>, or an ID
    /// that matches the <c>dm</c> key would give an ambiguous audience. Reject them.
    /// </summary>
    private static void RejectCollisions(string path, IReadOnlyList<string> channelIds, IReadOnlyList<string> conversationIds)
    {
        var all = channelIds.Concat(conversationIds).ToArray();
        foreach (var id in all)
        {
            if (string.Equals(id, K.DirectMessageAudienceKey, StringComparison.OrdinalIgnoreCase))
            {
                throw new RemoteChatChannelConfigurationException(
                    $"Configuration section '{path}' uses '{id}' as a channel or conversation ID. "
                    + $"'{K.DirectMessageAudienceKey}' is reserved for the direct-message audience.");
            }
        }

        foreach (var group in all.GroupBy(id => id, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() > 1)
            {
                throw new RemoteChatChannelConfigurationException(
                    $"Configuration section '{path}' has the channel ID {string.Join(", ", group.Select(id => $"'{id}'"))} more than once "
                    + $"across {K.Channels} and {K.DirectMessages}:{K.Conversations}, or in letter-case variants. Keep one entry.");
            }
        }
    }
}

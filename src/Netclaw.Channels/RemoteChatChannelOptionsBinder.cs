// -----------------------------------------------------------------------
// <copyright file="RemoteChatChannelOptionsBinder.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Globalization;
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
/// // present(key) = the key has a non-empty value or a child
/// v1 = present(AllowedChannelIds, ChannelAudiences, MentionRequiredInThreadByChannel, DefaultChannelId)
/// v2 = present(Channels, DirectMessages)
/// if v1 and v2: throw                      // no silent precedence
/// if not v2:    return section.Get&lt;T&gt;()    // version 1: unchanged behavior
/// if DefaultChannelName: throw              // only Channels admits in version 2
/// validate audiences (lower case), IDs, entry keys, case variants   // throw on error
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

        var v1Keys = K.Version1ChannelKeys.Where(key => HasValue(section.GetSection(key))).ToArray();
        var v2Keys = K.Version2ChannelKeys.Where(key => HasValue(section.GetSection(key))).ToArray();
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

    /// <summary>
    /// Runs the channel shape rules of <see cref="Bind{TOptions}"/> on each chat
    /// channel section that exists in <paramref name="configuration"/>. Returns
    /// null when every section binds, else one line with every binder message.
    /// The config watcher and <c>netclaw doctor</c> call it, so a hand edit that
    /// daemon startup would refuse is refused before a restart.
    /// </summary>
    public static string? CheckShape(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var errors = new List<string>();
        foreach (var sectionName in K.SectionNames)
        {
            var section = configuration.GetSection(sectionName);
            if (!section.Exists())
                continue;

            try
            {
                // The shape rules run before the options type binds, so a
                // small options type is enough here.
                Bind<ShapeOnlyOptions>(section);
            }
            catch (RemoteChatChannelConfigurationException ex)
            {
                errors.Add(ex.Message);
            }
        }

        return errors.Count == 0 ? null : string.Join(" ", errors);
    }

    /// <summary>
    /// The chat channel sections that hold a version 2 key (<c>Channels</c> or
    /// <c>DirectMessages</c> with a value) in any layer of
    /// <paramref name="configuration"/>. Configuration keys ignore letter case,
    /// so a lower-case key counts too.
    /// </summary>
    public static IReadOnlyList<string> Version2Sections(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return K.SectionNames
            .Where(name => K.Version2ChannelKeys.Any(key => HasValue(configuration.GetSection(name).GetSection(key))))
            .ToArray();
    }

    private sealed class ShapeOnlyOptions : IRemoteChatChannelOptions
    {
        public bool Enabled { get; init; }

        public bool AllowDirectMessages { get; init; }
    }

    /// <summary>
    /// A key counts as present only when it holds a value: a non-empty scalar or
    /// at least one child. The JSON provider stores <c>[]</c>, <c>{}</c>, and
    /// <c>""</c> as an empty string, and <c>null</c> as no value. None of them
    /// changes a runtime decision, so none of them selects a shape.
    /// </summary>
    public static bool HasValue(IConfigurationSection section)
        => !string.IsNullOrEmpty(section.Value) || section.GetChildren().Any();

    private static TOptions BindVersion2<TOptions>(IConfigurationSection section)
        where TOptions : class, IRemoteChatChannelOptions, new()
    {
        var path = section.Path;

        // SlackChannel resolves DefaultChannelName through the Slack API and
        // admits the channel it finds. In version 2 only Channels admits a
        // channel, so the name is not allowed.
        // SlackChannel ignores a blank or whitespace-only name, so it does not count.
        var defaultChannelName = section.GetSection(K.DefaultChannelName);
        if (!string.IsNullOrWhiteSpace(defaultChannelName.Value) || defaultChannelName.GetChildren().Any())
        {
            throw new RemoteChatChannelConfigurationException(
                $"Configuration section '{path}' uses the version 2 channel shape, so it cannot set {K.DefaultChannelName}. "
                + $"Put the channel ID in {K.Channels} and remove {K.DefaultChannelName}.");
        }

        var channelsSection = section.GetSection(K.Channels);
        RequireObject(channelsSection);
        RejectArray(channelsSection);
        var channels = new List<(string Id, string Audience, bool? MentionRequired)>();
        foreach (var child in channelsSection.GetChildren())
        {
            var entryPath = $"{path}:{K.Channels}:{child.Key}";
            RejectBlankId(child.Key, entryPath);
            RequireObject(child);
            RejectUnknownKeys(child, entryPath, K.Audience, K.MentionRequiredInThread);
            channels.Add((child.Key, RequireAudience(child, entryPath), ReadOptionalBool(child, K.MentionRequiredInThread, entryPath)));
        }

        var directMessages = section.GetSection(K.DirectMessages);
        RequireObject(directMessages);
        RejectUnknownKeys(directMessages, $"{path}:{K.DirectMessages}", K.Audience, K.Conversations);
        RequireScalar(directMessages.GetSection(K.Audience));
        string? dmAudience = null;
        if (directMessages[K.Audience] is { } dmAudienceText)
            dmAudience = ValidateAudience(dmAudienceText, $"{path}:{K.DirectMessages}:{K.Audience}");

        var conversationsSection = directMessages.GetSection(K.Conversations);
        RequireObject(conversationsSection);
        RejectArray(conversationsSection);
        var conversations = new List<(string Id, string Audience)>();
        foreach (var child in conversationsSection.GetChildren())
        {
            var entryPath = $"{path}:{K.DirectMessages}:{K.Conversations}:{child.Key}";
            RejectBlankId(child.Key, entryPath);
            RequireObject(child);
            RejectUnknownKeys(child, entryPath, K.Audience);
            conversations.Add((child.Key, RequireAudience(child, entryPath)));
        }

        RejectCollisions(path, channels.Select(c => c.Id).ToArray(), conversations.Select(c => c.Id).ToArray());

        // Copy every key of the section, then add the effective version 1
        // keys. The case-variant check above guarantees that no two generated
        // keys merge in this case-insensitive dictionary.
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in section.AsEnumerable(makePathsRelative: true))
        {
            // An empty version 1 key (for example "AllowedChannelIds": [])
            // holds no value, so the shape check let it pass. Drop it, so
            // that only the generated keys bind the version 1 properties.
            if (value is not null && !IsVersion1Key(key))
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

    private static bool IsVersion1Key(string relativeKey)
        => K.Version1ChannelKeys.Any(v1Key =>
            string.Equals(relativeKey, v1Key, StringComparison.OrdinalIgnoreCase)
            || relativeKey.StartsWith(v1Key + ConfigurationPath.KeyDelimiter, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A key that must hold an object, but holds a scalar from any layer (for
    /// example <c>NETCLAW_Slack__DirectMessages=public</c>). The .NET binder
    /// ignores such a value, so a rule would silently drop. Reject it.
    /// </summary>
    private static void RequireObject(IConfigurationSection section)
    {
        if (!string.IsNullOrEmpty(section.Value))
        {
            throw new RemoteChatChannelConfigurationException(
                $"Configuration key '{section.Path}' must be an object, but it holds the value '{section.Value}'.");
        }
    }

    /// <summary>
    /// The JSON provider flattens an array to the keys "0", "1", and so on, so
    /// <c>"Channels": [{ "Audience": "public" }]</c> would bind as channel ID
    /// "0". A child set whose keys are exactly 0..n-1 came from an array.
    /// Reject it: the value must be an object keyed by channel ID.
    /// </summary>
    private static void RejectArray(IConfigurationSection section)
    {
        var keys = section.GetChildren().Select(child => child.Key).ToArray();
        if (keys.Length == 0)
            return;

        var indexes = keys
            .Select(key => int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                           && string.Equals(index.ToString(CultureInfo.InvariantCulture), key, StringComparison.Ordinal)
                ? index
                : -1)
            .Order()
            .ToArray();
        if (indexes.Select((index, position) => index == position).All(match => match))
        {
            throw new RemoteChatChannelConfigurationException(
                $"Configuration key '{section.Path}' holds an array. It must be an object keyed by channel ID, "
                + "for example { \"C123\": { \"Audience\": \"team\" } }.");
        }
    }

    /// <summary>
    /// A key that must hold a value, but holds an object. Reading it returns
    /// null, so a rule would silently drop. Reject it.
    /// </summary>
    private static void RequireScalar(IConfigurationSection section)
    {
        if (section.GetChildren().Any())
            throw new RemoteChatChannelConfigurationException($"Configuration key '{section.Path}' must be a value, not an object or array.");
    }

    private static string RequireAudience(IConfigurationSection entry, string entryPath)
    {
        RequireScalar(entry.GetSection(K.Audience));
        var text = entry[K.Audience];
        if (text is null)
        {
            throw new RemoteChatChannelConfigurationException(
                $"Configuration entry '{entryPath}' has no {K.Audience}. Set it to personal, team, or public.");
        }

        return ValidateAudience(text, $"{entryPath}:{K.Audience}");
    }

    /// <summary>
    /// Version 2 accepts only the lower-case wire values, as its schema does.
    /// Version 1 keeps the case-insensitive parse of the runtime.
    /// </summary>
    private static string ValidateAudience(string text, string keyPath)
    {
        if (!SecurityPolicyDefaults.TryParseAudience(text, out var audience)
            || !string.Equals(text, audience.ToWireValue(), StringComparison.Ordinal))
        {
            throw new RemoteChatChannelConfigurationException(
                $"Configuration key '{keyPath}' is '{text}'. Set it to personal, team, or public (lower case).");
        }

        return text;
    }

    /// <summary>
    /// A typo in an entry key (for example <c>MentionRequiredInThred</c>) would
    /// silently turn off a rule, so an unknown key is an error.
    /// </summary>
    private static void RejectUnknownKeys(IConfigurationSection entry, string entryPath, params string[] allowed)
    {
        foreach (var child in entry.GetChildren())
        {
            if (!allowed.Contains(child.Key, StringComparer.OrdinalIgnoreCase))
            {
                throw new RemoteChatChannelConfigurationException(
                    $"Configuration key '{entryPath}:{child.Key}' is not known. Allowed keys: {string.Join(", ", allowed)}.");
            }
        }
    }

    private static bool? ReadOptionalBool(IConfigurationSection entry, string key, string entryPath)
    {
        RequireScalar(entry.GetSection(key));
        var text = entry[key];
        if (text is null)
            return null;

        // The JSON provider writes a JSON boolean as "True" or "False".
        if (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(text, "false", StringComparison.OrdinalIgnoreCase))
            return false;

        throw new RemoteChatChannelConfigurationException(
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

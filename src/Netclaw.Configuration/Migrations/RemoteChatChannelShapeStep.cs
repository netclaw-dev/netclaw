// -----------------------------------------------------------------------
// <copyright file="RemoteChatChannelShapeStep.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json.Nodes;
using K = Netclaw.Configuration.RemoteChatChannelConfigKeys;

namespace Netclaw.Configuration.Migrations;

/// <summary>
/// Rewrites the parallel configVersion 1 channel collections of the Slack,
/// Discord, and Mattermost sections into one <c>Channels</c> dictionary and
/// one <c>DirectMessages</c> object.
/// </summary>
/// <remarks>
/// The step keeps each ACL and audience decision of the runtime:
/// <list type="bullet">
/// <item><c>Channels</c> holds the admitted channels: <c>AllowedChannelIds</c>
/// and <c>DefaultChannelId</c>.</item>
/// <item>Each channel gets an explicit audience: the <c>ChannelAudiences</c>
/// override, else <c>team</c> for an allow-listed channel, else <c>public</c>
/// for a channel that only <c>DefaultChannelId</c> admits.</item>
/// <item>The step refuses a default-only channel without an override when
/// <c>AllowedUserIds</c> is not empty. Version 1 gives an allowed user the
/// team audience there, but gives other senders in thread history the public
/// audience. One version 2 audience cannot express both.</item>
/// <item>The <c>dm</c> audience key moves to <c>DirectMessages.Audience</c>.
/// Every other override for an ID that is not admitted moves to
/// <c>DirectMessages.Conversations</c>. It stays an override and never admits
/// a channel.</item>
/// <item>A <c>MentionRequiredInThreadByChannel</c> key for an ID that is not
/// admitted: <c>false</c> equals the default, so the step drops it. The
/// runtime reads a <c>true</c> value for a direct-message thread (deferred
/// history hydration), and version 2 has no place for it, so the step
/// refuses.</item>
/// </list>
/// The step keeps all other keys of the section, unknown keys too.
/// </remarks>
public sealed class RemoteChatChannelShapeStep : IConfigMigrationStep
{
    public string Name => "remote-chat-channels";

    public int FromVersion => 1;

    public IReadOnlyList<string> Apply(JsonObject root)
    {
        var notes = new List<string>();
        foreach (var sectionName in K.SectionNames)
        {
            var section = ConfigJson.GetObject(root, sectionName, sectionName);
            if (section is not null)
                MigrateSection(sectionName, section, notes);
        }

        return notes;
    }

    private static void MigrateSection(string sectionName, JsonObject section, List<string> notes)
    {
        var v1Keys = PresentKeys(section, K.Version1ChannelKeys);
        var v2Keys = PresentKeys(section, K.Version2ChannelKeys);
        if (v1Keys.Count > 0 && v2Keys.Count > 0)
        {
            throw new ConfigMigrationRefusedException(
                $"{sectionName} mixes version 1 keys ({string.Join(", ", v1Keys)}) "
                + $"with version 2 keys ({string.Join(", ", v2Keys)}). Keep one shape.");
        }

        if (v1Keys.Count == 0)
            return;

        var input = ReadVersion1(sectionName, section);
        RejectCaseVariants(sectionName, input);
        RejectIgnoredSlackChannelName(sectionName, section, input);

        var allowedSet = new HashSet<string>(input.AllowedChannelIds, StringComparer.Ordinal);
        var admitted = input.AllowedChannelIds.Distinct(StringComparer.Ordinal).ToList();
        if (input.DefaultChannelId is { } defaultId && !allowedSet.Contains(defaultId))
            admitted.Add(defaultId);
        var admittedSet = new HashSet<string>(admitted, StringComparer.Ordinal);

        var channels = new JsonObject();
        foreach (var id in admitted)
        {
            string audience;
            if (input.Audiences.TryGetValue(id, out var overrideAudience))
            {
                audience = overrideAudience;
            }
            else if (allowedSet.Contains(id))
            {
                audience = TrustAudience.Team.ToWireValue();
            }
            else if (input.AllowedUserCount > 0)
            {
                throw new ConfigMigrationRefusedException(
                    $"{sectionName}.{K.DefaultChannelId} '{id}' is not in {K.AllowedChannelIds} and has no "
                    + $"{K.ChannelAudiences} entry, and {K.AllowedUserIds} is not empty. Version 1 gives an allowed "
                    + "user the team audience in that channel, but gives other senders in thread history the public "
                    + $"audience. Version 2 needs one audience per channel. Add \"{id}\": \"team\" or \"public\" to "
                    + $"{sectionName}.{K.ChannelAudiences}, then upgrade again.");
            }
            else
            {
                audience = TrustAudience.Public.ToWireValue();
                notes.Add($"{sectionName}: the default channel '{id}' gets the public audience, the same as version 1.");
            }

            var entry = new JsonObject { [K.Audience] = audience };
            if (input.MentionRequired.TryGetValue(id, out var mentionRequired))
                entry[K.MentionRequiredInThread] = mentionRequired;
            channels[id] = entry;
        }

        foreach (var (id, mentionRequired) in input.MentionRequired)
        {
            if (admittedSet.Contains(id))
                continue;

            if (mentionRequired)
            {
                throw new ConfigMigrationRefusedException(
                    $"{sectionName}.{K.MentionRequiredInThreadByChannel} sets '{id}' to true, but '{id}' is not an "
                    + "admitted channel. The runtime still reads it for a direct-message thread in that conversation, "
                    + $"and version 2 has no place for it. Remove the key, or add '{id}' to {K.AllowedChannelIds}.");
            }

            notes.Add($"{sectionName}: dropped {K.MentionRequiredInThreadByChannel} '{id}': false, the default.");
        }

        JsonObject? directMessages = null;
        if (input.Audiences.TryGetValue(K.DirectMessageAudienceKey, out var dmAudience))
            directMessages = new JsonObject { [K.Audience] = dmAudience };

        var conversations = new JsonObject();
        foreach (var (id, audience) in input.Audiences)
        {
            if (string.Equals(id, K.DirectMessageAudienceKey, StringComparison.Ordinal) || admittedSet.Contains(id))
                continue;

            conversations[id] = new JsonObject { [K.Audience] = audience };
            notes.Add($"{sectionName}: '{id}' is not an admitted channel, so its audience moved to "
                      + $"{K.DirectMessages}.{K.Conversations}. It does not admit the channel.");
        }

        if (conversations.Count > 0)
        {
            directMessages ??= new JsonObject();
            directMessages[K.Conversations] = conversations;
        }

        foreach (var key in K.Version1ChannelKeys)
            ConfigJson.Remove(section, key);

        if (channels.Count > 0)
            section[K.Channels] = channels;
        if (directMessages is not null)
            section[K.DirectMessages] = directMessages;

        notes.Add($"{sectionName}: wrote {channels.Count} channel(s) to {K.Channels} and removed {string.Join(", ", v1Keys)}.");
    }

    private static List<string> PresentKeys(JsonObject section, IReadOnlyList<string> keys)
    {
        var present = new List<string>();
        foreach (var key in keys)
        {
            if (ConfigJson.TryGet(section, key, out var actualName, out _))
                present.Add(actualName);
        }

        return present;
    }

    private static Version1Channels ReadVersion1(string sectionName, JsonObject section)
    {
        var allowed = new List<string>();
        if (ConfigJson.TryGet(section, K.AllowedChannelIds, out var allowedName, out var allowedNode) && allowedNode is not null)
        {
            if (allowedNode is not JsonArray array)
                throw new ConfigMigrationRefusedException($"{sectionName}.{allowedName} must be a JSON array.");

            for (var i = 0; i < array.Count; i++)
                allowed.Add(ReadId(array[i], $"{sectionName}.{allowedName}[{i}]"));
        }

        string? defaultId = null;
        if (ConfigJson.TryGet(section, K.DefaultChannelId, out var defaultName, out var defaultNode) && defaultNode is not null)
        {
            // The runtime treats a blank default as "no default channel".
            var text = ConfigJson.ReadScalarText(defaultNode, $"{sectionName}.{defaultName}");
            defaultId = string.IsNullOrWhiteSpace(text) ? null : text;
        }

        var audiences = new Dictionary<string, string>(StringComparer.Ordinal);
        var audienceObject = ConfigJson.GetObject(section, K.ChannelAudiences, $"{sectionName}.{K.ChannelAudiences}");
        if (audienceObject is not null)
        {
            foreach (var (id, node) in audienceObject)
            {
                var path = $"{sectionName}.{K.ChannelAudiences}.{id}";
                RejectBlankId(id, path);
                var text = ConfigJson.ReadScalarText(node, path);
                if (!SecurityPolicyDefaults.TryParseAudience(text, out var audience))
                {
                    throw new ConfigMigrationRefusedException(
                        $"{path} is '{text}'. The runtime accepts only personal, team, or public. Fix the value, then upgrade again.");
                }

                audiences[id] = audience.ToWireValue();
            }
        }

        var mention = new Dictionary<string, bool>(StringComparer.Ordinal);
        var mentionObject = ConfigJson.GetObject(section, K.MentionRequiredInThreadByChannel, $"{sectionName}.{K.MentionRequiredInThreadByChannel}");
        if (mentionObject is not null)
        {
            foreach (var (id, node) in mentionObject)
            {
                var path = $"{sectionName}.{K.MentionRequiredInThreadByChannel}.{id}";
                RejectBlankId(id, path);
                mention[id] = ConfigJson.ReadBoolean(node, path);
            }
        }

        var userCount = 0;
        if (ConfigJson.TryGet(section, K.AllowedUserIds, out _, out var usersNode) && usersNode is JsonArray users)
            userCount = users.Count(user => user is not null);

        return new Version1Channels(allowed, defaultId, audiences, mention, userCount);
    }

    private static string ReadId(JsonNode? node, string path)
    {
        var id = ConfigJson.ReadScalarText(node, path);
        RejectBlankId(id, path);
        return id;
    }

    private static void RejectBlankId(string id, string path)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ConfigMigrationRefusedException($"{path} holds a blank channel ID. Remove it, then upgrade again.");
    }

    /// <summary>
    /// The runtime compares IDs with <see cref="StringComparer.Ordinal"/>, but a
    /// configuration key ignores letter case. Two IDs that differ only in letter
    /// case would merge into one version 2 key, so the step refuses them. The
    /// <c>dm</c> key takes part: a key such as <c>DM</c> is a channel override
    /// in version 1, but it would merge with the direct-message audience.
    /// </summary>
    private static void RejectCaseVariants(string sectionName, Version1Channels input)
    {
        var ids = input.AllowedChannelIds
            .Concat(input.DefaultChannelId is { } defaultId ? [defaultId] : [])
            .Concat(input.Audiences.Keys)
            .Concat(input.MentionRequired.Keys)
            .Append(K.DirectMessageAudienceKey)
            .Distinct(StringComparer.Ordinal);

        foreach (var group in ids.GroupBy(id => id, StringComparer.OrdinalIgnoreCase))
        {
            var variants = group.ToArray();
            if (variants.Length > 1)
            {
                throw new ConfigMigrationRefusedException(
                    $"{sectionName} has channel IDs that differ only in letter case: {string.Join(", ", variants.Select(v => $"'{v}'"))}. "
                    + "Version 2 keys ignore letter case. Remove the wrong ID, then upgrade again.");
            }
        }

        if (input.AllowedChannelIds.Contains(K.DirectMessageAudienceKey, StringComparer.Ordinal)
            || string.Equals(input.DefaultChannelId, K.DirectMessageAudienceKey, StringComparison.Ordinal))
        {
            throw new ConfigMigrationRefusedException(
                $"{sectionName} admits a channel with the ID '{K.DirectMessageAudienceKey}', which is the direct-message audience key.");
        }
    }

    /// <summary>
    /// SlackChannel resolves <c>DefaultChannelName</c> through the Slack API only
    /// when <c>DefaultChannelId</c> is blank. Version 2 has no
    /// <c>DefaultChannelId</c>, so a kept name would start to admit one more
    /// channel. The step keeps the name, so it refuses this case.
    /// </summary>
    private static void RejectIgnoredSlackChannelName(string sectionName, JsonObject section, Version1Channels input)
    {
        if (!string.Equals(sectionName, "Slack", StringComparison.Ordinal) || input.DefaultChannelId is null)
            return;

        if (ConfigJson.TryGet(section, "DefaultChannelName", out var nameKey, out var nameNode)
            && nameNode is not null
            && !string.IsNullOrWhiteSpace(ConfigJson.ReadScalarText(nameNode, $"{sectionName}.{nameKey}")))
        {
            throw new ConfigMigrationRefusedException(
                $"{sectionName} sets both {K.DefaultChannelId} and {nameKey}. Version 1 ignores the name. Version 2 has no "
                + $"{K.DefaultChannelId}, so the name would admit one more channel. Remove {sectionName}.{nameKey}, then upgrade again.");
        }
    }

    private sealed record Version1Channels(
        IReadOnlyList<string> AllowedChannelIds,
        string? DefaultChannelId,
        IReadOnlyDictionary<string, string> Audiences,
        IReadOnlyDictionary<string, bool> MentionRequired,
        int AllowedUserCount);
}

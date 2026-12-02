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
/// override, else <c>team</c> for an allow-listed channel.</item>
/// <item>The step refuses a channel that only <c>DefaultChannelId</c> admits
/// when it has no override. Its version 1 audience depends on
/// <c>AllowedUserIds</c> (from any layer) and on the sender, and one version 2
/// audience cannot express that.</item>
/// <item>The step refuses a Slack section with a non-blank
/// <c>DefaultChannelName</c>: the runtime resolves the name through the Slack
/// API, so the file does not hold the admitted channel ID. It removes a blank
/// name, which the runtime ignores.</item>
/// <item>The step refuses a section with a <c>dm</c> audience key when an
/// allow-listed ID has no override: version 1 gives a direct message in that
/// ID the <c>dm</c> audience, but a channel message team.</item>
/// <item>A version 1 key without a value (<c>[]</c>, <c>{}</c>, <c>""</c>,
/// <c>null</c>) does not count as present. The step removes it.</item>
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
/// The step keeps all other keys of the section, unknown keys too. A refusal
/// is cheap: the runtime reads both shapes, so the install keeps version 1.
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

        RejectSlackChannelName(sectionName, section, notes);

        // A version 1 key without a value ([], {}, "", null) changes no runtime
        // decision, and the version 2 schema does not list it. Remove it.
        foreach (var key in K.Version1ChannelKeys)
        {
            if (ConfigJson.TryGet(section, key, out var actualName, out var node) && !ConfigJson.HasValue(node))
            {
                section.Remove(actualName);
                notes.Add($"{sectionName}: removed {actualName}, which holds no value.");
            }
        }

        if (v1Keys.Count == 0)
            return;

        var input = ReadVersion1(sectionName, section);
        RejectCaseVariants(sectionName, input);

        var allowedSet = new HashSet<string>(input.AllowedChannelIds, StringComparer.Ordinal);
        var admitted = input.AllowedChannelIds.Distinct(StringComparer.Ordinal).ToList();
        if (input.DefaultChannelId is { } defaultId && !allowedSet.Contains(defaultId))
            admitted.Add(defaultId);
        var admittedSet = new HashSet<string>(admitted, StringComparer.Ordinal);
        RejectDirectMessageKeyWithImplicitChannels(sectionName, input, allowedSet);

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
            else
            {
                // The version 1 audience of a default-only channel depends on
                // AllowedUserIds, which secrets.json or an environment variable
                // can also set. The file alone cannot prove one audience, so refuse.
                throw new ConfigMigrationRefusedException(
                    $"{sectionName}.{K.DefaultChannelId} '{id}' is not in {K.AllowedChannelIds} and has no "
                    + $"{K.ChannelAudiences} entry. In version 1 its audience depends on {K.AllowedUserIds}, and on "
                    + "the sender in thread history. Version 2 needs one explicit audience per channel. Add "
                    + $"'{id}' to {sectionName}.{K.AllowedChannelIds}, or add \"{id}\": \"team\" or \"public\" to "
                    + $"{sectionName}.{K.ChannelAudiences}, then upgrade again.");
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
            if (ConfigJson.TryGet(section, key, out var actualName, out var node) && ConfigJson.HasValue(node))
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

        return new Version1Channels(allowed, defaultId, audiences, mention);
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
    /// SlackChannel resolves <c>DefaultChannelName</c> through the Slack API and
    /// admits the channel it finds. The file does not hold that channel ID, so
    /// the step cannot prove the same admission in version 2. It refuses.
    /// </summary>
    private static void RejectSlackChannelName(string sectionName, JsonObject section, List<string> notes)
    {
        if (!string.Equals(sectionName, "Slack", StringComparison.Ordinal)
            || !ConfigJson.TryGet(section, K.DefaultChannelName, out var nameKey, out var nameNode))
        {
            return;
        }

        // SlackChannel ignores a blank name. The key changes nothing, and the
        // version 2 schema and binder do not accept it, so remove it.
        if (nameNode is null || string.IsNullOrWhiteSpace(ConfigJson.ReadScalarText(nameNode, $"{sectionName}.{nameKey}")))
        {
            section.Remove(nameKey);
            notes.Add($"{sectionName}: removed {nameKey}, which is blank. The runtime ignores a blank name.");
            return;
        }

        {
            throw new ConfigMigrationRefusedException(
                $"{sectionName}.{nameKey} is set. The runtime resolves the name through the Slack API, so the file does "
                + $"not hold the channel ID that it admits. Put the channel ID in {sectionName}.{K.AllowedChannelIds}, "
                + $"remove {sectionName}.{nameKey}, then upgrade again.");
        }
    }

    /// <summary>
    /// In version 1, a direct message in an allow-listed conversation without
    /// its own override gets the <c>dm</c> audience, and a channel message in
    /// the same ID gets team. Version 2 gives each channel one audience. The
    /// file does not say whether an ID is a channel or a direct-message
    /// conversation, so the step refuses when both rules apply.
    /// </summary>
    private static void RejectDirectMessageKeyWithImplicitChannels(
        string sectionName,
        Version1Channels input,
        HashSet<string> allowedSet)
    {
        if (!input.Audiences.ContainsKey(K.DirectMessageAudienceKey))
            return;

        var implicitIds = allowedSet
            .Where(id => !input.Audiences.ContainsKey(id))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (implicitIds.Length == 0)
            return;

        throw new ConfigMigrationRefusedException(
            $"{sectionName}.{K.ChannelAudiences} has a '{K.DirectMessageAudienceKey}' entry, and these IDs in "
            + $"{K.AllowedChannelIds} have no audience of their own: {string.Join(", ", implicitIds.Select(id => $"'{id}'"))}. "
            + $"Version 1 gives a direct message in such an ID the '{K.DirectMessageAudienceKey}' audience, and a channel "
            + $"message team. Add an explicit audience for each ID to {sectionName}.{K.ChannelAudiences}, then upgrade again.");
    }

    private sealed record Version1Channels(
        IReadOnlyList<string> AllowedChannelIds,
        string? DefaultChannelId,
        IReadOnlyDictionary<string, string> Audiences,
        IReadOnlyDictionary<string, bool> MentionRequired);
}

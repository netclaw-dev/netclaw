// -----------------------------------------------------------------------
// <copyright file="ConfigDecisionEquivalence.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text;
using System.Text.Json.Nodes;
using Netclaw.Channels;
using Netclaw.Channels.Discord;
using Netclaw.Channels.Mattermost;
using Netclaw.Channels.Slack;
using Netclaw.Configuration;

namespace Netclaw.Daemon.Configuration.Migrations;

/// <summary>
/// Compares the runtime decisions of a <c>netclaw.json</c> before and after a
/// shape migration. An empty result means that the two files make the same
/// decisions. A caller must not write a migrated file when the result is not empty.
/// </summary>
/// <remarks>
/// <para>
/// This class lives in the daemon because it needs the real Slack, Discord, and
/// Mattermost ACL policies, and <c>Netclaw.Configuration</c> does not reference
/// the channel projects. It binds each file through
/// <see cref="RemoteChatChannelOptionsBinder"/>, the same binder as daemon
/// startup, and through <see cref="SessionConfig.BindFromConfiguration"/>.
/// </para>
/// <para>
/// For each platform section it compares:
/// <list type="bullet">
/// <item>the inbound ACL decision (allow or deny, deny reason, audience,
/// principal) of the real policy, for each probe channel and each probe user, as
/// a channel message;</item>
/// <item>the same decision as a direct message, for each probe ID that version 1
/// does not admit as a channel, plus an unknown ID;</item>
/// <item>the thread-history audience, with the input rules of each platform's
/// history fetcher;</item>
/// <item>the thread mention rule of each probe ID, the destination list, and the
/// scalar flags of the section.</item>
/// </list>
/// The probe channels are every ID in either file plus one unknown ID. The probe
/// users are every allowed user plus one unknown user.
/// </para>
/// <para>
/// Assumption: a platform gives each conversation ID one kind, channel or
/// direct message. So the check does not evaluate an admitted channel ID as a
/// direct message, except where a history fetcher derives the kind from the ID
/// (Slack: an ID that starts with <c>D</c>).
/// </para>
/// </remarks>
public static class ConfigDecisionEquivalence
{
    private const string UnknownChannelProbe = "netclaw-probe-unknown-channel";
    private const string UnknownUserProbe = "netclaw-probe-unknown-user";

    /// <param name="version1Root">The original <c>netclaw.json</c> root object.</param>
    /// <param name="version2Root">The migrated <c>netclaw.json</c> root object.</param>
    /// <param name="overlays">
    /// Configuration layers above <c>netclaw.json</c> (secrets, environment).
    /// The check adds them above both files, in order. Pass an empty list to
    /// compare the files alone.
    /// </param>
    public static IReadOnlyList<string> Compare(
        JsonObject version1Root,
        JsonObject version2Root,
        IReadOnlyList<IConfigurationSource> overlays)
    {
        ArgumentNullException.ThrowIfNull(version1Root);
        ArgumentNullException.ThrowIfNull(version2Root);
        ArgumentNullException.ThrowIfNull(overlays);

        var before = new Dictionary<string, string>(StringComparer.Ordinal);
        var after = new Dictionary<string, string>(StringComparer.Ordinal);
        var v1 = Build(version1Root, overlays);
        var v2 = Build(version2Root, overlays);

        ComparePlatform<SlackChannelOptions>(v1, v2, "Slack", before, after, SlackFacts,
            o => new ChannelView(o.AllowedChannelIds, o.DefaultChannelId, o.ChannelAudiences, o.MentionRequiredInThreadByChannel, o.AllowedUserIds));
        ComparePlatform<DiscordChannelOptions>(v1, v2, "Discord", before, after, DiscordFacts,
            o => new ChannelView(o.AllowedChannelIds, o.DefaultChannelId, o.ChannelAudiences, o.MentionRequiredInThreadByChannel, o.AllowedUserIds));
        ComparePlatform<MattermostChannelOptions>(v1, v2, "Mattermost", before, after, MattermostFacts,
            o => new ChannelView(o.AllowedChannelIds, o.DefaultChannelId, o.ChannelAudiences, o.MentionRequiredInThreadByChannel, o.AllowedUserIds));

        before["Session.Tuning"] = SessionTuningFact(v1);
        after["Session.Tuning"] = SessionTuningFact(v2);

        var differences = new List<string>();
        foreach (var key in before.Keys.Union(after.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            before.TryGetValue(key, out var beforeValue);
            after.TryGetValue(key, out var afterValue);
            if (!string.Equals(beforeValue, afterValue, StringComparison.Ordinal))
                differences.Add($"{key}: version 1 = {beforeValue ?? "(none)"}; version 2 = {afterValue ?? "(none)"}");
        }

        return differences;
    }

    private static IConfiguration Build(JsonObject root, IReadOnlyList<IConfigurationSource> overlays)
    {
        var builder = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(root.ToJsonString())));
        foreach (var overlay in overlays)
            builder.Add(overlay);
        return builder.Build();
    }

    private static string SessionTuningFact(IConfiguration configuration)
    {
        try
        {
            return SessionConfig.BindFromConfiguration(configuration.GetSection("Session")).Tuning.ToString();
        }
        catch (InvalidOperationException ex)
        {
            return $"bind error: {ex.Message}";
        }
    }

    /// <summary>
    /// Binds the section on both sides, then evaluates both sides over ONE
    /// probe set: the union of the IDs of both sides. A probe that only one
    /// side knows still gets a decision on the other side.
    /// </summary>
    private static void ComparePlatform<TOptions>(
        IConfiguration version1,
        IConfiguration version2,
        string sectionName,
        Dictionary<string, string> before,
        Dictionary<string, string> after,
        Action<Dictionary<string, string>, TOptions, ProbeSet> addFacts,
        Func<TOptions, ChannelView> view)
        where TOptions : class, IRemoteChatChannelOptions, new()
    {
        var options1 = TryBind<TOptions>(version1, sectionName, before);
        var options2 = TryBind<TOptions>(version2, sectionName, after);

        var views = new[] { options1, options2 }.Where(o => o is not null).Select(o => view(o!)).ToArray();
        if (views.Length == 0)
            return;

        // The version 1 side decides which probe IDs are direct-message
        // conversations: an ID that version 1 does not admit as a channel.
        var probes = Probes(views, admittedBy: views[0]);
        if (options1 is not null)
            AddCommonFacts(before, sectionName, options1, view(options1), probes, addFacts);
        if (options2 is not null)
            AddCommonFacts(after, sectionName, options2, view(options2), probes, addFacts);
    }

    private static TOptions? TryBind<TOptions>(IConfiguration configuration, string sectionName, Dictionary<string, string> facts)
        where TOptions : class, IRemoteChatChannelOptions, new()
    {
        try
        {
            var options = RemoteChatChannelOptionsBinder.Bind<TOptions>(configuration.GetSection(sectionName));
            facts[$"{sectionName}.bind"] = "ok";
            return options;
        }
        catch (InvalidOperationException ex)
        {
            // A bind error on either side is a difference: the daemon does not
            // start with that file, so the decisions cannot match.
            facts[$"{sectionName}.bind"] = $"error: {ex.Message}";
            return null;
        }
    }

    private static void AddCommonFacts<TOptions>(
        Dictionary<string, string> facts,
        string p,
        TOptions options,
        ChannelView view,
        ProbeSet probes,
        Action<Dictionary<string, string>, TOptions, ProbeSet> addFacts)
        where TOptions : class, IRemoteChatChannelOptions
    {
        facts[$"{p}.Enabled"] = options.Enabled.ToString();
        facts[$"{p}.AllowDirectMessages"] = options.AllowDirectMessages.ToString();
        facts[$"{p}.AllowedUserIds"] = string.Join(",", view.AllowedUserIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        facts[$"{p}.AllowedUserIds.Count>0"] = (view.AllowedUserIds.Length > 0).ToString();

        // Same rule as the Slack and Mattermost destination listings: the
        // default channel plus the allow-list, blank IDs removed, sorted.
        var destinations = view.AllowedChannelIds
            .Concat(view.DefaultId is null ? [] : [view.DefaultId])
            .Where(id => !Blank(id))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        facts[$"{p}.destinations"] = string.Join(",", destinations);

        foreach (var id in probes.Channels)
            facts[$"{p}.mentionRequiredInThread[{id}]"] = (view.MentionRequired.TryGetValue(id, out var required) && required).ToString();

        // The direct-message audience key matters for every direct message.
        facts[$"{p}.audience[dm]"] = view.Audiences.TryGetValue(RemoteChatChannelConfigKeys.DirectMessageAudienceKey, out var dm)
            ? AudienceWire(dm)
            : "(none)";

        addFacts(facts, options, probes);
    }

    private static void SlackFacts(Dictionary<string, string> facts, SlackChannelOptions options, ProbeSet probes)
    {
        const string p = "Slack";
        // SlackChannel resolves DefaultChannelName through the Slack API only
        // when DefaultChannelId is blank. Compare the name that the runtime uses.
        var defaultId = Blank(options.DefaultChannelId) ? null : options.DefaultChannelId;
        facts[$"{p}.SocketMode"] = options.SocketMode.ToString();
        facts[$"{p}.ResolvedDefaultChannelName"] = defaultId is null && !Blank(options.DefaultChannelName)
            ? options.DefaultChannelName!
            : "(none)";
        facts[$"{p}.MentionOnly"] = options.MentionOnly.ToString();
        facts[$"{p}.MentionRequiredInDm"] = options.MentionRequiredInDm.ToString();

        var defaultChannel = defaultId is null ? (SlackChannelId?)null : new SlackChannelId(defaultId);
        foreach (var user in probes.Users)
        {
            foreach (var channel in probes.Channels)
            {
                facts[$"{p}.inbound.channel[{channel}].user[{user}]"] = Format(SlackAclPolicy.EvaluateInbound(SlackMessage(channel, user, isDm: false), options, defaultChannel));
                facts[$"{p}.history[{channel}].user[{user}]"] = History(channel, channel.StartsWith("D", StringComparison.Ordinal), options.ChannelAudiences, options.AllowedChannelIds, options.AllowedUserIds, user);
            }

            // SlackThreadHistoryFetcher derives the kind from the ID, so the
            // loop above already covers the history of each probe ID.
            foreach (var dm in probes.DirectMessages)
                facts[$"{p}.inbound.dm[{dm}].user[{user}]"] = Format(SlackAclPolicy.EvaluateInbound(SlackMessage(dm, user, isDm: true), options, defaultChannel));
        }
    }

    private static void DiscordFacts(Dictionary<string, string> facts, DiscordChannelOptions options, ProbeSet probes)
    {
        const string p = "Discord";
        var defaultId = Blank(options.DefaultChannelId) ? null : options.DefaultChannelId;
        facts[$"{p}.MentionOnly"] = options.MentionOnly.ToString();
        facts[$"{p}.MentionRequiredInDm"] = options.MentionRequiredInDm.ToString();

        var defaultChannel = defaultId is null ? (DiscordChannelId?)null : new DiscordChannelId(defaultId);
        foreach (var user in probes.Users)
        {
            foreach (var channel in probes.Channels)
            {
                facts[$"{p}.inbound.channel[{channel}].user[{user}]"] = Format(DiscordAclPolicy.EvaluateInbound(DiscordMessage(channel, user, isDm: false), options, defaultChannel));
                facts[$"{p}.history[{channel}].user[{user}]"] = History(channel, isDirectMessage: false, options.ChannelAudiences, options.AllowedChannelIds, options.AllowedUserIds, user);
            }

            foreach (var dm in probes.DirectMessages)
            {
                facts[$"{p}.inbound.dm[{dm}].user[{user}]"] = Format(DiscordAclPolicy.EvaluateInbound(DiscordMessage(dm, user, isDm: true), options, defaultChannel));
                facts[$"{p}.history.dm[{dm}].user[{user}]"] = History(dm, isDirectMessage: true, options.ChannelAudiences, options.AllowedChannelIds, options.AllowedUserIds, user);
            }
        }
    }

    private static void MattermostFacts(Dictionary<string, string> facts, MattermostChannelOptions options, ProbeSet probes)
    {
        const string p = "Mattermost";
        var defaultId = Blank(options.DefaultChannelId) ? null : options.DefaultChannelId;
        facts[$"{p}.MentionOnly"] = options.MentionOnly.ToString();
        facts[$"{p}.MentionRequiredInDm"] = options.MentionRequiredInDm.ToString();

        var defaultChannel = defaultId is null ? (MattermostChannelId?)null : new MattermostChannelId(defaultId);
        foreach (var user in probes.Users)
        {
            // MattermostThreadHistoryFetcher always resolves history as a
            // channel message, also for a direct-message conversation.
            foreach (var channel in probes.Channels.Concat(probes.DirectMessages).Distinct(StringComparer.Ordinal))
                facts[$"{p}.history[{channel}].user[{user}]"] = History(channel, isDirectMessage: false, options.ChannelAudiences, options.AllowedChannelIds, options.AllowedUserIds, user);

            foreach (var channel in probes.Channels)
                facts[$"{p}.inbound.channel[{channel}].user[{user}]"] = Format(MattermostAclPolicy.EvaluateInbound(MattermostMessage(channel, user, isDm: false), options, defaultChannel));

            foreach (var dm in probes.DirectMessages)
                facts[$"{p}.inbound.dm[{dm}].user[{user}]"] = Format(MattermostAclPolicy.EvaluateInbound(MattermostMessage(dm, user, isDm: true), options, defaultChannel));
        }
    }

    private static ProbeSet Probes(IReadOnlyList<ChannelView> views, ChannelView admittedBy)
    {
        var admitted = new HashSet<string>(admittedBy.AllowedChannelIds, StringComparer.Ordinal);
        if (admittedBy.DefaultId is { } defaultId)
            admitted.Add(defaultId);

        var ids = views
            .SelectMany(view => view.AllowedChannelIds
                .Concat(view.DefaultId is null ? [] : [view.DefaultId])
                .Concat(view.Audiences.Keys.Where(key => !string.Equals(key, RemoteChatChannelConfigKeys.DirectMessageAudienceKey, StringComparison.Ordinal)))
                .Concat(view.MentionRequired.Keys))
            .Append(UnknownChannelProbe)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        var users = views
            .SelectMany(view => view.AllowedUserIds)
            .Append(UnknownUserProbe)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        return new ProbeSet(ids, ids.Where(id => !admitted.Contains(id)).ToArray(), users);
    }

    /// <summary>
    /// The audience rule of the thread-history fetchers: no user allow-list
    /// gate, explicit user and explicit channel from the effective options.
    /// </summary>
    private static string History(
        string channelId,
        bool isDirectMessage,
        IReadOnlyDictionary<string, string> audiences,
        string[] allowedChannelIds,
        string[] allowedUserIds,
        string userId)
    {
        var result = AudienceResult.Resolve(
            channelId,
            isDirectMessage,
            audiences,
            isExplicitUser: allowedUserIds.Contains(userId, StringComparer.Ordinal),
            isExplicitChannel: allowedChannelIds.Contains(channelId, StringComparer.Ordinal));
        return result.Error is null ? result.Audience.ToString() : $"error {result.Error}";
    }

    private static string AudienceWire(string text)
        => SecurityPolicyDefaults.TryParseAudience(text, out var audience) ? audience.ToString() : $"invalid '{text}'";

    private static string Format(IAclDecision decision)
        => decision.IsAllowed
            ? $"allow audience={decision.Audience} principal={decision.Principal}"
            : $"deny {decision.DenyReason}";

    private static bool Blank(string? value) => string.IsNullOrWhiteSpace(value);

    private static SlackInboundMessage SlackMessage(string channelId, string userId, bool isDm) => new(
        Kind: SlackInboundKind.Message,
        EventId: new SlackEventId("equivalence-probe"),
        ChannelId: new SlackChannelId(channelId),
        ThreadTs: null,
        EventTs: new SlackEventTs("1.000001"),
        UserId: new SlackUserId(userId),
        BotId: null,
        Text: "probe",
        Subtype: null,
        Hidden: false,
        IsDirectMessage: isDm);

    private static DiscordGatewayMessage DiscordMessage(string channelId, string userId, bool isDm) => new(
        EventId: new DiscordEventId("equivalence-probe"),
        ChannelId: new DiscordChannelId(channelId),
        ReplyChannelId: new DiscordReplyChannelId(channelId),
        MessageId: new DiscordMessageId("probe-message"),
        ThreadOrMessageId: new DiscordThreadOrMessageId("probe-thread"),
        RootMessageId: null,
        SenderId: new DiscordUserId(userId),
        IsBotMessage: false,
        IsDirectMessage: isDm,
        ContainsBotMention: false,
        Text: "probe",
        ReceivedAt: DateTimeOffset.UnixEpoch);

    private static MattermostGatewayMessage MattermostMessage(string channelId, string userId, bool isDm) => new(
        EventId: new MattermostEventId("equivalence-probe"),
        ChannelId: new MattermostChannelId(channelId),
        PostId: new MattermostPostId("probe-post"),
        RootPostId: new MattermostRootPostId(string.Empty),
        SenderId: new MattermostUserId(userId),
        IsBotMessage: false,
        IsDirectMessage: isDm,
        ContainsBotMention: false,
        Text: "probe",
        ReceivedAt: DateTimeOffset.UnixEpoch);

    /// <summary>The effective channel properties that every platform options type has.</summary>
    private sealed record ChannelView(
        string[] AllowedChannelIds,
        string? DefaultChannelId,
        IReadOnlyDictionary<string, string> Audiences,
        IReadOnlyDictionary<string, bool> MentionRequired,
        string[] AllowedUserIds)
    {
        public string? DefaultId => Blank(DefaultChannelId) ? null : DefaultChannelId;
    }

    /// <summary>
    /// <see cref="Channels"/> holds every probe ID (as a channel message).
    /// <see cref="DirectMessages"/> holds the probe IDs that version 1 does not
    /// admit, plus the unknown ID (as a direct message).
    /// </summary>
    private sealed record ProbeSet(
        IReadOnlyList<string> Channels,
        IReadOnlyList<string> DirectMessages,
        IReadOnlyList<string> Users);
}

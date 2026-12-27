// -----------------------------------------------------------------------
// <copyright file="EffectiveConfigReport.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Netclaw.Actors.Tools;
using Netclaw.Channels;
using Netclaw.Channels.Discord;
using Netclaw.Channels.Discord.Transport;
using Netclaw.Channels.Mattermost;
using Netclaw.Channels.Mattermost.Transport;
using Netclaw.Channels.Slack;
using Netclaw.Configuration;
using Netclaw.Configuration.Secrets;
using Netclaw.Tools;

namespace Netclaw.Cli.Tests.Config;

/// <summary>
/// What the daemon makes of the saved files, as sorted lines of text. A test compares the lines
/// before and after an edit, or the lines of two releases. The report binds each section as the
/// daemon does at startup and asks the real policies for each decision. It holds no rule of its own.
/// </summary>
/// <remarks>
/// It does not show what exists only in a running daemon: a channel name that Slack resolves, a
/// command-line argument, or the reload of a changed file.
/// </remarks>
internal static class EffectiveConfigReport
{
    // An ID that no file lists. It shows what the daemon does with a stranger.
    private const string Unlisted = "unlisted";

    private static readonly TrustAudience[] Audiences = [TrustAudience.Public, TrustAudience.Team, TrustAudience.Personal];

    private static readonly JsonSerializerOptions Format = new() { Converters = { new JsonStringEnumConverter() } };

    /// <summary>Who can talk to the agent and at which audience, and what each audience can use.</summary>
    public static IReadOnlyList<string> Access(NetclawPaths paths)
    {
        var lines = new List<string>();
        var configuration = Load(paths);
        AddSection(lines, "Slack", () => SlackAccess(configuration.GetSection("Slack").Get<SlackChannelOptions>() ?? new SlackChannelOptions()));
        AddSection(lines, "Discord", () => DiscordAccess(configuration.GetSection("Discord").Get<DiscordChannelOptions>() ?? new DiscordChannelOptions()));
        AddSection(lines, "Mattermost", () => MattermostAccess(configuration.GetSection("Mattermost").Get<MattermostChannelOptions>() ?? new MattermostChannelOptions()));
        AddSection(lines, "Tools", () => ToolAccess(configuration, paths));
        AddSection(lines, "Daemon", () =>
        {
            var daemon = DaemonConfig.BindFromConfiguration(configuration.GetSection("Daemon"));
            return [$"exposure = {daemon.ExposureMode}", $"host = {daemon.Host}", $"trusted proxies = {List(daemon.TrustedProxies)}"];
        });
        AddSection(lines, "Features", () =>
        [
            $"webhooks = {Section<WebhooksConfig>(configuration, "Webhooks").Enabled}",
            $"search = {Section<SearchConfig>(configuration, "Search").Enabled}",
            $"sub-agents = {Section<SubAgentConfig>(configuration, "SubAgents").Enabled}",
            $"scheduling = {Section<SchedulingConfig>(configuration, "Scheduling").Enabled}",
            $"skill sync = {Section<SkillSyncConfig>(configuration, "SkillSync").Enabled}",
            $"memory = {Section<MemoryConfig>(configuration, "Memory").Enabled}",
        ]);
        AddSection(lines, "Skills", () =>
            Section<SkillFeedsConfig>(configuration, "SkillFeeds").Feeds.Select(static feed => $"feed [{feed.Name}] = enabled {feed.Enabled}, {feed.Url}")
                .Concat(Flatten(Section<ExternalSkillsConfig>(configuration, "ExternalSkills"), Format)));
        return lines;
    }

    /// <summary>Each effective setting of each section. A secret shows as a fingerprint, so a change of it is visible.</summary>
    public static IReadOnlyList<string> Settings(NetclawPaths paths)
    {
        var lines = new List<string>();
        var configuration = Load(paths);
        var format = new JsonSerializerOptions(Format);
        format.Converters.Add(new SecretFingerprintConverter(SecretsProtection.CreateProtector(paths)));
        AddSection(lines, "Slack", () => Flatten(configuration.GetSection("Slack").Get<SlackChannelOptions>(), format));
        AddSection(lines, "Discord", () => Flatten(configuration.GetSection("Discord").Get<DiscordChannelOptions>(), format));
        AddSection(lines, "Mattermost", () => Flatten(configuration.GetSection("Mattermost").Get<MattermostChannelOptions>(), format));
        AddSection(lines, "Policy", () => Flatten(PolicyConfiguration.Bind(configuration), format));
        AddSection(lines, "Daemon", () => Flatten(DaemonConfig.BindFromConfiguration(configuration.GetSection("Daemon")), format));
        AddSection(lines, "Session", () => Flatten(SessionConfig.BindFromConfiguration(configuration.GetSection("Session")), format));
        AddSection(lines, "Models", () => Flatten(ModelConfigurationResolver.Resolve(configuration).Selection, format));
        AddSection(lines, "Providers", () => Flatten(ProviderConfigurationLoader.Load(configuration.GetSection("Providers")), format));
        AddSection(lines, "McpServers", () => Flatten(McpServers(configuration), format));
        AddSection(lines, "Webhooks", () => Flatten(Section<WebhooksConfig>(configuration, "Webhooks"), format));
        AddSection(lines, "Search", () => Flatten(Section<SearchConfig>(configuration, "Search"), format));
        AddSection(lines, "SkillFeeds", () => Flatten(Section<SkillFeedsConfig>(configuration, "SkillFeeds"), format));
        AddSection(lines, "ExternalSkills", () => Flatten(Section<ExternalSkillsConfig>(configuration, "ExternalSkills"), format));
        AddSection(lines, "SkillSync", () => Flatten(Section<SkillSyncConfig>(configuration, "SkillSync"), format));
        AddSection(lines, "SubAgents", () => Flatten(Section<SubAgentConfig>(configuration, "SubAgents"), format));
        AddSection(lines, "Memory", () => Flatten(Section<MemoryConfig>(configuration, "Memory"), format));
        AddSection(lines, "Scheduling", () => Flatten(Section<SchedulingConfig>(configuration, "Scheduling"), format));
        AddSection(lines, "Notifications", () => Flatten(Section<NotificationsConfig>(configuration, "Notifications"), format));
        return lines;
    }

    private static IConfigurationRoot Load(NetclawPaths paths) => new ConfigurationBuilder().AddNetclawDaemonSources(paths).Build();

    private static T Section<T>(IConfiguration configuration, string name) where T : new() => configuration.GetSection(name).Get<T>() ?? new T();

    private static Dictionary<string, McpServerEntry> McpServers(IConfiguration configuration)
        => configuration.GetSection("McpServers").Get<Dictionary<string, McpServerEntry>>() ?? [];

    // A section that does not bind stops the daemon. That is a result too, so the report shows it.
    private static void AddSection(List<string> lines, string section, Func<IEnumerable<string>> build)
    {
        try
        {
            lines.AddRange(build().Select(line => $"{section}: {line}").Order(StringComparer.Ordinal));
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or InvalidDataException)
        {
            lines.Add($"{section}: the daemon does not start: {ex.Message}");
        }
    }

    private static IEnumerable<string> SlackAccess(SlackChannelOptions options)
    {
        var defaultChannel = string.IsNullOrWhiteSpace(options.DefaultChannelId) ? (SlackChannelId?)null : new SlackChannelId(options.DefaultChannelId);
        if (defaultChannel is null && !string.IsNullOrWhiteSpace(options.DefaultChannelName))
            yield return $"default channel by name = {options.DefaultChannelName}";

        foreach (var line in ChannelAccess(
                     options.Enabled,
                     options.AllowedUserIds,
                     new MentionRules(options.MentionOnly, options.MentionRequiredInDm, options.MentionRequiredInThreadFor),
                     Ids(options.AllowedChannelIds, options.DefaultChannelId, options.ChannelAudiences.Keys, options.MentionRequiredInThreadByChannel.Keys),
                     (channel, user, isDirectMessage) => SlackAclPolicy.EvaluateInbound(
                         new SlackInboundMessage(
                             SlackInboundKind.Message, new SlackEventId("probe"), new SlackChannelId(channel), null, new SlackEventTs("1.0"),
                             new SlackUserId(user), null, "probe", null, false, isDirectMessage),
                         options,
                         defaultChannel),
                     (channel, user) => SlackThreadHistoryFetcher.ResolveHistoricalAudience(options, new SlackChannelId(channel), user)))
        {
            yield return line;
        }
    }

    private static IEnumerable<string> DiscordAccess(DiscordChannelOptions options)
    {
        var defaultChannel = string.IsNullOrWhiteSpace(options.DefaultChannelId) ? (DiscordChannelId?)null : new DiscordChannelId(options.DefaultChannelId);
        return ChannelAccess(
            options.Enabled,
            options.AllowedUserIds,
            new MentionRules(options.MentionOnly, options.MentionRequiredInDm, options.MentionRequiredInThreadFor),
            Ids(options.AllowedChannelIds, options.DefaultChannelId, options.ChannelAudiences.Keys, options.MentionRequiredInThreadByChannel.Keys),
            (channel, user, isDirectMessage) => DiscordAclPolicy.EvaluateInbound(
                new DiscordGatewayMessage(
                    new DiscordEventId("probe"), new DiscordChannelId(channel), new DiscordReplyChannelId(channel), new DiscordMessageId("probe"),
                    new DiscordThreadOrMessageId("probe"), null, new DiscordUserId(user), false, isDirectMessage, false, "probe",
                    DateTimeOffset.UnixEpoch),
                options,
                defaultChannel),
            (channel, user) => DiscordThreadHistoryFetcher.ResolveHistoricalAudience(
                options, new DiscordChannelId(channel), new DiscordThreadOrMessageId("probe"), user));
    }

    private static IEnumerable<string> MattermostAccess(MattermostChannelOptions options)
    {
        var defaultChannel = string.IsNullOrWhiteSpace(options.DefaultChannelId) ? (MattermostChannelId?)null : new MattermostChannelId(options.DefaultChannelId);
        return ChannelAccess(
            options.Enabled,
            options.AllowedUserIds,
            new MentionRules(options.MentionOnly, options.MentionRequiredInDm, options.MentionRequiredInThreadFor),
            Ids(options.AllowedChannelIds, options.DefaultChannelId, options.ChannelAudiences.Keys, options.MentionRequiredInThreadByChannel.Keys),
            (channel, user, isDirectMessage) => MattermostAclPolicy.EvaluateInbound(
                new MattermostGatewayMessage(
                    new MattermostEventId("probe"), new MattermostChannelId(channel), new MattermostPostId("probe"), new MattermostRootPostId("probe"),
                    new MattermostUserId(user), false, isDirectMessage, false, "probe", DateTimeOffset.UnixEpoch),
                options,
                defaultChannel),
            (channel, _) => MattermostThreadHistoryFetcher.ResolveHistoricalAudience(options, new MattermostChannelId(channel)));
    }

    private sealed record MentionRules(bool InChannel, bool InDirectMessage, Func<string, bool> InThread);

    // Each ID is tried as a channel and as a direct message, because the file does not say which one it is.
    private static IEnumerable<string> ChannelAccess(
        bool enabled,
        IEnumerable<string> allowedUsers,
        MentionRules mention,
        IReadOnlyList<string> channels,
        Func<string, string, bool, IAclDecision> inbound,
        Func<string, string, AudienceResult> history)
    {
        yield return $"enabled = {enabled}";
        yield return $"mention necessary = in a channel {mention.InChannel}, in a direct message {mention.InDirectMessage}, "
                     + $"in a thread of {List(channels.Where(mention.InThread))}";
        foreach (var user in allowedUsers.Append(Unlisted).Distinct(StringComparer.Ordinal))
        {
            foreach (var channel in channels)
            {
                yield return $"[{channel}] from [{user}]: channel = {Describe(inbound(channel, user, false))}, "
                             + $"direct message = {Describe(inbound(channel, user, true))}, history = {Describe(history(channel, user))}";
            }
        }
    }

    private static IReadOnlyList<string> Ids(IEnumerable<string> allowed, string? defaultChannel, IEnumerable<string> audiences, IEnumerable<string> mentions)
        => [.. allowed.Append(defaultChannel ?? Unlisted).Concat(audiences).Concat(mentions).Append(Unlisted).Distinct(StringComparer.Ordinal)];

    private static string Describe(IAclDecision decision)
        => decision.IsAllowed ? $"{decision.Audience} as {decision.Principal}" : $"denied ({decision.DenyReason})";

    private static string Describe(AudienceResult result) => result.Error is null ? result.Audience.ToString() : $"error ({result.Error})";

    private static IEnumerable<string> ToolAccess(IConfiguration configuration, NetclawPaths paths)
    {
        // The daemon takes the workspaces folder from the file, and each audience can read that folder.
        paths = new NetclawPaths(paths.BasePath, configuration.GetValue<string>("Workspaces:Directory"));
        var policy = PolicyConfiguration.Bind(configuration);
        yield return $"posture = {policy.Defaults.DeploymentPosture}";

        var resolver = new ToolAudienceProfileResolver(policy.Tools, paths);
        yield return $"read by each audience = {List(resolver.ResolveGlobalReadRoots().Select(root => Relative(root, paths)))}";

        yield return $"shell = {ToolAccessPolicy.ResolveShellMode(policy.Tools, policy.Defaults)}, denied patterns = {List(policy.Tools.HardDenyPatterns)}";

        yield return $"web fetch = https only {policy.Tools.WebFetch.RequireHttps}, http hosts {List(policy.Tools.WebFetch.HttpAllowList)}";

        // A server that is off keeps its grants, so the report shows it also.
        var servers = McpServers(configuration);
        foreach (var (name, server) in servers)
            yield return $"MCP server [{name}] = enabled {server.Enabled}, {server.Transport} {server.Url}{string.Join(' ', [server.Command, .. server.Arguments ?? []])}";

        foreach (var audience in Audiences)
        {
            var profile = resolver.ResolveProfile(audience);
            yield return $"{audience} tools = {List(ToolAudienceProfileToolCatalog.ProfileManagedTools.Where(tool => resolver.IsToolAllowed(new ToolName(tool), audience)))}";
            yield return $"{audience} files = read {Describe(profile.ReadFiles)}, write {Describe(profile.WriteFiles)}, attach {Describe(profile.AttachFiles)}";
            yield return $"{audience} attachments = {JsonSerializer.Serialize(profile.ChannelAttachments, Format)}";
            foreach (var line in Flatten(profile.ApprovalPolicy, Format))
                yield return $"{audience} approval {line.TrimStart()}";

            foreach (var name in servers.Keys.Append(Unlisted))
            {
                var server = new McpServerName(name);
                var tools = profile.McpServerToolGrants?.SelectMany(static grant => grant.Value).Append(Unlisted).Distinct(StringComparer.Ordinal) ?? [Unlisted];
                yield return $"{audience} MCP server [{name}] = {(resolver.IsMcpServerAllowed(server, audience) ? "allowed" : "denied")}, "
                             + $"tools {List(tools.Where(tool => resolver.IsMcpToolAllowed(server, new ToolName(tool), audience)))}";
            }
        }
    }

    private static string Describe(ToolFilesystemAccessProfile access)
        => access.Mode == ToolFilesystemMode.Roots ? List(access.Roots) : access.Mode.ToString();

    private static string List(IEnumerable<string> items) => $"[{string.Join(", ", items.Order(StringComparer.Ordinal))}]";

    private static string Relative(string path, NetclawPaths paths)
        => path.StartsWith(paths.BasePath, StringComparison.Ordinal) ? $"~{path[paths.BasePath.Length..].Replace('\\', '/')}" : path;

    private static IEnumerable<string> Flatten<T>(T value, JsonSerializerOptions format) => Flatten(JsonSerializer.SerializeToNode(value, format), string.Empty);

    private static IEnumerable<string> Flatten(JsonNode? node, string path)
    {
        if (node is JsonObject properties)
            return properties.SelectMany(property => Flatten(property.Value, path.Length == 0 ? property.Key : $"{path}.{property.Key}"));

        return [$"{path} = {node?.ToJsonString() ?? "null"}"];
    }

    // A save encrypts a secret again, and the stored text changes. The fingerprint is of the secret itself.
    private sealed class SecretFingerprintConverter(ISecretsProtector protector) : JsonConverter<SensitiveString>
    {
        public override SensitiveString Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException("The report only writes.");

        public override void Write(Utf8JsonWriter writer, SensitiveString value, JsonSerializerOptions options)
        {
            var secret = ISecretsProtector.IsEncrypted(value.Value) ? protector.Unprotect(value.Value) : value.Value;
            writer.WriteStringValue($"secret {Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)))[..8]}");
        }
    }
}

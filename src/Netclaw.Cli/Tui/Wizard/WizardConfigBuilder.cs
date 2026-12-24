// -----------------------------------------------------------------------
// <copyright file="WizardConfigBuilder.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Netclaw.Cli.Config;
using Netclaw.Cli.Json;
using Netclaw.Cli.Secrets;
using Netclaw.Cli.Tui.Sections;
using Netclaw.Cli.Tui.Wizard.Steps;
using Netclaw.Configuration;
using Netclaw.Configuration.Secrets;

namespace Netclaw.Cli.Tui.Wizard;

/// <summary>
/// Typed config builder that replaces the manual dictionary assembly in WriteConfig().
/// Each step contributes its section via <see cref="IWizardStepViewModel.ContributeConfig"/>.
/// </summary>
public sealed class WizardConfigBuilder
{
    private readonly NetclawPaths _paths;
    private readonly Dictionary<string, object> _existingConfig;
    private readonly List<SectionContribution> _sectionContributions = [];

    public WizardConfigBuilder(NetclawPaths paths)
    {
        _paths = paths;
        _existingConfig = ConfigFileHelper.LoadJsonDict(paths.NetclawConfigPath);
    }

    // ── Typed sections populated by steps ──

    public ProviderConfigSection? Provider { get; set; }
    public ModelConfigSection? Model { get; set; }
    public SlackConfigSection? Slack { get; set; }
    public DiscordConfigSection? Discord { get; set; }
    public MattermostConfigSection? Mattermost { get; set; }
    public SecurityConfigSection Security { get; set; } = new();
    public ToolsConfigSection? Tools { get; set; }
    public IdentityConfigSection? Identity { get; set; }
    public WorkspacesConfigSection? Workspaces { get; set; }
    public DaemonConfigSection? Daemon { get; set; }
    public FeatureSelectionsConfigSection? FeatureSelections { get; set; }

    /// <summary>
    /// Assemble the typed sections into netclaw.json and write it.
    /// Preserves <c>Daemon.UpdateChannel</c> from an existing config when no wizard step
    /// explicitly sets it — so <c>install.sh --channel beta</c> followed by <c>netclaw init</c>
    /// doesn't lose the channel preference.
    /// </summary>
    public void WriteConfigFile()
    {
        _paths.EnsureDirectoriesExist();
        PreserveExistingUpdateChannel();
        var config = BuildConfigDictionary();
        ApplyEditorStateContributions();
        ConfigFileHelper.WriteConfigFile(_paths.NetclawConfigPath, config);
    }

    private void PreserveExistingUpdateChannel()
    {
        if (Daemon?.UpdateChannel is not null)
            return;

        if (!File.Exists(_paths.NetclawConfigPath))
            return;

        var config = new ConfigurationBuilder()
            .AddJsonFile(_paths.NetclawConfigPath, optional: true, reloadOnChange: false)
            .Build();

        var existing = DaemonConfig.BindFromConfiguration(config.GetSection("Daemon"));
        if (existing.UpdateChannel == UpdateChannel.Stable)
            return;

        var prev = Daemon ?? new DaemonConfigSection();
        Daemon = prev with { UpdateChannel = existing.UpdateChannel };
    }

    private static bool DaemonUpdateChannelIsStable(Dictionary<string, object> daemon)
        => daemon.TryGetValue("UpdateChannel", out var value)
            && (value switch
            {
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
                string s => s,
                _ => null
            }) is { } channel
            && string.Equals(channel, "stable", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Assemble the non-secret config dictionary from typed sections.
    /// </summary>
    internal Dictionary<string, object> BuildConfigDictionary()
    {
        var config = _existingConfig.Count == 0
            ? new Dictionary<string, object>()
            : new Dictionary<string, object>(_existingConfig, StringComparer.Ordinal);

        config["configVersion"] = 1;

        // Provider section
        if (Provider is not null)
        {
            var providers = ConfigFileHelper.GetOrCreateSection(config, "Providers");
            var providerEntry = new Dictionary<string, object>
            {
                ["Type"] = Provider.TypeKey
            };

            if (Provider.AuthMethod != AuthMethod.None)
                providerEntry["AuthMethod"] = Provider.AuthMethod.ToString();
            else
                providerEntry.Remove("AuthMethod");

            if (!string.IsNullOrWhiteSpace(Provider.Endpoint))
                providerEntry["Endpoint"] = Provider.Endpoint;

            if (Provider.VendorOptions is not null && Provider.VendorOptions.Count > 0)
                providerEntry["VendorOptions"] = Provider.VendorOptions;

            providers[Provider.TypeKey] = providerEntry;
        }

        // Models section
        if (Model is not null)
        {
            var models = ConfigFileHelper.GetOrCreateSection(config, "Models");
            ModelEntryWriter.WriteRole(
                models,
                "Main",
                Model.Provider,
                Model.ModelId,
                Model.Provenance,
                ValueOverride<int>.Unset,
                ValueOverride<ModelModality>.Unset,
                ValueOverride<ModelModality>.Unset);
        }

        // Slack section
        if (Slack is { Enabled: true })
        {
            var slackSection = new Dictionary<string, object>
            {
                ["Enabled"] = true,
                ["SocketMode"] = true
            };

            if (Slack.AllowedChannelIds is { Count: > 0 })
            {
                slackSection["AllowedChannelIds"] = Slack.AllowedChannelIds.ToArray();
                slackSection["DefaultChannelId"] = Slack.AllowedChannelIds[0];
            }

            if (Slack.AllowDirectMessages)
                slackSection["AllowDirectMessages"] = true;

            if (Slack.AllowedUserIds is { Count: > 0 })
                slackSection["AllowedUserIds"] = Slack.AllowedUserIds.ToArray();

            if (Slack.ChannelAudiences is { Count: > 0 })
                slackSection["ChannelAudiences"] = new Dictionary<string, string>(Slack.ChannelAudiences);

            config["Slack"] = slackSection;
        }

        // Discord section
        if (Discord is { Enabled: true })
        {
            var discordSection = new Dictionary<string, object>
            {
                ["Enabled"] = true
            };

            if (!string.IsNullOrWhiteSpace(Discord.DefaultChannelId))
                discordSection["DefaultChannelId"] = Discord.DefaultChannelId;

            if (Discord.AllowedChannelIds is { Count: > 0 })
            {
                discordSection["AllowedChannelIds"] = Discord.AllowedChannelIds.ToArray();

                if (!discordSection.ContainsKey("DefaultChannelId"))
                    discordSection["DefaultChannelId"] = Discord.AllowedChannelIds[0];
            }

            if (Discord.AllowDirectMessages)
                discordSection["AllowDirectMessages"] = true;

            if (Discord.AllowedUserIds is { Count: > 0 })
                discordSection["AllowedUserIds"] = Discord.AllowedUserIds.ToArray();

            if (Discord.ChannelAudiences is { Count: > 0 })
                discordSection["ChannelAudiences"] = new Dictionary<string, string>(Discord.ChannelAudiences);

            config["Discord"] = discordSection;
        }

        // Mattermost section
        if (Mattermost is { Enabled: true })
        {
            var mattermostSection = new Dictionary<string, object>
            {
                ["Enabled"] = true
            };

            if (!string.IsNullOrWhiteSpace(Mattermost.ServerUrl))
                mattermostSection["ServerUrl"] = Mattermost.ServerUrl;

            if (!string.IsNullOrWhiteSpace(Mattermost.CallbackUrl))
                mattermostSection["CallbackUrl"] = Mattermost.CallbackUrl;

            if (!string.IsNullOrWhiteSpace(Mattermost.DefaultChannelId))
                mattermostSection["DefaultChannelId"] = Mattermost.DefaultChannelId;

            if (Mattermost.AllowedChannelIds is { Count: > 0 })
            {
                mattermostSection["AllowedChannelIds"] = Mattermost.AllowedChannelIds.ToArray();

                if (!mattermostSection.ContainsKey("DefaultChannelId"))
                    mattermostSection["DefaultChannelId"] = Mattermost.AllowedChannelIds[0];
            }

            if (Mattermost.AllowDirectMessages)
                mattermostSection["AllowDirectMessages"] = true;

            if (Mattermost.AllowedUserIds is { Count: > 0 })
                mattermostSection["AllowedUserIds"] = Mattermost.AllowedUserIds.ToArray();

            if (Mattermost.ChannelAudiences is { Count: > 0 })
                mattermostSection["ChannelAudiences"] = new Dictionary<string, string>(Mattermost.ChannelAudiences);

            config["Mattermost"] = mattermostSection;
        }

        // Security section
        config["Security"] = new Dictionary<string, object>
        {
            ["DeploymentPosture"] = Security.DeploymentPosture.ToString(),
            ["ShellExecutionMode"] = Security.ShellExecutionMode.ToString(),
            ["StrictDefaults"] = true
        };

        // Tools section: only the shell mode. The daemon computes the audience profiles and the
        // other Tools defaults from the posture, so a copy of a default never freezes here.
        if (Tools is not null)
            config["Tools"] = SecurityPostureStepViewModel.BuildToolsDictionary(Tools.ShellMode);

        // Workspaces section
        if (Workspaces is not null)
        {
            config["Workspaces"] = new Dictionary<string, object>
            {
                ["Directory"] = Workspaces.Directory
            };
        }

        if (Identity is not null)
        {
            config["Identity"] = new Dictionary<string, object>
            {
                ["AgentName"] = Identity.AgentName,
                ["CommunicationStyle"] = Identity.CommunicationStyle,
                ["UserTimezone"] = Identity.UserTimezone
            };

            if (!string.IsNullOrWhiteSpace(Identity.UserName)
                && config["Identity"] is Dictionary<string, object> identity)
            {
                identity["UserName"] = Identity.UserName;
            }
        }

        // Daemon section — written when an update channel is set
        if (Daemon is not null)
        {
            if (Daemon.UpdateChannel is { } updateChannel)
            {
                // Merge into the existing section. It can hold the exposure mode, the host, and the
                // trusted proxies, which the wizard does not own. A replaced section would reset the
                // daemon to local mode on a wizard run.
                var daemonSection = ConfigFileHelper.GetSectionOrNull(config, "Daemon") ?? [];
                daemonSection["UpdateChannel"] = updateChannel.ToWireValue();
                config["Daemon"] = daemonSection;
            }
        }
        else if (ConfigFileHelper.GetSectionOrNull(config, "Daemon") is { } existingDaemon
            && DaemonUpdateChannelIsStable(existingDaemon))
        {
            // BuildConfigDictionary seeds from the existing config to preserve unrelated
            // sections, but a default `stable` UpdateChannel must not be persisted
            // (PreserveExistingUpdateChannel deliberately leaves the typed Daemon null for
            // it). Strip it, and drop the Daemon section only if nothing else remains —
            // a Daemon carrying real fields (exposure, host, proxies) stays preserved.
            existingDaemon.Remove("UpdateChannel");
            if (existingDaemon.Count == 0)
                config.Remove("Daemon");
            else
                config["Daemon"] = existingDaemon;
        }

        // Feature selections — merge Enabled flags into existing or new sections
        if (FeatureSelections is not null)
        {
            MergeEnabledFlag(config, "Memory", FeatureSelections.MemoryEnabled);
            MergeEnabledFlag(config, "Search", FeatureSelections.SearchEnabled);
            MergeEnabledFlag(config, "SkillSync", FeatureSelections.SkillsEnabled);
            MergeEnabledFlag(config, "Scheduling", FeatureSelections.SchedulingEnabled);
            MergeEnabledFlag(config, "SubAgents", FeatureSelections.SubAgentsEnabled);
            MergeEnabledFlag(config, "Webhooks", FeatureSelections.WebhooksEnabled);
        }

        ApplySectionContributions(config);
        return config;
    }

    /// <summary>
    /// Merge an <c>Enabled</c> flag into an existing config section dictionary,
    /// or create a new section with just the flag if one does not exist.
    /// </summary>
    private static void MergeEnabledFlag(Dictionary<string, object> config, string sectionKey, bool enabled)
    {
        if (config.TryGetValue(sectionKey, out var existing) && existing is Dictionary<string, object> section)
        {
            section["Enabled"] = enabled;
        }
        else
        {
            config[sectionKey] = new Dictionary<string, object>
            {
                ["Enabled"] = enabled
            };
        }
    }

    internal void ApplyContribution(SectionContribution contribution)
    {
        _sectionContributions.Add(contribution);
    }

    private static void ApplyContribution(Dictionary<string, object> config, SectionContribution contribution)
        => ConfigEditorSession.ApplyFieldActions(config, contribution);

    private void ApplySectionContributions(Dictionary<string, object> config)
    {
        foreach (var contribution in _sectionContributions)
            ApplyContribution(config, contribution);
    }

    private void ApplyEditorStateContributions()
        => ConfigEditorSession.ApplyEditorStateActions(_paths, _sectionContributions);
}

/// <summary>
/// Typed secrets builder for non-provider secrets (Slack tokens, search API keys, etc.).
/// </summary>
public sealed class WizardSecretsBuilder
{
    private readonly NetclawPaths _paths;
    private readonly Dictionary<string, object> _secrets = [];
    private readonly List<SectionContribution> _sectionContributions = [];

    public WizardSecretsBuilder(NetclawPaths paths)
    {
        _paths = paths;
    }

    /// <summary>Add a section to the secrets file.</summary>
    public void AddSection(string key, Dictionary<string, object> section)
    {
        _secrets[key] = section;
    }

    /// <summary>Write secrets.json if any secrets were contributed.</summary>
    public void WriteSecretsFile()
    {
        var hasDirectSecrets = _secrets.Count > 0;
        if (!hasDirectSecrets && _sectionContributions.Count == 0)
            return;

        // Encrypt with the protector for THIS config's keys directory (the same one the
        // read/decrypt path derives) rather than the process-wide SensitiveStringTypeConverter
        // .Protector static — that global is an ambient hook for the framework-instantiated
        // converters only; reaching for it here as a service locator is what let a parallel test
        // leak a foreign protector and break the encrypt/decrypt round-trip.
        SecretsFileWriter.Update(
            _paths.SecretsPath,
            (latestRoot, fileExisted) =>
            {
                var latest = JsonSerializer.Deserialize<Dictionary<string, object>>(
                                 latestRoot.ToJsonString(JsonDefaults.ConfigFile),
                                 JsonDefaults.ConfigRead)
                             ?? [];

                var contributionChanged = false;
                foreach (var contribution in _sectionContributions)
                    contributionChanged |= ConfigEditorSession.ApplySecretActions(latest, contribution);

                if (!hasDirectSecrets && !contributionChanged)
                    return (null, false);

                var mergedRoot = JsonSerializer.SerializeToNode(latest, JsonDefaults.ConfigFile)?.AsObject()
                                 ?? [];

                foreach (var (key, value) in _secrets)
                {
                    var segments = SecretsJsonUpdater.ParseKeyPath(key);
                    var node = JsonSerializer.SerializeToNode(value, JsonDefaults.ConfigFile);
                    if (node is JsonObject obj)
                        SecretsJsonUpdater.MergeObject(mergedRoot, segments, obj);
                    else
                        SecretsJsonUpdater.UpsertNode(mergedRoot, segments, node);
                }

                var shouldWrite = hasDirectSecrets || contributionChanged && (fileExisted || HasUserSecretData(latest));
                return shouldWrite ? (mergedRoot, true) : (null, false);
            },
            SecretsProtection.CreateProtector(_paths),
            JsonDefaults.ConfigFile);
    }

    internal void ApplyContribution(SectionContribution contribution)
        => _sectionContributions.Add(contribution);

    private static bool HasUserSecretData(Dictionary<string, object> secrets)
        => secrets.Keys.Any(static key => !string.Equals(key, "configVersion", StringComparison.Ordinal));
}

// ── Typed config section records ──

public sealed class ProviderConfigSection
{
    public required string TypeKey { get; init; }
    public AuthMethod AuthMethod { get; init; } = AuthMethod.None;
    public string? Endpoint { get; init; }
    public IReadOnlyDictionary<string, object?>? VendorOptions { get; init; }
}

public sealed class ModelConfigSection
{
    public required string Provider { get; init; }
    public string? ModelId { get; init; }
    public ModelDiscoverySource? Provenance { get; init; }
}

public sealed class SlackConfigSection
{
    public bool Enabled { get; init; }
    public List<string>? AllowedChannelIds { get; init; }
    public bool AllowDirectMessages { get; init; }
    public List<string>? AllowedUserIds { get; init; }
    public Dictionary<string, string>? ChannelAudiences { get; init; }
}

public sealed class DiscordConfigSection
{
    public bool Enabled { get; init; }
    public string? DefaultChannelId { get; init; }
    public List<string>? AllowedChannelIds { get; init; }
    public bool AllowDirectMessages { get; init; }
    public List<string>? AllowedUserIds { get; init; }
    public Dictionary<string, string>? ChannelAudiences { get; init; }
}

public sealed class MattermostConfigSection
{
    public bool Enabled { get; init; }
    public string? ServerUrl { get; init; }
    public string? CallbackUrl { get; init; }
    public string? DefaultChannelId { get; init; }
    public List<string>? AllowedChannelIds { get; init; }
    public bool AllowDirectMessages { get; init; }
    public List<string>? AllowedUserIds { get; init; }
    public Dictionary<string, string>? ChannelAudiences { get; init; }
}

public sealed class SecurityConfigSection
{
    public DeploymentPosture DeploymentPosture { get; set; } = DeploymentPosture.Personal;
    public ShellExecutionMode ShellExecutionMode { get; set; } = ShellExecutionMode.HostAllowed;
}

/// <summary>
/// The Tools keys that <c>netclaw init</c> writes: only the shell mode for the posture. It does
/// not hold audience profiles or other defaults. The daemon computes them from the posture.
/// </summary>
public sealed record ToolsConfigSection(ShellExecutionMode ShellMode);

public sealed class WorkspacesConfigSection
{
    public required string Directory { get; init; }
}

public sealed class IdentityConfigSection
{
    public required string AgentName { get; init; }
    public required string CommunicationStyle { get; init; }
    public string? UserName { get; init; }
    public required string UserTimezone { get; init; }
}

public sealed record DaemonConfigSection
{
    /// <summary>
    /// Release channel for the daemon's self-update mechanism. When null, the Daemon
    /// section omits the key and <see cref="DaemonConfig"/> defaults to
    /// <see cref="UpdateChannel.Stable"/>.
    /// </summary>
    public UpdateChannel? UpdateChannel { get; init; }
}

public sealed class FeatureSelectionsConfigSection
{
    public bool MemoryEnabled { get; init; } = true;
    public bool SearchEnabled { get; init; } = true;
    public bool SkillsEnabled { get; init; } = true;
    public bool SchedulingEnabled { get; init; } = true;
    public bool SubAgentsEnabled { get; init; } = true;
    public bool WebhooksEnabled { get; init; } = true;
}

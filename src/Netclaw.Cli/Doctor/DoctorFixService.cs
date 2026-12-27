// -----------------------------------------------------------------------
// <copyright file="DoctorFixService.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json.Nodes;
using System.Text.Json;
using Json.Schema;
using Microsoft.Extensions.Configuration;
using Netclaw.Cli.Config;
using Netclaw.Cli.Daemon;
using Netclaw.Cli.Json;
using Netclaw.Configuration;
using Netclaw.Configuration.Secrets;

namespace Netclaw.Cli.Doctor;

public sealed class DoctorFixService
{
    private readonly NetclawPaths _paths;
    private readonly string _systemdUnitPath;
    private readonly bool _systemdEnabled;

    public DoctorFixService(NetclawPaths paths)
        : this(paths, DaemonManager.SystemdUserUnitFilePath, OperatingSystem.IsLinux())
    {
    }

    /// <summary>
    /// Test seam: explicit systemd unit path and platform gate so the daemon PATH
    /// rehydration fix can be exercised hermetically, without depending on the host's
    /// real <c>~/.config/systemd/user/netclaw.service</c>.
    /// </summary>
    internal DoctorFixService(NetclawPaths paths, string systemdUnitPath, bool systemdEnabled)
    {
        _paths = paths;
        _systemdUnitPath = systemdUnitPath;
        _systemdEnabled = systemdEnabled;
    }

    public Task<DoctorFixPlan> BuildPlanAsync()
    {
        var fixes = new List<DoctorFileFix>();

        // Daemon shell-tool PATH rehydration is independent of netclaw.json — it must be
        // evaluated even when the app config file is absent, so it runs before the
        // config-file early-return below.
        TryAddDaemonPathEnvironmentFix(fixes);
        TryAddToolApprovalHygieneFix(fixes);

        if (!File.Exists(_paths.NetclawConfigPath))
            return Task.FromResult(new DoctorFixPlan(fixes, []));

        string original;
        JsonObject? obj;
        (JsonSchema Schema, JsonObject Json)? schema;
        bool spellingChanged;
        // The daemon's view of the file. A fix that adds a missing setting asks this view, because the setting
        // can have another form in the file, such as "AllowedChannelIds:0" or "Otlp:Endpoint".
        IConfiguration loadedConfig;
        var appliedFixes = new List<ConfigFixStep>();
        try
        {
            original = File.ReadAllText(_paths.NetclawConfigPath);
            loadedConfig = ConfigJson.Load(original);
            var joined = ConfigJson.Parse(original);
            schema = LoadSchema(joined);
            if (schema is { } loaded)
                SchemaFixResolver.RestoreDeclaredKeys(loaded.Json, joined);

            // From here on a lookup respects letter case, like the schema.
            obj = JsonNode.Parse(joined.ToJsonString()) as JsonObject;
            spellingChanged = !JsonNode.DeepEquals(JsonNode.Parse(original), obj);
        }
        catch
        {
            return Task.FromResult(new DoctorFixPlan(fixes, []));
        }

        if (obj is null)
            return Task.FromResult(new DoctorFixPlan(fixes, []));

        // Each fix starts from the result of the one before. The daemon must be able to load the result, so a fix
        // that would write a setting beside the same setting in colon form stays out. The other fixes still apply.
        var notApplied = new List<string>();
        void Apply(ConfigFixStep step, Func<JsonObject, bool> fix)
        {
            var candidate = obj.DeepClone().AsObject();
            try
            {
                if (!fix(candidate))
                    return;
                ConfigJson.RequireLoads(candidate.ToJsonString(), Path.GetFileName(_paths.NetclawConfigPath));
            }
            catch (ConfigWriteRefusedException ex)
            {
                notApplied.Add($"{step.Name}: {ex.Message}");
                return;
            }

            obj = candidate;
            appliedFixes.Add(step);
        }

        Apply(new ConfigFixStep.NamedModelDefinitions(), static config =>
        {
            if (config["Models"] is not JsonObject modelsNode)
                return false;

            var models = ConfigFileHelper.ParseObject(modelsNode.ToJsonString());
            if (!ModelEntryWriter.IsLegacy(models))
                return false;

            // The migration reads the nested form only. First, because it fails on a role that has a part in colon form.
            ConfigFileHelper.RequireNoColonKey(JsonSerializer.SerializeToElement(config), "netclaw.json", ["Models"], insideValue: true);
            ModelEntryWriter.MigrateLegacy(models);
            config["Models"] = JsonNode.Parse(JsonSerializer.Serialize(models, JsonDefaults.ConfigFile));
            return true;
        });

        // --- Manual fixes (not derivable from schema alone) ---

        Apply(new ConfigFixStep.CopiedAllowedTools(), TryDeleteDefaultAllowedToolsCopies);
        Apply(new ConfigFixStep.RetiredOAuthExpiry(), TryRemoveRetiredOAuthExpiryKeys);
        Apply(new ConfigFixStep.Edit("configVersion"), static config =>
        {
            if (config["configVersion"] is not null)
                return false;

            config["configVersion"] = EmbeddedSchemaLoader.CurrentSchemaVersion;
            return true;
        });

        Apply(new ConfigFixStep.Edit("Slack ACL defaults"), config =>
        {
            if (config["Slack"] is not JsonObject slack
                || !DoctorJsonConfigReader.ReadBool(slack, "Enabled")
                || loadedConfig.GetSection("Slack:AllowedChannelIds").GetChildren().Any()
                || !string.IsNullOrWhiteSpace(loadedConfig["Slack:DefaultChannelId"])
                || !string.IsNullOrWhiteSpace(loadedConfig["Slack:DefaultChannelName"]))
            {
                return false;
            }

            slack["AllowedChannelIds"] = new JsonArray();
            return true;
        });

        Apply(new ConfigFixStep.Edit("telemetry endpoint"), config =>
        {
            if (config["Telemetry"] is not JsonObject telemetry
                || !DoctorJsonConfigReader.ReadBool(telemetry, "Enabled")
                || !string.IsNullOrWhiteSpace(loadedConfig["Telemetry:Otlp:Endpoint"]))
            {
                return false;
            }

            telemetry["Otlp"] ??= new JsonObject();
            if (telemetry["Otlp"] is not JsonObject otlp)
                return false;

            otlp["Endpoint"] = "http://127.0.0.1:4317";
            return true;
        });

        // Webhook format auto-detection
        for (var i = 0; i < NotificationWebhookSecretsMigration.Entries(obj).Count(); i++)
        {
            var index = i;
            Apply(new ConfigFixStep.Edit("webhook format"), config => TrySetSlackWebhookFormat(NotificationWebhookSecretsMigration.Entries(config).ElementAt(index)));
        }

        // After the format fix above, which reads the URL from the list shape.
        Apply(new ConfigFixStep.NotificationWebhookSecrets(), config =>
        {
            var before = JsonSerializer.SerializeToElement(config);
            if (NotificationWebhookSecretsMigration.ConvertToKeyed(config).Count == 0)
                return false;

            // "Webhooks:0:Headers:Authorization" belongs to the list item 0, and the fix gives that item a name.
            ConfigFileHelper.RequireNoColonKey(before, "netclaw.json", ["Notifications", "Webhooks"], insideValue: true);
            NotificationWebhookSecretsMigration.RequireKeyedSecrets(_paths);
            return true;
        });

        // --- Schema-driven fixes ---
        if (schema is var (jsonSchema, json) && SchemaFixResolver.TryApplySchemaFixes(jsonSchema, json, obj, out var schemaFixes))
            appliedFixes.AddRange(schemaFixes);

        // The daemon and the schema check accept each spelling, so letter case alone is no reason to rewrite the file.
        if (spellingChanged && appliedFixes.Count > 0)
            appliedFixes.Insert(0, new ConfigFixStep.Edit("standard letter case of setting names"));

        if (appliedFixes.Count > 0)
        {
            var normalized = obj.ToJsonString(JsonDefaults.Indented);

            var replacement = normalized.EndsWith(Environment.NewLine, StringComparison.Ordinal)
                ? normalized
                : normalized + Environment.NewLine;

            fixes.Add(new DoctorFileFix.NetclawConfig(
                FilePath: _paths.NetclawConfigPath,
                Steps: appliedFixes,
                OriginalText: original,
                UpdatedText: replacement));
        }

        return Task.FromResult(new DoctorFixPlan(fixes, notApplied));
    }

    private static bool TrySetSlackWebhookFormat(JsonObject webhook)
    {
        if (Text(webhook["Url"]) is not { } url
            || string.IsNullOrWhiteSpace(url)
            || WebhookFormatDetection.InferFromUrl(url) != WebhookFormat.Slack)
        {
            return false;
        }

        // A number is also a valid format for the daemon, so it stays.
        if (webhook["Format"] is { } format && !string.Equals(Text(format), nameof(WebhookFormat.Generic), StringComparison.OrdinalIgnoreCase))
            return false;

        webhook["Format"] = nameof(WebhookFormat.Slack);
        return true;

        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    // Applying the fix first copies each date to secrets.json (see ApplyAsync). Without an entry
    // there, a provider has no expiry, and a Copilot token that expires then fails with HTTP 401 and no refresh.
    // A key that holds anything other than JSON null or a date stays. The model configuration check reports it.
    private static bool TryRemoveRetiredOAuthExpiryKeys(JsonObject config)
    {
        var removed = false;
        foreach (var key in OAuthTokenExpiryStorage.FindRetired(config))
        {
            if (!OAuthTokenExpiryStorage.IsNullOrDate(key.Value))
                continue;

            key.Entry.Remove(key.Key);
            removed = true;
        }

        return removed;
    }

    /// <summary>
    /// Deletes each Public or Team AllowedTools key that exactly matches a default list that a
    /// release shipped, which includes the current default. The audience then follows the
    /// default of each later release. The daemon already applies the current default for such a
    /// list, so the bound tools do not change. A list that differs from every shipped default is
    /// operator intent, so this fix keeps it. The fix never writes a default list.
    /// </summary>
    private static bool TryDeleteDefaultAllowedToolsCopies(JsonObject config)
    {
        var changed = false;
        foreach (var copy in DefaultAllowedToolsCopies.Find(config))
        {
            copy.Profile.Remove(copy.AllowedToolsKey);
            changed = true;
        }

        return changed;
    }

    // Returns netclaw.json.<name>.bak, then .<name>.2.bak, and so on: the first name that is
    // not a file. A directory at a candidate name is not skipped, so the copy fails loudly
    // instead of the fix writing without a backup.
    internal static string NextBackupPath(string configPath, string name)
    {
        var candidate = $"{configPath}.{name}.bak";
        for (var number = 2; File.Exists(candidate); number++)
            candidate = $"{configPath}.{name}.{number}.bak";

        return candidate;
    }

    private static (JsonSchema Schema, JsonObject Json)? LoadSchema(JsonObject config)
    {
        var version = EmbeddedSchemaLoader.CurrentSchemaVersion;
        if (config["configVersion"] is JsonValue versionValue
            && versionValue.TryGetValue<int>(out var parsedVersion))
        {
            version = parsedVersion;
        }

        var schemaText = EmbeddedSchemaLoader.LoadConfigSchema(version);
        if (schemaText is null)
            return null;

        try
        {
            return JsonNode.Parse(schemaText) is JsonObject json ? (JsonSchema.FromText(schemaText), json) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Rehydrates the daemon's shell-tool PATH environment file
    /// (<see cref="NetclawPaths.DaemonEnvironmentFilePath"/>) from the operator's
    /// current, real PATH when it is missing or no longer includes the daemon's install
    /// directory. The CLI process running <c>doctor --fix</c> is a child of the operator's
    /// shell, so its PATH is the value we want — captured with zero shell execution.
    /// </summary>
    /// <remarks>
    /// Only acts when the installed unit already references this env file. Legacy units
    /// (inline <c>Environment=PATH=</c>, no <c>EnvironmentFile=</c>) are routed to
    /// <c>netclaw daemon install</c> by <c>SystemdUnitPathDoctorCheck</c>; doctor --fix
    /// does not rewrite systemd units. The fix writes the file only — the operator must run
    /// <c>systemctl --user restart netclaw</c> (surfaced in the description) for the daemon
    /// to pick it up; we never restart the daemon implicitly.
    /// </remarks>
    private void TryAddDaemonPathEnvironmentFix(List<DoctorFileFix> fixes)
    {
        if (!_systemdEnabled || !File.Exists(_systemdUnitPath))
            return;

        string[] unitLines;
        try
        {
            unitLines = File.ReadAllLines(_systemdUnitPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        // Require the unit to reference OUR env file and to expose an install dir; anything
        // else is a reinstall case, not a file-content rehydration.
        if (!DaemonPathEnvironmentFile.TryGetEnvironmentFilePath(unitLines, out var referencedEnvPath)
            || !DaemonPathEnvironmentFile.TryGetInstallDir(unitLines, out var installDir))
        {
            return;
        }

        var envPath = _paths.DaemonEnvironmentFilePath;
        try
        {
            if (!string.Equals(Path.GetFullPath(referencedEnvPath), Path.GetFullPath(envPath), StringComparison.Ordinal))
                return;
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            // A hand-edited/malformed EnvironmentFile= value is not our managed file; skip the
            // daemon-PATH fix rather than aborting the whole doctor --fix run on GetFullPath.
            return;
        }

        string? existing = null;
        if (File.Exists(envPath))
        {
            try
            {
                existing = File.ReadAllText(envPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }
        }

        var healthy = existing is not null
            && DaemonPathEnvironmentFile.ReadPathValue(existing) is { } current
            && DaemonPathEnvironmentFile.PathContainsDirectory(current, installDir);

        if (healthy)
            return;

        var captured = DaemonPathEnvironmentFile.CaptureCurrentPath();
        var updated = DaemonPathEnvironmentFile.Merge(existing, installDir, captured);

        fixes.Add(new DoctorFileFix.DaemonEnvironment(
            FilePath: envPath,
            Description: "Rehydrate the daemon's shell-tool PATH from your current environment. "
                + "Run `systemctl --user restart netclaw` afterward for the daemon to pick it up.",
            OriginalText: existing ?? string.Empty,
            UpdatedText: updated));
    }

    // Removes the grants that add nothing. The store text of the plan comes from
    // the store itself, and the apply step writes it only when the store did not
    // change in between.
    private void TryAddToolApprovalHygieneFix(List<DoctorFileFix> fixes)
    {
        if (!File.Exists(_paths.ToolApprovalsPath))
            return;

        ApprovalHygieneReport report;
        try
        {
            report = ToolApprovalHygieneDoctorCheck.CreateStore(_paths).AnalyzeHygiene();
        }
        catch (Exception)
        {
            // The hygiene check reports an unreadable store. The fix plan has nothing to change.
            return;
        }

        if (report is { OriginalText: { } original, UpdatedText: { } updated })
        {
            fixes.Add(new DoctorFileFix.ToolApprovals(
                _paths.ToolApprovalsPath,
                $"{ToolApprovalHygieneFixName}: remove {report.Findings.Count(static finding => finding.Removable)} grant(s) "
                + "that another grant covers.",
                original,
                updated));
        }
    }

    /// <summary>
    /// The backup files that applying the fix writes: the audience tool list fix, the legacy
    /// model migration and the property removal each delete or rewrite user data.
    /// </summary>
    public static IReadOnlyList<string> PlannedBackups(DoctorFileFix fix)
        => [.. PlannedBackupCopies(fix).Select(static copy => copy.Backup)];

    private static List<(string Source, string Backup)> PlannedBackupCopies(DoctorFileFix fix)
        => fix switch
        {
            DoctorFileFix.NetclawConfig config => ConfigBackupCopies(config),
            DoctorFileFix.DaemonEnvironment or DoctorFileFix.ToolApprovals => [],
        };

    private static List<(string Source, string Backup)> ConfigBackupCopies(DoctorFileFix.NetclawConfig fix)
    {
        if (!File.Exists(fix.FilePath))
            return [];

        // Each removed property is one step, and all of them share one backup.
        return [.. fix.Steps
            .SelectMany(step => BackupsOf(step, fix.FilePath))
            .Distinct()
            .Where(static backup => File.Exists(backup.Source))
            .Select(static backup => (backup.Source, NextBackupPath(backup.Source, backup.Name)))];
    }

    private static (string Source, string Name)[] BackupsOf(ConfigFixStep step, string configPath)
        => step switch
        {
            ConfigFixStep.NamedModelDefinitions => [(configPath, "legacy-models")],
            ConfigFixStep.CopiedAllowedTools => [(configPath, "legacy-tool-defaults")],
            ConfigFixStep.RetiredOAuthExpiry => [(configPath, "retired-oauth-expiry")],
            // The fix rewrites secrets.json, and a position entry replaces a name entry there. The copy keeps the
            // original ciphertext, so it holds no plain secret. netclaw.json and secrets.json share a directory.
            ConfigFixStep.NotificationWebhookSecrets =>
            [
                (configPath, "notification-webhook-secrets"),
                (Path.Combine(Path.GetDirectoryName(configPath)!, "secrets.json"), "notification-webhook-secrets"),
            ],
            ConfigFixStep.RemovedProperty => [(configPath, "removed-keys")],
            ConfigFixStep.Edit => [],
        };

    private static void CopyFileMode(string source, string temp)
    {
        if (!OperatingSystem.IsWindows() && File.Exists(source))
            File.SetUnixFileMode(temp, File.GetUnixFileMode(source));
    }

    internal const string ToolApprovalHygieneFixName = "tool approval grants";

    /// <summary>
    /// Writes every fix in the plan. A fix that deletes user data first copies the original file
    /// to a backup. All backups are written before the first file changes, so a failed backup
    /// leaves every file as it was. Returns the backup paths.
    /// </summary>
    public Task<IReadOnlyList<string>> ApplyAsync(DoctorFixPlan plan, CancellationToken cancellationToken = default)
    {
        // Refuse before any backup or write, so a refusal leaves every file as it was.
        if (plan.Fixes.OfType<DoctorFileFix.NetclawConfig>().Any(static fix => fix.Steps.Any(static step => step is ConfigFixStep.NotificationWebhookSecrets)))
            NotificationWebhookSecretsMigration.RequireKeyedSecrets(_paths);

        // The new text comes from the old text. If another process changed the file, its edit would be lost.
        foreach (var fix in plan.Fixes)
        {
            if (File.Exists(fix.FilePath) && File.ReadAllText(fix.FilePath) != fix.OriginalText)
                throw new InvalidOperationException($"{fix.FilePath} changed during the check. Run `netclaw doctor --fix` again.");
        }

        var backups = new List<string>();
        foreach (var fix in plan.Fixes)
        {
            // A failed copy throws before any write. An older backup is never overwritten: each
            // run that applies one of these fixes writes a new file.
            foreach (var (source, backupPath) in PlannedBackupCopies(fix))
            {
                File.Copy(source, backupPath, overwrite: false);
                backups.Add(backupPath);
            }
        }

        foreach (var fix in plan.Fixes)
        {
            // A switch expression, not a statement: the build fails for a file case that has no write.
            Action write = fix switch
            {
                DoctorFileFix.ToolApprovals => () => WriteToolApprovals(fix),
                DoctorFileFix.DaemonEnvironment => () => WriteFile(fix, cancellationToken),
                DoctorFileFix.NetclawConfig config => () =>
                {
                    MoveSecrets(config);
                    WriteFile(config, cancellationToken);
                },
            };
            write();
        }

        return Task.FromResult<IReadOnlyList<string>>(backups);
    }

    // The grant store has its own lock. The write fails when the store changed after the plan.
    private void WriteToolApprovals(DoctorFileFix fix)
    {
        var change = ToolApprovalHygieneDoctorCheck.CreateStore(_paths).TryApplyHygiene(
            new ApprovalHygieneReport([], fix.OriginalText, fix.UpdatedText));
        if (change is ApprovalStoreChangeResult.Unavailable unavailable)
        {
            throw new InvalidOperationException(
                $"The grant store changed or is unavailable ({unavailable.Failure}). Run `netclaw doctor --fix` again.");
        }
    }

    private void MoveSecrets(DoctorFileFix.NetclawConfig fix)
    {
        // Copy the dates to secrets.json first. A crash before the netclaw.json write leaves both
        // values, and the secrets.json value wins, so the result is the same. No secrets.json backup:
        // a copy of the credentials file is a new secret file, and the netclaw.json backup holds the date.
        if (fix.Steps.Any(static step => step is ConfigFixStep.RetiredOAuthExpiry))
        {
            OAuthTokenExpiryStorage.MoveRetiredToSecrets(
                _paths,
                ConfigJson.Parse(fix.OriginalText),
                SecretsProtection.CreateProtector(_paths));
        }

        // secrets.json first, as for the dates above. During a list conversion the keys differ: the list
        // item "0" becomes "ops". A crash between the two writes leaves the old list item and the new keyed
        // secrets entry, so the daemon delivers to both until the next `netclaw doctor --fix` converges.
        // The backup of netclaw.json holds the plain values.
        if (fix.Steps.Any(static step => step is ConfigFixStep.NotificationWebhookSecrets))
        {
            NotificationWebhookSecretsMigration.MoveToSecrets(
                _paths,
                NotificationWebhookSecretsMigration.Find(ConfigJson.Parse(fix.OriginalText)),
                SecretsProtection.CreateProtector(_paths));
        }
    }

    private static void WriteFile(DoctorFileFix fix, CancellationToken cancellationToken)
    {
        // Ensure the parent directory exists before writing. The daemon-PATH fix can
        // target ~/.netclaw/config even after that directory has been removed, so a bare
        // File.WriteAllTextAsync would throw DirectoryNotFoundException and abort the run.
        var dir = Path.GetDirectoryName(fix.FilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        cancellationToken.ThrowIfCancellationRequested();
        // The rewrite keeps the file's mode: a netclaw.json that holds a token and is
        // owner-only must not come back readable by others.
        AtomicFile.WriteAllText(fix.FilePath, fix.UpdatedText, temp => CopyFileMode(fix.FilePath, temp));
    }
}

/// <summary>
/// Finds the Public and Team <c>AllowedTools</c> keys in netclaw.json that exactly match a
/// shipped default list. <c>netclaw doctor</c> reports them and <c>netclaw doctor --fix</c>
/// deletes them. It reads the raw JSON because a bound profile cannot show whether the key is
/// present: an absent key binds to the current default.
/// </summary>
internal static class DefaultAllowedToolsCopies
{
    internal sealed record Copy(TrustAudience Audience, JsonObject Profile, string AllowedToolsKey, IReadOnlyList<string> AllowedTools);

    internal static IReadOnlyList<Copy> Find(JsonObject config)
    {
        if (Get(config, "Tools") is not JsonObject tools || Get(tools, "AudienceProfiles") is not JsonObject profiles)
            return [];

        var copies = new List<Copy>();
        foreach (var audience in (TrustAudience[])[TrustAudience.Public, TrustAudience.Team])
        {
            if (Get(profiles, audience.ToString()) is not JsonObject profile
                || FindKey(profile, "AllowedTools") is not { } allowedToolsKey
                || profile[allowedToolsKey] is not JsonArray allowedTools
                || !IsAllowlistMode(profile))
            {
                continue;
            }

            var stored = new List<string>();
            foreach (var item in allowedTools)
            {
                if (item is not JsonValue value || !value.TryGetValue<string>(out var tool))
                    break;
                stored.Add(tool);
            }

            if (stored.Count == allowedTools.Count
                && ToolAudienceProfileDefaults.IsLegacyDefaultAllowedTools(audience, stored))
            {
                copies.Add(new Copy(audience, profile, allowedToolsKey, stored));
            }
        }

        return copies;
    }

    // AllowedTools applies only in Allowlist mode, which is the default when ToolsMode is absent.
    // Any other value, which includes a number, is not a match, so the key stays.
    private static bool IsAllowlistMode(JsonObject profile)
        => Get(profile, "ToolsMode") switch
        {
            null => FindKey(profile, "ToolsMode") is null,
            JsonValue value when value.TryGetValue<string>(out var mode)
                => string.Equals(mode, nameof(ToolProfileMode.Allowlist), StringComparison.OrdinalIgnoreCase),
            _ => false
        };

    // The daemon reads configuration keys without case, so this lookup does the same.
    private static JsonNode? Get(JsonObject parent, string name)
        => FindKey(parent, name) is { } key ? parent[key] : null;

    private static string? FindKey(JsonObject parent, string name)
        => parent.Select(property => property.Key)
            .FirstOrDefault(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase));
}

/// <param name="Fixes">The files to write.</param>
/// <param name="NotApplied">Each fix that Netclaw left out, with the reason.</param>
public sealed record DoctorFixPlan(IReadOnlyList<DoctorFileFix> Fixes, IReadOnlyList<string> NotApplied)
{
    public bool HasChanges => Fixes.Count > 0;
}

/// <summary>
/// One file that the plan writes. <paramref name="Description"/> is display text. Code reads the case and
/// the steps, never the text, to select a backup or a secrets move.
/// </summary>
public closed record DoctorFileFix(
    string FilePath,
    string Description,
    string OriginalText,
    string UpdatedText)
{
    /// <summary>netclaw.json, with the steps that made the new text, in the order that they ran.</summary>
    public sealed record NetclawConfig(
        string FilePath,
        IReadOnlyList<ConfigFixStep> Steps,
        string OriginalText,
        string UpdatedText)
        : DoctorFileFix(
            FilePath,
            $"Apply safe configuration autofixes ({string.Join(", ", Steps.Select(static step => step.Name))}).",
            OriginalText,
            UpdatedText);

    /// <summary>The environment file that gives the daemon its shell-tool PATH.</summary>
    public sealed record DaemonEnvironment(string FilePath, string Description, string OriginalText, string UpdatedText)
        : DoctorFileFix(FilePath, Description, OriginalText, UpdatedText);

    /// <summary>The tool approval grant store.</summary>
    public sealed record ToolApprovals(string FilePath, string Description, string OriginalText, string UpdatedText)
        : DoctorFileFix(FilePath, Description, OriginalText, UpdatedText);
}

/// <summary>
/// One autofix step in netclaw.json. The case selects the backups and the secrets moves.
/// <paramref name="Name"/> is display text.
/// </summary>
public closed record ConfigFixStep(string Name)
{
    /// <summary>Rewrites the legacy model roles as named definitions.</summary>
    public sealed record NamedModelDefinitions() : ConfigFixStep("named model definitions");

    /// <summary>Deletes an audience tool list that is a copy of a shipped default.</summary>
    public sealed record CopiedAllowedTools() : ConfigFixStep("remove copied default audience tool lists");

    /// <summary>Moves the retired OAuth expiry dates to secrets.json.</summary>
    public sealed record RetiredOAuthExpiry() : ConfigFixStep("move retired OAuthTokenExpiry keys to secrets.json");

    /// <summary>Moves the notification webhook URLs and headers to secrets.json.</summary>
    public sealed record NotificationWebhookSecrets()
        : ConfigFixStep("move notification webhook URLs and headers to secrets.json");

    /// <summary>Deletes a property that the schema does not allow.</summary>
    public sealed record RemovedProperty(string InstancePath)
        : ConfigFixStep($"Removed disallowed property {InstancePath}");

    /// <summary>
    /// Adds a value or gives a value its standard form. It writes no backup and moves no secret, so a step
    /// that deletes or moves user data needs its own case.
    /// </summary>
    public sealed record Edit(string Name) : ConfigFixStep(Name);
}

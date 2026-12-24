// -----------------------------------------------------------------------
// <copyright file="ConfigEditorSession.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Netclaw.Cli.Config;
using Netclaw.Cli.Json;
using Netclaw.Cli.Secrets;
using Netclaw.Configuration;

namespace Netclaw.Cli.Tui.Sections;

/// <summary>
/// Shared merge pipeline for config leaf editors. It applies explicit editor
/// contributions to runtime config, secrets, and passive editor state.
/// </summary>
internal sealed class ConfigEditorSession
{
    private readonly NetclawPaths _paths;
    private readonly ConfigEditorStateStore _stateStore;
    private readonly List<SectionContribution> _secretContributions = [];
    private readonly string? _configText;

    public ConfigEditorSession(NetclawPaths paths)
    {
        _paths = paths;
        _stateStore = new ConfigEditorStateStore(paths);
        _configText = ReadText(paths.NetclawConfigPath);
        Config = ConfigFileHelper.LoadJsonDict(paths.NetclawConfigPath);
        Secrets = ConfigFileHelper.LoadJsonDict(paths.SecretsPath);
    }

    internal Dictionary<string, object> Config { get; }

    internal Dictionary<string, object> Secrets { get; }

    public void Apply(SectionContribution contribution)
    {
        ApplyFieldActions(Config, contribution);
        ApplySecretActions(Secrets, contribution);
        if (HasMutatingSecretActions(contribution))
            _secretContributions.Add(contribution);
        _stateStore.Apply(contribution.StateActionsOrEmpty);
    }

    public void Save()
    {
        _paths.EnsureDirectoriesExist();
        Config["configVersion"] = EmbeddedSchemaLoader.CurrentSchemaVersion;
        EnsureLoads();

        string? secretsBefore = null;
        string? secretsAfter = null;
        if (_secretContributions.Count > 0)
        {
            ConfigFileHelper.UpdateSecretsFile(_paths, (secrets, fileExisted) =>
            {
                secretsBefore = ReadText(_paths.SecretsPath);
                var changed = false;
                foreach (var contribution in _secretContributions)
                    changed |= ApplySecretActions(secrets, contribution);

                return changed && (fileExisted || HasUserSecretData(secrets));
            });
            secretsAfter = ReadText(_paths.SecretsPath);
        }

        // The access rules are in netclaw.json, so it is the last one: after a failure of the write above, the
        // screen says "not saved", and no channel or user may have access. After a failure here, secrets.json
        // gets its old text back for the same reason.
        try
        {
            // Another process can change the access rules after this session read them.
            if (ReadText(_paths.NetclawConfigPath) != _configText)
                throw new IOException("netclaw.json changed during the save. Repeat the edit.");

            ConfigFileHelper.WriteConfigFile(_paths.NetclawConfigPath, Config);
        }
        catch (Exception ex) when (secretsAfter != secretsBefore)
        {
            RestoreSecrets(secretsBefore, secretsAfter, ex);
            throw;
        }
    }

    private void RestoreSecrets(string? before, string? after, Exception cause)
    {
        try
        {
            // This gives the lock of the file only. The text goes back as it was, so there is no update to write.
            ConfigFileHelper.UpdateSecretsFile(_paths, (_, _) =>
            {
                if (ReadText(_paths.SecretsPath) != after)
                    throw new IOException("another process changed the file.");

                if (before is null)
                    File.Delete(_paths.SecretsPath);
                else
                    AtomicFile.WriteAllText(_paths.SecretsPath, before, AtomicFile.HardenOwnerOnly);
                return false;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            throw new IOException($"{cause.Message} secrets.json keeps the new secrets: {ex.Message}", cause);
        }
    }

    private static string? ReadText(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

    // Validate after the version assignment, which can introduce a duplicate key.
    private void EnsureLoads()
    {
        try
        {
            using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(Config, JsonDefaults.ConfigFile));
            new ConfigurationBuilder().AddJsonStream(stream).Build();
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or JsonException)
        {
            throw new InvalidOperationException($"The new netclaw.json would not load: {ex.Message}");
        }
    }

    internal static bool ApplyFieldActions(Dictionary<string, object> config, SectionContribution contribution)
    {
        var changed = false;
        foreach (var action in contribution.FieldActionsOrEmpty)
        {
            // The daemon reads keys without case: write into the spelling the file already has,
            // or the file gets a second "Identity" beside "identity" and the daemon will not start.
            var path = ConfigFileHelper.ResolveExistingKeyPath(config, action.Path);
            switch (action.Action)
            {
                case SectionFieldActionKind.Set:
                    ConfigFileHelper.SetPathValue(config, path, action.Value);
                    changed = true;
                    break;
                case SectionFieldActionKind.Delete:
                    changed |= ConfigFileHelper.RemovePath(config, path);
                    break;
            }
        }

        return changed;
    }

    internal static bool ApplySecretActions(Dictionary<string, object> secrets, SectionContribution contribution)
    {
        var changed = false;
        foreach (var action in contribution.SecretActionsOrEmpty)
        {
            switch (action.Action)
            {
                case SectionSecretActionKind.Preserve:
                    break;
                case SectionSecretActionKind.Set:
                    SetSecretPathValue(secrets, action.Path, action.Value!);
                    changed = true;
                    break;
                case SectionSecretActionKind.Delete:
                    changed |= RemoveSecretPath(secrets, action.Path);
                    break;
            }
        }

        return changed;
    }

    internal static void ApplyEditorStateActions(
        NetclawPaths paths,
        IEnumerable<SectionContribution> contributions)
    {
        var stateStore = new ConfigEditorStateStore(paths);
        foreach (var contribution in contributions)
            stateStore.Apply(contribution.StateActionsOrEmpty);
    }

    private static bool HasUserSecretData(Dictionary<string, object> secrets)
        => secrets.Keys.Any(static key => !string.Equals(key, "configVersion", StringComparison.Ordinal));

    private static bool HasMutatingSecretActions(SectionContribution contribution)
        => contribution.SecretActionsOrEmpty.Any(static action => action.Action is not SectionSecretActionKind.Preserve);

    // Mirrors SecretsJsonUpdater's path-merge (colon-collision cleanup + nested upsert), but over the
    // Dictionary<string, object> shape ConfigFileHelper loads rather than a JsonObject. The two share
    // ParseKeyPath; keep the collision cleanup below in sync with
    // SecretsJsonUpdater.RemoveLiteralCollisionKeys. Note one deliberate difference: this engine
    // rejects a scalar at an intermediate segment (GetOrCreateSection throws) instead of overwriting
    // it the way SecretsJsonUpdater does — see ConfigEditorSessionTests for the pinned behavior.
    private static void SetSecretPathValue(Dictionary<string, object> secrets, string path, object value)
    {
        var segments = SecretsJsonUpdater.ParseKeyPath(path);
        RemoveLiteralCollisionKeys(secrets, segments);

        var current = secrets;
        for (var i = 0; i < segments.Length - 1; i++)
            current = ConfigFileHelper.GetOrCreateSection(current, segments[i]);

        current[segments[^1]] = value;
    }

    private static bool RemoveSecretPath(Dictionary<string, object> secrets, string path)
    {
        var segments = SecretsJsonUpdater.ParseKeyPath(path);
        var changed = RemovePathBySegments(secrets, segments);
        changed |= RemoveLiteralCollisionKeys(secrets, segments);
        return changed;
    }

    private static bool RemovePathBySegments(Dictionary<string, object> root, IReadOnlyList<string> segments)
    {
        var current = root;
        for (var i = 0; i < segments.Count - 1; i++)
        {
            var next = ConfigFileHelper.GetSectionOrNull(current, segments[i]);
            if (next is null)
                return false;

            current = next;
        }

        var removed = current.Remove(segments[^1]);
        if (removed)
            PruneEmptySections(root, segments);

        return removed;
    }

    private static bool RemoveLiteralCollisionKeys(Dictionary<string, object> root, IReadOnlyList<string> segments)
        => RemoveLiteralCollisionKeys(root, segments, offset: 0);

    private static bool RemoveLiteralCollisionKeys(Dictionary<string, object> current, IReadOnlyList<string> segments, int offset)
    {
        var changed = false;
        for (var end = offset + 2; end <= segments.Count; end++)
            changed |= current.Remove(string.Join(':', segments.Skip(offset).Take(end - offset)));

        if (offset < segments.Count - 1 && ConfigFileHelper.GetSectionOrNull(current, segments[offset]) is { } child)
            changed |= RemoveLiteralCollisionKeys(child, segments, offset + 1);

        return changed;
    }

    private static void PruneEmptySections(Dictionary<string, object> root, IReadOnlyList<string> segments)
    {
        for (var depth = segments.Count - 1; depth > 0; depth--)
        {
            var parent = root;
            for (var i = 0; i < depth - 1; i++)
            {
                var next = ConfigFileHelper.GetSectionOrNull(parent, segments[i]);
                if (next is null)
                    return;

                parent = next;
            }

            var key = segments[depth - 1];
            if (ConfigFileHelper.GetSectionOrNull(parent, key) is { Count: 0 })
                parent.Remove(key);
            else
                return;
        }
    }
}

// -----------------------------------------------------------------------
// <copyright file="ConfigFileHelper.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Netclaw.Cli.Json;
using Netclaw.Configuration;
using Netclaw.Configuration.Secrets;

namespace Netclaw.Cli.Config;

/// <summary>
/// Shared helpers for reading and writing netclaw.json and secrets.json config files.
/// Extracted from McpCommand for reuse by ProviderCommand, ModelCommand, and TUI flows.
/// </summary>
internal static class ConfigFileHelper
{
    /// <summary>
    /// Appended to TUI status messages after a config write. True whether or not a daemon is
    /// running: the daemon's config watcher reloads on change, and with none running the next
    /// start reads the file.
    /// </summary>
    internal const string DaemonAppliesChange = "A running daemon applies the change automatically.";

    /// <summary>
    /// Load both netclaw.json and secrets.json as mutable dictionaries.
    /// Missing files get a default <c>{ "configVersion": 1 }</c> skeleton.
    /// </summary>
    internal static (Dictionary<string, object> config, Dictionary<string, object> secrets)
        LoadConfigFiles(Configuration.NetclawPaths paths)
    {
        var config = LoadJsonDict(paths.NetclawConfigPath);
        return (config, LoadSecrets(paths));
    }

    /// <summary>
    /// Loads secrets.json with each provider and webhook in the nested form. See <see cref="ConfigJson.ParseSecrets"/>.
    /// </summary>
    internal static Dictionary<string, object> LoadSecrets(Configuration.NetclawPaths paths)
        => File.Exists(paths.SecretsPath)
            ? ToDictionary(ConfigJson.ParseSecrets(File.ReadAllText(paths.SecretsPath)))
            : LoadJsonDict(paths.SecretsPath);

    /// <summary>
    /// Binds the <c>Tools</c> section of netclaw.json the same way as the daemon: on top of the
    /// defaults for the configured posture. A missing file gives the defaults.
    /// </summary>
    /// <remarks>
    /// Do not deserialize <see cref="ToolConfig"/> from the raw JSON. A deserializer replaces a
    /// partial audience profile with an empty one, so an unset <c>McpServersMode</c> reads as an
    /// empty allowlist while the daemon reads the posture default. An editor that saves from that
    /// view narrows the profile (issue #2362).
    /// </remarks>
    internal static ToolConfig LoadToolConfig(Configuration.NetclawPaths paths)
        => LoadPolicyConfiguration(paths).Tools;

    internal static PolicyConfiguration LoadPolicyConfiguration(Configuration.NetclawPaths paths)
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(paths.NetclawConfigPath, optional: true, reloadOnChange: false)
            .Build();
        return PolicyConfiguration.Bind(configuration);
    }

    // The commands show the other fields, and the provider page writes them back to netclaw.json. A value that
    // secrets.json has for one of those is not read, so that it stays there.
    private static readonly HashSet<string> SecretFields = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(ProviderEntry.ApiKey), nameof(ProviderEntry.OAuthAccessToken), nameof(ProviderEntry.OAuthRefreshToken),
        nameof(ProviderEntry.OAuthAccountId), nameof(ProviderEntry.OAuthTokenExpiry),
        nameof(McpServerEntry.EnvironmentVariables), nameof(McpServerEntry.Headers), nameof(McpServerEntry.OAuthClientSecret),
    };

    /// <summary>
    /// Loads the entries of one netclaw.json section with the reader of the daemon, and puts their decrypted
    /// secret fields on top. Use it to read typed settings: a JSON deserializer refuses values that the daemon
    /// accepts, such as <c>"Enabled": "false"</c>. The <c>NETCLAW_*</c> variables of the daemon are not in it.
    /// </summary>
    internal static List<IConfigurationSection> LoadEntriesWithSecrets(Configuration.NetclawPaths paths, string section)
    {
        var entries = new ConfigurationBuilder().AddNetclawJsonFile(paths.NetclawConfigPath).Build()
            .GetSection(section).GetChildren().ToList();
        var secrets = new ConfigurationBuilder().AddNetclawJsonFile(paths.SecretsPath).Build().GetSection(section);
        foreach (var entry in entries)
        {
            foreach (var (key, value) in secrets.GetSection(entry.Key).AsEnumerable(makePathsRelative: true))
            {
                if (SecretFields.Contains(key.Split(':')[0]))
                    entry[key] = value is null ? null : DecryptIfEncrypted(paths, value);
            }
        }

        return entries;
    }

    /// <summary>Like <see cref="ConfigJson.Parse"/>, as the mutable dictionary that the config writers use.</summary>
    internal static Dictionary<string, object> ParseObject(string json, JsonDocumentOptions options = default)
        => ToDictionary(ConfigJson.Parse(json, options));

    private static Dictionary<string, object> ToDictionary(JsonObject root)
        => root.ToDictionary(
            static property => property.Key,
            static property => property.Value is null ? null! : (object)JsonSerializer.SerializeToElement(property.Value),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>Finds a property of a configuration object without letter case, as the daemon does.</summary>
    internal static bool TryGetKey(this JsonElement element, string key, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Resolves a name typed by the operator to the spelling the file already has. Configuration
    /// keys are read without case, so "Git" is the server "git". An exact match wins; a name that
    /// matches nothing comes back unchanged.
    /// </summary>
    internal static string ResolveName(IEnumerable<string> storedNames, string name)
    {
        var stored = storedNames.ToList();
        return stored.Contains(name, StringComparer.Ordinal)
            ? name
            : stored.FirstOrDefault(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) ?? name;
    }

    /// <summary>
    /// Load a JSON file as a mutable dictionary. Returns a default skeleton if the file doesn't exist.
    /// Comments and trailing commas are an error unless <paramref name="readOnly"/> is set: a caller
    /// that writes the dictionary back would drop them. Read-only callers accept what the daemon accepts.
    /// </summary>
    internal static Dictionary<string, object> LoadJsonDict(string path, bool readOnly = false)
    {
        return File.Exists(path)
            ? ParseObject(File.ReadAllText(path), readOnly ? JsonDefaults.ConfigDocument : default)
            : new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["configVersion"] = EmbeddedSchemaLoader.CurrentSchemaVersion };
    }

    /// <summary>
    /// Load a JSON file as a mutable dictionary, or <c>null</c> when the file is missing or empty.
    /// Distinct from <see cref="LoadJsonDict"/>, which returns a <c>{ "configVersion": 1 }</c>
    /// skeleton for a missing file — callers that need to detect "no existing config" use this.
    /// </summary>
    internal static Dictionary<string, object>? LoadJsonDictOrNull(string path)
    {
        if (!File.Exists(path))
            return null;

        var config = LoadJsonDict(path);
        return config.Count == 0 ? null : config;
    }

    /// <summary>
    /// Like <see cref="LoadJsonDictOrNull"/> but never throws on an unreadable / malformed file:
    /// returns the parsed dict (or <c>null</c> when missing/empty/unreadable) and, via
    /// <paramref name="error"/>, a human-readable reason when the file existed but could not be read.
    /// Lets a view-model constructor degrade to a safe default and surface the error instead of
    /// crashing the page on open when netclaw.json is hand-corrupted or its keys directory is gone.
    /// </summary>
    internal static Dictionary<string, object>? TryLoadJsonDictOrNull(string path, out string? error)
    {
        error = null;
        try
        {
            return LoadJsonDictOrNull(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            error = $"Could not read {Path.GetFileName(path)}: {ex.Message}";
            return null;
        }
    }

    /// <summary>
    /// Get or create a nested dictionary section. Handles JsonElement deserialization
    /// when the section was loaded from a file.
    /// </summary>
    internal static Dictionary<string, object> GetOrCreateSection(
        Dictionary<string, object> dict, string key)
    {
        if (dict.TryGetValue(key, out var existing) && existing is not null)
        {
            if (existing is JsonElement je)
            {
                var parsed = ParseSection(je);
                dict[key] = parsed;
                return parsed;
            }

            return (Dictionary<string, object>)existing;
        }

        var section = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        dict[key] = section;
        return section;
    }

    /// <summary>
    /// Get an existing nested dictionary section, or null if it doesn't exist.
    /// </summary>
    internal static Dictionary<string, object>? GetSectionOrNull(
        Dictionary<string, object> dict, string key)
    {
        if (!dict.TryGetValue(key, out var existing))
            return null;

        if (existing is JsonElement je)
        {
            var parsed = ParseSection(je);
            dict[key] = parsed;
            return parsed;
        }

        return existing as Dictionary<string, object>;
    }

    // The daemon reads null, [] and "" as a section with no settings, as it reads {}. Any other value that is not
    // an object is an error here, because an edit would replace text that the operator wrote.
    private static Dictionary<string, object> ParseSection(JsonElement value)
        => value.ValueKind is JsonValueKind.Null
           || (value.ValueKind is JsonValueKind.Array && value.GetArrayLength() == 0)
           || (value.ValueKind is JsonValueKind.String && value.ValueEquals(string.Empty))
            ? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            : ParseObject(value.GetRawText());

    /// <summary>
    /// Deserialize a loaded config section value into <typeparamref name="T"/>. The value may be a
    /// <see cref="JsonElement"/> (freshly loaded from disk) or an already-materialized CLR object
    /// (just written in-memory) — both shapes are handled. Returns <c>default</c> when the value
    /// deserializes to null; callers decide whether that means a fresh instance or an error.
    /// </summary>
    internal static T? DeserializeSection<T>(object raw)
    {
        var json = raw is JsonElement element
            ? element.GetRawText()
            : JsonSerializer.Serialize(raw, JsonDefaults.ConfigFile);
        return JsonSerializer.Deserialize<T>(json, JsonDefaults.ConfigRead);
    }

    /// <summary>
    /// Read a typed config section out of a loaded config dictionary, returning <c>new T()</c>
    /// when the section is absent, null, or deserializes to null.
    /// </summary>
    internal static T LoadSection<T>(Dictionary<string, object> root, string sectionName) where T : new()
    {
        if (!root.TryGetValue(sectionName, out var raw) || raw is null)
            return new T();

        return DeserializeSection<T>(raw) ?? new T();
    }

    /// <summary>
    /// Serialize a config dictionary and write it to disk, creating parent directories if needed.
    /// The file keeps its mode (an owner-only netclaw.json stays owner-only), and a symbolic link is
    /// followed so the file it points at is rewritten and the link stays a link. When the link's
    /// target is not writable (permission denied, read-only, or busy), the link itself is replaced; any other write error is thrown.
    /// </summary>
    internal static void WriteConfigFile(string path, Dictionary<string, object> data)
        => WriteConfigFile(path, data, AtomicFile.WriteAllText);

    /// <summary>
    /// Refuses an edit that a key with a colon would undo. With <c>"github:0": "delete_repo"</c> in the file, the
    /// daemon still grants that tool after an edit of the list <c>github</c>.
    /// </summary>
    internal static void RequireNoColonKey(Dictionary<string, object> config, params string[] path)
        => RequireNoColonKey(JsonSerializer.SerializeToElement(config, JsonDefaults.ConfigFile), "netclaw.json", path);

    internal static void RequireNoColonKey(JsonElement root, string fileName, IReadOnlyList<string> path, bool insideValue = false)
    {
        if (ConfigJson.FindColonKey(root, path, insideValue) is { } key)
        {
            throw new ConfigWriteRefusedException(
                $"{fileName} has the key \"{key}\", and this change does not replace it. Write that value in the nested form, and repeat the change. The file is unchanged.");
        }
    }

    /// <summary>Refuses an edit that reads all models. It would lose or miss a model that is in colon form.</summary>
    internal static void RequireNoColonKeyInModels(Dictionary<string, object> config)
        => RequireNoColonKey(JsonSerializer.SerializeToElement(config, JsonDefaults.ConfigFile), "netclaw.json", ["Models"], insideValue: true);

    /// <summary>Refuses an edit of a provider that has a setting in colon form in one of the two files.</summary>
    internal static void RequireNoColonKeyOfProvider(Dictionary<string, object> config, Dictionary<string, object> secrets, string name)
    {
        RequireNoColonKey(config, "Providers", name);
        RequireNoColonKey(JsonSerializer.SerializeToElement(secrets, JsonDefaults.ConfigFile), "secrets.json", ["Providers", name]);
    }

    internal const string ToolWithColonAdvice = "To limit this tool, set McpServersMode to Allowlist and list the permitted tools of the server.";

    /// <summary>Refuses a new key that the daemon would read as two names, such as the provider <c>lab:a100</c>.</summary>
    internal static void RequireNameWithoutColon(string name, string advice)
    {
        if (name.Contains(':', StringComparison.Ordinal))
            throw new ConfigWriteRefusedException($"\"{name}\" has a colon, and the daemon cannot read it as a name here. {advice} The file is unchanged.");
    }

    // The writer is a parameter so a test can make the write fail like a full disk.
    internal static void WriteConfigFile(
        string path,
        Dictionary<string, object> data,
        Action<string, string, Action<string>?> atomicWrite)
    {
        var info = new FileInfo(path);
        var target = info.LinkTarget is null ? path : info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
        var json = JsonSerializer.Serialize(data, JsonDefaults.ConfigFile);
        ConfigJson.RequireLoads(json, Path.GetFileName(path));

        try
        {
            WriteKeepingMode(target, data, json, atomicWrite);
        }
        catch (Exception ex) when (target != path && CanReplaceLink(ex))
        {
            // The link's target cannot take a new file: another owner, a read-only file system, or
            // a single file mounted into a container (busy). Replace the link itself, as saves did
            // before links were followed. Any other write failure, such as a full disk, is a save
            // error: replacing the link would detach it.
            WriteKeepingMode(path, data, json, atomicWrite);
        }
    }

    // .NET on Unix puts the errno in IOException.HResult. These values are the same on Linux and macOS.
    private const int BusyErrno = 16;
    private const int ReadOnlyFileSystemErrno = 30;

    /// <summary>
    /// True for the write errors that mean the link's target cannot take the file: permission
    /// denied, a read-only file system, or a busy file (a single-file bind mount).
    /// </summary>
    internal static bool CanReplaceLink(Exception ex)
        => ex is UnauthorizedAccessException
           || (ex is IOException { HResult: BusyErrno or ReadOnlyFileSystemErrno } && !OperatingSystem.IsWindows());

    private static void WriteKeepingMode(string path, Dictionary<string, object> data, string json, Action<string, string, Action<string>?> atomicWrite)
    {
        PreserveLegacyModelsBackup(path, data);
        atomicWrite(path, json, temp => AtomicFile.CopyUnixMode(path, temp));
    }

    private static void PreserveLegacyModelsBackup(string path, Dictionary<string, object> data)
    {
        if (!File.Exists(path)
            || GetSectionOrNull(data, "Models") is not { } newModels
            || !newModels.ContainsKey("Definitions"))
            return;

        var old = ConfigJson.Parse(File.ReadAllText(path));
        var oldModels = old["Models"] as JsonObject;
        if (oldModels?.ContainsKey("Definitions") == true)
            return;

        // The migration reads the nested form only, so a value such as "Main:ModelId" would be lost.
        RequireNoColonKey(JsonSerializer.SerializeToElement(old), Path.GetFileName(path), ["Models"], insideValue: true);
        if (oldModels?.ContainsKey("Main") != true)
            return;

        ModelEntryWriter.ThrowIfLegacyEnvironmentOverride();

        File.Copy(path, Doctor.DoctorFixService.NextBackupPath(path, "legacy-models"), overwrite: false);
    }

    /// <summary>
    /// Serialize and write secrets.json using hardened permissions and encryption-at-rest.
    /// </summary>
    internal static void WriteSecretsFile(Configuration.NetclawPaths paths, Dictionary<string, object> data)
    {
        var protector = SecretsProtection.CreateProtector(paths);
        SecretsFileWriter.Write(paths.SecretsPath, data, options: JsonDefaults.Indented, protector: protector);
    }

    internal static void UpdateSecretsFile(
        Configuration.NetclawPaths paths,
        Func<Dictionary<string, object>, bool, bool> update,
        ISecretsProtector? protector = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);

        UpdateSecretsFile<object?>(
            paths,
            (secrets, fileExisted) => (update(secrets, fileExisted), null),
            protector,
            cancellationToken);
    }

    internal static TResult UpdateSecretsFile<TResult>(
        Configuration.NetclawPaths paths,
        Func<Dictionary<string, object>, bool, (bool Write, TResult Result)> update,
        ISecretsProtector? protector = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);

        var effectiveProtector = protector ?? SecretsProtection.CreateProtector(paths);
        return SecretsFileWriter.Update(
            paths.SecretsPath,
            (root, fileExisted) =>
            {
                var secrets = ParseObject(root.ToJsonString());
                var outcome = update(secrets, fileExisted);
                if (!outcome.Write)
                    return (null, outcome.Result);

                var updatedRoot = JsonSerializer.SerializeToNode(secrets, JsonDefaults.ConfigFile)?.AsObject()
                                  ?? [];
                return (updatedRoot, outcome.Result);
            },
            effectiveProtector,
            JsonDefaults.Indented,
            cancellationToken);
    }

    internal static bool PathPresent(Dictionary<string, object> root, string path)
        => TryGetPathValue(root, path, out _);

    internal static bool TryGetPathValue(Dictionary<string, object> root, string path, out object? value)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        object? current = root;

        foreach (var segment in segments)
        {
            if (!TryGetChildValue(current, segment, out current))
            {
                value = null;
                return false;
            }
        }

        value = NormalizeNodeValue(current);
        return true;
    }

    internal static void SetPathValue(Dictionary<string, object> root, string path, object? value)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        Dictionary<string, object> current = root;

        for (var i = 0; i < segments.Length - 1; i++)
        {
            var segment = segments[i];
            current = GetOrCreateSection(current, segment);
        }

        current[segments[^1]] = value!;
    }

    internal static bool RemovePath(Dictionary<string, object> root, string path)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        Dictionary<string, object>? current = root;

        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = current is null ? null : GetSectionOrNull(current, segments[i]);
            if (current is null)
                return false;
        }

        if (current is null)
            return false;

        var removed = current.Remove(segments[^1]);
        if (!removed)
            return false;

        PruneEmptySections(root, segments);
        return true;
    }

    internal static bool SecretPresent(Configuration.NetclawPaths paths, string path)
    {
        var secrets = LoadJsonDict(paths.SecretsPath, readOnly: true);
        return PathPresent(secrets, path);
    }

    internal static string DecryptIfEncrypted(Configuration.NetclawPaths paths, string? value)
    {
        if (string.IsNullOrEmpty(value) || !ISecretsProtector.IsEncrypted(value))
            return value ?? string.Empty;

        var protector = SecretsProtection.CreateProtector(paths);
        return protector.Unprotect(value);
    }

    /// <summary>
    /// Read a secret value from secrets.json at <paramref name="path"/>, decrypting it if it was
    /// stored encrypted-at-rest. Returns <c>null</c> when the file or path is absent. Deliberately
    /// does NOT apply whitespace normalization — credential surfaces differ on whether a blank
    /// value means "null", "empty string", or a trimmed value, so each caller applies its own
    /// policy to the result.
    /// </summary>
    internal static string? ReadDecryptedSecret(Configuration.NetclawPaths paths, string path)
    {
        var secrets = LoadJsonDict(paths.SecretsPath, readOnly: true);
        return TryGetPathValue(secrets, path, out var value)
            ? DecryptIfEncrypted(paths, value?.ToString())
            : null;
    }

    private static bool TryGetChildValue(object? current, string segment, out object? child)
    {
        switch (current)
        {
            case Dictionary<string, object> dict when dict.TryGetValue(segment, out child):
                return true;
            case JsonObject jsonObject when jsonObject.TryGetPropertyValue(segment, out var node):
                child = node;
                return true;
            case JsonElement element when element.ValueKind == JsonValueKind.Object && element.TryGetKey(segment, out var property):
                child = property;
                return true;
            default:
                child = null;
                return false;
        }
    }

    private static object? NormalizeNodeValue(object? value)
        => value switch
        {
            JsonElement element when element.ValueKind == JsonValueKind.Object
                => ParseObject(element.GetRawText()),
            JsonElement element when element.ValueKind == JsonValueKind.Array
                => JsonSerializer.Deserialize<object[]>(element.GetRawText()),
            JsonElement element when element.ValueKind == JsonValueKind.String
                => element.GetString(),
            JsonElement element when element.ValueKind == JsonValueKind.True
                => true,
            JsonElement element when element.ValueKind == JsonValueKind.False
                => false,
            JsonElement element when element.ValueKind == JsonValueKind.Null
                => null,
            JsonElement element when element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var longValue)
                => longValue,
            JsonElement element when element.ValueKind == JsonValueKind.Number
                => element.GetDouble(),
            JsonNode node => node.Deserialize<object>(),
            _ => value
        };

    private static void PruneEmptySections(Dictionary<string, object> root, string[] segments)
    {
        for (var depth = segments.Length - 1; depth > 0; depth--)
        {
            var parentPath = string.Join('.', segments.Take(depth));
            if (!TryGetPathValue(root, parentPath, out var parentValue)
                || parentValue is not Dictionary<string, object> parentSection)
            {
                continue;
            }

            if (parentSection.Count != 0)
                break;

            RemovePath(root, parentPath);
        }
    }
}

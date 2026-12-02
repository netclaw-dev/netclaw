// -----------------------------------------------------------------------
// <copyright file="ConfigMigrationPlan.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Netclaw.Configuration.Migrations;

/// <summary>
/// One pure change to the shape of <c>netclaw.json</c>.
/// </summary>
/// <remarks>
/// A step changes only the root object that it gets. It does no I/O. It
/// returns notes for the operator. It throws
/// <see cref="ConfigMigrationRefusedException"/> when it cannot keep the
/// runtime behavior of the file. A step must be idempotent: a second run on
/// its own output changes nothing.
/// </remarks>
public interface IConfigMigrationStep
{
    /// <summary>A short stable name. A refusal names the step.</summary>
    string Name { get; }

    /// <summary>The configVersion of the files that this step reads.</summary>
    int FromVersion { get; }

    IReadOnlyList<string> Apply(JsonObject root);
}

/// <summary>
/// A step throws this exception when it cannot migrate the file without a
/// change to runtime behavior.
/// </summary>
public sealed class ConfigMigrationRefusedException(string message) : InvalidOperationException(message);

/// <summary>A note that a step gives about one change it made.</summary>
public sealed record ConfigMigrationNote(string Step, string Text);

/// <summary>The step that refused, and the reason.</summary>
public sealed record ConfigMigrationRefusal(string Step, string Reason);

/// <summary>
/// The result of <see cref="ConfigMigrationPlan.Migrate"/>. On success,
/// <see cref="Migrated"/> holds a new root object; the input object is not
/// changed. On refusal, <see cref="Migrated"/> is null.
/// </summary>
public sealed record ConfigMigrationResult
{
    private ConfigMigrationResult(
        JsonObject? migrated,
        int? fromVersion,
        IReadOnlyList<ConfigMigrationNote> notes,
        ConfigMigrationRefusal? refusal)
    {
        Migrated = migrated;
        FromVersion = fromVersion;
        Notes = notes;
        Refusal = refusal;
    }

    public JsonObject? Migrated { get; }

    /// <summary>The version of the input file, or null when the version is not usable.</summary>
    public int? FromVersion { get; }

    public IReadOnlyList<ConfigMigrationNote> Notes { get; }

    public ConfigMigrationRefusal? Refusal { get; }

    public bool Succeeded => Refusal is null;

    /// <summary>True when the plan ran at least one step.</summary>
    public bool Changed => Succeeded && FromVersion < ConfigShapeVersion.Latest;

    internal static ConfigMigrationResult Success(JsonObject migrated, int fromVersion, IReadOnlyList<ConfigMigrationNote> notes)
        => new(migrated, fromVersion, notes, null);

    internal static ConfigMigrationResult Refused(int? fromVersion, IReadOnlyList<ConfigMigrationNote> notes, string step, string reason)
        => new(null, fromVersion, notes, new ConfigMigrationRefusal(step, reason));
}

/// <summary>
/// Runs the migration steps of each configVersion in order, on a copy of the
/// root object, until the copy has <see cref="ConfigShapeVersion.Latest"/>.
/// </summary>
/// <remarks>
/// Schematic flow (the plan does no I/O; the caller reads and writes files):
/// <code>
/// version = ConfigShapeVersion.Read(root)        // refuse when unknown
/// copy    = root.DeepClone()
/// while version &lt; Latest:
///     for step in steps[version]: notes += step.Apply(copy)   // refuse on throw
///     version = ConfigShapeVersion.Read(copy)    // the last step stamps version + 1
/// return copy, notes
/// </code>
/// </remarks>
public sealed class ConfigMigrationPlan
{
    /// <summary>The configVersion 1 → 2 plan.</summary>
    public static ConfigMigrationPlan Default { get; } = new(
    [
        new SessionTuningAliasStep(),
        new RemoteChatChannelShapeStep(),
        new SlackSocketModeStep(),
        new StampConfigVersionStep(fromVersion: 1),
    ]);

    private readonly IReadOnlyList<IConfigMigrationStep> _steps;

    public ConfigMigrationPlan(IReadOnlyList<IConfigMigrationStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        _steps = steps;
    }

    public IReadOnlyList<IConfigMigrationStep> Steps => _steps;

    /// <summary>Parses the UTF-8 bytes of <c>netclaw.json</c> and migrates them.</summary>
    public ConfigMigrationResult Migrate(ReadOnlySpan<byte> netclawJsonUtf8)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(netclawJsonUtf8, documentOptions: ConfigShapeVersion.DocumentOptions);
        }
        catch (JsonException ex)
        {
            return ConfigMigrationResult.Refused(null, [], ConfigShapeVersion.Key, $"netclaw.json is not valid JSON: {ex.Message}");
        }

        return node is JsonObject root
            ? Migrate(root)
            : ConfigMigrationResult.Refused(null, [], ConfigShapeVersion.Key, "netclaw.json must contain a JSON object at the root.");
    }

    public ConfigMigrationResult Migrate(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);

        var read = ConfigShapeVersion.Read(root);
        if (read.Version is not { } fromVersion)
            return ConfigMigrationResult.Refused(null, [], ConfigShapeVersion.Key, read.Refusal!);

        var copy = (JsonObject)root.DeepClone();
        var notes = new List<ConfigMigrationNote>();
        var version = fromVersion;
        while (version < ConfigShapeVersion.Latest)
        {
            var steps = _steps.Where(step => step.FromVersion == version).ToArray();
            if (steps.Length == 0)
                return ConfigMigrationResult.Refused(fromVersion, notes, ConfigShapeVersion.Key, $"No migration steps exist for configVersion {version}.");

            foreach (var step in steps)
            {
                try
                {
                    notes.AddRange(step.Apply(copy).Select(text => new ConfigMigrationNote(step.Name, text)));
                }
                catch (ConfigMigrationRefusedException ex)
                {
                    return ConfigMigrationResult.Refused(fromVersion, notes, step.Name, ex.Message);
                }
            }

            var next = ConfigShapeVersion.Read(copy);
            if (next.Version is not { } nextVersion || nextVersion <= version)
            {
                return ConfigMigrationResult.Refused(
                    fromVersion, notes, ConfigShapeVersion.Key,
                    $"The steps for configVersion {version} did not stamp a higher version.");
            }

            version = nextVersion;
        }

        return ConfigMigrationResult.Success(copy, fromVersion, notes);
    }
}

/// <summary>
/// JSON object helpers that match the key rules of .NET configuration: a
/// configuration key ignores letter case.
/// </summary>
internal static class ConfigJson
{
    /// <summary>
    /// Finds a property by name and ignores letter case. Refuses when two
    /// properties differ only in letter case: the .NET JSON configuration
    /// provider rejects such a file, so the migration does too.
    /// </summary>
    public static bool TryGet(JsonObject obj, string name, out string actualName, out JsonNode? value)
    {
        actualName = string.Empty;
        value = null;
        var found = false;
        foreach (var (key, node) in obj)
        {
            if (!string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                continue;

            if (found)
                throw new ConfigMigrationRefusedException($"The keys '{actualName}' and '{key}' differ only in letter case.");

            found = true;
            actualName = key;
            value = node;
        }

        return found;
    }

    /// <summary>
    /// True when a node holds a value that the configuration binder would see:
    /// a non-empty array or object, a non-empty string, a number, or a boolean.
    /// </summary>
    public static bool HasValue(JsonNode? node) => node switch
    {
        null => false,
        JsonArray array => array.Count > 0,
        JsonObject obj => obj.Count > 0,
        JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>().Length > 0,
        _ => true,
    };

    public static JsonObject? GetObject(JsonObject parent, string name, string path)
    {
        if (!TryGet(parent, name, out _, out var node) || node is null)
            return null;

        return node as JsonObject
            ?? throw new ConfigMigrationRefusedException($"{path} must be a JSON object.");
    }

    public static bool Remove(JsonObject obj, string name)
        => TryGet(obj, name, out var actualName, out _) && obj.Remove(actualName);

    /// <summary>
    /// Reads a scalar the way the JSON configuration provider does: a string,
    /// a number, or a boolean becomes its text. Discord snowflake IDs are often
    /// written as numbers.
    /// </summary>
    public static string ReadScalarText(JsonNode? node, string path)
    {
        if (node is JsonValue value)
        {
            switch (value.GetValueKind())
            {
                case JsonValueKind.String:
                    return value.GetValue<string>();
                case JsonValueKind.Number:
                    return value.ToJsonString();
            }
        }

        throw new ConfigMigrationRefusedException($"{path} must be a string. The value is {node?.ToJsonString() ?? "null"}.");
    }

    public static bool ReadBoolean(JsonNode? node, string path)
    {
        if (node is JsonValue value)
        {
            switch (value.GetValueKind())
            {
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                case JsonValueKind.String when bool.TryParse(value.GetValue<string>(), out var parsed):
                    return parsed;
            }
        }

        throw new ConfigMigrationRefusedException($"{path} must be true or false. The value is {node?.ToJsonString() ?? "null"}.");
    }
}

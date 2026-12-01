// -----------------------------------------------------------------------
// <copyright file="ConfigShapeVersion.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Netclaw.Configuration.Migrations;

/// <summary>
/// Reads the <c>configVersion</c> of a <c>netclaw.json</c> file.
/// </summary>
/// <remarks>
/// Read the version from the bytes of <c>netclaw.json</c> only. Do not read it
/// from a merged <c>IConfiguration</c>: <c>secrets.json</c> and environment
/// variables can also carry a <c>configVersion</c> key, and the shape of the
/// file is a property of the file.
/// </remarks>
public static class ConfigShapeVersion
{
    public const string Key = "configVersion";

    /// <summary>The version that a file without <see cref="Key"/> has.</summary>
    public const int Initial = 1;

    /// <summary>The highest version that this build can read and migrate to.</summary>
    public const int Latest = 2;

    /// <summary>
    /// The JSON options of the .NET JSON configuration provider. The migration
    /// accepts every file that the runtime accepts.
    /// </summary>
    internal static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Parses the UTF-8 bytes of <c>netclaw.json</c> and reads its version.</summary>
    public static ConfigShapeVersionResult Read(ReadOnlySpan<byte> netclawJsonUtf8)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(netclawJsonUtf8, documentOptions: DocumentOptions);
        }
        catch (JsonException ex)
        {
            return ConfigShapeVersionResult.Refuse($"netclaw.json is not valid JSON: {ex.Message}");
        }

        return node is JsonObject root
            ? Read(root)
            : ConfigShapeVersionResult.Refuse("netclaw.json must contain a JSON object at the root.");
    }

    /// <summary>Reads the version of the parsed root object of <c>netclaw.json</c>.</summary>
    public static ConfigShapeVersionResult Read(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);

        JsonNode? value;
        try
        {
            if (!ConfigJson.TryGet(root, Key, out _, out value))
                return ConfigShapeVersionResult.Known(Initial);
        }
        catch (ConfigMigrationRefusedException ex)
        {
            return ConfigShapeVersionResult.Refuse(ex.Message);
        }

        if (value is not JsonValue jsonValue
            || jsonValue.GetValueKind() != JsonValueKind.Number
            || !jsonValue.TryGetValue<int>(out var version))
        {
            return ConfigShapeVersionResult.Refuse(
                $"{Key} must be an integer. The value is {value?.ToJsonString() ?? "null"}.");
        }

        if (version < Initial)
            return ConfigShapeVersionResult.Refuse($"{Key} {version} is not valid. The lowest version is {Initial}.");

        if (version > Latest)
        {
            return ConfigShapeVersionResult.Refuse(
                $"{Key} {version} is newer than this Netclaw build can read. The highest known version is {Latest}. "
                + "Install a newer Netclaw build, or restore a netclaw.json backup.");
        }

        return ConfigShapeVersionResult.Known(version);
    }
}

/// <summary>
/// The result of <see cref="ConfigShapeVersion.Read(JsonObject)"/>: a known
/// version, or a refusal that tells the operator why the version is not usable.
/// </summary>
public sealed record ConfigShapeVersionResult
{
    private ConfigShapeVersionResult(int? version, string? refusal)
    {
        Version = version;
        Refusal = refusal;
    }

    public int? Version { get; }

    public string? Refusal { get; }

    public static ConfigShapeVersionResult Known(int version) => new(version, null);

    public static ConfigShapeVersionResult Refuse(string reason) => new(null, reason);
}

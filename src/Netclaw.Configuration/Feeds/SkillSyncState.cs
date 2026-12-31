// -----------------------------------------------------------------------
// <copyright file="SkillSyncState.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Netclaw.Configuration.Feeds;

/// <summary>
/// Tracks which skills or sub-agents a server feed sync installed.
/// Persisted at <see cref="NetclawPaths.ServerFeedSyncStatePath"/> and
/// <see cref="NetclawPaths.ServerFeedAgentSyncStatePath"/>. The tool path
/// policy write-protects both files for each configured feed.
/// </summary>
public sealed class SkillSyncState
{
    [JsonPropertyName("lastSyncUtc")]
    public DateTimeOffset LastSyncUtc { get; set; }

    [JsonPropertyName("skills")]
    public Dictionary<string, SyncedSkillState> Skills { get; set; } = [];

    [JsonPropertyName("plugins")]
    public Dictionary<string, SyncedPlugin> Plugins { get; init; } = [];

    public static SkillSyncState Read(string path)
    {
        if (!File.Exists(path))
            return new SkillSyncState();

        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonSerializer.Deserialize(file, SkillSyncJsonContext.Default.SkillSyncState)
            ?? throw new JsonException("Empty feed receipt.");
    }

    public void Write(string path)
        => AtomicFile.WriteAllText(path, JsonSerializer.Serialize(this, SkillSyncJsonContext.Default.SkillSyncState));
}

/// <summary>
/// The receipt selects one complete directory. A withdrawal retains the generation to reject stale indexes.
/// </summary>
public sealed record SyncedPlugin(
    long Generation, string? Revision, Guid DirectoryId, Dictionary<string, SyncedSkillState> Members)
{
    public string Root(string feedDirectory) => Path.Combine(feedDirectory, $".plugin-{DirectoryId:N}");
}

/// <summary>
/// Per-skill sync tracking within <see cref="SkillSyncState"/>.
/// </summary>
public sealed class SyncedSkillState
{
    [JsonPropertyName("version")]
    public required string Version { get; set; }

    [JsonPropertyName("sha256")]
    public required string Sha256 { get; set; }

    [JsonPropertyName("syncedAtUtc")]
    public DateTimeOffset SyncedAtUtc { get; set; }

    /// <summary>
    /// The SHA-256 of each installed skill file, keyed by its relative path with
    /// <c>/</c> separators. The feed sync compares the skill directory with this
    /// map and installs the published version again when they differ.
    /// </summary>
    /// <remarks>
    /// Null in a record that an older daemon wrote, and in a sub-agent record.
    /// The feed sync installs a skill again once to record the map.
    /// </remarks>
    [JsonPropertyName("files")]
    public Dictionary<string, string>? Files { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(SkillSyncState))]
internal sealed partial class SkillSyncJsonContext : JsonSerializerContext;

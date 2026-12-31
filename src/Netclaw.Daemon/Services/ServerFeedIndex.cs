// -----------------------------------------------------------------------
// <copyright file="ServerFeedIndex.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Netclaw.Configuration;
using Netclaw.Configuration.Feeds;
using Netclaw.SkillClient;

namespace Netclaw.Daemon.Services;

// SkillClient 0.4.1 drops RFC extensions. Read the group marker and its entries from one response.
internal sealed record ServerFeedIndex
{
    public required List<FeedSkill> Skills { get; init; }
    public List<PluginGroup> PluginGroups { get; init; } = [];

    public static async Task<ServerFeedIndex> ReadAsync(HttpClient http, int timeoutSeconds, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        using var request = new HttpRequestMessage(HttpMethod.Get, ".well-known/agent-skills/index.json");
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await http.SendAsync(request, timeout.Token);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange is not null
            || response.Content.Headers.ContentLength is { } length && length != bytes.Length)
            throw new InvalidDataException("Incomplete RFC response.");

        return JsonSerializer.Deserialize(bytes, ServerFeedJsonContext.Default.ServerFeedIndex)
            ?? throw new JsonException("Missing RFC index.");
    }

    // Validation ties each marker to exactly its member names. Compare identities independent of wire order.
    public bool SameInventory(ServerFeedIndex other)
    {
        static (string, long, string?) Marker(PluginGroup group)
            => (group.PluginId, group.Generation, group.Revision);
        static (string?, string, string, string) Artifact(FeedSkill skill)
            => (skill.PluginId, skill.Name, skill.Digest, skill.Url);

        return PluginGroups.Select(Marker).ToHashSet().SetEquals(other.PluginGroups.Select(Marker))
            && Skills.Select(Artifact).ToHashSet().SetEquals(other.Skills.Select(Artifact));
    }

    public ILookup<string?, FeedSkill> ValidateAndGroup(SkillSyncState state)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, plugin) in state.Plugins)
        {
            foreach (var name in plugin.Members.Keys)
                owners.Add(name, id);
        }

        var members = Skills.ToLookup(entry => entry.PluginId);
        var groups = new Dictionary<string, PluginGroup>(StringComparer.Ordinal);
        foreach (var group in PluginGroups)
        {
            if (string.IsNullOrWhiteSpace(group.PluginId) || !groups.TryAdd(group.PluginId, group)
                || group.Generation < 0 || (group.Revision is null) != (group.Names.Count == 0)
                || group.Revision is not null && !IsDigest(group.Revision))
                throw new InvalidDataException("Invalid plugin marker.");

            var expected = group.Names.ToHashSet(StringComparer.Ordinal);
            if (expected.Count != group.Names.Count || !expected.SetEquals(members[group.PluginId].Select(s => s.Name)))
                throw new InvalidDataException("Incomplete plugin inventory.");

            if (state.Plugins.TryGetValue(group.PluginId, out var prior)
                && (group.Generation < prior.Generation || group.Generation == prior.Generation
                    && (group.Revision != prior.Revision || !expected.SetEquals(prior.Members.Keys))))
                throw new InvalidDataException("Stale or inconsistent plugin generation.");
        }

        if (groups.Count > 0 && state.Plugins.Keys.Any(id => !groups.ContainsKey(id)))
            throw new InvalidDataException("Missing plugin marker.");

        foreach (var entry in Skills)
        {
            if (!names.Add(entry.Name) || string.IsNullOrWhiteSpace(entry.Name)
                || entry.Name.StartsWith('.', StringComparison.Ordinal) || entry.Name.IndexOfAny(['/', '\\', ':', '\0']) >= 0
                || entry.Name != entry.Name.Trim())
                throw new InvalidDataException("Unsafe or duplicate skill name.");

            if (owners.TryGetValue(entry.Name, out var owner) && owner != entry.PluginId)
                throw new InvalidDataException("A skill name belongs to another publisher.");

            if (entry.PluginId is null && entry.Generation is null && entry.PluginRevision is null)
            {
                if (entry.Type is not ("skill-md" or "skill" or "archive"))
                    throw new InvalidDataException("Unsupported standalone skill type.");
                continue;
            }

            if (entry.PluginId is null || !groups.TryGetValue(entry.PluginId, out var group)
                || group.Revision is null || entry.PluginRevision != group.Revision
                || entry.Generation != group.Generation || !SkillSyncHelpers.IsSafeManagedFileStem(entry.Name)
                || entry.Type != "archive" || !IsDigest(entry.Digest) || entry.Resources is { Count: > 0 })
                throw new InvalidDataException("Invalid plugin member.");

            if (state.Plugins.TryGetValue(entry.PluginId, out var prior) && group.Generation == prior.Generation
                && (!prior.Members.TryGetValue(entry.Name, out var member) || member.Sha256 != entry.Digest[7..]))
                throw new InvalidDataException("Member digest changed within a generation.");
        }

        return members;
    }

    private static bool IsDigest(string value) => value is { Length: 71 }
        && value.StartsWith("sha256:", StringComparison.Ordinal) && value.AsSpan(7).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
}

internal sealed record PluginGroup(string PluginId, long Generation, string? Revision, List<string> Names);

internal sealed record FeedSkill
{
    public required string Name { get; init; }
    public required string Url { get; init; }
    public required string Digest { get; init; }
    public string Type { get; init; } = "skill-md";
    public string? Version { get; init; }
    public IReadOnlyList<RfcResourceEntry>? Resources { get; init; }
    public string? PluginId { get; init; }
    public long? Generation { get; init; }
    public string? PluginRevision { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(ServerFeedIndex))]
internal sealed partial class ServerFeedJsonContext : JsonSerializerContext;

internal sealed class FeedRequestHandler(Uri origin, HttpMessageHandler transport) : DelegatingHandler(transport)
{
    private const int MaxResponseBytes = 32 * 1024 * 1024;

    public static HttpClient CreateClient(SkillFeedSource feed, HttpMessageHandler transport)
    {
        var origin = new Uri(feed.Url.TrimEnd('/') + "/");
        var client = new HttpClient(new FeedRequestHandler(origin, transport)) { BaseAddress = origin };
        if (feed.ApiKey is { Value.Length: > 0 } key)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key.Value);
        return client;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        if (uri.Scheme != origin.Scheme || uri.IdnHost != origin.IdnHost || uri.Port != origin.Port
            || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new HttpRequestException("Refused an unsafe skill feed link.");

        var response = await base.SendAsync(request, cancellationToken);
        try
        {
            await response.Content.LoadIntoBufferAsync(MaxResponseBytes, cancellationToken);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}

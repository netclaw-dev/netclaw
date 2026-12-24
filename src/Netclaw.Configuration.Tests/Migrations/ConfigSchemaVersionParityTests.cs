// -----------------------------------------------------------------------
// <copyright file="ConfigSchemaVersionParityTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json.Nodes;
using Xunit;

namespace Netclaw.Configuration.Tests.Migrations;

/// <summary>
/// The doctor validates a file against the schema of its <c>configVersion</c>.
/// Most schema objects set <c>additionalProperties: false</c>, so a key that is
/// added to the v1 schema but not to the v2 schema makes a v2 file fail the
/// doctor, and <c>netclaw doctor --fix</c> deletes the key. This test fails on
/// any difference between the two schemas that is not in the list below.
/// </summary>
public sealed class ConfigSchemaVersionParityTests
{
    private static readonly string[] Platforms = ["Slack", "Discord", "Mattermost"];

    private static readonly string[] Version1ChannelKeys =
        ["AllowedChannelIds", "ChannelAudiences", "DefaultChannelId", "MentionRequiredInThreadByChannel"];

    // configVersion 2 removes the v1 channel keys and the Session root tuning
    // aliases. Every other difference between the schemas is drift.
    private static IEnumerable<string> ExpectedDifferences()
    {
        yield return "differs: /$id";
        yield return "differs: /title";
        yield return "differs: /properties/configVersion/const";
        foreach (var platform in Platforms)
            foreach (var key in Version1ChannelKeys)
                yield return $"only v1: /properties/{platform}/properties/{key}";
        yield return "only v1: /properties/Slack/properties/DefaultChannelName";
        foreach (var alias in SessionConfig.LegacyRootTuningAliases)
            yield return $"only v1: /properties/Session/properties/{alias}";
    }

    [Fact]
    public void Version2SchemaDiffersFromVersion1OnlyByTheMigratedKeys()
    {
        var v1 = LoadSchema(1);
        var v2 = LoadSchema(2);

        var differences = new List<string>();
        Compare(v1, v2, string.Empty, differences);

        Assert.Equal(
            ExpectedDifferences().Order(StringComparer.Ordinal),
            differences.Order(StringComparer.Ordinal));
    }

    private static JsonNode LoadSchema(int version)
    {
        var text = EmbeddedSchemaLoader.LoadConfigSchema(version);
        Assert.NotNull(text);
        return Assert.IsAssignableFrom<JsonNode>(JsonNode.Parse(text));
    }

    private static void Compare(JsonNode? v1, JsonNode? v2, string path, List<string> differences)
    {
        if (v1 is JsonObject left && v2 is JsonObject right)
        {
            foreach (var (key, value) in left)
            {
                if (!right.TryGetPropertyValue(key, out var other))
                    differences.Add($"only v1: {path}/{key}");
                else
                    Compare(value, other, $"{path}/{key}", differences);
            }

            foreach (var (key, _) in right)
            {
                if (!left.ContainsKey(key))
                    differences.Add($"only v2: {path}/{key}");
            }

            return;
        }

        if (!JsonNode.DeepEquals(v1, v2))
            differences.Add($"differs: {path}");
    }
}

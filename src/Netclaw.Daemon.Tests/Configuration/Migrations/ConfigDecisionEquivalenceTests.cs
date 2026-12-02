// -----------------------------------------------------------------------
// <copyright file="ConfigDecisionEquivalenceTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using Netclaw.Configuration.Migrations;
using Netclaw.Daemon.Configuration.Migrations;
using Xunit;

namespace Netclaw.Daemon.Tests.Configuration.Migrations;

/// <summary>
/// Runs the real Slack, Discord, and Mattermost ACL policies over each
/// configVersion 1 fixture and over its migrated configVersion 2 file, through
/// the same binder as daemon startup, and asserts identical decisions.
/// </summary>
public sealed class ConfigDecisionEquivalenceTests
{
    public static TheoryData<string> MigratableFixtures => new()
    {
        "v1-all-platforms-explicit.json",
        "v1-slack-socket-mode-false-no-name.json",
        "v1-session-aliases.json",
        "v1-session-aliases-with-tuning.json",
        "v1-no-channel-sections.json",
        "v1-no-config-version-explicit.json",
        "v1-unknown-channel-keys-no-name.json",
        "v1-empty-v1-keys-beside-v2.json",
        "v1-slack-blank-default-channel-name.json",
    };

    [Theory]
    [MemberData(nameof(MigratableFixtures))]
    public void Migrated_fixture_makes_the_same_runtime_decisions(string fixture)
    {
        var original = LoadFixture(fixture);
        var result = ConfigMigrationPlan.Default.Migrate(original);
        Assert.True(result.Succeeded, result.Refusal?.ToString());

        var differences = ConfigDecisionEquivalence.Compare(original, result.Migrated!, []);

        Assert.Empty(differences);
    }

    [Fact]
    public void Expected_version_2_file_makes_the_same_decisions_as_the_main_fixture()
    {
        var differences = ConfigDecisionEquivalence.Compare(
            LoadFixture("v1-all-platforms-explicit.json"),
            LoadFixture("v2-all-platforms-explicit.expected.json"),
            []);

        Assert.Empty(differences);
    }

    /// <summary>
    /// The first expected file gave Slack C2 the team audience, but the first
    /// main fixture has a <c>dm</c> key and no override for C2. A direct
    /// message in C2 gets the <c>dm</c> audience in version 1. The check sees
    /// it, and the migration now refuses that fixture.
    /// </summary>
    [Fact]
    public void Check_reports_the_dm_audience_change_in_the_first_expected_file()
    {
        var differences = ConfigDecisionEquivalence.Compare(
            LoadFixture("v1-all-platforms.json"),
            LoadFixture("v2-all-platforms.expected.json"),
            []);

        Assert.Contains(differences, d => d.StartsWith("Slack.inbound.dm[C2].user[U1]:", StringComparison.Ordinal));
    }

    /// <summary>
    /// A hand-built unsafe pair for each platform: version 1 has a <c>dm</c>
    /// override and an allow-listed ID without its own override; version 2
    /// gives that ID team. The check must probe the ID as a direct message
    /// through the real policy and report the difference.
    /// </summary>
    [Theory]
    [InlineData("Slack", "D3")]
    [InlineData("Discord", "333")]
    [InlineData("Mattermost", "mm-dm-3")]
    public void Check_reports_a_dm_audience_that_version_2_raises(string platform, string id)
    {
        var v1 = JsonNode.Parse($$"""
            {
              "configVersion": 1,
              "{{platform}}": {
                "Enabled": true,
                "AllowDirectMessages": true,
                "AllowedChannelIds": ["{{id}}"],
                "ChannelAudiences": { "dm": "public" }
              }
            }
            """)!.AsObject();
        var v2 = JsonNode.Parse($$"""
            {
              "configVersion": 2,
              "{{platform}}": {
                "Enabled": true,
                "AllowDirectMessages": true,
                "Channels": { "{{id}}": { "Audience": "team" } },
                "DirectMessages": { "Audience": "public" }
              }
            }
            """)!.AsObject();

        var differences = ConfigDecisionEquivalence.Compare(v1, v2, []);

        Assert.Contains(differences, d => d.StartsWith($"{platform}.inbound.dm[{id}].user[netclaw-probe-unknown-user]:", StringComparison.Ordinal));
    }

    /// <summary>
    /// Negative control: the check must see a real change. With allowed users,
    /// a default-only channel gets team for an allowed user in version 1, but
    /// public for other senders in thread history. Each single version 2
    /// audience changes one of those decisions. An upper layer (here an
    /// in-memory provider that stands in for an environment variable) supplies
    /// the users. This is why the migration refuses every default-only channel
    /// without an explicit audience.
    /// </summary>
    [Theory]
    [InlineData("public", "Slack.inbound.channel[C9].user[U1]")]
    [InlineData("team", "Slack.history[C9].user[netclaw-probe-unknown-user]")]
    public void Check_reports_the_change_that_the_default_only_refusal_prevents(string audience, string expectedFact)
    {
        var v1 = LoadFixture("refuse-default-only-no-users-without-audience.json");
        var v2 = HandBuiltDefaultOnly(audience);

        var differences = ConfigDecisionEquivalence.Compare(v1, v2, [AllowedUsersOverlay("U1")]);

        Assert.Contains(differences, d => d.StartsWith(expectedFact + ":", StringComparison.Ordinal));
    }

    /// <summary>
    /// The hand-built pair is equal when the file is read alone. Only the upper
    /// layer makes it unsafe. The check sees the difference when the caller
    /// passes that layer.
    /// </summary>
    [Fact]
    public void Check_reports_an_unsafe_pair_only_with_the_upper_layer_that_sets_allowed_users()
    {
        var v1 = LoadFixture("refuse-default-only-no-users-without-audience.json");
        var v2 = HandBuiltDefaultOnly("public");

        Assert.Empty(ConfigDecisionEquivalence.Compare(v1, v2, []));
        Assert.Contains(
            ConfigDecisionEquivalence.Compare(v1, v2, [AllowedUsersOverlay("U9")]),
            d => d.StartsWith("Slack.inbound.channel[C9].user[U9]:", StringComparison.Ordinal));
    }

    private static JsonObject HandBuiltDefaultOnly(string audience) => JsonNode.Parse($$"""
        {
          "configVersion": 2,
          "Slack": {
            "Enabled": true,
            "Channels": { "C1": { "Audience": "team" }, "C9": { "Audience": "{{audience}}" } }
          }
        }
        """)!.AsObject();

    private static MemoryConfigurationSource AllowedUsersOverlay(string userId) => new()
    {
        InitialData = new Dictionary<string, string?> { ["Slack:AllowedUserIds:0"] = userId },
    };

    [Fact]
    public void Check_reports_an_admission_that_version_2_adds()
    {
        var v1 = LoadFixture("v1-all-platforms-explicit.json");
        var v2 = LoadFixture("v2-all-platforms-explicit.expected.json");
        v2["Discord"]!["Channels"]!.AsObject()["300"] = new JsonObject { ["Audience"] = "personal" };
        v2["Discord"]!["DirectMessages"]!.AsObject().Remove("Conversations");

        var differences = ConfigDecisionEquivalence.Compare(v1, v2, []);

        Assert.Contains(differences, d => d.StartsWith("Discord.inbound.channel[300].user[netclaw-probe-unknown-user]:", StringComparison.Ordinal));
        Assert.Contains(differences, d => d.StartsWith("Discord.destinations:", StringComparison.Ordinal));
    }

    [Fact]
    public void Check_reports_a_session_tuning_change()
    {
        var v1 = LoadFixture("v1-session-aliases.json");
        var v2 = ConfigMigrationPlan.Default.Migrate(v1).Migrated!;
        v2["Session"]!["Tuning"]!.AsObject().Remove("SnapshotInterval");

        var differences = ConfigDecisionEquivalence.Compare(v1, v2, []);

        Assert.Contains(differences, d => d.StartsWith("Session.Tuning:", StringComparison.Ordinal));
    }

    /// <summary>
    /// A version 1 channel key in an upper layer (secrets or environment) over
    /// a migrated version 2 file is a mixed section. The daemon does not start
    /// with it, so the check reports a difference.
    /// </summary>
    [Fact]
    public void Check_reports_a_version_1_overlay_over_a_migrated_file()
    {
        var v1 = LoadFixture("v1-all-platforms-explicit.json");
        var v2 = ConfigMigrationPlan.Default.Migrate(v1).Migrated!;
        var overlay = new MemoryConfigurationSource
        {
            InitialData = new Dictionary<string, string?> { ["Slack:AllowedChannelIds:0"] = "C1" },
        };

        var differences = ConfigDecisionEquivalence.Compare(v1, v2, [overlay]);

        Assert.Contains(differences, d => d.StartsWith("Slack.bind:", StringComparison.Ordinal) && d.Contains("mixes", StringComparison.Ordinal));
    }

    /// <summary>
    /// SlackChannel resolves DefaultChannelName through the Slack API and admits
    /// the channel it finds. A version 2 section must not set the name: the
    /// binder rejects it, and the check reports the bind error.
    /// </summary>
    [Fact]
    public void Check_reports_a_slack_channel_name_in_a_version_2_section()
    {
        var v1 = LoadFixture("refuse-slack-default-id-and-name.json");
        var v2 = JsonNode.Parse("""
            {
              "configVersion": 2,
              "Slack": { "Enabled": true, "DefaultChannelName": "general", "Channels": { "C1": { "Audience": "public" } } }
            }
            """)!.AsObject();

        var differences = ConfigDecisionEquivalence.Compare(v1, v2, []);

        Assert.Contains(differences, d => d.StartsWith("Slack.bind:", StringComparison.Ordinal) && d.Contains("DefaultChannelName", StringComparison.Ordinal));
    }

    private static JsonObject LoadFixture(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Migrations", "Fixtures", name);
        return JsonNode.Parse(File.ReadAllBytes(path), documentOptions: ConfigShapeVersion.DocumentOptions)!.AsObject();
    }
}

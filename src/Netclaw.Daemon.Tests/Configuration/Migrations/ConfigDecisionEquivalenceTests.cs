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
        "v1-all-platforms.json",
        "v1-slack-socket-mode-false.json",
        "v1-session-aliases.json",
        "v1-session-aliases-with-tuning.json",
        "v1-no-channel-sections.json",
        "v1-no-config-version.json",
        "v1-unknown-channel-keys.json",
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
            LoadFixture("v1-all-platforms.json"),
            LoadFixture("v2-all-platforms.expected.json"),
            []);

        Assert.Empty(differences);
    }

    /// <summary>
    /// Negative control: the check must see a real change. A default-only
    /// channel with allowed users gets team for an allowed user in version 1,
    /// but public for other senders in thread history. Each single version 2
    /// audience changes one of those decisions. This is why the migration
    /// refuses the fixture.
    /// </summary>
    [Theory]
    [InlineData("public", "Slack.inbound.channel[C9].user[U1]")]
    [InlineData("team", "Slack.history[C9].user[netclaw-probe-unknown-user]")]
    public void Check_reports_the_change_that_the_default_only_refusal_prevents(string audience, string expectedFact)
    {
        var v1 = LoadFixture("refuse-default-only-with-allowed-users.json");
        var v2 = JsonNode.Parse($$"""
            {
              "configVersion": 2,
              "Slack": {
                "Enabled": true,
                "AllowedUserIds": ["U1"],
                "Channels": { "C1": { "Audience": "team" }, "C9": { "Audience": "{{audience}}" } }
              }
            }
            """)!.AsObject();

        var differences = ConfigDecisionEquivalence.Compare(v1, v2, []);

        Assert.Contains(differences, d => d.StartsWith(expectedFact + ":", StringComparison.Ordinal));
    }

    [Fact]
    public void Check_reports_an_admission_that_version_2_adds()
    {
        var v1 = LoadFixture("v1-all-platforms.json");
        var v2 = LoadFixture("v2-all-platforms.expected.json");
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
        var v1 = LoadFixture("v1-all-platforms.json");
        var v2 = ConfigMigrationPlan.Default.Migrate(v1).Migrated!;
        var overlay = new MemoryConfigurationSource
        {
            InitialData = new Dictionary<string, string?> { ["Slack:AllowedChannelIds:0"] = "C1" },
        };

        var differences = ConfigDecisionEquivalence.Compare(v1, v2, [overlay]);

        Assert.Contains(differences, d => d.StartsWith("Slack.bind:", StringComparison.Ordinal) && d.Contains("mixes", StringComparison.Ordinal));
    }

    /// <summary>
    /// SlackChannel resolves DefaultChannelName only when DefaultChannelId is
    /// blank. A version 2 file that keeps the name without the ID starts to
    /// resolve it. The migration refuses that case; the check must see it.
    /// </summary>
    [Fact]
    public void Check_reports_a_slack_channel_name_that_starts_to_resolve()
    {
        var v1 = LoadFixture("refuse-slack-default-id-and-name.json");
        var v2 = JsonNode.Parse("""
            {
              "configVersion": 2,
              "Slack": { "Enabled": true, "DefaultChannelName": "general", "Channels": { "C1": { "Audience": "public" } } }
            }
            """)!.AsObject();

        var differences = ConfigDecisionEquivalence.Compare(v1, v2, []);

        Assert.Contains(differences, d => d.StartsWith("Slack.ResolvedDefaultChannelName:", StringComparison.Ordinal));
    }

    private static JsonObject LoadFixture(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Migrations", "Fixtures", name);
        return JsonNode.Parse(File.ReadAllBytes(path), documentOptions: ConfigShapeVersion.DocumentOptions)!.AsObject();
    }
}

// -----------------------------------------------------------------------
// <copyright file="ConfigMigrationPlanTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text;
using System.Text.Json.Nodes;
using Netclaw.Configuration.Migrations;
using Xunit;

namespace Netclaw.Configuration.Tests.Migrations;

/// <summary>
/// Upgrade tests over the frozen configVersion 1 corpus in <c>Migrations/Fixtures</c>.
/// The decision equivalence of each fixture is proven in
/// <c>Netclaw.Daemon.Tests</c>, which can reach the channel ACL policies.
/// </summary>
public sealed class ConfigMigrationPlanTests
{
    /// <summary>
    /// Fixture files are frozen: never edit one. When a rule changes, move the
    /// fixture between these two lists, and add a new fixture for the new case.
    /// </summary>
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

    public static TheoryData<string, string, string> RefusalFixtures => new()
    {
        { "refuse-case-variant-ids.json", "remote-chat-channels", "differ only in letter case" },
        { "refuse-invalid-audience.json", "remote-chat-channels", "'everyone'" },
        { "refuse-config-version-3.json", ConfigShapeVersion.Key, "highest known version is 2" },
        { "refuse-config-version-not-integer.json", ConfigShapeVersion.Key, "must be an integer" },
        { "refuse-default-only-without-audience.json", "remote-chat-channels", "Add 'C9' to Slack.AllowedChannelIds, or add \"C9\": \"team\" or \"public\"" },
        // Without AllowedUserIds in the file: an upper layer can still supply them.
        { "refuse-default-only-no-users-without-audience.json", "remote-chat-channels", "Add 'C9' to Slack.AllowedChannelIds, or add \"C9\": \"team\" or \"public\"" },
        { "refuse-default-only-with-allowed-users.json", "remote-chat-channels", "Add 'C9' to Slack.AllowedChannelIds" },
        { "refuse-mention-true-outside-allowlist.json", "remote-chat-channels", "'mm-dm' is not an admitted channel" },
        { "refuse-mixed-shapes.json", "remote-chat-channels", "mixes version 1 keys (AllowedChannelIds) with version 2 keys (Channels)" },
        { "refuse-slack-default-id-and-name.json", "remote-chat-channels", "remove Slack.DefaultChannelName" },
        { "refuse-slack-default-channel-name.json", "remote-chat-channels", "Put the channel ID in Slack.AllowedChannelIds" },
        { "refuse-dm-key-with-implicit-channel.json", "remote-chat-channels", "have no audience of their own: 'D3'" },
        // The init wizard writes a Discord default channel outside AllowedChannelIds.
        { "refuse-discord-wizard-default-outside-allowlist.json", "remote-chat-channels", "Add '111111111111111111' to Discord.AllowedChannelIds" },
        // Frozen fixtures of the first corpus that the current rules refuse.
        { "v1-all-platforms.json", "remote-chat-channels", "have no audience of their own: 'C2'" },
        { "v1-slack-socket-mode-false.json", "remote-chat-channels", "Slack.DefaultChannelName is set" },
        { "v1-unknown-channel-keys.json", "remote-chat-channels", "Slack.DefaultChannelName is set" },
        { "v1-no-config-version.json", "remote-chat-channels", "have no audience of their own: '4243'" },
    };

    [Theory]
    [MemberData(nameof(MigratableFixtures))]
    public void Migration_reaches_version_2_and_a_second_run_changes_nothing(string fixture)
    {
        var original = LoadFixture(fixture);
        var originalText = original.ToJsonString();

        var first = ConfigMigrationPlan.Default.Migrate(original);
        Assert.True(first.Succeeded, first.Refusal?.ToString());
        Assert.Equal(ConfigShapeVersion.Latest, ConfigShapeVersion.Read(first.Migrated!).Version);

        // The plan works on a copy: the caller's object stays the same.
        Assert.Equal(originalText, original.ToJsonString());

        var second = ConfigMigrationPlan.Default.Migrate(first.Migrated!);
        Assert.True(second.Succeeded, second.Refusal?.ToString());
        Assert.False(second.Changed);
        Assert.Empty(second.Notes);
        Assert.Equal(first.Migrated!.ToJsonString(), second.Migrated!.ToJsonString());

        // Each step is idempotent on its own output too.
        var copy = (JsonObject)first.Migrated!.DeepClone();
        foreach (var step in ConfigMigrationPlan.Default.Steps.Where(step => step is not StampConfigVersionStep))
            step.Apply(copy);
        Assert.Equal(first.Migrated!.ToJsonString(), copy.ToJsonString());
    }

    [Fact]
    public void Main_fixture_migrates_to_the_expected_version_2_file()
    {
        var result = ConfigMigrationPlan.Default.Migrate(LoadFixture("v1-all-platforms-explicit.json"));

        Assert.True(result.Succeeded, result.Refusal?.ToString());
        var expected = LoadFixture("v2-all-platforms-explicit.expected.json");
        // Compact text compare: same keys, same values, same key order.
        Assert.Equal(expected.ToJsonString(), result.Migrated!.ToJsonString());
    }

    [Fact]
    public void Migration_does_not_touch_sections_outside_its_scope()
    {
        var original = LoadFixture("v1-all-platforms-explicit.json");
        var result = ConfigMigrationPlan.Default.Migrate(original);

        Assert.True(result.Succeeded);
        foreach (var key in new[] { "Tools", "Models" })
            Assert.True(JsonNode.DeepEquals(original[key], result.Migrated![key]), key);
    }

    [Theory]
    [MemberData(nameof(RefusalFixtures))]
    public void Refusal_fixture_names_the_step_and_the_reason(string fixture, string step, string reasonFragment)
    {
        var bytes = File.ReadAllBytes(FixturePath(fixture));

        var result = ConfigMigrationPlan.Default.Migrate(bytes);

        Assert.False(result.Succeeded);
        Assert.Null(result.Migrated);
        Assert.Equal(step, result.Refusal!.Step);
        Assert.Contains(reasonFragment, result.Refusal.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Version_2_file_passes_through_unchanged()
    {
        var v2 = LoadFixture("v2-all-platforms.expected.json");

        var result = ConfigMigrationPlan.Default.Migrate(v2);

        Assert.True(result.Succeeded);
        Assert.False(result.Changed);
        Assert.Equal(v2.ToJsonString(), result.Migrated!.ToJsonString());
    }

    [Theory]
    [InlineData("{}", 1)]
    [InlineData("{\"configVersion\": 1}", 1)]
    [InlineData("{\"configVersion\": 2}", 2)]
    [InlineData("{\"ConfigVersion\": 2}", 2)]
    public void Version_reader_accepts_known_versions(string json, int expected)
    {
        var result = ConfigShapeVersion.Read(Encoding.UTF8.GetBytes(json));

        Assert.Null(result.Refusal);
        Assert.Equal(expected, result.Version);
    }

    [Theory]
    [InlineData("{\"configVersion\": 3}", "newer than this Netclaw build")]
    [InlineData("{\"configVersion\": \"2\"}", "must be an integer")]
    [InlineData("{\"configVersion\": 1.5}", "must be an integer")]
    [InlineData("{\"configVersion\": null}", "must be an integer")]
    [InlineData("{\"configVersion\": 0}", "not valid")]
    [InlineData("{\"configVersion\": 1, \"CONFIGVERSION\": 2}", "differ only in letter case")]
    [InlineData("[1]", "JSON object at the root")]
    [InlineData("{", "not valid JSON")]
    public void Version_reader_refuses_unusable_versions(string json, string reasonFragment)
    {
        var result = ConfigShapeVersion.Read(Encoding.UTF8.GetBytes(json));

        Assert.Null(result.Version);
        Assert.Contains(reasonFragment, result.Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void Session_alias_moves_only_when_tuning_has_no_value()
    {
        var result = ConfigMigrationPlan.Default.Migrate(LoadFixture("v1-session-aliases-with-tuning.json"));

        Assert.True(result.Succeeded);
        var session = result.Migrated!["Session"]!.AsObject();
        var tuning = session["Tuning"]!.AsObject();

        foreach (var alias in SessionConfig.LegacyRootTuningAliases)
            Assert.False(session.ContainsKey(alias), alias);

        // Tuning wins over the root alias.
        Assert.Equal(0.8, tuning["CompactionThreshold"]!.GetValue<double>());
        // A null Tuning value does not win, so the root value moves in.
        Assert.Equal(9, tuning["KeepRecentMessages"]!.GetValue<int>());
        Assert.Equal(4, tuning["TitleGenerationInterval"]!.GetValue<int>());
        Assert.Equal(30, tuning["SnapshotInterval"]!.GetValue<int>());
    }

    [Fact]
    public void Slack_socket_mode_false_stays_and_true_goes()
    {
        var falseResult = ConfigMigrationPlan.Default.Migrate(LoadFixture("v1-slack-socket-mode-false-no-name.json"));
        var trueResult = ConfigMigrationPlan.Default.Migrate(LoadFixture("v1-all-platforms-explicit.json"));

        Assert.False(falseResult.Migrated!["Slack"]!["SocketMode"]!.GetValue<bool>());
        Assert.False(trueResult.Migrated!["Slack"]!.AsObject().ContainsKey("SocketMode"));
    }

    [Fact]
    public void Unknown_section_keys_and_lower_case_v1_keys_are_handled()
    {
        var result = ConfigMigrationPlan.Default.Migrate(LoadFixture("v1-unknown-channel-keys-no-name.json"));

        Assert.True(result.Succeeded, result.Refusal?.ToString());
        var slack = result.Migrated!["Slack"]!.AsObject();
        Assert.Equal("keep me", slack["LegacyNote"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("{\"Nested\":[1,2]}"), slack["FutureSetting"]));

        var mattermost = result.Migrated!["Mattermost"]!.AsObject();
        Assert.False(mattermost.ContainsKey("allowedChannelIds"));
        Assert.True(mattermost.ContainsKey("UnknownFlag"));
        Assert.Equal("team", mattermost["Channels"]!["lower-case-key"]!["Audience"]!.GetValue<string>());
    }

    [Fact]
    public void Numeric_discord_ids_and_a_missing_version_migrate()
    {
        var result = ConfigMigrationPlan.Default.Migrate(File.ReadAllBytes(FixturePath("v1-no-config-version-explicit.json")));

        Assert.True(result.Succeeded, result.Refusal?.ToString());
        Assert.Equal(1, result.FromVersion);
        var migrated = result.Migrated!;
        Assert.Equal("configVersion", migrated.First().Key);
        var discord = migrated["Discord"]!.AsObject();
        Assert.Equal("team", discord["Channels"]!["4243"]!["Audience"]!.GetValue<string>());
        Assert.Equal("public", discord["Channels"]!["4242"]!["Audience"]!.GetValue<string>());
        Assert.Equal("personal", discord["DirectMessages"]!["Audience"]!.GetValue<string>());
    }

    [Fact]
    public void Empty_version_1_keys_beside_version_2_keys_are_removed()
    {
        var result = ConfigMigrationPlan.Default.Migrate(LoadFixture("v1-empty-v1-keys-beside-v2.json"));

        Assert.True(result.Succeeded, result.Refusal?.ToString());
        var discord = result.Migrated!["Discord"]!.AsObject();
        Assert.False(discord.ContainsKey("AllowedChannelIds"));
        Assert.False(discord.ContainsKey("DefaultChannelId"));
        Assert.Equal("team", discord["Channels"]!["5"]!["Audience"]!.GetValue<string>());
    }

    [Fact]
    public void Blank_slack_default_channel_name_is_removed()
    {
        var result = ConfigMigrationPlan.Default.Migrate(LoadFixture("v1-slack-blank-default-channel-name.json"));

        Assert.True(result.Succeeded, result.Refusal?.ToString());
        Assert.False(result.Migrated!["Slack"]!.AsObject().ContainsKey("DefaultChannelName"));
        Assert.Contains(result.Notes, note => note.Text.Contains("DefaultChannelName, which is blank", StringComparison.Ordinal));
    }

    internal static JsonObject LoadFixture(string name)
        => JsonNode.Parse(File.ReadAllBytes(FixturePath(name)), documentOptions: ConfigShapeVersion.DocumentOptions)!.AsObject();

    internal static string FixturePath(string name)
        => Path.Combine(AppContext.BaseDirectory, "Migrations", "Fixtures", name);
}

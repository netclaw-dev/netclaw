// -----------------------------------------------------------------------
// <copyright file="EffectiveConfigReportTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.RegularExpressions;
using Netclaw.Cli.Doctor;
using Netclaw.Cli.Mcp;
using Netclaw.Cli.Provider;
using Netclaw.Cli.Tui.Config;
using Netclaw.Configuration;
using Netclaw.Tests.Utilities;
using Xunit;

namespace Netclaw.Cli.Tests.Config;

/// <summary>
/// Two gates for people who already have a <c>netclaw.json</c>. A release must not change what an
/// unedited file allows, and an edit must not change access that the operator did not edit.
/// </summary>
public sealed class EffectiveConfigReportTests : IDisposable
{
    private const string NoOverrides = "no overrides";

    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    // Made-up files. Each one covers a shape that an install can have.
    private static readonly Dictionary<string, string> Samples = new()
    {
        [NoOverrides] = """{ "configVersion": 1 }""",
        ["posture Personal"] = """{ "configVersion": 1, "Security": { "DeploymentPosture": "Personal" } }""",
        ["posture Team"] = """{ "configVersion": 1, "Security": { "DeploymentPosture": "Team" } }""",
        ["posture Public"] = """{ "configVersion": 1, "Security": { "DeploymentPosture": "Public" } }""",
        ["posture Personal, saved by an old init"] = OldInit(DeploymentPosture.Personal),
        ["posture Team, saved by an old init"] = OldInit(DeploymentPosture.Team),
        ["posture Public, saved by an old init"] = OldInit(DeploymentPosture.Public),
        ["shell off, denied patterns"] = """
            { "configVersion": 1, "Security": { "DeploymentPosture": "Personal", "ShellExecutionMode": "Off" }, "Tools": { "ShellMode": "Off", "HardDenyPatterns": [ "rm -rf" ] } }
            """,
        ["Slack, listed channels and users"] = """
            { "configVersion": 1, "Slack": { "Enabled": true, "AllowedChannelIds": [ "C01", "C02" ], "AllowedUserIds": [ "U01" ],
              "ChannelAudiences": { "C01": "Team", "C02": "Public" }, "MentionRequiredInThreadByChannel": { "C01": true } } }
            """,
        ["Slack, direct messages as Personal"] = """
            { "configVersion": 1, "Slack": { "Enabled": true, "AllowDirectMessages": true, "AllowedChannelIds": [ "C01" ], "AllowedUserIds": [ "U01" ],
              "ChannelAudiences": { "C01": "Team", "dm": "Personal" } } }
            """,
        ["Slack, each user, no audiences"] = """{ "configVersion": 1, "Slack": { "Enabled": true, "AllowDirectMessages": true, "AllowedChannelIds": [ "C01" ] } }""",
        ["Slack, default channel only"] = """{ "configVersion": 1, "Slack": { "Enabled": true, "DefaultChannelId": "C09", "AllowedUserIds": [ "U01" ] } }""",
        ["Slack, default channel by name"] = """{ "configVersion": 1, "Slack": { "Enabled": true, "DefaultChannelName": "ops", "AllowedUserIds": [ "U01" ] } }""",
        ["Slack, audience for a channel that is not listed"] = """
            { "configVersion": 1, "Slack": { "Enabled": true, "AllowedChannelIds": [ "C01" ], "ChannelAudiences": { "C05": "Personal" } } }
            """,
        ["Slack, audience under a channel name"] = """
            { "configVersion": 1, "Slack": { "Enabled": true, "SocketMode": true, "AllowDirectMessages": true, "AllowedChannelIds": [ "C01" ], "DefaultChannelId": "C01",
              "AllowedUserIds": [ "U01" ], "ChannelAudiences": { "dm": "personal", "general": "team" } } }
            """,
        ["Slack, turned off"] = """{ "configVersion": 1, "Slack": { "Enabled": false, "AllowedChannelIds": [ "C01" ], "ChannelAudiences": { "C01": "Team" } } }""",
        ["Slack, names in other letter case"] = """
            { "configVersion": 1, "slack": { "enabled": true, "allowedChannelIds": [ "C01" ], "channelAudiences": { "C01": "TEAM" } } }
            """,
        ["Slack, a value that does not bind"] = """{ "configVersion": 1, "Slack": { "Enabled": true, "AllowDirectMessages": "sometimes" } }""",
        ["Discord"] = """
            { "configVersion": 1, "Discord": { "Enabled": true, "AllowDirectMessages": true, "AllowedChannelIds": [ "101" ], "DefaultChannelId": "109", "AllowedUserIds": [ "201" ],
              "ChannelAudiences": { "101": "Team", "dm": "Personal" } } }
            """,
        ["Mattermost"] = """
            { "configVersion": 1, "Mattermost": { "Enabled": true, "ServerUrl": "https://chat.example.test", "AllowedChannelIds": [ "town" ], "DefaultChannelId": "ops",
              "AllowedUserIds": [ "ann" ], "ChannelAudiences": { "town": "Public" } } }
            """,
        ["MCP servers and grants"] = """
            { "configVersion": 1, "Security": { "DeploymentPosture": "Personal" },
              "McpServers": { "docs": { "Transport": "http", "Url": "https://docs.example.test/mcp" }, "old": { "Transport": "stdio", "Command": "npx", "Enabled": false } },
              "Tools": { "AudienceProfiles": { "Team": { "McpServersMode": "Allowlist", "AllowedMcpServers": [ "docs" ], "McpServerToolGrants": { "docs": [ "search" ] } } } } }
            """,
        ["tool lists and approval"] = """
            { "configVersion": 1, "Tools": { "AudienceProfiles": {
              "Public": { "ToolsMode": "Allowlist", "AllowedTools": [ "web_search" ] },
              "Personal": { "ToolsMode": "All", "ApprovalPolicy": { "DefaultMode": "Approval", "ToolOverrides": { "file_write": "Deny" } } } } } }
            """,
        ["file folders"] = """
            { "configVersion": 1, "Workspaces": { "Directory": "/srv/work" }, "Tools": { "AudienceProfiles": {
              "Team": { "ReadFiles": { "Mode": "Roots", "Roots": [ "/srv/shared" ] }, "WriteFiles": { "Mode": "All" } }, "GlobalReadRoots": [ "/srv/public" ] } } }
            """,
        ["reachable from the network"] = """{ "configVersion": 1, "Daemon": { "ExposureMode": "tailscale-serve" } }""",
        ["an audience that does not exist"] = """
            { "configVersion": 1, "Slack": { "Enabled": true, "AllowedChannelIds": [ "C01" ], "ChannelAudiences": { "C01": "Everyone" } } }
            """,
    };

    // The pattern names the only report lines that the edit can change.
    private static readonly Dictionary<string, (string CanChange, Func<NetclawPaths, Task> Run)> Edits = new()
    {
        ["provider add"] = ("^$", async paths => Assert.Equal(0, await ProviderCommand.RunAsync(
            ["provider", "add", "added", "ollama", "--endpoint", "http://127.0.0.1:1"], paths, output: TextWriter.Null))),
        // A new server is open to Personal only.
        ["mcp add"] = (@"^Tools: (Personal MCP server \[added\]|(Public|Team) MCP server \[added\] = denied|\w+ approval = )", async paths => Assert.Equal(0, await McpCommand.RunAsync(
            ["mcp", "add", "--transport", "http", "added", "https://added.example.test/mcp"], paths, output: TextWriter.Null))),
        ["doctor --fix"] = ("^$", async paths =>
        {
            var service = new DoctorFixService(paths, Path.Combine(paths.BasePath, "unused.service"), systemdEnabled: false);
            await service.ApplyAsync(await service.BuildPlanAsync(Ct), Ct);
        }),
        ["telemetry editor"] = ("^$", paths =>
        {
            using var vm = new TelemetryAlertingConfigViewModel(paths);
            Assert.True(vm.Save());
            return Task.CompletedTask;
        }),
        ["webhook editor"] = ("^$", paths =>
        {
            using var vm = new InboundWebhooksConfigViewModel(paths);
            Assert.True(vm.Save());
            return Task.CompletedTask;
        }),
        ["feature editor"] = ("^$", paths =>
        {
            using var vm = new SecurityAccessViewModel(paths);
            vm.OpenFeatureEditor();
            vm.ToggleSelectedFeature();
            return Task.CompletedTask;
        }),
        ["audience editor, reset Team"] = ("^Tools: Team ", paths =>
        {
            using var vm = new SecurityAccessViewModel(paths);
            vm.OpenAudienceList();
            vm.SelectedAudienceIndex.Value = vm.AudienceOptions.ToList().FindIndex(static option => option.Value == TrustAudience.Team);
            vm.OpenSelectedAudienceProfile();
            vm.ResetSelectedAudienceProfile();
            return Task.CompletedTask;
        }),
    };

    private readonly DisposableTempDir _dir = new();

    public static TheoryData<string> EditNames => [.. Edits.Keys];

    public void Dispose() => _dir.Dispose();

    /// <summary>
    /// A failure here means that an existing file allows something else than before. If that is the
    /// purpose of the change, copy the new file over the old one and name the change in the release notes.
    /// </summary>
    [Fact]
    public void An_unedited_file_gives_the_access_that_the_checked_in_report_shows()
    {
        var noOverrides = Access(Write(NoOverrides));
        var actual = new List<string>();
        foreach (var name in Samples.Keys)
        {
            var access = Access(Write(name));
            actual.Add($"### {name}");
            actual.AddRange(name == NoOverrides ? access : Changes(noOverrides, access));
            actual.Add(string.Empty);
        }

        var expectedPath = Path.Combine(AppContext.BaseDirectory, "Config", "AccessReport.expected.txt");
        var actualPath = Path.Combine(AppContext.BaseDirectory, "Config", "AccessReport.actual.txt");
        File.WriteAllLines(actualPath, actual);
        var changes = Changes(File.ReadAllLines(expectedPath), actual);
        Assert.True(File.ReadAllLines(expectedPath).SequenceEqual(actual), $"The access changed. New report: {actualPath}\n{string.Join('\n', changes)}");
    }

    [Theory]
    [MemberData(nameof(EditNames))]
    public async Task An_edit_changes_no_other_access(string edit)
    {
        var (canChange, run) = Edits[edit];
        foreach (var name in Samples.Keys)
        {
            var paths = Write(name);
            var before = Access(paths);

            await run(paths);

            var unexpected = Changes(before, Access(paths)).Where(line => !Regex.IsMatch(line[2..], canChange));
            Assert.True(!unexpected.Any(), $"'{edit}' changed the access of '{name}':\n{string.Join('\n', unexpected)}");
        }
    }

    private static IReadOnlyList<string> Access(NetclawPaths paths) => EffectiveConfigReport.Access(paths);

    private static IReadOnlyList<string> Changes(IReadOnlyList<string> before, IReadOnlyList<string> after)
        => [.. before.Except(after).Select(static line => $"- {line}").Concat(after.Except(before).Select(static line => $"+ {line}")).OrderBy(static line => line[2..], StringComparer.Ordinal)];

    private NetclawPaths Write(string sample)
    {
        var paths = new NetclawPaths(Path.Combine(_dir.Path, Guid.NewGuid().ToString("N")));
        paths.EnsureDirectoriesExist();
        File.WriteAllText(paths.NetclawConfigPath, Samples[sample]);
        return paths;
    }

    private static string OldInit(DeploymentPosture posture)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Tui", "Wizard", "InitOutput", $"before-init-saves-intent.{posture}.json"));
}

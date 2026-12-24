// -----------------------------------------------------------------------
// <copyright file="ConfigKeyCaseTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Netclaw.Cli.Config;
using Netclaw.Cli.Doctor;
using Netclaw.Cli.Mcp;
using Netclaw.Cli.Model;
using Netclaw.Cli.Provider;
using Netclaw.Cli.Secrets;
using Netclaw.Cli.Skills;
using Netclaw.Cli.Tests.Tui;
using Netclaw.Cli.Tui.Config;
using Netclaw.Cli.Tui.Wizard;
using Netclaw.Configuration;
using Netclaw.Configuration.Secrets;
using Netclaw.Tests.Utilities;
using Xunit;

namespace Netclaw.Cli.Tests.Config;

/// <summary>
/// The daemon reads configuration keys without letter case, so <c>mcpServers</c> and <c>McpServers</c>
/// are one section. Each command and editor must read and write a hand-written file the same way.
/// </summary>
public sealed class ConfigKeyCaseTests : IDisposable
{
    private const string Config = """
        {
          "configVersion": 1,
          "Security": { "DeploymentPosture": "Personal" },
          "Slack": {
            "Enabled": true,
            "AllowDirectMessages": false,
            "AllowedChannelIds": [ "C01", "C02" ],
            "AllowedUserIds": [ "U01" ],
            "ChannelAudiences": { "C01": "Team", "C02": "Public" },
            "MentionRequiredInThreadByChannel": { "C01": true }
          },
          "Providers": {
            "local": { "Type": "ollama", "Endpoint": "http://localhost:11434" },
            "spare": { "Type": "openai-compatible", "Endpoint": "http://localhost:8000", "AuthMethod": "ApiKey" }
          },
          "Models": {
            "Definitions": { "main": { "Provider": "local", "ModelId": "qwen3:30b", "ContextWindow": 32768 } },
            "Roles": { "Main": "main" }
          },
          "McpServers": {
            "docs": { "Transport": "http", "Url": "https://docs.example.test/mcp", "Enabled": false, "GrantCategory": "docs" },
            "browser_playwright": { "Transport": "stdio", "Command": "npx", "Enabled": true }
          },
          "ExternalSkills": { "Sources": [ { "Name": "team", "Path": "/srv/skills", "Enabled": true } ] },
          "Telemetry": { "Enabled": true, "Otlp": { "Endpoint": "http://127.0.0.1:4317" } },
          "Webhooks": { "Enabled": false, "ExecutionTimeoutSeconds": 90 },
          "Memory": { "Enabled": true },
          "Tools": { "AudienceProfiles": { "Team": { "McpServersMode": "Allowlist", "AllowedMcpServers": [ "docs" ] } } }
        }
        """;

    private const string Secrets = """
        {
          "configVersion": 1,
          "Slack": { "BotToken": "xoxb-old", "AppToken": "xapp-old" },
          "Providers": { "spare": { "ApiKey": "sk-old" } },
          "McpServers": { "docs": { "Headers": { "Authorization": "Bearer old" } } }
        }
        """;

    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, Func<NetclawPaths, Task>> Actions = new()
    {
        ["mcp add an existing server"] = paths => Mcp(paths, "add", "--transport", "http", "docs", "https://docs.example.test/v2"),
        ["mcp add a new server"] = paths => Mcp(paths, "add", "--transport", "http", "extra", "https://extra.example.test/mcp"),
        ["mcp enable"] = paths => Mcp(paths, "enable", "docs"),
        ["mcp disable"] = paths => Mcp(paths, "disable", "browser_playwright"),
        ["mcp remove"] = paths => Mcp(paths, "remove", "docs"),
        ["provider add"] = paths => Provider(paths, "add", "second", "ollama", "--endpoint", "http://localhost:11435"),
        ["provider remove"] = paths => Provider(paths, "remove", "spare"),
        ["provider rename"] = paths => Provider(paths, "rename", "spare", "renamed"),
        ["model set"] = async paths => Assert.Equal(0, await ModelCommand.RunAsync(
            ["model", "set", "main", "local", "llama3.2:latest", "--context-window", "8192"], paths, probe: null, output: TextWriter.Null)),
        ["skill source add"] = async paths =>
        {
            // The path is outside the two config folders, so that both runs save the same value.
            var skills = Directory.CreateDirectory(Path.Combine(paths.BasePath, "..", "skills")).FullName;
            Assert.Equal(0, await SkillCommand.RunAsync(
                ["skill", "source", "add", "more", "--path", skills], paths, daemonApi: null, output: TextWriter.Null));
        },
        ["secrets set"] = paths =>
        {
            Assert.Equal(0, SecretsCommand.Run(["secrets", "set", "Slack.BotToken", "xoxb-new"], paths, TextWriter.Null));
            return Task.CompletedTask;
        },
        ["doctor --fix"] = async paths =>
        {
            var service = new DoctorFixService(paths, Path.Combine(paths.BasePath, "unused.service"), systemdEnabled: false);
            await service.ApplyAsync(await service.BuildPlanAsync(Ct), Ct);
        },
        ["init wizard"] = paths =>
        {
            var config = new WizardConfigBuilder(paths)
            {
                Slack = new SlackConfigSection { Enabled = true, AllowedChannelIds = ["C03"] },
                FeatureSelections = new FeatureSelectionsConfigSection { MemoryEnabled = false, WebhooksEnabled = true },
            };
            config.WriteConfigFile();
            var secrets = new WizardSecretsBuilder(paths);
            secrets.AddSection("Slack", new Dictionary<string, object> { ["BotToken"] = "xoxb-new" });
            secrets.WriteSecretsFile();
            return Task.CompletedTask;
        },
        ["channel editor"] = async paths =>
        {
            using var vm = new ChannelsConfigViewModel(paths, new FakeSlackProbe(), new FakeDiscordProbe(), new FakeMattermostProbe());
            Assert.True(await vm.SaveAsync());
        },
        ["browser automation editor"] = paths =>
        {
            using var vm = new BrowserAutomationConfigViewModel(paths, new ReadyBrowserProbe());
            Assert.True(vm.Save());
            return Task.CompletedTask;
        },
        ["telemetry editor"] = paths =>
        {
            using var vm = new TelemetryAlertingConfigViewModel(paths);
            Assert.True(vm.Save());
            return Task.CompletedTask;
        },
        ["webhook editor"] = paths =>
        {
            using var vm = new InboundWebhooksConfigViewModel(paths);
            Assert.True(vm.Save());
            return Task.CompletedTask;
        },
        ["feature editor"] = paths =>
        {
            using var vm = new SecurityAccessViewModel(paths);
            vm.OpenFeatureEditor();
            vm.SelectedFeatureIndex.Value = 0;
            vm.ToggleSelectedFeature();
            return Task.CompletedTask;
        },
    };

    private readonly DisposableTempDir _dir = new();

    public static MatrixTheoryData<string, bool> Cases => new(Actions.Keys, [false, true]);

    public void Dispose() => _dir.Dispose();

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task An_action_gives_the_daemon_the_same_configuration_for_each_spelling(string action, bool nestedKeysOnly)
    {
        var canonical = await RunAsync("canonical", action, static json => json);
        var handWritten = await RunAsync("hand-written", action, json => CamelCaseKeys(json, nestedKeysOnly));

        Assert.Equal(canonical, handWritten);
    }

    [Theory]
    [InlineData("mcp disable")]
    [InlineData("doctor --fix")]
    public async Task A_section_in_two_spellings_is_one_section(string action)
    {
        // An earlier release could write the second spelling beside a hand-written one. The daemon joins them.
        var joined = await RunAsync("joined", action, static json => json);
        var split = await RunAsync("split", action, static json =>
        {
            var root = JsonNode.Parse(json)!.AsObject();
            var servers = root["McpServers"]!.AsObject();
            var docs = servers["docs"]!;
            servers.Remove("docs");
            root["mcpServers"] = new JsonObject { ["docs"] = docs };
            return root.ToJsonString();
        });

        Assert.Equal(joined, split);
    }

    private async Task<string> RunAsync(string folder, string action, Func<string, string> spell)
    {
        var paths = new NetclawPaths(Path.Combine(_dir.Path, folder));
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath, spell(Config), Ct);
        SecretsFileWriter.Write(paths.SecretsPath, spell(Secrets), SecretsProtection.CreateProtector(paths));

        await Actions[action](paths);

        // The build fails when a file has two spellings of one key, as the daemon does.
        var values = new ConfigurationBuilder().AddNetclawDaemonSources(paths).Build().AsEnumerable()
            .Where(static pair => pair.Value is not null)
            .Select(pair => $"{pair.Key.ToLowerInvariant()} = {ConfigFileHelper.DecryptIfEncrypted(paths, pair.Value)}");
        return string.Join('\n', values.Order(StringComparer.Ordinal));
    }

    // Changes the first letter of each setting name. A name such as a channel ID stays as it is.
    private static string CamelCaseKeys(string json, bool nestedKeysOnly)
    {
        return Convert(JsonNode.Parse(json), keepKeys: nestedKeysOnly)!.ToJsonString();

        static JsonNode? Convert(JsonNode? node, bool keepKeys) => node switch
        {
            JsonObject obj => new JsonObject(obj.Select(pair =>
                KeyValuePair.Create(keepKeys ? pair.Key : Spell(pair.Key), Convert(pair.Value, keepKeys: false)))),
            JsonArray array => new JsonArray([.. array.Select(item => Convert(item, keepKeys: false))]),
            _ => node?.DeepClone(),
        };

        static string Spell(string key) => char.IsDigit(key[1]) ? key : char.ToLowerInvariant(key[0]) + key[1..];
    }

    private static async Task Mcp(NetclawPaths paths, params string[] args)
        => Assert.Equal(0, await McpCommand.RunAsync(["mcp", .. args], paths, output: TextWriter.Null));

    private static async Task Provider(NetclawPaths paths, params string[] args)
        => Assert.Equal(0, await ProviderCommand.RunAsync(["provider", .. args], paths, output: TextWriter.Null));

    private sealed class ReadyBrowserProbe : IBrowserAutomationPrerequisiteProbe
    {
        public BrowserAutomationPrerequisiteStatus Detect(BrowserAutomationBackend backend) => new(true, "ok", [], []);
    }
}

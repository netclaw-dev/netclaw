// -----------------------------------------------------------------------
// <copyright file="ConfigKeyCaseTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Netclaw.Actors.Channels;
using Netclaw.Cli.Config;
using Netclaw.Cli.Doctor;
using Netclaw.Cli.Mcp;
using Netclaw.Cli.Model;
using Netclaw.Cli.Provider;
using Netclaw.Cli.Secrets;
using Netclaw.Cli.Tests.Tui.Config;
using Netclaw.Cli.Skills;
using Netclaw.Cli.Tests.Tui;
using Netclaw.Cli.Tui;
using Netclaw.Cli.Tui.Config;
using Netclaw.Cli.Tui.Wizard;
using Netclaw.Configuration;
using Netclaw.Configuration.Secrets;
using Netclaw.Providers.OAuth;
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
            "DefaultChannelId": "C09",
            "ChannelAudiences": { "C01": "Team", "C02": "Public" },
            "MentionRequiredInThreadByChannel": { "C01": true }
          },
          "Providers": {
            "local": { "Type": "ollama", "Endpoint": "http://localhost:11434" },
            "spare": { "Type": "openai-compatible", "Endpoint": "http://localhost:8000", "AuthMethod": "ApiKey" },
            "copilot": { "Type": "github-copilot", "OAuthTokenExpiry": "2027-01-01T00:00:00+00:00" }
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
          "Notifications": { "Enabled": true, "Webhooks": {
            "ops": { "Url": "https://hooks.slack.com/services/T/B/X", "Format": "Generic" },
            "audit": { "Url": "https://hooks.example.test/a", "Headers": { "X-Token": "t1" } }
          } },
          "Memory": { "Enabled": true },
          "Tools": { "AudienceProfiles": { "Team": { "McpServersMode": "Allowlist", "AllowedMcpServers": [ "docs" ] } } }
        }
        """;

    private const string Secrets = """
        {
          "configVersion": 1,
          "Slack": { "BotToken": "xoxb-old", "AppToken": "xapp-old" },
          "Providers": { "spare": { "ApiKey": "sk-old" }, "copilot": { "OAuthAccessToken": "token-old", "OAuthRefreshToken": "refresh-old" } },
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
        ["provider token refresh"] = paths =>
        {
            OAuthTokenPersistence.PersistTokens(paths, "copilot",
                new OAuthDeviceFlowResult(new SensitiveString("token-new"), RefreshToken: null, ExpiresAt: null), SecretsProtection.CreateProtector(paths));
            Assert.Equal("refresh-old", OAuthTokenPersistence.LoadTokens(paths, "copilot")?.RefreshToken?.Value);
            return Task.CompletedTask;
        },
        ["provider editor replaces the key"] = paths => FixProviderCredentials(paths, OptionalApiKeyUpdate.Replace),
        ["provider editor removes the key"] = paths => FixProviderCredentials(paths, OptionalApiKeyUpdate.Remove),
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
            await service.ApplyAsync(await service.BuildPlanAsync(), Ct);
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
            vm.OpenAdapterManagement(ChannelType.Slack);
            vm.BeginAddChannel();
            vm.AddChannelInput = "C222";
            await vm.AddChannelFromInputAsync();
            vm.BeginAllowedUsers();
            vm.AllowedUsersInput += ", U222";
            vm.ApplyAllowedUsers();
            Assert.Equal(ConfigStatusTone.Success, vm.Status.Value.Tone);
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
    [InlineData("mcp disable", "McpServers", "docs")]
    [InlineData("doctor --fix", "McpServers", "docs")]
    [InlineData("doctor --fix", "Notifications", "Webhooks")]
    [InlineData("doctor --fix", "Providers", "copilot")]
    public async Task A_section_in_two_spellings_is_one_section(string action, string section, string entry)
    {
        // An earlier release could write the second spelling beside a hand-written one. The daemon joins them.
        var joined = await RunAsync("joined", action, static json => json);
        var split = await RunAsync("split", action, json =>
        {
            var root = JsonNode.Parse(json)!.AsObject();
            if (root[section] is not JsonObject values || values[entry] is not { } moved)
                return json;
            values.Remove(entry);
            root[char.ToLowerInvariant(section[0]) + section[1..]] = new JsonObject { [entry] = moved };
            return root.ToJsonString();
        });

        Assert.Equal(joined, split);
    }

    [Theory]
    [InlineData("""{ "ConfigVersion": 1, "memory": { "enabled": true } }""")]
    [InlineData("""{ "configVersion": 1, "Slack": null, "slack": { "enabled": false } }""")]
    [InlineData("""{ "configVersion": 1, "Models": { "definitions": { "main": { "provider": "local", "modelId": "m1" } }, "roles": { "main": "main" } } }""")]
    [InlineData("""{ "configVersion": 1, "models": { "main": { "provider": "local", "modelId": "m1" } } }""")]
    public async Task Doctor_fix_gives_a_file_that_the_daemon_loads_and_the_schema_accepts(string json)
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath, json, Ct);

        await Actions["doctor --fix"](paths);

        new ConfigurationBuilder().AddNetclawDaemonSources(paths).Build();
        var check = await new ConfigSchemaDoctorCheck(paths).RunAsync(Ct);
        Assert.Equal((DoctorSeverity.Pass, ""), (check.Severity, check.Severity is DoctorSeverity.Pass ? "" : check.Message));
        var saved = ConfigJson.Parse(await File.ReadAllTextAsync(paths.NetclawConfigPath, Ct));
        if (json.Contains("odels", StringComparison.Ordinal))
            Assert.Equal("m1", (string?)saved["Models"]!["Definitions"]!.AsObject().Single().Value!["ModelId"]);
    }

    // The schema does not know these forms of a list, but the daemon reads them. An empty user list admits
    // everyone, and an empty channel list admits no channel.
    [Theory]
    [InlineData(""" "AllowedUserIds:0": "U1", "AllowedChannelIds:0": "C1", "AllowedChannelIds:2": "C2" """)]
    [InlineData(""" "AllowedUserIds": { "0": "U1" }, "AllowedChannelIds": { "0": "C1", "1": "C2" } """)]
    [InlineData(""" "AllowedUserIds": [ "U1" ], "AllowedUserIds:1": "U2", "allowedChannelIds:1": "C1" """)]
    public async Task Doctor_fix_keeps_a_list_in_each_form_that_the_daemon_reads(string lists)
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath, $$"""{ "Unknown": 1, "Slack": { "Enabled": true, "Unknown": 1, {{lists}} } }""", Ct);
        var before = DaemonChannelAccess.Load(paths).Slack;

        await Actions["doctor --fix"](paths);

        var after = DaemonChannelAccess.Load(paths).Slack;
        Assert.DoesNotContain("Unknown", ConfigJson.Parse(await File.ReadAllTextAsync(paths.NetclawConfigPath, Ct))["Slack"]!.AsObject());
        Assert.Equal(before.AllowedUserIds, after.AllowedUserIds);
        Assert.Equal(before.AllowedChannelIds, after.AllowedChannelIds);
        Assert.NotEmpty(after.AllowedUserIds);
        Assert.NotEmpty(after.AllowedChannelIds);
    }

    // The schema sees "docs:Headers" as a server with an unknown setting "X-A".
    [Fact]
    public async Task Doctor_fix_keeps_a_value_below_a_key_with_a_colon()
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath, """
            { "Slack": { "Unknown": 1 }, "McpServers": { "docs": { "Transport": "http", "Url": "https://docs.example.test/mcp" }, "docs:Headers": { "X-A": "1" } } }
            """, Ct);

        await Actions["doctor --fix"](paths);

        var config = new ConfigurationBuilder().AddNetclawDaemonSources(paths).Build();
        Assert.Null(config["Slack:Unknown"]);
        Assert.Equal("1", config["McpServers:docs:Headers:X-A"]);
    }

    [Fact]
    public async Task Doctor_fix_adds_no_default_endpoint_beside_one_with_a_colon()
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath, """
            { "Slack": { "Unknown": 1 }, "Telemetry": { "Enabled": true, "Otlp:Endpoint": "http://10.0.0.5:4317" } }
            """, Ct);

        await Actions["doctor --fix"](paths);

        var config = new ConfigurationBuilder().AddNetclawDaemonSources(paths).Build();
        Assert.Null(config["Slack:Unknown"]);
        Assert.Equal("http://10.0.0.5:4317", config["Telemetry:Otlp:Endpoint"]);
    }

    // The daemon would not start with the setting in both forms.
    [Fact]
    public async Task A_command_does_not_write_a_setting_beside_the_same_setting_in_colon_form()
    {
        const string original = """{ "configVersion": 1, "McpServers": { "docs": { "Command": "npx" } }, "McpServers:docs:Enabled": true }""";
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath, original, Ct);

        var error = await Assert.ThrowsAnyAsync<IOException>(() => McpCommand.RunAsync(["mcp", "disable", "docs"], paths, output: TextWriter.Null));

        Assert.True(CliConfigPreflight.TryDescribeLoadFailure(error, paths, out var message));
        Assert.Contains("McpServers:docs:Enabled", message, StringComparison.Ordinal);
        Assert.Equal(original, await File.ReadAllTextAsync(paths.NetclawConfigPath, Ct));
    }

    // The name of a tool, a variable, or a header can have a colon. It is not a nested setting.
    [Fact]
    public async Task A_command_keeps_a_name_with_a_colon()
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath, """
            { "configVersion": 1, "McpServers": { "docs": { "Command": "npx" } },
              "Tools": { "AudienceProfiles": { "Team": { "ApprovalPolicy": { "ToolOverrides": { "file_write": "Deny", "file_write:control-plane": "Approval" } } } } } }
            """, Ct);

        Assert.Equal(0, await McpCommand.RunAsync(["mcp", "add", "--env", "Logging:Level=x", "n1", "npx"], paths, output: TextWriter.Null));
        Assert.Equal(0, await McpCommand.RunAsync(["mcp", "remove", "docs"], paths, output: TextWriter.Null));
        Assert.Equal(1, await McpCommand.RunAsync(["mcp", "add", "n1:work", "npx"], paths, output: TextWriter.Null));

        var variables = ConfigJson.Parse(await File.ReadAllTextAsync(paths.SecretsPath, Ct))["McpServers"]!["n1"]!["EnvironmentVariables"]!;
        Assert.Equal(["Logging:Level"], variables.AsObject().Select(static entry => entry.Key));
        // The daemon does not give this variable to the server, so the commands do not show it.
        Assert.DoesNotContain(McpCommand.LoadMcpServers(paths)["n1"].EnvironmentVariables ?? [], static pair => pair.Value is null);
        Assert.Equal(0, await McpCommand.RunAsync(["mcp", "get", "n1"], paths, output: TextWriter.Null));
        var overrides = ConfigJson.Parse(await File.ReadAllTextAsync(paths.NetclawConfigPath, Ct))["Tools"]!["AudienceProfiles"]!["Team"]!["ApprovalPolicy"]!["ToolOverrides"]!;
        Assert.Equal(["file_write", "file_write:control-plane"], overrides.AsObject().Select(static entry => entry.Key));
    }

    // The daemon does not start with this value, whatever the letter case of its section is.
    [Theory]
    [InlineData("Daemon")]
    [InlineData("daemon")]
    public async Task Schema_check_reads_a_section_in_any_letter_case(string section)
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath, $$"""{ "configVersion": 1, "{{section}}": { "ExposureMode": "nonsense" } }""", Ct);

        var check = await new ConfigSchemaDoctorCheck(paths).RunAsync(Ct);

        Assert.Equal(DoctorSeverity.Error, check.Severity);
        Assert.Contains("ExposureMode", check.Message, StringComparison.Ordinal);
    }

    // The new text comes from the text that the plan read. A write would undo the edit of the other process.
    [Fact]
    public async Task Doctor_fix_refuses_a_file_that_changed_after_the_check()
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath, """{ "Slack": { "Enabled": true, "AllowedChannelIds": [ "C1", "C2" ] } }""", Ct);
        var service = new DoctorFixService(paths, Path.Combine(paths.BasePath, "unused.service"), systemdEnabled: false);
        var plan = await service.BuildPlanAsync();
        Assert.True(plan.HasChanges);
        const string changed = """{ "Slack": { "Enabled": true, "AllowedChannelIds": [ "C1" ] } }""";
        await File.WriteAllTextAsync(paths.NetclawConfigPath, changed, Ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyAsync(plan, Ct));

        Assert.Equal(changed, await File.ReadAllTextAsync(paths.NetclawConfigPath, Ct));
        Assert.Equal([paths.NetclawConfigPath], Directory.GetFiles(Path.GetDirectoryName(paths.NetclawConfigPath)!, "netclaw.json*"));
    }

    // The daemon reads the header as the text "42".
    [Fact]
    public async Task Doctor_fix_moves_a_webhook_header_that_is_a_number()
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """{ "configVersion": 1, "Notifications": { "Webhooks": { "ops": { "Url": "https://hook.example.test/x", "Headers": { "X-Tenant": 42 } } } } }""", Ct);

        await Actions["doctor --fix"](paths);

        var header = new ConfigurationBuilder().AddNetclawDaemonSources(paths).Build()["Notifications:Webhooks:ops:Headers:X-Tenant"];
        Assert.Equal("42", ConfigFileHelper.DecryptIfEncrypted(paths, header));
    }

    [Theory]
    [InlineData("--env", "Path=a", "PATH=b")]
    [InlineData("--header", "X-Key: a", "x-key: b")]
    public async Task Mcp_add_refuses_two_names_that_the_daemon_reads_as_one(string option, string first, string second)
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath, Config, Ct);
        using var output = new StringWriter();

        var exitCode = await McpCommand.RunAsync(["mcp", "add", option, first, option, second, "extra", "npx"], paths, output: output);

        Assert.Equal(1, exitCode);
        Assert.Contains("differ only in letter case", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(Config, await File.ReadAllTextAsync(paths.NetclawConfigPath, Ct));
        Assert.False(File.Exists(paths.SecretsPath));
    }

    [Fact]
    public async Task A_section_beside_a_plain_value_is_reported_and_not_changed()
    {
        const string json = """{ "configVersion": 1, "mcpServers": "none", "McpServers": { "docs": { "Url": "https://docs.example.test/mcp" } } }""";
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath, json, Ct);

        var error = await Assert.ThrowsAnyAsync<JsonException>(() => Mcp(paths, "disable", "docs"));

        Assert.True(CliConfigPreflight.TryDescribeLoadFailure(error, paths, out var message));
        Assert.Equal("Couldn't read netclaw.json: A duplicate key 'McpServers' was found.", message);
        Assert.Equal(json, await File.ReadAllTextAsync(paths.NetclawConfigPath, Ct));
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

    private static async Task FixProviderCredentials(NetclawPaths paths, OptionalApiKeyUpdate update)
    {
        using var vm = new ProviderManagerViewModel(paths, ProviderCommand.CreateDefaultRegistry(), new FakeProviderProbe());
        vm.RefreshDisplayProviders();
        await vm.ProbeAllConfiguredAsync();
        vm.StartFixCredentials(vm.DisplayProviders.Single(static provider => provider.ConfiguredName == "spare"));
        vm.FixEndpoint = "https://new.example.test/v1";
        vm.AdvanceToFixOptionalApiKeyUpdate();
        vm.SelectFixOptionalApiKeyUpdate(update);
        if (update is OptionalApiKeyUpdate.Replace)
        {
            vm.FixApiKey = "sk-new";
            vm.SubmitFixCredentials();
        }

        await vm.ProbeCompletion!.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await vm.EagerProbeCompletion!.WaitAsync(TimeSpan.FromSeconds(5), Ct);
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

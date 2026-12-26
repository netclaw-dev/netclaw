// -----------------------------------------------------------------------
// <copyright file="ConfigColonKeyTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Netclaw.Cli.Config;
using Netclaw.Cli.Daemon;
using Netclaw.Cli.Doctor;
using Netclaw.Cli.Mcp;
using Netclaw.Cli.Model;
using Netclaw.Cli.Provider;
using Netclaw.Cli.Secrets;
using Netclaw.Cli.Tui.Config;
using Netclaw.Cli.Tui.Sections;
using Netclaw.Configuration;
using Netclaw.Configuration.Secrets;
using Netclaw.Providers.OAuth;
using Netclaw.Tests.Utilities;
using Netclaw.Tools;
using Xunit;

namespace Netclaw.Cli.Tests.Config;

/// <summary>
/// The daemon reads <c>"AllowedUserIds:0"</c> as an item of the list <c>AllowedUserIds</c>. An edit of the nested
/// list does not change it. These tests make sure that no command says "saved" when the daemon keeps the old value.
/// </summary>
public sealed class ConfigColonKeyTests : IDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private readonly DisposableTempDir _dir = new();
    private readonly NetclawPaths _paths;

    public ConfigColonKeyTests()
    {
        _paths = new NetclawPaths(_dir.Path);
        _paths.EnsureDirectoriesExist();
    }

    public void Dispose() => _dir.Dispose();

    // Each file gives the Team audience the tool "delete" of the server "github".
    public static TheoryData<string> GrantFiles() => new(
        """ { "Tools": { "AudienceProfiles": { "Team": { "AllowedMcpServers": ["github"], "McpServerToolGrants": { "github": ["read"], "GitHub:1": "delete" } } } } } """,
        """ { "Tools": { "AudienceProfiles": { "Team": { "AllowedMcpServers": ["github"], "McpServerToolGrants:github": ["read", "delete"] } } } } """,
        """ { "Tools:AudienceProfiles:Team": { "AllowedMcpServers": ["github"], "McpServerToolGrants": { "github": ["read", "delete"] } } } """);

    [Theory]
    [MemberData(nameof(GrantFiles))]
    public async Task Revoke_does_not_say_saved_when_the_daemon_keeps_the_grant(string config)
        => await RefusedAsync(config, () => McpCommand.RunAsync(
            ["mcp", "tools", "github", "--revoke", "delete", "--audience", "team"], _paths, DaemonWithTools("github", "read", "delete"), TextWriter.Null));

    [Theory]
    [MemberData(nameof(GrantFiles))]
    public async Task Snapshot_does_not_say_saved_when_the_daemon_keeps_another_grant(string config)
        => await RefusedAsync(config, () => McpCommand.RunAsync(
            ["mcp", "tools", "github", "--snapshot", "--audience", "team"], _paths, DaemonWithTools("github", "read"), TextWriter.Null));

    [Theory]
    [MemberData(nameof(GrantFiles))]
    public async Task Mcp_add_does_not_say_no_tools_when_the_daemon_has_a_grant(string config)
        => await RefusedAsync(config, () => McpCommand.RunAsync(["mcp", "add", "github", "npx"], _paths, output: TextWriter.Null));

    [Theory]
    [InlineData(""" "AllowedMcpServers": ["docs"], "AllowedMcpServers:1": "github" """)]
    [InlineData(""" "AllowedMcpServers:0": "github" """)]
    public void Permission_screen_does_not_say_saved_when_the_daemon_keeps_the_server(string team)
    {
        var config = $$"""{ "configVersion": 1, "Tools": { "AudienceProfiles": { "Team": { "McpServersMode": "Allowlist", {{team}} } } } }""";
        File.WriteAllText(_paths.NetclawConfigPath, config);
        var vm = new McpToolPermissionsViewModel(_paths, DaemonWithTools("github", "read"), navigationState: null);
        vm.InitializeForTests(new McpServerName("github"), ["read"]);
        vm.SetSelectedAudienceForTests(TrustAudience.Team);
        vm.ToggleServerAccess();

        Assert.False(vm.Save());

        Assert.Contains("AllowedMcpServers:", vm.StatusMessage.Value, StringComparison.Ordinal);
        Assert.Equal(config, File.ReadAllText(_paths.NetclawConfigPath));
    }

    [Theory]
    [InlineData(""" "Slack": { "Enabled": true, "AllowedUserIds": ["U1"], "AllowedUserIds:1": "U2" } """, "Slack.AllowedUserIds")]
    [InlineData(""" "Slack:ChannelAudiences": { "C1": "personal" }, "Slack": { "Enabled": true } """, "Slack.ChannelAudiences.C1")]
    [InlineData(""" "Slack": { "ChannelAudiences:C1": "personal" } """, "Slack.ChannelAudiences")]
    public void Config_screen_does_not_delete_half_of_a_setting(string setting, string path)
    {
        var config = $$"""{ "configVersion": 1, {{setting}} }""";
        File.WriteAllText(_paths.NetclawConfigPath, config);
        var session = new ConfigEditorSession(_paths);

        Assert.Throws<ConfigWriteRefusedException>(() => session.Apply(new SectionContribution(
            FieldActions: [new SectionFieldAction(path, SectionFieldActionKind.Delete)])));
    }

    // A key with a colon of another setting is no reason to refuse.
    [Fact]
    public void Config_screen_saves_beside_another_setting_in_colon_form()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """{ "configVersion": 1, "Slack": { "AllowedUserIds:0": "U1", "ChannelAudiences:C1": "public" }, "Slack:Enabled": true }""");
        var session = new ConfigEditorSession(_paths);

        session.Apply(new SectionContribution(FieldActions:
        [
            new SectionFieldAction("Slack.AllowedChannelIds", SectionFieldActionKind.Set, new[] { "C1" }),
            new SectionFieldAction("Slack.ChannelAudiences.C2", SectionFieldActionKind.Set, "team"),
        ]));
        session.Save();

        var saved = Daemon();
        Assert.Equal(("C1", "U1", "public", "team"), (saved["Slack:AllowedChannelIds:0"], saved["Slack:AllowedUserIds:0"], saved["Slack:ChannelAudiences:C1"], saved["Slack:ChannelAudiences:C2"]));
    }

    [Fact]
    public async Task Snapshot_keeps_the_grants_of_the_other_servers()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """
            { "configVersion": 1, "Tools": { "AudienceProfiles": { "Team": { "AllowedMcpServers": ["github", "docs"], "McpServerToolGrants": { "docs": ["read"] } } } } }
            """);

        Assert.Equal(0, await McpCommand.RunAsync(
            ["mcp", "tools", "github", "--snapshot", "--audience", "team"], _paths, DaemonWithTools("github", "list"), TextWriter.Null));

        var grants = ConfigFileHelper.LoadToolConfig(_paths).AudienceProfiles.Team.McpServerToolGrants!;
        Assert.Equal(["read"], grants["docs"]);
        Assert.Equal(["list"], grants["github"]);
    }

    // One fix that the daemon could not load must not block the others.
    [Theory]
    [InlineData(""" "Notifications": { "Webhooks": { "ops": { "Url": "https://hooks.slack.com/services/T/B/X" }, "ops:Format": "Generic" } } """, "webhook format")]
    [InlineData(""" "Telemetry": { "Enabled": true, "Otlp:Endpoint": "" } """, "telemetry endpoint")]
    [InlineData(""" "Models": { "Main": { "Provider": "p", "ModelId": "m" }, "Main:ContextWindow": 4096 } """, "named model definitions")]
    [InlineData(""" "Models": { "Main": { "Provider": "p", "ModelId": "m" } }, "Models:Main:ContextWindow": 4096 """, "named model definitions")]
    [InlineData(""" "Models": { "Main": { "Provider": "p", "ModelId": "m" }, "Fallback": { "Provider": "p" }, "Fallback:ModelId": "m2" } """, "named model definitions")]
    [InlineData(""" "Notifications": { "Webhooks": [ { "Name": "ops", "Url": "https://h.example.test/a" } ], "Webhooks:0:Headers:Authorization": "t" } """, "move notification webhook")]
    public async Task Doctor_fix_leaves_out_one_fix_and_applies_the_others(string setting, string leftOut)
    {
        File.WriteAllText(_paths.NetclawConfigPath, $$"""{ "configVersion": 1, "Slack": { "Unknown": 1 }, {{setting}} }""");
        var before = Daemon();

        var plan = await FixAsync();

        Assert.Contains(plan.NotApplied, reason => reason.StartsWith(leftOut, StringComparison.Ordinal));
        var after = Daemon();
        Assert.Null(after["Slack:Unknown"]);
        foreach (var (key, value) in before.AsEnumerable().Where(static pair => pair.Key.StartsWith("Models", StringComparison.Ordinal) || pair.Key.StartsWith("Notifications", StringComparison.Ordinal)))
            Assert.Equal(value, after[key]);
    }

    // The schema lists "personal" first, and the C# enum has Public as 0.
    [Fact]
    public async Task Doctor_fix_does_not_change_the_number_of_a_channel_audience_to_a_name()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """{ "configVersion": 1, "Slack": { "Unknown": 1, "AllowedChannelIds": ["C1"], "ChannelAudiences": { "C1": 0 } } }""");

        await FixAsync();

        Assert.Equal("0", Daemon()["Slack:ChannelAudiences:C1"]);
        Assert.Null(Daemon()["Slack:Unknown"]);
    }

    [Fact]
    public async Task Doctor_fix_accepts_a_webhook_format_that_is_a_number()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """
            { "configVersion": 1, "Slack": { "Unknown": 1 }, "Notifications": { "Webhooks": { "ops": { "Url": "https://hooks.slack.com/services/T/B/X", "Format": 1 } } } }
            """);

        await FixAsync();

        Assert.Null(Daemon()["Slack:Unknown"]);
    }

    // The daemon reads the item 0 of the list, and both keys set its header.
    [Fact]
    public void New_secret_replaces_the_same_secret_in_colon_form_below_a_list()
    {
        var root = ConfigJson.Parse("""{ "Webhooks": [ { "Url": "u", "Headers:Authorization": "old" }, { "Url": "v" } ] }""");

        SecretsJsonUpdater.UpsertNode(root, ["Webhooks", "0", "Headers", "Authorization"], JsonValue.Create("new"));

        var loaded = ConfigJson.Load(root.ToJsonString());
        Assert.Equal(("new", "u", "v"), (loaded["Webhooks:0:Headers:Authorization"], loaded["Webhooks:0:Url"], loaded["Webhooks:1:Url"]));
    }

    [Fact]
    public void Merged_secrets_keep_the_items_of_a_list()
    {
        var root = ConfigJson.Parse("""{ "Webhooks": [ { "Url": "u" }, { "Url": "v" } ] }""");

        SecretsJsonUpdater.MergeObject(root, ["Webhooks"], new JsonObject { ["ops"] = new JsonObject { ["Url"] = "w" } });

        var loaded = ConfigJson.Load(root.ToJsonString());
        Assert.Equal(("u", "v", "w"), (loaded["Webhooks:0:Url"], loaded["Webhooks:1:Url"], loaded["Webhooks:ops:Url"]));
    }

    // Up to 0.21, `netclaw secrets set Providers.my.ApiKey` wrote the key "Providers:my:ApiKey".
    public static TheoryData<string> OldProviderSecrets() => new(
        """{ "Providers:my:ApiKey": "old-key" }""",
        """{ "Providers": { "my:ApiKey": "old-key" } }""",
        """{ "providers:My": { "apiKey": "old-key" } }""");

    [Theory]
    [MemberData(nameof(OldProviderSecrets))]
    public async Task Provider_add_replaces_a_key_in_the_old_form(string secrets)
    {
        WriteProvider(secrets);

        Assert.Equal(0, await ProviderCommand.RunAsync(
            ["provider", "add", "my", "openai-compatible", "--endpoint", "http://127.0.0.1:2/v1", "--api-key", "new-key"], _paths, output: TextWriter.Null));

        Assert.Equal(("new-key", "http://127.0.0.1:2/v1"), (Secret("Providers:my:ApiKey"), Daemon()["Providers:my:Endpoint"]));
    }

    [Theory]
    [MemberData(nameof(OldProviderSecrets))]
    public void Provider_rename_moves_a_key_in_the_old_form(string secrets)
    {
        WriteProvider(secrets);

        Assert.True(ProviderRenamer.Rename(_paths, "my", "work").Success);

        Assert.Equal(("old-key", null), (Secret("Providers:work:ApiKey"), Secret("Providers:my:ApiKey")));
    }

    // Without the refusal, the provider "work" would get the key of a removed provider "my".
    [Theory]
    [MemberData(nameof(OldProviderSecrets))]
    public void Provider_rename_does_not_take_the_name_of_a_key_in_the_old_form(string secrets)
    {
        WriteProvider(secrets, name: "work");
        var before = File.ReadAllText(_paths.NetclawConfigPath);

        Assert.Contains("already exists in secrets", ProviderRenamer.Rename(_paths, "work", "my").ErrorMessage);

        Assert.Equal(before, File.ReadAllText(_paths.NetclawConfigPath));
        Assert.Equal(secrets, File.ReadAllText(_paths.SecretsPath));
    }

    [Theory]
    [MemberData(nameof(OldProviderSecrets))]
    public async Task Provider_remove_deletes_a_key_in_the_old_form(string secrets)
    {
        WriteProvider(secrets);

        Assert.Equal(0, await ProviderCommand.RunAsync(["provider", "remove", "my"], _paths, output: TextWriter.Null));

        Assert.Empty(Daemon().GetSection("Providers").GetChildren());
    }

    [Theory]
    [MemberData(nameof(OldProviderSecrets))]
    public void Token_refresh_replaces_a_key_in_the_old_form(string secrets)
    {
        WriteProvider(secrets);

        OAuthTokenPersistence.PersistTokens(_paths, "my", new OAuthDeviceFlowResult(new SensitiveString("access"), null, null, null), SecretsProtection.CreateProtector(_paths));

        Assert.Equal(("access", null), (Secret("Providers:my:OAuthAccessToken"), Secret("Providers:my:ApiKey")));
    }

    // The tokens of the MCP servers are read by exact name, and a name can be an address.
    [Fact]
    public void Secrets_with_names_of_their_own_keep_a_colon()
    {
        const string token = """{"https://mcp.example.test:8080":{"AccessToken":"t"}}""";
        var root = ConfigJson.ParseSecrets("""{ "Providers:my:ApiKey": "k", "McpOAuthTokens": """ + token + """, "Slack:BotToken": "b" }""");

        Assert.Equal("""{"Providers":{"my":{"ApiKey":"k"}},"McpOAuthTokens":""" + token + ""","Slack:BotToken":"b"}""", root.ToJsonString());
    }

    // The daemon does not load this file, so the caller must see both values.
    [Fact]
    public void Secrets_with_one_setting_in_both_forms_stay_as_they_are()
    {
        const string secrets = """{"Providers":{"my":{"ApiKey":"a"}},"Providers:my:ApiKey":"b"}""";

        Assert.Equal(secrets, ConfigJson.ParseSecrets(secrets).ToJsonString());
    }

    [Theory]
    [InlineData("""{ "Notifications:Webhooks:ops:Url": "https://s.example.test/a" }""")]
    [InlineData("""{ "Notifications": { "Webhooks": { "ops:Url": "https://s.example.test/a" } } }""")]
    public void Webhook_screen_removes_an_address_in_the_old_form(string secrets)
    {
        File.WriteAllText(_paths.NetclawConfigPath, """{ "configVersion": 1, "Notifications": { "Webhooks": { "ops": { "Format": "Generic" } } } }""");
        File.WriteAllText(_paths.SecretsPath, secrets);
        using var vm = new TelemetryAlertingConfigViewModel(_paths);
        vm.SelectedRow.Value = vm.AddRowIndex - 1;

        vm.RemoveSelectedWebhook();

        Assert.Empty(Daemon().GetSection("Notifications:Webhooks").GetChildren());
    }

    // The tool "delete" keeps the value of the key with a colon, whatever the command writes beside it.
    [Fact]
    public async Task Tool_override_in_colon_form_is_not_reported_as_changed()
        => await RefusedAsync(
            """{ "Tools": { "AudienceProfiles": { "Team": { "McpServersMode": "All", "ApprovalPolicy": { "ToolOverrides:github/delete": "Deny" } } } } }""",
            () => McpCommand.RunAsync(["mcp", "tools", "github", "--grant", "delete", "--audience", "team"], _paths, DaemonWithTools("github", "delete"), TextWriter.Null));

    [Theory]
    [InlineData(""" "ToolOverrides:github/delete": "Auto" """, false)]
    [InlineData(""" "McpServerDefaults:github": "Auto" """, true)]
    public void Permission_screen_does_not_say_saved_when_the_daemon_keeps_the_approval(string policy, bool server)
    {
        var config = $$"""{ "configVersion": 1, "Tools": { "AudienceProfiles": { "Team": { "McpServersMode": "All", "ApprovalPolicy": { {{policy}} } } } } }""";
        File.WriteAllText(_paths.NetclawConfigPath, config);
        var vm = new McpToolPermissionsViewModel(_paths, DaemonWithTools("github", "delete"), navigationState: null);
        vm.InitializeForTests(new McpServerName("github"), ["delete"]);
        vm.SetSelectedAudienceForTests(TrustAudience.Team);
        if (server)
            vm.CycleServerDefault();
        else
            vm.CycleToolOverride(new ToolName("delete"));

        Assert.False(vm.Save());

        Assert.Contains("nested form", vm.StatusMessage.Value, StringComparison.Ordinal);
        Assert.Equal(config, File.ReadAllText(_paths.NetclawConfigPath));
    }

    [Fact]
    public async Task Doctor_fix_moves_a_date_beside_tokens_in_the_old_form()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """{ "configVersion": 1, "Providers": { "copilot": { "Type": "github-copilot", "OAuthTokenExpiry": "2026-06-01T01:00:00+00:00" } } }""");
        File.WriteAllText(_paths.SecretsPath, """{ "Providers:copilot:OAuthAccessToken": "a" }""");

        await FixAsync();

        Assert.DoesNotContain("Expiry", File.ReadAllText(_paths.NetclawConfigPath), StringComparison.Ordinal);
        Assert.StartsWith("2026-06-01T01:00:00", Daemon()["Providers:copilot:OAuthTokenExpiry"], StringComparison.Ordinal);
    }

    // The daemon loads the webhook list together with the key "Notifications:Webhooks:0:...".
    [Fact]
    public void Section_that_stays_in_colon_form_does_not_stop_the_others()
    {
        WriteProvider("""{ "Providers:my:ApiKey": "old-key", "Notifications": { "Webhooks": [{ "Url": "https://s.example.test/a" }] }, "Notifications:Webhooks:0:Headers:Authorization": "t" }""");

        Assert.True(ProviderRenamer.Rename(_paths, "my", "work").Success);

        Assert.Equal(("old-key", "t"), (Secret("Providers:work:ApiKey"), Secret("Notifications:Webhooks:0:Headers:Authorization")));
    }

    // The daemon reads "lab:a100" as the setting "a100" of the provider "lab".
    [Fact]
    public async Task Provider_name_with_a_colon_is_refused_and_can_be_replaced()
    {
        const string secrets = """{ "Providers": { "lab:a100": { "ApiKey": "old-key" } } }""";
        WriteProvider(secrets, name: "lab:a100");
        var before = File.ReadAllText(_paths.NetclawConfigPath);

        await Assert.ThrowsAsync<ConfigWriteRefusedException>(() => ProviderCommand.RunAsync(
            ["provider", "add", "lab:b200", "openai-compatible", "--endpoint", "http://127.0.0.1:2/v1", "--api-key", "k"], _paths, output: TextWriter.Null));
        Assert.Contains("has a colon", ProviderRenamer.Rename(_paths, "lab:a100", "lab:b200").ErrorMessage);
        Assert.Equal((before, secrets), (File.ReadAllText(_paths.NetclawConfigPath), File.ReadAllText(_paths.SecretsPath)));

        Assert.True(ProviderRenamer.Rename(_paths, "lab:a100", "my").Success);
        Assert.Equal("old-key", Secret("Providers:my:ApiKey"));
    }

    [Fact]
    public async Task Provider_with_a_secret_that_cannot_move_is_not_changed()
    {
        const string secrets = """{ "Providers": { "my:VendorOptions": { "Token": "t" } } }""";
        WriteProvider(secrets);
        var before = File.ReadAllText(_paths.NetclawConfigPath);

        await Assert.ThrowsAsync<ConfigWriteRefusedException>(() => ProviderCommand.RunAsync(["provider", "remove", "my"], _paths, output: TextWriter.Null));
        await Assert.ThrowsAsync<ConfigWriteRefusedException>(() => ProviderCommand.RunAsync(
            ["provider", "add", "my", "openai-compatible", "--endpoint", "http://127.0.0.1:2/v1", "--api-key", "k"], _paths, output: TextWriter.Null));
        Assert.Contains("secrets.json has the key", ProviderRenamer.Rename(_paths, "my", "work").ErrorMessage);

        Assert.Equal((before, secrets), (File.ReadAllText(_paths.NetclawConfigPath), File.ReadAllText(_paths.SecretsPath)));
    }

    [Theory]
    [InlineData(""" "Models": { "Main:Provider": "my", "Main:ModelId": "q" } """)]
    [InlineData(""" "Models": { "Definitions:m:Provider": "my", "Definitions:m:ModelId": "q", "Roles:Main": "m" } """)]
    [InlineData(""" "Models:Main:Provider": "my", "Models:Main:ModelId": "q" """)]
    public void Provider_rename_does_not_leave_a_model_on_the_old_name(string models)
    {
        var config = $$"""{ "configVersion": 1, "Providers": { "my": { "Type": "ollama" } }, {{models}} }""";
        File.WriteAllText(_paths.NetclawConfigPath, config);

        Assert.Contains("nested form", ProviderRenamer.Rename(_paths, "my", "work").ErrorMessage);

        Assert.Equal(config, File.ReadAllText(_paths.NetclawConfigPath));
    }

    // The change to named models reads only the nested roles. A role in colon form would be lost.
    [Theory]
    [InlineData(""" "Models": { "Main:Provider": "my", "Main:ModelId": "q", "Fallback": { "Provider": "my", "ModelId": "f" } } """, "clear", "fallback")]
    [InlineData(""" "Models": { "Main:Provider": "my", "Main:ModelId": "q" } """, "set", "fallback", "my", "x")]
    [InlineData(""" "Models": { "Main:Provider": "my", "Main:ModelId": "q", "Fallback:Provider": "my", "Fallback:ModelId": "f" } """, "set", "main", "my", "x")]
    [InlineData(""" "Models:Main:Provider": "my", "Models:Main:ModelId": "q" """, "set", "main", "my", "x")]
    public async Task Model_command_does_not_drop_a_role_in_colon_form(string models, params string[] command)
        => await RefusedAsync(
            $$"""{ "configVersion": 1, "Providers": { "my": { "Type": "ollama", "Endpoint": "http://127.0.0.1:1" } }, {{models}} }""",
            () => ModelCommand.RunAsync(["model", .. command], _paths, output: TextWriter.Null));

    // The daemon splits "github/repo:delete" at the colon, so the tool would keep the mode of the server.
    [Fact]
    public async Task Override_of_a_tool_with_a_colon_is_refused()
    {
        const string config = """{ "configVersion": 1, "Tools": { "AudienceProfiles": { "Team": { "McpServersMode": "All" } } } }""";
        File.WriteAllText(_paths.NetclawConfigPath, config);
        var daemon = DaemonWithTools("github", "repo:delete");
        var vm = new McpToolPermissionsViewModel(_paths, daemon, navigationState: null);
        vm.InitializeForTests(new McpServerName("github"), ["repo:delete"]);
        vm.SetSelectedAudienceForTests(TrustAudience.Team);
        vm.CycleToolOverride(new ToolName("repo:delete"));

        Assert.False(vm.Save());
        Assert.Contains("has a colon", vm.StatusMessage.Value, StringComparison.Ordinal);
        var error = await Assert.ThrowsAsync<ConfigWriteRefusedException>(() => McpCommand.RunAsync(
            ["mcp", "tools", "github", "--revoke", "repo:delete", "--audience", "team"], _paths, daemon, TextWriter.Null));

        Assert.Contains("Allowlist", error.Message, StringComparison.Ordinal);
        Assert.Equal(config, File.ReadAllText(_paths.NetclawConfigPath));
    }

    // The daemon must read the date, so it is not encrypted.
    [Fact]
    public void Write_of_another_secret_keeps_a_date_in_the_old_form_readable()
    {
        File.WriteAllText(_paths.SecretsPath, """{ "Providers:copilot:OAuthTokenExpiry": "2027-06-01T01:00:00+00:00" }""");

        ConfigFileHelper.UpdateSecretsFile(_paths, (_, _) => true, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("2027-06-01T01:00:00+00:00", Daemon()["Providers:copilot:OAuthTokenExpiry"]);
    }

    [Fact]
    public void Provider_list_reads_a_key_in_the_old_form()
    {
        WriteProvider("""{ "Providers:my:ApiKey": "old-key" }""");

        Assert.Equal("old-key", ProviderCommand.LoadProviders(_paths)["my"].ApiKey?.Value);
    }

    private IConfiguration Daemon() => new ConfigurationBuilder().AddNetclawDaemonSources(_paths).Build();

    private string? Secret(string key)
        => Daemon()[key] is { } value ? ConfigFileHelper.DecryptIfEncrypted(_paths, value) : null;

    private void WriteProvider(string secrets, string name = "my")
    {
        File.WriteAllText(_paths.NetclawConfigPath, $$"""{ "configVersion": 1, "Providers": { "{{name}}": { "Type": "openai-compatible", "Endpoint": "http://127.0.0.1:1/v1" } } }""");
        File.WriteAllText(_paths.SecretsPath, secrets);
    }

    private async Task<DoctorFixPlan> FixAsync()
    {
        var service = new DoctorFixService(_paths, Path.Combine(_paths.BasePath, "unused.service"), systemdEnabled: false);
        var plan = await service.BuildPlanAsync();
        await service.ApplyAsync(plan, Ct);
        return plan;
    }

    private async Task RefusedAsync(string config, Func<Task<int>> command)
    {
        File.WriteAllText(_paths.NetclawConfigPath, config);

        var error = await Assert.ThrowsAsync<ConfigWriteRefusedException>(command);

        Assert.Contains(":", error.Message, StringComparison.Ordinal);
        Assert.Contains("nested form", error.Message, StringComparison.Ordinal);
        Assert.Equal(config, File.ReadAllText(_paths.NetclawConfigPath));
        Assert.False(File.Exists(_paths.SecretsPath));
    }

    private DaemonApi DaemonWithTools(string server, params string[] tools)
    {
        var body = JsonSerializer.Serialize(tools);
        return new DaemonApi(
            new FakeHttpClientFactory(request => request.RequestUri!.AbsolutePath == $"/api/mcp/tools/{server}"
                ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)),
            _paths,
            DaemonApiTestDependencies.CreateProofProtector(),
            TimeProvider.System);
    }
}

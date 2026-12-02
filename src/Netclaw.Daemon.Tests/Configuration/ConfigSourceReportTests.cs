// -----------------------------------------------------------------------
// <copyright file="ConfigSourceReportTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Configuration.Memory;
using Netclaw.Channels.Discord;
using Netclaw.Channels.Slack;
using Netclaw.Configuration;
using Netclaw.Daemon.Services;
using Netclaw.Security;
using Netclaw.Tests.Utilities;
using Xunit;

namespace Netclaw.Daemon.Tests.Configuration;

/// <summary>
/// These tests set NETCLAW_ variables of the test process. Other tests load every NETCLAW_
/// variable, so this collection runs alone.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConfigSourceEnvironmentCollection
{
    public const string Name = "Config source report environment";
}

[Collection(ConfigSourceEnvironmentCollection.Name)]
public sealed class ConfigSourceReportTests : IDisposable
{
    private readonly DisposableTempDir _dir = new();
    private readonly NetclawPaths _paths;
    private readonly List<string> _variables = [];

    public ConfigSourceReportTests()
    {
        _paths = new NetclawPaths(_dir.Path);
        _paths.EnsureDirectoriesExist();
    }

    public void Dispose()
    {
        foreach (var variable in _variables)
            Environment.SetEnvironmentVariable(variable, null);
        _dir.Dispose();
    }

    [Fact]
    public void File_only_keys_report_the_file_with_values()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """{ "SrcRpt": { "Name": "alpha", "Port": 5199 } }""");

        var report = Build();

        var name = Single(report, "SrcRpt:Name");
        Assert.Equal(ConfigValueSource.File, name.Source);
        Assert.Equal("alpha", name.Value);
        Assert.False(name.IsSecret);
        Assert.False(name.IsReadOnly);
        Assert.Null(name.EnvironmentVariable);
        Assert.Empty(name.ShadowedSources);
        Assert.Equal("5199", Single(report, "SrcRpt:Port").Value);
    }

    [Fact]
    public void Secrets_layer_wins_over_the_file_and_its_value_is_redacted()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """{ "SrcRpt": { "Name": "file-value", "Plain": "visible" } }""");
        File.WriteAllText(_paths.SecretsPath, """{ "SrcRpt": { "Name": "secret-value", "OnlySecret": "hidden" } }""");

        var report = Build();

        var name = Single(report, "SrcRpt:Name");
        Assert.Equal(ConfigValueSource.Secrets, name.Source);
        Assert.True(name.IsSecret);
        Assert.Null(name.Value);
        Assert.Equal([ConfigValueSource.File], name.ShadowedSources);

        var onlySecret = Single(report, "SrcRpt:OnlySecret");
        Assert.Equal(ConfigValueSource.Secrets, onlySecret.Source);
        Assert.True(onlySecret.IsSecret);
        Assert.Null(onlySecret.Value);

        Assert.Equal("visible", Single(report, "SrcRpt:Plain").Value);
    }

    [Fact]
    public void Environment_variable_wins_over_the_file_and_names_the_variable()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """{ "SrcRpt": { "Name": "file-value" } }""");
        SetVariable("NETCLAW_SrcRpt__Name", "env-value");

        var entry = Single(Build(), "SrcRpt:Name");

        Assert.Equal(ConfigValueSource.Environment, entry.Source);
        Assert.Equal("NETCLAW_SrcRpt__Name", entry.EnvironmentVariable);
        Assert.Equal("env-value", entry.Value);
        Assert.True(entry.IsReadOnly);
        Assert.Equal([ConfigValueSource.File], entry.ShadowedSources);
    }

    [Fact]
    public void List_items_set_by_index_from_two_layers_report_each_index_separately()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """{ "SrcRpt": { "Items": ["first", "second"] } }""");
        SetVariable("NETCLAW_SrcRpt__Items__1", "replaced");

        var report = Build();

        var first = Single(report, "SrcRpt:Items:0");
        Assert.Equal(ConfigValueSource.File, first.Source);
        Assert.Equal("first", first.Value);
        Assert.Empty(first.ShadowedSources);

        var second = Single(report, "SrcRpt:Items:1");
        Assert.Equal(ConfigValueSource.Environment, second.Source);
        Assert.Equal("replaced", second.Value);
        Assert.Equal("NETCLAW_SrcRpt__Items__1", second.EnvironmentVariable);
        Assert.Equal([ConfigValueSource.File], second.ShadowedSources);
    }

    [Fact]
    public void Keys_that_differ_only_in_case_are_one_entry_in_the_winning_spelling()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """{ "SrcRpt": { "Mode": "file" } }""");
        SetVariable("NETCLAW_SRCRPT__MODE", "env");

        var report = Build();

        var entry = Assert.Single(report.Entries, e => string.Equals(e.Key, "SrcRpt:Mode", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("SRCRPT:MODE", entry.Key);
        Assert.Equal("NETCLAW_SRCRPT__MODE", entry.EnvironmentVariable);
        Assert.Equal("env", entry.Value);
        Assert.Equal([ConfigValueSource.File], entry.ShadowedSources);
    }

    [Fact]
    public void Control_variables_device_token_and_config_version_are_excluded()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """{ "configVersion": 1, "DeviceToken": "device", "SrcRpt": { "Name": "kept" } }""");
        SetVariable("NETCLAW_SRCRPTCONTROL", "control");

        var report = Build();

        Assert.DoesNotContain(report.Entries, e => e.Key.Equals("SRCRPTCONTROL", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(report.Entries, e => e.Source is ConfigValueSource.Environment && !e.Key.Contains(':'));
        Assert.DoesNotContain(report.Entries, e => e.Key.StartsWith("configVersion", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(report.Entries, e => e.Key.StartsWith("DeviceToken", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("kept", Single(report, "SrcRpt:Name").Value);
    }

    [Fact]
    public void Host_only_keys_are_left_out_and_a_shadowed_host_value_is_named()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """{ "SrcRpt": { "Name": "file-value" } }""");
        var layers = new NetclawConfigurationLayers();
        var root = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SrcRpt:HostOnly"] = "host",
                ["SrcRpt:Name"] = "host-value",
            })
            .AddNetclawDaemonSources(_paths, layers)
            .Build();

        var report = ConfigSourceReportBuilder.Build(root, layers);

        Assert.DoesNotContain(report.Entries, e => e.Key == "SrcRpt:HostOnly");
        var entry = Single(report, "SrcRpt:Name");
        Assert.Equal(ConfigValueSource.File, entry.Source);
        Assert.Equal([ConfigValueSource.Host], entry.ShadowedSources);
    }

    [Fact]
    public void Daemon_baseline_records_captured_netclaw_json_as_the_file_layer()
    {
        // The daemon wiring: ConfigReloadBaseline.Load adds netclaw.json as captured bytes to the
        // host ConfigurationManager, after the host providers.
        var bytes = Encoding.UTF8.GetBytes("""{ "SrcRpt": { "Name": "captured", "Hidden": "file" } }""");
        File.WriteAllText(_paths.SecretsPath, """{ "SrcRpt": { "Token": "x" } }""");
        SetVariable("NETCLAW_SrcRpt__Hidden", "env");
        var layers = new NetclawConfigurationLayers();
        var manager = new ConfigurationManager();
        manager.AddInMemoryCollection(new Dictionary<string, string?> { ["SrcRpt:HostOnly"] = "host" });

        ConfigReloadBaseline.Load(manager, _paths, bytes, layers);
        var report = ConfigSourceReportBuilder.Build(manager, layers);

        var providers = ((IConfigurationRoot)manager).Providers.ToList();
        // The baseline keeps the host values in a memory provider of its own, so more than one
        // memory provider exists. Each one is a host provider.
        var memoryProviders = providers.OfType<MemoryConfigurationProvider>().ToList();
        Assert.NotEmpty(memoryProviders);
        Assert.All(memoryProviders, provider => Assert.Equal(ConfigValueSource.Host, layers.Classify(provider)));
        Assert.Equal(ConfigValueSource.File, layers.Classify(providers.OfType<JsonStreamConfigurationProvider>().Single()));
        Assert.Equal(ConfigValueSource.Secrets, layers.Classify(providers.OfType<JsonConfigurationProvider>().Single()));
        Assert.Equal(ConfigValueSource.Environment, layers.Classify(providers.OfType<EnvironmentVariablesConfigurationProvider>().Single()));

        var entry = Single(report, "SrcRpt:Name");
        Assert.Equal(ConfigValueSource.File, entry.Source);
        Assert.Equal("captured", entry.Value);
        var hidden = Single(report, "SrcRpt:Hidden");
        Assert.Equal(ConfigValueSource.Environment, hidden.Source);
        Assert.Equal([ConfigValueSource.File], hidden.ShadowedSources);
        Assert.Equal(ConfigValueSource.Secrets, Single(report, "SrcRpt:Token").Source);
        Assert.DoesNotContain(report.Entries, e => e.Key == "SrcRpt:HostOnly");
    }

    [Theory]
    [InlineData("Models:Definitions:main:MaxOutputTokens", "32000", false)]
    [InlineData("Slack:Enabled", "true", false)]
    [InlineData("Slack:BotToken", "xoxb-not-a-number", true)]
    [InlineData("Search:BraveApiKey", "true", true)]
    [InlineData("Custom:AccessToken", "abc123", true)]
    [InlineData("Custom:AccessToken", "1234567890", true)]
    [InlineData("X:Password", "73915542", true)]
    [InlineData("Providers:corp:VendorOptions:Password", "12345", true)]
    [InlineData("Slack:BotToken", "123456789", true)]
    [InlineData("Slack:BotToken", "true", true)]
    [InlineData("Custom:Tokens", "5", true)]
    [InlineData("Custom:AccessTokens:0", "12345", true)]
    [InlineData("Models:Definitions:main:ThinkingBudgetTokens", "8000", false)]
    [InlineData("Models:Definitions:main:MaxOutputTokens", "not-a-count", true)]
    [InlineData("MODELS:DEFINITIONS:MAIN:MAXOUTPUTTOKENS", "8000", false)]
    [InlineData("Custom:ApiTokens", "123456", true)]
    [InlineData("Custom:RefreshTokens", "12345", true)]
    [InlineData("Custom:AuthTokens", "4821", true)]
    [InlineData("Providers:azure:VendorOptions:SubscriptionKey", "0123456789abcdef0123456789abcdef", true)]
    [InlineData("Providers:local:VendorOptions:ThinkingDialect", "qwen", true)]
    [InlineData("Custom:AccessKey", "0123456789abcdef", true)]
    [InlineData("Custom:MasterKey", "0123456789abcdef", true)]
    public void Only_a_token_count_under_a_credential_word_is_shown(string key, string value, bool expected)
    {
        // "MaxOutputTokens" has the word "token" in it, but its value is a count. Only a token
        // count name shows a short integer. Any other credential word hides every value, and a
        // property of the SensitiveString type stays secret, whatever its value looks like.
        Assert.Equal(expected, ConfigSourceReportBuilder.IsSecret(key, value));
    }

    [Fact]
    public void Sensitive_property_scan_finds_channel_option_properties()
    {
        // The channel assemblies hold SensitiveString properties that the Configuration
        // assembly does not. AppToken exists only on SlackChannelOptions.
        Assert.NotNull(typeof(SlackChannelOptions).GetProperty(nameof(SlackChannelOptions.AppToken)));
        Assert.NotNull(typeof(DiscordChannelOptions).GetProperty(nameof(DiscordChannelOptions.BotToken)));

        Assert.True(ConfigSourceReportBuilder.IsSensitivePropertyName("AppToken"));
        Assert.True(ConfigSourceReportBuilder.IsSensitivePropertyName("BotToken"));
        Assert.False(ConfigSourceReportBuilder.IsSensitivePropertyName("Enabled"));
    }

    [Fact]
    public void Mcp_server_command_line_values_are_secret()
    {
        const string fileCanary = "CANARY-mcp-file-arg-0d7c11";
        const string envCanary = "CANARY-mcp-env-arg-58ae03";
        const string commandCanary = "CANARY-mcp-command-b4f9e2";
        File.WriteAllText(_paths.NetclawConfigPath, $$"""
            {
              "McpServers": {
                "ctx7": { "Command": "npx", "Arguments": ["-y", "@upstash/context7-mcp", "--api-key", "{{fileCanary}}"] },
                "x": { "Command": "{{commandCanary}}", "Arguments": ["serve"] }
              }
            }
            """);
        SetVariable("NETCLAW_McpServers__x__Arguments__3", envCanary);

        var report = Build();
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.DoesNotContain(fileCanary, json, StringComparison.Ordinal);
        Assert.DoesNotContain(envCanary, json, StringComparison.Ordinal);
        Assert.DoesNotContain(commandCanary, json, StringComparison.Ordinal);
        var argument = Single(report, "McpServers:x:Arguments:3");
        Assert.True(argument.IsSecret);
        Assert.Equal(ConfigValueSource.Environment, argument.Source);
        Assert.Equal("NETCLAW_McpServers__x__Arguments__3", argument.EnvironmentVariable);
        Assert.True(Single(report, "McpServers:ctx7:Arguments:3").IsSecret);
        Assert.True(Single(report, "McpServers:ctx7:Command").IsSecret);
    }

    [Fact]
    public void Serialized_report_never_contains_a_secret_value()
    {
        const string secretsCanary = "CANARY-secrets-5d1f0c";
        const string sensitiveEnvCanary = "CANARY-sensitive-env-a93e27";
        const string sensitiveFileCanary = "CANARY-sensitive-file-6b04e8";
        const string namedEnvCanary = "CANARY-named-env-c27d51";
        const string overriddenSecretCanary = "CANARY-overridden-secret-4e8a90";
        File.WriteAllText(_paths.NetclawConfigPath, $$"""
            {
              "Providers": { "srcrpt": { "OAuthAccountId": "{{sensitiveFileCanary}}", "Type": "openai" } },
              "SrcRpt": { "Visible": "shown" }
            }
            """);
        File.WriteAllText(_paths.SecretsPath, $$"""
            {
              "SrcRpt": { "Hook": { "Value": "{{secretsCanary}}" }, "Shared": "{{overriddenSecretCanary}}" }
            }
            """);
        // WebhookTarget.Url is a SensitiveString, and its name matches no credential word.
        SetVariable("NETCLAW_Notifications__Webhooks__0__Url", "https://example.invalid/" + sensitiveEnvCanary);
        SetVariable("NETCLAW_SrcRpt__Slack__BotToken", namedEnvCanary);
        // The environment hides a secrets.json value. The hidden value must not leak either.
        SetVariable("NETCLAW_SrcRpt__Shared", overriddenSecretCanary);

        var report = Build();
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Contains("shown", json, StringComparison.Ordinal);
        foreach (var canary in new[] { secretsCanary, sensitiveEnvCanary, sensitiveFileCanary, namedEnvCanary, overriddenSecretCanary })
            Assert.DoesNotContain(canary, json, StringComparison.Ordinal);

        var url = Single(report, "Notifications:Webhooks:0:Url");
        Assert.True(url.IsSecret);
        Assert.Equal(ConfigValueSource.Environment, url.Source);
        Assert.True(Single(report, "SrcRpt:Shared").IsSecret);
    }

    private ConfigSourceReport.Response Build()
    {
        var layers = new NetclawConfigurationLayers();
        var root = new ConfigurationBuilder().AddNetclawDaemonSources(_paths, layers).Build();
        return ConfigSourceReportBuilder.Build(root, layers);
    }

    private static ConfigSourceReport.Entry Single(ConfigSourceReport.Response report, string key)
        => Assert.Single(report.Entries, entry => entry.Key == key);

    private void SetVariable(string name, string value)
    {
        _variables.Add(name);
        Environment.SetEnvironmentVariable(name, value);
    }
}

// -----------------------------------------------------------------------
// <copyright file="ConfigSourceReportTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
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
        var bytes = Encoding.UTF8.GetBytes("""{ "SrcRpt": { "Name": "captured" } }""");
        File.WriteAllText(_paths.SecretsPath, """{ "SrcRpt": { "Token": "x" } }""");
        var layers = new NetclawConfigurationLayers();
        var manager = new ConfigurationManager();

        ConfigReloadBaseline.Load(manager, _paths, bytes, layers);
        var report = ConfigSourceReportBuilder.Build(manager, layers);

        var entry = Single(report, "SrcRpt:Name");
        Assert.Equal(ConfigValueSource.File, entry.Source);
        Assert.Equal("captured", entry.Value);
        Assert.Equal(ConfigValueSource.Secrets, Single(report, "SrcRpt:Token").Source);
    }

    [Theory]
    [InlineData("Models:Definitions:main:MaxOutputTokens", "32000", false)]
    [InlineData("Slack:Enabled", "true", false)]
    [InlineData("Slack:BotToken", "xoxb-not-a-number", true)]
    [InlineData("Search:BraveApiKey", "true", true)]
    [InlineData("Custom:AccessToken", "abc123", true)]
    [InlineData("Custom:AccessToken", "1234567890", true)]
    public void A_count_or_a_switch_under_a_credential_word_is_not_secret(string key, string value, bool expected)
    {
        // "MaxOutputTokens" has the word "token" in it, but its value is a count. A property of
        // the SensitiveString type stays secret, whatever its value looks like.
        Assert.Equal(expected, ConfigSourceReportBuilder.IsSecret(key, value));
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

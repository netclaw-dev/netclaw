// -----------------------------------------------------------------------
// <copyright file="WizardConfigBuilderTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Netclaw.Actors.Channels;
using Netclaw.Cli.Tests.Tui.Config;
using Netclaw.Cli.Tui;
using Netclaw.Cli.Tui.Sections;
using Netclaw.Cli.Tui.Wizard;
using Netclaw.Configuration;
using Netclaw.Configuration.Secrets;
using Xunit;

namespace Netclaw.Cli.Tests.Tui.Wizard;

/// <summary>
/// Tests for <see cref="WizardConfigBuilder"/> config dictionary assembly.
/// </summary>
public sealed class WizardConfigBuilderTests : WizardStepTestBase
{

    [Fact]
    public void BuildConfigDictionary_AlwaysIncludesConfigVersion()
    {
        var builder = new WizardConfigBuilder(Context.Paths);
        var config = builder.BuildConfigDictionary();

        Assert.Equal(1, config["configVersion"]);
    }

    [Fact]
    public void BuildConfigDictionary_IncludesProviderSection()
    {
        var builder = new WizardConfigBuilder(Context.Paths)
        {
            Provider = new ProviderConfigSection
            {
                TypeKey = "openai",
                AuthMethod = AuthMethod.ApiKey,
                Endpoint = "https://api.openai.com"
            }
        };

        var config = builder.BuildConfigDictionary();

        var providers = (Dictionary<string, object>)config["Providers"];
        var openai = (Dictionary<string, object>)providers["openai"];
        Assert.Equal("openai", openai["Type"]);
        Assert.Equal("ApiKey", openai["AuthMethod"]);
        Assert.Equal("https://api.openai.com", openai["Endpoint"]);
    }

    [Fact]
    public void BuildConfigDictionary_OmitsAuthMethod_WhenNone()
    {
        var builder = new WizardConfigBuilder(Context.Paths)
        {
            Provider = new ProviderConfigSection
            {
                TypeKey = "ollama",
                AuthMethod = AuthMethod.None
            }
        };

        var config = builder.BuildConfigDictionary();

        var providers = (Dictionary<string, object>)config["Providers"];
        var ollama = (Dictionary<string, object>)providers["ollama"];
        Assert.False(ollama.ContainsKey("AuthMethod"));
    }

    [Fact]
    public void BuildConfigDictionary_IncludesModelsSection()
    {
        var builder = new WizardConfigBuilder(Context.Paths)
        {
            Model = new ModelConfigSection
            {
                Provider = "openai",
                ModelId = "gpt-4.1"
            }
        };

        var config = builder.BuildConfigDictionary();

        var models = (Dictionary<string, object>)config["Models"];
        var roles = (Dictionary<string, object>)models["Roles"];
        var definitions = (Dictionary<string, object>)models["Definitions"];
        var main = (Dictionary<string, object>)definitions[(string)roles["Main"]];
        Assert.Equal("openai", main["Provider"]);
        Assert.Equal("gpt-4.1", main["ModelId"]);
    }

    [Fact]
    public void BuildConfigDictionary_IncludesSlackSection_WhenEnabled()
    {
        var builder = new WizardConfigBuilder(Context.Paths)
        {
            Slack = new SlackConfigSection
            {
                Enabled = true,
                AllowedChannelIds = ["C123", "C456"],
                AllowDirectMessages = true,
                AllowedUserIds = ["U789"],
                ChannelAudiences = new Dictionary<string, string> { ["C123"] = "team" }
            }
        };

        var config = builder.BuildConfigDictionary();

        var slack = (Dictionary<string, object>)config["Slack"];
        Assert.Equal(true, slack["Enabled"]);
        Assert.Equal(true, slack["AllowDirectMessages"]);
        Assert.Equal("C123", ((string[])slack["AllowedChannelIds"])[0]);
        Assert.Equal("U789", ((string[])slack["AllowedUserIds"])[0]);
    }

    // The daemon must admit each listed channel without the copies of defaults that init wrote before.
    [Fact]
    public void Channel_sections_hold_no_default_copies_and_the_daemon_admits_each_listed_channel()
    {
        new WizardConfigBuilder(Context.Paths)
        {
            Slack = new SlackConfigSection { Enabled = true, AllowedChannelIds = ["C1", "C2"] },
            Discord = new DiscordConfigSection { Enabled = true, AllowedChannelIds = ["D1", "D2"] },
            Mattermost = new MattermostConfigSection { Enabled = true, AllowedChannelIds = ["M1", "M2"] }
        }.WriteConfigFile();

        var text = File.ReadAllText(Context.Paths.NetclawConfigPath);
        Assert.DoesNotContain("DefaultChannelId", text, StringComparison.Ordinal);
        Assert.DoesNotContain("SocketMode", text, StringComparison.Ordinal);

        var access = DaemonChannelAccess.Load(Context.Paths);
        Assert.True(access.Slack.SocketMode);
        Assert.All((string[])["C1", "C2"], id => Assert.True(access.Allows(ChannelType.Slack, id)));
        Assert.All((string[])["D1", "D2"], id => Assert.True(access.Allows(ChannelType.Discord, id)));
        Assert.All((string[])["M1", "M2"], id => Assert.True(access.Allows(ChannelType.Mattermost, id)));
        Assert.All(
            (ChannelType[])[ChannelType.Slack, ChannelType.Discord, ChannelType.Mattermost],
            type => Assert.False(access.Allows(type, "not-listed")));
    }

    [Fact]
    public void BuildConfigDictionary_OmitsSlack_WhenNotEnabled()
    {
        var builder = new WizardConfigBuilder(Context.Paths)
        {
            Slack = new SlackConfigSection { Enabled = false }
        };

        var config = builder.BuildConfigDictionary();

        Assert.False(config.ContainsKey("Slack"));
    }

    [Fact]
    public void BuildConfigDictionary_IncludesDiscordSection_WhenEnabled()
    {
        var builder = new WizardConfigBuilder(Context.Paths)
        {
            Discord = new DiscordConfigSection
            {
                Enabled = true,
                AllowedChannelIds = ["129847561203948576"],
                AllowDirectMessages = true,
                AllowedUserIds = ["130111223344556677"],
                ChannelAudiences = new Dictionary<string, string> { ["dm"] = "team" }
            }
        };

        var config = builder.BuildConfigDictionary();

        var discord = (Dictionary<string, object>)config["Discord"];
        Assert.Equal(true, discord["Enabled"]);
        Assert.Equal(true, discord["AllowDirectMessages"]);
        Assert.Equal("129847561203948576", ((string[])discord["AllowedChannelIds"])[0]);
        Assert.Equal("130111223344556677", ((string[])discord["AllowedUserIds"])[0]);
    }

    [Fact]
    public void BuildConfigDictionary_OmitsDiscord_WhenNotEnabled()
    {
        var builder = new WizardConfigBuilder(Context.Paths)
        {
            Discord = new DiscordConfigSection { Enabled = false }
        };

        var config = builder.BuildConfigDictionary();

        Assert.False(config.ContainsKey("Discord"));
    }

    [Fact]
    public void BuildConfigDictionary_IncludesMattermostSection_WhenEnabled()
    {
        var builder = new WizardConfigBuilder(Context.Paths)
        {
            Mattermost = new MattermostConfigSection
            {
                Enabled = true,
                ServerUrl = "https://mm.example.com",
                CallbackUrl = "http://netclaw-host:5199/api/mattermost/actions",
                AllowedChannelIds = ["4xp9p3onpins8"],
                AllowDirectMessages = true,
                AllowedUserIds = ["9rp7q1abcdef"],
                ChannelAudiences = new Dictionary<string, string> { ["dm"] = "team" }
            }
        };

        var config = builder.BuildConfigDictionary();

        var mattermost = (Dictionary<string, object>)config["Mattermost"];
        Assert.Equal(true, mattermost["Enabled"]);
        Assert.Equal("https://mm.example.com", mattermost["ServerUrl"]);
        Assert.Equal("http://netclaw-host:5199/api/mattermost/actions", mattermost["CallbackUrl"]);
        Assert.Equal(true, mattermost["AllowDirectMessages"]);
        Assert.Equal("4xp9p3onpins8", ((string[])mattermost["AllowedChannelIds"])[0]);
        Assert.Equal("9rp7q1abcdef", ((string[])mattermost["AllowedUserIds"])[0]);
    }

    [Fact]
    public void BuildConfigDictionary_OmitsMattermost_WhenNotEnabled()
    {
        var builder = new WizardConfigBuilder(Context.Paths)
        {
            Mattermost = new MattermostConfigSection { Enabled = false }
        };

        var config = builder.BuildConfigDictionary();

        Assert.False(config.ContainsKey("Mattermost"));
    }

    [Fact]
    public void BuildConfigDictionary_OmitsMattermostCallbackUrl_WhenBlank()
    {
        var builder = new WizardConfigBuilder(Context.Paths)
        {
            Mattermost = new MattermostConfigSection
            {
                Enabled = true,
                ServerUrl = "https://mm.example.com",
                CallbackUrl = null
            }
        };

        var config = builder.BuildConfigDictionary();

        var mattermost = (Dictionary<string, object>)config["Mattermost"];
        Assert.False(mattermost.ContainsKey("CallbackUrl"));
    }

    [Fact]
    public void BuildConfigDictionary_IncludesSecuritySection()
    {
        var builder = new WizardConfigBuilder(Context.Paths)
        {
            Security = new SecurityConfigSection
            {
                DeploymentPosture = DeploymentPosture.Team,
                ShellExecutionMode = ShellExecutionMode.Off
            }
        };

        var config = builder.BuildConfigDictionary();

        var security = (Dictionary<string, object>)config["Security"];
        Assert.Equal("Team", security["DeploymentPosture"]);
        Assert.Equal("Off", security["ShellExecutionMode"]);
        Assert.Equal(true, security["StrictDefaults"]);
    }

    [Fact]
    public void WriteSecretsFile_ExistingSection_OverwritesContributedSecretsAndPreservesUnrelatedValues()
    {
        // WizardSecretsBuilder.WriteSecretsFile now derives its protector from its paths, so this
        // test no longer touches the process-wide SensitiveStringTypeConverter.Protector static at
        // all — every encrypt/decrypt below uses this explicit, paths-bound protector.
        var protector = SecretsProtection.CreateProtector(Context.Paths);

        // The daemon does not load this file, so the writer would refuse it.
        File.WriteAllText(Context.Paths.SecretsPath,
            """
            {
              "Discord": {
                "BotToken": "old-token",
                "OtherSecret": "keep-discord"
              },
              "Discord:BotToken": "literal-collision",
              "Search": {
                "BraveApiKey": "keep-search"
              }
            }
            """);

        var builder = new WizardSecretsBuilder(Context.Paths);
        builder.AddSection("Discord", new Dictionary<string, object>
        {
            ["BotToken"] = "new-token"
        });

        builder.WriteSecretsFile();

        var encryptedJson = File.ReadAllText(Context.Paths.SecretsPath);
        Assert.DoesNotContain("\"Discord:BotToken\"", encryptedJson, StringComparison.Ordinal);

        var decryptedJson = SecretsFileWriter.DecryptJsonLeaves(encryptedJson, protector);
        using var document = JsonDocument.Parse(decryptedJson);

        var root = document.RootElement;
        var discord = root.GetProperty("Discord");
        Assert.Equal("new-token", discord.GetProperty("BotToken").GetString());
        Assert.Equal("keep-discord", discord.GetProperty("OtherSecret").GetString());
        Assert.Equal("keep-search", root.GetProperty("Search").GetProperty("BraveApiKey").GetString());
        Assert.False(root.TryGetProperty("Discord:BotToken", out _));
    }

    [Fact]
    public void WriteSecretsFile_ReplaysWizardContributionsAgainstLatestSecrets()
    {
        var protector = SecretsProtection.CreateProtector(Context.Paths);
        SecretsFileWriter.Write(Context.Paths.SecretsPath,
            """
            {
              "Slack": {
                "BotToken": "stored-slack-token"
              }
            }
            """,
            protector);

        var builder = new WizardSecretsBuilder(Context.Paths);

        SecretsFileWriter.Update(
            Context.Paths.SecretsPath,
            (root, _) =>
            {
                root["McpOAuthTokens"] = new JsonObject
                {
                    ["memorizer"] = new JsonObject
                    {
                        ["AccessToken"] = "rotated-access-token"
                    }
                };
                return (root, true);
            },
            protector: protector,
            cancellationToken: TestContext.Current.CancellationToken);

        builder.ApplyContribution(new SectionContribution(
            SecretActions:
            [
                new SectionSecretAction("Search.BraveApiKey", SectionSecretActionKind.Set, new SensitiveString("new-brave-key"))
            ]));

        builder.WriteSecretsFile();

        var decryptedJson = SecretsFileWriter.DecryptJsonLeaves(File.ReadAllText(Context.Paths.SecretsPath), protector);
        using var document = JsonDocument.Parse(decryptedJson);
        var root = document.RootElement;
        Assert.Equal("stored-slack-token", root.GetProperty("Slack").GetProperty("BotToken").GetString());
        Assert.Equal("new-brave-key", root.GetProperty("Search").GetProperty("BraveApiKey").GetString());
        Assert.Equal("rotated-access-token",
            root.GetProperty("McpOAuthTokens").GetProperty("memorizer").GetProperty("AccessToken").GetString());
    }

    [Fact]
    public void BuildConfigDictionary_OmitsFeatureFlags_WhenFeatureSelectionsNull()
    {
        var builder = new WizardConfigBuilder(Context.Paths);

        var config = builder.BuildConfigDictionary();

        // No Enabled flag should be injected into any feature section.
        // Some sections (e.g., SkillSync) exist unconditionally with other keys.
        AssertNoEnabledKey(config, "Memory");
        AssertNoEnabledKey(config, "Search");
        AssertNoEnabledKey(config, "SkillSync");
        AssertNoEnabledKey(config, "Scheduling");
        AssertNoEnabledKey(config, "SubAgents");
        AssertNoEnabledKey(config, "Webhooks");
    }

    // ── Daemon.UpdateChannel ────────────────────────────────────────────────

    [Fact]
    public void BuildConfigDictionary_DaemonWithBetaChannel_WritesUpdateChannel()
    {
        var builder = new WizardConfigBuilder(Context.Paths)
        {
            Daemon = new DaemonConfigSection
            {
                UpdateChannel = UpdateChannel.Beta,
            }
        };

        var config = builder.BuildConfigDictionary();

        Assert.True(config.ContainsKey("Daemon"));
        var daemon = (Dictionary<string, object>)config["Daemon"];
        Assert.Equal("beta", daemon["UpdateChannel"]);
        Assert.False(daemon.ContainsKey("ExposureMode"));
    }

    [Fact]
    public void BuildConfigDictionary_DaemonWithNullChannel_OmitsDaemonSection()
    {
        var builder = new WizardConfigBuilder(Context.Paths)
        {
            Daemon = new DaemonConfigSection()
        };

        var config = builder.BuildConfigDictionary();

        Assert.False(config.ContainsKey("Daemon"));
    }

    [Fact]
    public void WriteConfigFile_PreservesExistingBetaChannel_WhenWizardDoesNotSetOne()
    {
        File.WriteAllText(Context.Paths.NetclawConfigPath, """
            {
              "configVersion": 1,
              "Daemon": { "UpdateChannel": "beta" }
            }
            """);

        var builder = new WizardConfigBuilder(Context.Paths)
        {
            Security = new SecurityConfigSection()
        };

        builder.WriteConfigFile();

        var written = JsonSerializer.Deserialize<JsonElement>(
            File.ReadAllText(Context.Paths.NetclawConfigPath));
        var daemon = written.GetProperty("Daemon");
        Assert.Equal("beta", daemon.GetProperty("UpdateChannel").GetString());
    }

    // A wizard run on an install with a non-stable channel must not reset the exposure settings.
    // A lost ExposureMode moves the daemon back to local mode, and remote clients lose access.
    [Fact]
    public void WriteConfigFile_KeepsExposureSettings_WhenItPreservesANonStableChannel()
    {
        File.WriteAllText(Context.Paths.NetclawConfigPath, """
            {
              "configVersion": 1,
              "Daemon": {
                "UpdateChannel": "beta",
                "ExposureMode": "reverse-proxy",
                "Host": "10.0.0.5",
                "TrustedProxies": ["10.0.0.1"]
              }
            }
            """);

        var builder = new WizardConfigBuilder(Context.Paths)
        {
            Security = new SecurityConfigSection()
        };

        builder.WriteConfigFile();

        var daemon = JsonSerializer.Deserialize<JsonElement>(
            File.ReadAllText(Context.Paths.NetclawConfigPath)).GetProperty("Daemon");
        Assert.Equal("beta", daemon.GetProperty("UpdateChannel").GetString());
        Assert.Equal("reverse-proxy", daemon.GetProperty("ExposureMode").GetString());
        Assert.Equal("10.0.0.5", daemon.GetProperty("Host").GetString());
        Assert.Equal("10.0.0.1", Assert.Single(daemon.GetProperty("TrustedProxies").EnumerateArray()).GetString());
    }

    // The daemon ignores the letter case of a key, so a section named "daemon" holds the same settings.
    [Fact]
    public void WriteConfigFile_KeepsExposureSettings_WhenTheSectionIsInLowerCase()
    {
        File.WriteAllText(Context.Paths.NetclawConfigPath, """
            {
              "configVersion": 1,
              "daemon": {
                "updateChannel": "beta",
                "exposureMode": "reverse-proxy",
                "host": "10.0.0.5",
                "trustedProxies": ["10.0.0.1"]
              }
            }
            """);

        new WizardConfigBuilder(Context.Paths) { Security = new SecurityConfigSection() }.WriteConfigFile();

        var daemon = new ConfigurationBuilder().AddJsonFile(Context.Paths.NetclawConfigPath).Build().GetSection("Daemon");
        Assert.Equal("beta", daemon["UpdateChannel"]);
        Assert.Equal("reverse-proxy", daemon["ExposureMode"]);
        Assert.Equal("10.0.0.5", daemon["Host"]);
        Assert.Equal("10.0.0.1", daemon["TrustedProxies:0"]);
    }

    [Fact]
    public void WriteConfigFile_DoesNotPreserveStableChannel()
    {
        File.WriteAllText(Context.Paths.NetclawConfigPath, """
            {
              "configVersion": 1,
              "Daemon": { "UpdateChannel": "stable" }
            }
            """);

        var builder = new WizardConfigBuilder(Context.Paths)
        {
            Security = new SecurityConfigSection()
        };

        builder.WriteConfigFile();

        var written = JsonSerializer.Deserialize<JsonElement>(
            File.ReadAllText(Context.Paths.NetclawConfigPath));
        Assert.False(written.TryGetProperty("Daemon", out _));
    }

    [Fact]
    public void WriteConfigFile_ExplicitChannelOnBuilder_TakesPrecedenceOverExisting()
    {
        File.WriteAllText(Context.Paths.NetclawConfigPath, """
            {
              "configVersion": 1,
              "Daemon": { "UpdateChannel": "beta" }
            }
            """);

        var builder = new WizardConfigBuilder(Context.Paths)
        {
            Daemon = new DaemonConfigSection
            {
                UpdateChannel = UpdateChannel.Stable,
            },
            Security = new SecurityConfigSection()
        };

        builder.WriteConfigFile();

        var written = JsonSerializer.Deserialize<JsonElement>(
            File.ReadAllText(Context.Paths.NetclawConfigPath));
        var daemon = written.GetProperty("Daemon");
        Assert.Equal("stable", daemon.GetProperty("UpdateChannel").GetString());
    }

}

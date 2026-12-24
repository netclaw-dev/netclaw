// -----------------------------------------------------------------------
// <copyright file="ConfigSchemaDoctorCheckTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Tests.Utilities;
using Netclaw.Cli;
using Netclaw.Cli.Doctor;
using Netclaw.Configuration;
using System.Text.Json;
using System.Text.Json.Nodes;
using Netclaw.Cli.Json;
using Xunit;

namespace Netclaw.Cli.Tests.Doctor;

[Collection(Netclaw.Cli.Tests.LegacyModelEnvironmentCollection.Name)]
public sealed class ConfigSchemaDoctorCheckTests : IDisposable
{
    private readonly DisposableTempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task ReturnsWarning_WhenConfigFileMissing()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Warning, result.Severity);
        Assert.Equal(CliConfigPreflight.MissingConfigMessage, result.Message);
    }

    [Fact]
    public async Task ReturnsPass_WhenConfigFileMissingButEnvConfigPresent()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        // An env-only instance: no netclaw.json, configuration bound from
        // NETCLAW_ env vars. Schema validation applies to the file only —
        // warning "run netclaw init" here would misdiagnose a healthy daemon.
        Environment.SetEnvironmentVariable("NETCLAW_Models__Main__ModelId", "test-model");
        try
        {
            var check = new ConfigSchemaDoctorCheck(paths);
            var result = await check.RunAsync(TestContext.Current.CancellationToken);

            Assert.Equal(DoctorSeverity.Pass, result.Severity);
            Assert.Contains("environment configuration detected", result.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NETCLAW_Models__Main__ModelId", null);
        }
    }

    [Fact]
    public void HasEnvironmentConfig_CountsOnlyConfigBindingVariables()
    {
        // Control variables (path/endpoint resolution) are not daemon config.
        Assert.False(DoctorJsonConfigReader.HasEnvironmentConfig(
            new System.Collections.Hashtable
            {
                ["NETCLAW_HOME"] = "/tmp/x",
                ["NETCLAW_DAEMON_ENDPOINT"] = "http://127.0.0.1:5299",
                ["UNRELATED"] = "1",
            }));

        // Double-underscore section keys are configuration binding.
        Assert.True(DoctorJsonConfigReader.HasEnvironmentConfig(
            new System.Collections.Hashtable
            {
                ["NETCLAW_Providers__eval__Type"] = "openai-compatible",
            }));
    }

    [Fact]
    public async Task ReturnsPass_WhenMigratedConfigMatchesSchemaV2()
    {
        var paths = new NetclawPaths(CreateTempBasePath());
        paths.EnsureDirectoriesExist();
        // The fixture carries placeholder Tools and Models sections only to prove
        // that the migration does not touch them. They are not valid config, so
        // remove them before the schema check.
        var config = JsonNode.Parse(await File.ReadAllTextAsync(MigrationFixture("v2-all-platforms.expected.json"), TestContext.Current.CancellationToken))!.AsObject();
        config.Remove("Tools");
        config.Remove("Models");
        await File.WriteAllTextAsync(paths.NetclawConfigPath, config.ToJsonString(), TestContext.Current.CancellationToken);

        var result = await new ConfigSchemaDoctorCheck(paths).RunAsync(TestContext.Current.CancellationToken);

        Assert.True(result.Severity == DoctorSeverity.Pass, result.Message);
    }

    [Theory]
    [InlineData("""{ "configVersion": 2, "Slack": { "AllowedChannelIds": ["C1"] } }""")]
    [InlineData("""{ "configVersion": 2, "Discord": { "Channels": { "1": { "MentionRequiredInThread": true } } } }""")]
    [InlineData("""{ "configVersion": 2, "Mattermost": { "DirectMessages": { "Audience": "everyone" } } }""")]
    [InlineData("""{ "configVersion": 2, "Session": { "CompactionThreshold": 0.5 } }""")]
    [InlineData("""{ "configVersion": 2, "Slack": { "Channels": { "C1": { "Audience": "Team" } } } }""")]
    [InlineData("""{ "configVersion": 2, "Slack": { "Channels": { "dm": { "Audience": "team" } } } }""")]
    [InlineData("""{ "configVersion": 2, "Slack": { "Channels": { " ": { "Audience": "team" } } } }""")]
    [InlineData("""{ "configVersion": 2, "Slack": { "DefaultChannelName": "general" } }""")]
    public async Task ReturnsError_WhenSchemaV2ConfigUsesVersion1OrInvalidChannelKeys(string json)
    {
        var paths = new NetclawPaths(CreateTempBasePath());
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath, json, TestContext.Current.CancellationToken);

        var result = await new ConfigSchemaDoctorCheck(paths).RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
    }

    [Fact]
    public async Task ReturnsPass_WhenVersion1FileUsesVersion2ChannelKeys()
    {
        var paths = new NetclawPaths(CreateTempBasePath());
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath, """
            {"configVersion":1,"Slack":{"Enabled":true,"AllowDirectMessages":true,"AllowedUserIds":["U1"],"DirectMessages":{"Audience":"public"}}}
            """, TestContext.Current.CancellationToken);

        var result = await new ConfigSchemaDoctorCheck(paths).RunAsync(TestContext.Current.CancellationToken);

        Assert.True(result.Severity == DoctorSeverity.Pass, result.Message);
    }

    private static string MigrationFixture(string name)
        => Path.Combine(AppContext.BaseDirectory, "Migrations", "Fixtures", name);

    [Fact]
    public async Task ReturnsPass_WhenConfigMatchesSchemaV1()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Slack": {
                "Enabled": true,
                "MentionOnly": true,
                "AllowDirectMessages": false,
                "AllowedChannelIds": ["C123"]
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Theory]
    [InlineData("plaintext-client-secret")]
    [InlineData("ENC:encrypted-client-secret")]
    public async Task ReturnsError_WhenMcpOAuthClientSecretAppearsInPublicConfig(string clientSecret)
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            $$"""
            {
              "configVersion": 1,
              "McpServers": {
                "github": {
                  "Transport": "http",
                  "Url": "https://api.githubcopilot.com/mcp/",
                  "OAuthClientId": "configured-client",
                  "OAuthClientSecret": "{{clientSecret}}"
                }
              }
            }
            """,
            TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
    }

    [Fact]
    public async Task ReturnsError_WhenConfigAttemptsToSelectPersistence()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Persistence": {
                "Provider": "InMemory"
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
    }

    [Theory]
    [InlineData("""{ "configVersion": 1, "Retention": { "Logs": { "Days": 14 } } }""")]
    [InlineData("""{ "configVersion": 1, "Retention": { "Logs": { "Days": 0 } } }""")]
    // The Retention node stays open so a retention setting added later does not fail an older doctor.
    [InlineData("""{ "configVersion": 1, "Retention": { "Logs": { "Days": 14 }, "Sessions": { "Days": 90 } } }""")]
    public async Task ReturnsPass_WhenRetentionConfigIsValid(string json)
    {
        var paths = new NetclawPaths(CreateTempBasePath());
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath, json, TestContext.Current.CancellationToken);

        var result = await new ConfigSchemaDoctorCheck(paths).RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public async Task ReturnsNonPass_WhenLogRetentionDaysIsNegative()
    {
        var paths = new NetclawPaths(CreateTempBasePath());
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """{ "configVersion": 1, "Retention": { "Logs": { "Days": -1 } } }""", TestContext.Current.CancellationToken);

        var result = await new ConfigSchemaDoctorCheck(paths).RunAsync(TestContext.Current.CancellationToken);

        Assert.NotEqual(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public async Task ReturnsPass_WhenMemoryEmbeddingsConfigMatchesSchemaV1()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Memory": {
                "Enabled": true,
                "Embeddings": {
                  "Enabled": true,
                  "ModelId": "snowflake-arctic-embed-m",
                  "AutoDownload": false
                }
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public async Task ReturnsError_WhenMemoryEmbeddingsHasAnUnknownProperty()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Memory": {
                "Embeddings": {
                  "Enabled": true,
                  "NotARealProperty": "oops"
                }
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
    }

    [Fact]
    public async Task ReturnsPass_WhenMemoryCurationConfigMatchesSchemaV1()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Memory": {
                "Enabled": true,
                "Curation": {
                  "NominatorSimilarityThreshold": 0.9,
                  "NominatorK": 3,
                  "LlmMaxOutputTokens": 2048,
                  "LlmTimeoutSeconds": 15
                }
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public async Task ReturnsError_WhenMemoryCurationHasAnUnknownProperty()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Memory": {
                "Curation": {
                  "NominatorK": 3,
                  "NotARealProperty": "oops"
                }
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
    }

    [Fact]
    public async Task ReturnsPass_WhenMemoryRecallConfigMatchesSchemaV1()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Memory": {
                "Enabled": true,
                "Recall": {
                  "VectorWeight": 0.6,
                  "LexicalWeight": 0.4,
                  "MinCosineSimilarity": 0.5,
                  "RecencyHalfLifeDays": 45
                }
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    // memory-query-prefix design D3: MinCosineSimilarity is now nullable
    // ("type": ["number", "null"]) — an explicit null (the default, meaning "follow the active
    // model's manifest calibration") must remain schema-valid, not just an omitted property.
    [Fact]
    public async Task ReturnsPass_WhenMemoryRecallMinCosineSimilarityIsExplicitlyNull()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Memory": {
                "Enabled": true,
                "Recall": {
                  "MinCosineSimilarity": null
                }
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public async Task ReturnsError_WhenMemoryRecallHasAnUnknownProperty()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Memory": {
                "Recall": {
                  "VectorWeight": 0.6,
                  "NotARealProperty": "oops"
                }
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
    }

    [Fact]
    public async Task ReturnsPass_WhenReverseProxyTrustedProxiesLookValid()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Daemon": {
                "Host": "10.0.0.10",
                "ExposureMode": "reverse-proxy",
                "TrustedProxies": ["10.0.0.5", "10.0.0.0/24"]
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public async Task ReturnsPass_WhenSkipTunnelProcessCheck_IsBoolean()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Daemon": {
                "ExposureMode": "tailscale-serve",
                "SkipTunnelProcessCheck": true
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public async Task ReturnsError_WhenTrustedProxyMalformed()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Daemon": {
                "ExposureMode": "reverse-proxy",
                "TrustedProxies": ["not-an-ip"]
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
        Assert.Contains("TrustedProxies", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReturnsError_WhenTrustedProxyCidrMalformed()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Daemon": {
                "ExposureMode": "reverse-proxy",
                "TrustedProxies": ["127.0.0.1/999"]
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
        Assert.Contains("TrustedProxies", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReturnsPass_WhenMemoryAndSubAgentsSectionsValid()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Memory": {
                "RecallTimeoutMs": 500,
                "AutoRecallMaxItems": 5
              },
              "SubAgents": {
                "PrefillTimeoutSeconds": 1800,
                "NoProgressTimeoutSeconds": 1200
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public async Task Fix_removes_retired_system_skill_sync_switch_and_preserves_access_switch()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "SkillSync": {
                "Enabled": false,
                "DisableSystemSkillSync": true
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);

        var fixService = new DoctorFixService(paths);
        var plan = await fixService.BuildPlanAsync(TestContext.Current.CancellationToken);
        Assert.Contains(plan.Fixes, fix => fix.FilePath == paths.NetclawConfigPath);
        await fixService.ApplyAsync(plan, TestContext.Current.CancellationToken);

        using var config = JsonDocument.Parse(await File.ReadAllTextAsync(
            paths.NetclawConfigPath,
            TestContext.Current.CancellationToken));
        var skillSync = config.RootElement.GetProperty("SkillSync");
        Assert.False(skillSync.TryGetProperty("DisableSystemSkillSync", out _));
        Assert.False(skillSync.GetProperty("Enabled").GetBoolean());

        result = await check.RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public async Task ReturnsPass_WhenToolsAudienceProfilesAndMcpCapabilityValid()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Tools": {
                "ShellMode": "HostAllowed",
                "AudienceProfiles": {
                  "Public": {
                    "ToolsMode": "Allowlist",
                    "AllowedTools": ["file_read", "file_write", "attach_file"],
                    "McpServersMode": "Allowlist",
                    "AllowedMcpServers": [],
                    "ReadFiles": { "Mode": "Roots", "Roots": ["{session_dir}"] },
                    "WriteFiles": { "Mode": "Roots", "Roots": ["{session_dir}"] },
                    "AttachFiles": { "Mode": "Roots", "Roots": ["{session_dir}"] }
                  },
                  "Personal": {
                    "ToolsMode": "All",
                    "McpServersMode": "All",
                    "ReadFiles": { "Mode": "All" },
                    "WriteFiles": { "Mode": "All" },
                    "AttachFiles": { "Mode": "All" }
                  }
                }
              },
              "McpServers": {
                "memorizer": {
                  "Transport": "stdio",
                  "Command": "uvx",
                  "Arguments": ["memorizer-mcp"],
                  "Enabled": false
                }
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public async Task ReturnsError_WhenMemoryProviderInvalid()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Memory": {
                "Provider": "redis"
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
    }

    [Fact]
    public async Task ReturnsError_WhenSubAgentTimeoutTooLow()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "SubAgents": {
                "PrefillTimeoutSeconds": 2
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
    }

    [Fact]
    public async Task ReturnsError_WhenSubAgentTimeoutTooHigh()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "SubAgents": {
                "PrefillTimeoutSeconds": 99999
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
    }

    [Fact]
    public async Task ReturnsPass_WhenDaemonSectionValid()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Daemon": {
                "Host": "0.0.0.0",
                "Port": 8443,
                "ExposureMode": "tailscale-serve"
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public async Task ReturnsError_WhenDaemonExposureModeInvalid()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Daemon": {
                "ExposureMode": "kubernetes-ingress"
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
    }

    [Fact]
    public async Task ReturnsPass_WhenDaemonSectionAbsent()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public async Task ReturnsPass_WhenToolsSectionMissingChannelAttachments()
    {
        // Bear-trap test for the channel-ingress-attachments migration path:
        // an existing config without any ChannelAttachments block must
        // continue to validate against schema v1. New fields on
        // ToolAudienceProfile are optional, so omitting them is legal.
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Tools": {
                "AudienceProfiles": {
                  "Public": {
                    "ToolsMode": "Allowlist",
                    "AllowedTools": ["file_read"],
                    "ReadFiles": { "Mode": "Roots", "Roots": ["{session_dir}"] }
                  },
                  "Team": {
                    "ToolsMode": "Allowlist",
                    "AllowedTools": ["file_read", "attach_file"],
                    "ReadFiles": { "Mode": "Roots", "Roots": ["{session_dir}"] }
                  },
                  "Personal": {
                    "ToolsMode": "All",
                    "ReadFiles": { "Mode": "All" }
                  }
                }
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public async Task ReturnsPass_WhenChannelAttachmentsBlockIsExplicit()
    {
        // Config that explicitly sets a ChannelAttachments block on one
        // profile should also validate.
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Tools": {
                "AudienceProfiles": {
                  "Public": {
                    "ChannelAttachments": {
                      "AllowedCategories": ["Image"],
                      "MaxFileBytes": 26214400,
                      "MaxFilesPerMessage": 10
                    }
                  }
                }
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public async Task schema_accepts_both_fields()
    {
        var paths = new NetclawPaths(CreateTempBasePath());
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Models": {
                "Definitions": {
                  "d": { "Provider": "p", "ModelId": "m", "MaxOutputTokens": 32000, "Thinking": "Low" }
                },
                "Roles": { "Main": "d" }
              }
            }
            """, TestContext.Current.CancellationToken);

        var result = await new ConfigSchemaDoctorCheck(paths).RunAsync(TestContext.Current.CancellationToken);

        Assert.True(result.Severity == DoctorSeverity.Pass, result.Message);
    }

    [Fact]
    public async Task ReturnsPass_WhenInputModalitiesIsValidCommaString()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Models": {
                "Main": {
                  "Provider": "p",
                  "ModelId": "m",
                  "InputModalities": "Text, Image",
                  "OutputModalities": "Text"
                }
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public async Task ReturnsError_WhenInputModalitiesIsArray()
    {
        // Regression for #988: the legacy array form must now fail schema
        // validation so operators discover the binding mismatch instead of
        // silently getting a wrong (no-override) runtime value.
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Models": {
                "Main": {
                  "Provider": "p",
                  "ModelId": "m",
                  "InputModalities": ["Text", "Image"]
                }
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
    }

    [Fact]
    public async Task ReturnsPass_WhenSessionMaxToolIterationsPerTurnSet()
    {
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Session": {
                "MaxToolIterationsPerTurn": 50
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public async Task ReturnsPass_WhenSessionTuningCheckInThresholdsSet()
    {
        // The binder reads these keys. additionalProperties: false would otherwise reject them, and
        // doctor --fix would delete them without a backup.
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Session": {
                "Tuning": {
                  "CheckInStatusSeconds": 120,
                  "CheckInWithdrawSeconds": 900
                }
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public async Task ReturnsError_WhenStaleSessionMaxToolCallsPerTurnPresent()
    {
        // Regression guard for the rename: the old MaxToolCallsPerTurn property
        // must be rejected as an unknown property by the Session schema, so
        // operators upgrading discover the rename via netclaw doctor instead of
        // a silently-ignored value at runtime.
        var basePath = CreateTempBasePath();
        var paths = new NetclawPaths(basePath);
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Session": {
                "MaxToolCallsPerTurn": 30
              }
            }
            """, TestContext.Current.CancellationToken);

        var check = new ConfigSchemaDoctorCheck(paths);
        var result = await check.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
        Assert.Contains("MaxToolCallsPerTurn", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("ToolOverrides", "shell_execute", "null")]
    [InlineData("ToolOverrides", "shell_execute", "{}")]
    [InlineData("ToolOverrides", "shell_execute", "[]")]
    [InlineData("ToolOverrides", "shell_execute", "\"\"")]
    [InlineData("McpServerDefaults", "notion", "null")]
    [InlineData("McpServerDefaults", "notion", "{}")]
    [InlineData("McpServerDefaults", "notion", "[]")]
    [InlineData("McpServerDefaults", "notion", "\"\"")]
    public async Task ReturnsPass_WhenApprovalPolicyMapHasValuelessEntry(string map, string key, string value)
    {
        // The config loader drops a null, "", {} or [] entry with a warning, so the schema check must not fail it.
        var result = await RunSchemaCheck($$"""
            { "configVersion": 1, "Tools": { "AudienceProfiles": { "Team": { "ApprovalPolicy": { "{{map}}": { "{{key}}": {{value}} } } } } } }
            """);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Theory]
    [InlineData("ToolOverrides")]
    [InlineData("McpServerDefaults")]
    public async Task ReturnsPass_WhenApprovalPolicyMapIsNull(string map)
    {
        var result = await RunSchemaCheck($$"""
            { "configVersion": 1, "Tools": { "AudienceProfiles": { "Team": { "ApprovalPolicy": { "{{map}}": null } } } } }
            """);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Theory]
    [InlineData("{ \"AudienceProfiles\": { \"Team\": { \"AllowedTools\": VALUE } } }")]
    [InlineData("{ \"AudienceProfiles\": { \"Team\": { \"AllowedMcpServers\": VALUE } } }")]
    [InlineData("{ \"AudienceProfiles\": { \"Team\": { \"ReadFiles\": { \"Roots\": VALUE } } } }")]
    [InlineData("{ \"AudienceProfiles\": { \"Team\": { \"WriteFiles\": { \"Roots\": VALUE } } } }")]
    [InlineData("{ \"AudienceProfiles\": { \"Team\": { \"AttachFiles\": { \"Roots\": VALUE } } } }")]
    [InlineData("{ \"AudienceProfiles\": { \"Team\": { \"ChannelAttachments\": { \"AllowedCategories\": VALUE } } } }")]
    [InlineData("{ \"AudienceProfiles\": { \"GlobalReadRoots\": VALUE } }")]
    [InlineData("{ \"WebFetch\": { \"HttpAllowList\": VALUE } }")]
    public async Task DefaultedLists_AcceptNullEmptyObjectEmptyArrayAndEmptyString_ButNotAScalar(string toolsTemplate)
    {
        foreach (var value in new[] { "null", "{}", "[]", "\"\"" })
        {
            var result = await RunSchemaCheck(
                "{ \"configVersion\": 1, \"Tools\": " + toolsTemplate.Replace("VALUE", value, StringComparison.Ordinal) + " }");
            Assert.True(result.Severity == DoctorSeverity.Pass, $"{value} in {toolsTemplate}: {result.Message}");
        }

        var scalar = await RunSchemaCheck(
            "{ \"configVersion\": 1, \"Tools\": " + toolsTemplate.Replace("VALUE", "\"file_read\"", StringComparison.Ordinal) + " }");
        Assert.Equal(DoctorSeverity.Error, scalar.Severity);
        Assert.Contains("array", scalar.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("ToolOverrides", "[]")]
    [InlineData("ToolOverrides", "\"\"")]
    [InlineData("McpServerDefaults", "[]")]
    [InlineData("McpServerDefaults", "\"\"")]
    public async Task ReturnsPass_WhenApprovalPolicyMapIsEmptyArrayOrString(string map, string value)
    {
        var result = await RunSchemaCheck($$"""
            { "configVersion": 1, "Tools": { "AudienceProfiles": { "Team": { "ApprovalPolicy": { "{{map}}": {{value}} } } } } }
            """);

        Assert.Equal(DoctorSeverity.Pass, result.Severity);
    }

    [Fact]
    public void IntegerApprovalModes_AreFixedAgainstTheEmbeddedSchema()
    {
        // The fix maps an integer to the enum entry at that index, so Auto, Approval and Deny must
        // stay first in the approval mode enums, in the order of ToolApprovalMode.
        var schemaText = EmbeddedSchemaLoader.LoadConfigSchema(EmbeddedSchemaLoader.CurrentSchemaVersion)!;
        var schema = global::Json.Schema.JsonSchema.FromText(schemaText);
        var schemaJson = JsonNode.Parse(schemaText)!.AsObject();
        var config = JsonNode.Parse("""
            { "configVersion": 1, "Tools": { "AudienceProfiles": { "Team": { "ApprovalPolicy": {
              "DefaultMode": 1,
              "ToolOverrides": { "a": 0, "b": 1, "c": 2, "d": 3, "e": -1 },
              "McpServerDefaults": { "s": 2 } } } } } }
            """)!.AsObject();

        Assert.Equal(["Auto", "Approval", "Deny"], Enum.GetNames<ToolApprovalMode>());
        Assert.True(SchemaFixResolver.TryApplySchemaFixes(schema, schemaJson, config, out _));

        var policy = config["Tools"]!["AudienceProfiles"]!["Team"]!["ApprovalPolicy"]!;
        Assert.Equal("Approval", policy["DefaultMode"]!.GetValue<string>());
        Assert.Equal("Auto", policy["ToolOverrides"]!["a"]!.GetValue<string>());
        Assert.Equal("Approval", policy["ToolOverrides"]!["b"]!.GetValue<string>());
        Assert.Equal("Deny", policy["ToolOverrides"]!["c"]!.GetValue<string>());
        Assert.Equal(3, policy["ToolOverrides"]!["d"]!.GetValue<int>());
        Assert.Equal(-1, policy["ToolOverrides"]!["e"]!.GetValue<int>());
        Assert.Equal("Deny", policy["McpServerDefaults"]!["s"]!.GetValue<string>());

        // Without the two values that the fix leaves alone, the fixed config is valid.
        policy["ToolOverrides"]!.AsObject().Remove("d");
        policy["ToolOverrides"]!.AsObject().Remove("e");
        Assert.True(schema.Evaluate(config).IsValid);
    }

    [Fact]
    public async Task ValidListsAreNotReportedAsErrors_WhenAnotherFieldIsInvalid()
    {
        // The list schemas use anyOf. A valid array must not leave a failed branch in the report,
        // or the real errors fall out of the first five lines and the lists look wrong.
        var result = await RunSchemaCheck("""
            {
              "configVersion": 1,
              "Slack": { "Enabled": "yes" },
              "Tools": {
                "WebFetch": { "HttpAllowList": ["localhost"] },
                "AudienceProfiles": {
                  "GlobalReadRoots": ["{skills_dir}"],
                  "Team": {
                    "AllowedTools": ["file_read"],
                    "AllowedMcpServers": ["notion"],
                    "ReadFiles": { "Roots": ["/srv/a"] },
                    "WriteFiles": { "Roots": ["/srv/a"] },
                    "AttachFiles": { "Roots": ["/srv/a"] },
                    "ChannelAttachments": { "AllowedCategories": ["Image"] },
                    "ApprovalPolicy": { "ToolOverrides": { "shell_execute": "Sometimes" } }
                  }
                }
              }
            }
            """);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
        Assert.Contains("/Slack/Enabled", result.Message, StringComparison.Ordinal);
        Assert.Contains("/ToolOverrides/shell_execute", result.Message, StringComparison.Ordinal);
        foreach (var list in new[] { "HttpAllowList", "GlobalReadRoots", "AllowedTools", "AllowedMcpServers", "Roots", "AllowedCategories" })
            Assert.DoesNotContain(list, result.Message, StringComparison.Ordinal);
    }

    private async Task<DoctorCheckResult> RunSchemaCheck(string json)
    {
        var paths = new NetclawPaths(CreateTempBasePath());
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath, json, TestContext.Current.CancellationToken);
        return await new ConfigSchemaDoctorCheck(paths).RunAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ReturnsError_WhenToolOverridesHasUnknownMode()
    {
        var paths = new NetclawPaths(CreateTempBasePath());
        paths.EnsureDirectoriesExist();

        await File.WriteAllTextAsync(paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Tools": { "AudienceProfiles": { "Team": { "ApprovalPolicy": { "ToolOverrides": { "shell_execute": "Sometimes" } } } } } }
            """, TestContext.Current.CancellationToken);

        var result = await new ConfigSchemaDoctorCheck(paths).RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
    }

    private string CreateTempBasePath()
    {
        var path = Path.Combine(_temp.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}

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

    public sealed record SchemaCase
    {
        public required string Name { get; init; }
        public required DoctorSeverity Severity { get; init; }
        public required string Config { get; init; }
        public string[] MessageContainsIgnoreCase { get; init; } = [];

        public override string ToString() => Name;
    }

    public static TheoryData<SchemaCase> SchemaCases() => new()
    {
        new SchemaCase
        {
            Name = "ReturnsPass_WhenConfigMatchesSchemaV1",
            Severity = DoctorSeverity.Pass,
            Config = """
                {
                  "configVersion": 1,
                  "Slack": {
                    "Enabled": true,
                    "MentionOnly": true,
                    "AllowDirectMessages": false,
                    "AllowedChannelIds": ["C123"]
                  }
                }
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsError_WhenConfigAttemptsToSelectPersistence",
            Severity = DoctorSeverity.Error,
            Config = """
                {
                  "configVersion": 1,
                  "Persistence": {
                    "Provider": "InMemory"
                  }
                }
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsPass_WhenMemoryEmbeddingsConfigMatchesSchemaV1",
            Severity = DoctorSeverity.Pass,
            Config = """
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
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsError_WhenMemoryEmbeddingsHasAnUnknownProperty",
            Severity = DoctorSeverity.Error,
            Config = """
                {
                  "configVersion": 1,
                  "Memory": {
                    "Embeddings": {
                      "Enabled": true,
                      "NotARealProperty": "oops"
                    }
                  }
                }
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsPass_WhenMemoryCurationConfigMatchesSchemaV1",
            Severity = DoctorSeverity.Pass,
            Config = """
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
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsError_WhenMemoryCurationHasAnUnknownProperty",
            Severity = DoctorSeverity.Error,
            Config = """
                {
                  "configVersion": 1,
                  "Memory": {
                    "Curation": {
                      "NominatorK": 3,
                      "NotARealProperty": "oops"
                    }
                  }
                }
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsPass_WhenMemoryRecallConfigMatchesSchemaV1",
            Severity = DoctorSeverity.Pass,
            Config = """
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
                """,
        },
        // memory-query-prefix design D3: MinCosineSimilarity is now nullable
        // ("type": ["number", "null"]) — an explicit null (the default, meaning "follow the active
        // model's manifest calibration") must remain schema-valid, not just an omitted property.
        new SchemaCase
        {
            Name = "ReturnsPass_WhenMemoryRecallMinCosineSimilarityIsExplicitlyNull",
            Severity = DoctorSeverity.Pass,
            Config = """
                {
                  "configVersion": 1,
                  "Memory": {
                    "Enabled": true,
                    "Recall": {
                      "MinCosineSimilarity": null
                    }
                  }
                }
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsError_WhenMemoryRecallHasAnUnknownProperty",
            Severity = DoctorSeverity.Error,
            Config = """
                {
                  "configVersion": 1,
                  "Memory": {
                    "Recall": {
                      "VectorWeight": 0.6,
                      "NotARealProperty": "oops"
                    }
                  }
                }
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsPass_WhenReverseProxyTrustedProxiesLookValid",
            Severity = DoctorSeverity.Pass,
            Config = """
                {
                  "configVersion": 1,
                  "Daemon": {
                    "Host": "10.0.0.10",
                    "ExposureMode": "reverse-proxy",
                    "TrustedProxies": ["10.0.0.5", "10.0.0.0/24"]
                  }
                }
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsPass_WhenSkipTunnelProcessCheck_IsBoolean",
            Severity = DoctorSeverity.Pass,
            Config = """
                {
                  "configVersion": 1,
                  "Daemon": {
                    "ExposureMode": "tailscale-serve",
                    "SkipTunnelProcessCheck": true
                  }
                }
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsPass_WhenMemoryAndSubAgentsSectionsValid",
            Severity = DoctorSeverity.Pass,
            Config = """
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
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsPass_WhenToolsAudienceProfilesAndMcpCapabilityValid",
            Severity = DoctorSeverity.Pass,
            Config = """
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
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsError_WhenMemoryProviderInvalid",
            Severity = DoctorSeverity.Error,
            Config = """
                {
                  "configVersion": 1,
                  "Memory": {
                    "Provider": "redis"
                  }
                }
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsError_WhenSubAgentTimeoutTooLow",
            Severity = DoctorSeverity.Error,
            Config = """
                {
                  "configVersion": 1,
                  "SubAgents": {
                    "PrefillTimeoutSeconds": 2
                  }
                }
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsError_WhenSubAgentTimeoutTooHigh",
            Severity = DoctorSeverity.Error,
            Config = """
                {
                  "configVersion": 1,
                  "SubAgents": {
                    "PrefillTimeoutSeconds": 99999
                  }
                }
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsPass_WhenDaemonSectionValid",
            Severity = DoctorSeverity.Pass,
            Config = """
                {
                  "configVersion": 1,
                  "Daemon": {
                    "Host": "0.0.0.0",
                    "Port": 8443,
                    "ExposureMode": "tailscale-serve"
                  }
                }
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsError_WhenDaemonExposureModeInvalid",
            Severity = DoctorSeverity.Error,
            Config = """
                {
                  "configVersion": 1,
                  "Daemon": {
                    "ExposureMode": "kubernetes-ingress"
                  }
                }
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsPass_WhenDaemonSectionAbsent",
            Severity = DoctorSeverity.Pass,
            Config = """
                {
                  "configVersion": 1
                }
                """,
        },
        // Bear-trap test for the channel-ingress-attachments migration path:
        // an existing config without any ChannelAttachments block must
        // continue to validate against schema v1. New fields on
        // ToolAudienceProfile are optional, so omitting them is legal.
        new SchemaCase
        {
            Name = "ReturnsPass_WhenToolsSectionMissingChannelAttachments",
            Severity = DoctorSeverity.Pass,
            Config = """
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
                """,
        },
        // Config that explicitly sets a ChannelAttachments block on one
        // profile should also validate.
        new SchemaCase
        {
            Name = "ReturnsPass_WhenChannelAttachmentsBlockIsExplicit",
            Severity = DoctorSeverity.Pass,
            Config = """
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
                """,
        },
        new SchemaCase
        {
            Name = "schema_accepts_both_fields",
            Severity = DoctorSeverity.Pass,
            Config = """
                {
                  "configVersion": 1,
                  "Models": {
                    "Definitions": {
                      "d": { "Provider": "p", "ModelId": "m", "MaxOutputTokens": 32000, "Thinking": "Low" }
                    },
                    "Roles": { "Main": "d" }
                  }
                }
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsPass_WhenInputModalitiesIsValidCommaString",
            Severity = DoctorSeverity.Pass,
            Config = """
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
                """,
        },
        // Regression for #988: the legacy array form must now fail schema
        // validation so operators discover the binding mismatch instead of
        // silently getting a wrong (no-override) runtime value.
        new SchemaCase
        {
            Name = "ReturnsError_WhenInputModalitiesIsArray",
            Severity = DoctorSeverity.Error,
            Config = """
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
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsPass_WhenSessionMaxToolIterationsPerTurnSet",
            Severity = DoctorSeverity.Pass,
            Config = """
                {
                  "configVersion": 1,
                  "Session": {
                    "MaxToolIterationsPerTurn": 50
                  }
                }
                """,
        },
        // The binder reads these keys. additionalProperties: false would otherwise reject them, and
        // doctor --fix would delete them without a backup.
        new SchemaCase
        {
            Name = "ReturnsPass_WhenSessionTuningCheckInThresholdsSet",
            Severity = DoctorSeverity.Pass,
            Config = """
                {
                  "configVersion": 1,
                  "Session": {
                    "Tuning": {
                      "CheckInStatusSeconds": 120,
                      "CheckInWithdrawSeconds": 900
                    }
                  }
                }
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsError_WhenToolOverridesHasUnknownMode",
            Severity = DoctorSeverity.Error,
            Config = """
                { "configVersion": 1, "Tools": { "AudienceProfiles": { "Team": { "ApprovalPolicy": { "ToolOverrides": { "shell_execute": "Sometimes" } } } } } }
                """,
        },
        new SchemaCase
        {
            Name = "ReturnsError_WhenTrustedProxyMalformed",
            Severity = DoctorSeverity.Error,
            Config = """
                {
                  "configVersion": 1,
                  "Daemon": {
                    "ExposureMode": "reverse-proxy",
                    "TrustedProxies": ["not-an-ip"]
                  }
                }
                """,
            MessageContainsIgnoreCase = ["TrustedProxies"],
        },
        new SchemaCase
        {
            Name = "ReturnsError_WhenTrustedProxyCidrMalformed",
            Severity = DoctorSeverity.Error,
            Config = """
                {
                  "configVersion": 1,
                  "Daemon": {
                    "ExposureMode": "reverse-proxy",
                    "TrustedProxies": ["127.0.0.1/999"]
                  }
                }
                """,
            MessageContainsIgnoreCase = ["TrustedProxies"],
        },
        // Regression guard for the rename: the old MaxToolCallsPerTurn property
        // must be rejected as an unknown property by the Session schema, so
        // operators upgrading discover the rename via netclaw doctor instead of
        // a silently-ignored value at runtime.
        new SchemaCase
        {
            Name = "ReturnsError_WhenStaleSessionMaxToolCallsPerTurnPresent",
            Severity = DoctorSeverity.Error,
            Config = """
                {
                  "configVersion": 1,
                  "Session": {
                    "MaxToolCallsPerTurn": 30
                  }
                }
                """,
            MessageContainsIgnoreCase = ["MaxToolCallsPerTurn"],
        },
    };

    [Theory]
    [MemberData(nameof(SchemaCases))]
    public async Task SchemaCheck_ReportsExpectedResult(SchemaCase row)
    {
        var result = await RunSchemaCheck(row.Config);

        Assert.True(result.Severity == row.Severity, $"{row.Name}: {result.Severity} {result.Message}");
        foreach (var part in row.MessageContainsIgnoreCase)
            Assert.Contains(part, result.Message, StringComparison.OrdinalIgnoreCase);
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

    private string CreateTempBasePath()
    {
        var path = Path.Combine(_temp.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}

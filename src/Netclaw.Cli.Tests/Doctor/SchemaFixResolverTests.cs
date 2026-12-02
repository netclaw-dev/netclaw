// -----------------------------------------------------------------------
// <copyright file="SchemaFixResolverTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json.Nodes;
using Json.Schema;
using Netclaw.Cli.Doctor;
using Xunit;

namespace Netclaw.Cli.Tests.Doctor;

public sealed class SchemaFixResolverTests
{
    private const string ServerLevelEnumSchema = """
        {
          "type": "object",
          "properties": {
            "Servers": {
              "type": "object",
              "additionalProperties": {
                "type": "object",
                "properties": {
                  "Level": {
                    "type": "string",
                    "enum": ["Low", "Medium", "High"],
                    "default": "Low"
                  }
                },
                "additionalProperties": false
              }
            }
          }
        }
        """;

    [Fact]
    public void FixesIntegerEnumToString()
    {
        var (schema, schemaJson) = ParseSchema(ServerLevelEnumSchema);

        var config = JsonNode.Parse("""
            {
              "Servers": {
                "alpha": { "Level": 2 }
              }
            }
            """)!.AsObject();

        var result = SchemaFixResolver.TryApplySchemaFixes(schema, schemaJson, config, out var fixes);

        Assert.True(result);
        Assert.Single(fixes);
        Assert.Contains("High", fixes[0]);
        Assert.Equal("High", config["Servers"]!["alpha"]!["Level"]!.GetValue<string>());
    }

    private const string ModeMapSchema = """
        {
          "type": "object",
          "properties": {
            "Overrides": {
              "type": "object",
              "additionalProperties": {
                "type": ["string", "null", "array", "object"],
                "enum": ["Auto", "Approval", "Deny", "", null, [], {}]
              }
            }
          }
        }
        """;

    [Theory]
    [InlineData(1, "Approval")]
    [InlineData(3, null)]
    [InlineData(5, null)]
    public void IntegerModeInAMapThatAlsoListsIgnoredValues_IsFixedOnlyToAMode(int value, string? expected)
    {
        var (schema, schemaJson) = ParseSchema(ModeMapSchema);
        var config = JsonNode.Parse($$"""{ "Overrides": { "shell_execute": {{value}} } }""")!.AsObject();

        var result = SchemaFixResolver.TryApplySchemaFixes(schema, schemaJson, config, out _);

        Assert.Equal(expected is not null, result);
        if (expected is not null)
            Assert.Equal(expected, config["Overrides"]!["shell_execute"]!.GetValue<string>());
    }

    [Fact]
    public void SkipsAlreadyCorrectStringEnum()
    {
        var (schema, schemaJson) = ParseSchema(ServerLevelEnumSchema);

        var config = JsonNode.Parse("""
            {
              "Servers": {
                "alpha": { "Level": "Medium" }
              }
            }
            """)!.AsObject();

        var result = SchemaFixResolver.TryApplySchemaFixes(schema, schemaJson, config, out var fixes);

        Assert.False(result);
        Assert.Empty(fixes);
    }

    [Fact]
    public void SkipsOutOfRangeIntegerEnum()
    {
        var (schema, schemaJson) = ParseSchema(ServerLevelEnumSchema);

        var config = JsonNode.Parse("""
            {
              "Servers": {
                "alpha": { "Level": 99 }
              }
            }
            """)!.AsObject();

        var result = SchemaFixResolver.TryApplySchemaFixes(schema, schemaJson, config, out var fixes);

        // Should not fix — integer is out of enum range.
        // The type+enum error is still raised but we can't map 99 to a valid value.
        Assert.False(result);
        Assert.Empty(fixes);
    }

    [Fact]
    public void FixesMultipleServerEntries()
    {
        var (schema, schemaJson) = ParseSchema(ServerLevelEnumSchema);

        var config = JsonNode.Parse("""
            {
              "Servers": {
                "alpha": { "Level": 0 },
                "beta": { "Level": "High" },
                "gamma": { "Level": 1 }
              }
            }
            """)!.AsObject();

        var result = SchemaFixResolver.TryApplySchemaFixes(schema, schemaJson, config, out var fixes);

        Assert.True(result);
        Assert.Equal(2, fixes.Count);
        Assert.Equal("Low", config["Servers"]!["alpha"]!["Level"]!.GetValue<string>());
        Assert.Equal("High", config["Servers"]!["beta"]!["Level"]!.GetValue<string>());
        Assert.Equal("Medium", config["Servers"]!["gamma"]!["Level"]!.GetValue<string>());
    }

    [Fact]
    public void InsertsDefaultForMissingRequiredProperty()
    {
        var (schema, schemaJson) = ParseSchema("""
            {
              "type": "object",
              "required": ["configVersion"],
              "properties": {
                "configVersion": {
                  "type": "integer",
                  "default": 1
                },
                "Name": {
                  "type": "string"
                }
              }
            }
            """);

        var config = JsonNode.Parse("""
            {
              "Name": "test"
            }
            """)!.AsObject();

        var result = SchemaFixResolver.TryApplySchemaFixes(schema, schemaJson, config, out var fixes);

        Assert.True(result);
        Assert.Single(fixes);
        Assert.Contains("configVersion", fixes[0]);
        Assert.Equal(1, config["configVersion"]!.GetValue<int>());
    }

    [Fact]
    public void SkipsMissingRequiredWithoutDefault()
    {
        var (schema, schemaJson) = ParseSchema("""
            {
              "type": "object",
              "required": ["configVersion"],
              "properties": {
                "configVersion": {
                  "type": "integer"
                }
              }
            }
            """);

        var config = JsonNode.Parse("""
            {
              "Name": "test"
            }
            """)!.AsObject();

        var result = SchemaFixResolver.TryApplySchemaFixes(schema, schemaJson, config, out var fixes);

        Assert.False(result);
        Assert.Empty(fixes);
    }

    [Fact]
    public void RemovesDisallowedAdditionalProperty()
    {
        var (schema, schemaJson) = ParseSchema("""
            {
              "type": "object",
              "properties": {
                "Servers": {
                  "type": "object",
                  "additionalProperties": {
                    "type": "object",
                    "properties": {
                      "Transport": {
                        "type": "string"
                      }
                    },
                    "additionalProperties": false
                  }
                }
              }
            }
            """);

        var config = JsonNode.Parse("""
            {
              "Servers": {
                "alpha": {
                  "Transport": "stdio",
                  "CapabilityClass": "MemorySafe"
                }
              }
            }
            """)!.AsObject();

        var result = SchemaFixResolver.TryApplySchemaFixes(schema, schemaJson, config, out var fixes);

        Assert.True(result);
        Assert.Single(fixes);
        Assert.Contains("CapabilityClass", fixes[0]);
        Assert.Null(config["Servers"]!["alpha"]!["CapabilityClass"]);
        Assert.Equal("stdio", config["Servers"]!["alpha"]!["Transport"]!.GetValue<string>());
    }

    [Fact]
    public void LeavesAllowedPropertiesUntouched()
    {
        var (schema, schemaJson) = ParseSchema("""
            {
              "type": "object",
              "properties": {
                "Name": { "type": "string" },
                "Value": { "type": "integer" }
              },
              "additionalProperties": true
            }
            """);

        var config = JsonNode.Parse("""
            {
              "Name": "test",
              "Value": 42,
              "Extra": "custom"
            }
            """)!.AsObject();

        var result = SchemaFixResolver.TryApplySchemaFixes(schema, schemaJson, config, out var fixes);

        Assert.False(result);
        Assert.Empty(fixes);
    }

    [Fact]
    public void HandlesRefBasedEnumSchema()
    {
        var (schema, schemaJson) = ParseSchema("""
            {
              "type": "object",
              "properties": {
                "Mode": { "$ref": "#/$defs/AccessMode" }
              },
              "additionalProperties": false,
              "$defs": {
                "AccessMode": {
                  "type": "string",
                  "enum": ["ReadOnly", "ReadWrite", "Admin"]
                }
              }
            }
            """);

        var config = JsonNode.Parse("""
            {
              "Mode": 1
            }
            """)!.AsObject();

        var result = SchemaFixResolver.TryApplySchemaFixes(schema, schemaJson, config, out var fixes);

        Assert.True(result);
        Assert.Single(fixes);
        Assert.Equal("ReadWrite", config["Mode"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("oneOf")]
    [InlineData("anyOf")]
    public void IgnoresDisallowedPropertiesFromInactiveUnionBranch(string unionKeyword)
    {
        var (schema, schemaJson) = ParseSchema($$"""
            {
              "type": "object",
              "properties": {
                "Models": {
                  "{{unionKeyword}}": [
                    {
                      "type": "object",
                      "properties": {
                        "Main": { "type": "string" }
                      },
                      "additionalProperties": false
                    },
                    {
                      "type": "object",
                      "required": ["Definitions", "Roles"],
                      "properties": {
                        "Definitions": { "type": "object" },
                        "Roles": { "type": "object" }
                      },
                      "additionalProperties": false
                    }
                  ]
                },
                "Settings": {
                  "type": "object",
                  "properties": {
                    "Enabled": { "type": "boolean" }
                  },
                  "additionalProperties": false
                }
              }
            }
            """);

        var config = JsonNode.Parse("""
            {
              "Models": {
                "Definitions": {},
                "Roles": {}
              },
              "Settings": {
                "Enabled": true,
                "Retired": true
              }
            }
            """)!.AsObject();

        var result = SchemaFixResolver.TryApplySchemaFixes(schema, schemaJson, config, out var fixes);

        Assert.True(result);
        Assert.Single(fixes);
        Assert.Null(config["Settings"]!["Retired"]);
        Assert.NotNull(config["Models"]!["Definitions"]);
        Assert.NotNull(config["Models"]!["Roles"]);
    }

    /// <summary>
    /// A typo key inside a version 2 channel entry stops the daemon at startup.
    /// The fix must keep it, so the error stays loud; a removal would silently
    /// turn the mention rule off. Other stale keys still go.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void KeepsUnknownKeysUnderVersion2ChannelShape(int version)
    {
        var (schema, schemaJson) = ParseSchema(Netclaw.Configuration.EmbeddedSchemaLoader.LoadConfigSchema(version)!);
        var config = JsonNode.Parse($$"""
            {
              "configVersion": {{version}},
              "Slack": {
                "Enabled": true,
                "Channels": { "C1": { "Audience": "team", "MentionRequiredInThred": true } },
                "DirectMessages": { "Audience": "public", "Conversation": { "D1": { "Audience": "team" } } }
              },
              "McpServers": {
                "memorizer": { "Transport": "stdio", "Command": "uvx", "Enabled": true, "CapabilityClass": "MemorySafe" }
              }
            }
            """)!.AsObject();

        SchemaFixResolver.TryApplySchemaFixes(schema, schemaJson, config, out _);

        Assert.True(config["Slack"]!["Channels"]!["C1"]!.AsObject().ContainsKey("MentionRequiredInThred"));
        Assert.True(config["Slack"]!["DirectMessages"]!.AsObject().ContainsKey("Conversation"));
        Assert.False(config["McpServers"]!["memorizer"]!.AsObject().ContainsKey("CapabilityClass"));
    }

    private static (JsonSchema Schema, JsonObject Json) ParseSchema(string schemaText)
    {
        var schema = JsonSchema.FromText(schemaText);
        var json = JsonNode.Parse(schemaText)!.AsObject();
        return (schema, json);
    }
}

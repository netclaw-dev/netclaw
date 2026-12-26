// -----------------------------------------------------------------------
// <copyright file="ConfigJsonTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Netclaw.Configuration.Tests;

public sealed class ConfigJsonTests
{
    [Theory]
    [InlineData("""{ "Slack": "", "slack": { "Enabled": true } }""")]
    [InlineData("""{ "slack": { "Enabled": true }, "Slack": "" }""")]
    [InlineData("""{ "McpServers": { "a": { "Url": "u" } }, "mcpServers": { "b": { "Url": "v" }, "A": { "Enabled": false } } }""")]
    [InlineData("""{ "Slack": null, "slack": { "Enabled": true } }""")]
    [InlineData("""{ "slack": { "Enabled": true }, "Slack": null }""")]
    [InlineData("""{ "Slack": { "Enabled": true }, "slack": {} }""")]
    [InlineData("""{ "Slack": { "AllowedChannelIds": ["C1"], "allowedChannelIds": [] } }""")]
    [InlineData("""{ "Slack": { "allowedChannelIds": [], "AllowedChannelIds": ["C1"] } }""")]
    [InlineData("""{ "mcpServers": [], "McpServers": { "a": { "Url": "u" } } }""")]
    [InlineData("""{ "Slack": { "Enabled": true }, "Slack": { "SocketMode": true } }""")]
    [InlineData("""{ "Daemon:Port": 5199, "Sources": [ { "Name": "a" }, [ 1, 2.5e3, true, null ] ] }""")]
    public void Parse_gives_the_values_that_the_configuration_provider_reads(string json)
        => Assert.Equal(Load(json), Load(ConfigJson.Parse(json).ToJsonString()));

    [Theory]
    [InlineData("""{ "Slack": { "Enabled": true, "enabled": false } }""", "Slack:enabled")]
    [InlineData("""{ "Slack": { "AllowedChannelIds": ["C1"] }, "slack": { "allowedChannelIds": ["C2"] } }""", "slack:allowedChannelIds")]
    public void Parse_refuses_two_values_for_one_setting_like_the_provider(string json, string path)
    {
        Assert.ThrowsAny<FormatException>(() => Load(json));
        Assert.Contains($"'{path}'", Assert.Throws<JsonException>(() => ConfigJson.Parse(json)).Message, StringComparison.Ordinal);
    }

    // The provider keeps both values, but a JSON file cannot. A write would drop one of them.
    [Theory]
    [InlineData("""{ "Slack": "x", "slack": { "Enabled": true } }""")]
    [InlineData("""{ "Slack": { "Enabled": true }, "slack": "x" }""")]
    [InlineData("""{ "Webhooks": [ { "Url": "u" } ], "webhooks": { "ops": { "Url": "v" } } }""")]
    public void Parse_refuses_a_file_that_a_write_cannot_keep(string json)
        => Assert.Throws<JsonException>(() => ConfigJson.Parse(json));

    private static string Load(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return string.Join('\n', new ConfigurationBuilder().AddJsonStream(stream).Build().AsEnumerable()
            .Where(static pair => !string.IsNullOrEmpty(pair.Value))
            .Select(static pair => $"{pair.Key.ToLowerInvariant()} = {pair.Value}")
            .Order(StringComparer.Ordinal));
    }
}

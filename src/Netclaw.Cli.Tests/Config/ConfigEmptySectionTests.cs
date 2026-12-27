// -----------------------------------------------------------------------
// <copyright file="ConfigEmptySectionTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using Netclaw.Cli.Config;
using Netclaw.Configuration;
using Xunit;

namespace Netclaw.Cli.Tests.Config;

/// <summary>
/// The daemon reads four JSON forms as a section with no settings. The commands that edit the file must accept
/// the same forms.
/// </summary>
public sealed class ConfigEmptySectionTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"\"")]
    public void An_edit_accepts_each_form_that_the_daemon_reads_as_a_section_with_no_settings(string value)
    {
        var json = $$"""{ "McpServers": {{value}} }""";
        Assert.Empty(ConfigJson.Load(json).GetSection("McpServers").GetChildren());

        Assert.Empty(ConfigFileHelper.GetSectionOrNull(ConfigFileHelper.ParseObject(json), "McpServers") ?? []);

        var config = ConfigFileHelper.ParseObject(json);
        ConfigFileHelper.GetOrCreateSection(config, "McpServers")["github"] = new { Transport = "stdio" };
        Assert.Equal("stdio", ConfigJson.Load(JsonSerializer.Serialize(config))["McpServers:github:Transport"]);
    }

    [Theory]
    [InlineData("[\"github\"]")]
    [InlineData("\"github\"")]
    [InlineData("0")]
    public void An_edit_does_not_replace_a_value_that_is_not_a_section(string value)
    {
        var json = $$"""{ "McpServers": {{value}} }""";
        var config = ConfigFileHelper.ParseObject(json);

        Assert.Throws<JsonException>(() => ConfigFileHelper.GetOrCreateSection(config, "McpServers"));
        Assert.Throws<JsonException>(() => ConfigFileHelper.GetSectionOrNull(config, "McpServers"));

        Assert.Equal(value, ((JsonElement)config["McpServers"]).GetRawText());
    }
}

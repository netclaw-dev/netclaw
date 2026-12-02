// -----------------------------------------------------------------------
// <copyright file="ChannelConfigShapeDoctorCheckTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text;
using Microsoft.Extensions.Configuration;
using Netclaw.Cli.Doctor;
using Xunit;

namespace Netclaw.Cli.Tests.Doctor;

public sealed class ChannelConfigShapeDoctorCheckTests
{
    [Theory]
    [InlineData("""{ "configVersion": 1 }""")]
    [InlineData("""{ "configVersion": 1, "Slack": { "Enabled": true, "AllowedChannelIds": ["C1"], "ChannelAudiences": { "dm": "team" } } }""")]
    [InlineData("""{ "configVersion": 2, "Discord": { "Enabled": true, "Channels": { "1": { "Audience": "team" } }, "DirectMessages": { "Audience": "public" } } }""")]
    public async Task Passes_for_a_section_that_the_daemon_binds(string json)
    {
        var result = await new ChannelConfigShapeDoctorCheck(Layers(json)).RunAsync(TestContext.Current.CancellationToken);

        Assert.True(result.Severity == DoctorSeverity.Pass, result.Message);
    }

    [Theory]
    [InlineData("""{ "configVersion": 1, "Slack": { "AllowedChannelIds": ["C1"], "Channels": { "C2": { "Audience": "team" } } } }""", "mixes")]
    [InlineData("""{ "configVersion": 2, "Slack": { "DefaultChannelName": "general", "Channels": { "C2": { "Audience": "team" } } } }""", "DefaultChannelName")]
    [InlineData("""{ "configVersion": 2, "Mattermost": { "Channels": { "a1": { "Audience": "team" } }, "DirectMessages": { "Conversations": { "A1": { "Audience": "team" } } } } }""", "more than once")]
    public async Task Reports_an_error_for_a_section_that_the_daemon_refuses(string json, string fragment)
    {
        var result = await new ChannelConfigShapeDoctorCheck(Layers(json)).RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
        Assert.Contains(fragment, result.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The schema check reads only netclaw.json. A version 1 key from an upper
    /// layer (secrets.json or a NETCLAW_* variable) over a version 2 file is
    /// visible only to this check.
    /// </summary>
    [Fact]
    public async Task Reports_a_mixed_shape_across_layers()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(
                """{ "configVersion": 2, "Slack": { "Channels": { "C1": { "Audience": "team" } } } }""")))
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Slack:AllowedChannelIds:0"] = "C9" })
            .Build();

        var result = await new ChannelConfigShapeDoctorCheck(configuration).RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DoctorSeverity.Error, result.Severity);
        Assert.Contains("mixes", result.Message, StringComparison.Ordinal);
    }

    private static IConfiguration Layers(string json)
        => new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();
}

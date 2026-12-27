// -----------------------------------------------------------------------
// <copyright file="McpServerEntryBindingTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Microsoft.Extensions.Configuration;
using Netclaw.Configuration.Secrets;
using Netclaw.Tests.Utilities;
using Xunit;

namespace Netclaw.Configuration.Tests;

/// <summary>
/// Pins the daemon-side binding behavior for <see cref="McpServerEntry.Headers"/>
/// and <see cref="McpServerEntry.EnvironmentVariables"/>. Before SensitiveString
/// wrapping, the daemon was binding the raw ciphertext (<c>ENC:…</c>) verbatim
/// into <see cref="Dictionary{TKey,TValue}"/>, then forwarding it as the literal
/// <c>Authorization</c> header / env value. Any HTTP MCP server that authenticates
/// from the first byte rejected the resulting garbage with 401 (see issue #1118).
/// </summary>
[Collection(SensitiveStringStaticStateCollection.Name)]
public sealed class McpServerEntryBindingTests : IDisposable
{
    private readonly DisposableTempDir _dir = new();
    private readonly ISecretsProtector? _previousProtector;

    public McpServerEntryBindingTests()
    {
        _previousProtector = SensitiveStringTypeConverter.Protector;
    }

    public void Dispose()
    {
        SensitiveStringTypeConverter.Protector = _previousProtector;
        _dir.Dispose();
    }

    [Fact]
    public void Headers_bound_from_configuration_decrypt_ENC_values()
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        var protector = SecretsProtection.CreateProtector(paths);
        SensitiveStringTypeConverter.Protector = protector;

        var encrypted = protector.Protect("Bearer real-token-abc");
        Assert.StartsWith("ENC:", encrypted, StringComparison.Ordinal);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["McpServers:atlassian:Transport"] = "http",
                ["McpServers:atlassian:Url"] = "https://mcp.example.com/v1/mcp",
                ["McpServers:atlassian:Headers:Authorization"] = encrypted,
            })
            .Build();

        var bound = config.GetSection("McpServers")
            .Get<Dictionary<string, McpServerEntry>>() ?? [];

        var entry = Assert.Contains("atlassian", bound);
        var header = Assert.Contains("Authorization", entry.Headers!);
        Assert.Equal("Bearer real-token-abc", header.Value);
    }

    [Fact]
    public void EnvironmentVariables_bound_from_configuration_decrypt_ENC_values()
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        var protector = SecretsProtection.CreateProtector(paths);
        SensitiveStringTypeConverter.Protector = protector;

        var encrypted = protector.Protect("sk-very-real-key");

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["McpServers:weather:Transport"] = "stdio",
                ["McpServers:weather:Command"] = "weather-mcp",
                ["McpServers:weather:EnvironmentVariables:API_KEY"] = encrypted,
            })
            .Build();

        var bound = config.GetSection("McpServers")
            .Get<Dictionary<string, McpServerEntry>>() ?? [];

        var entry = Assert.Contains("weather", bound);
        var env = Assert.Contains("API_KEY", entry.EnvironmentVariables!);
        Assert.Equal("sk-very-real-key", env.Value);
    }

    [Fact]
    public void OAuthClientSecret_bound_from_configuration_decrypts_ENC_value()
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        var protector = SecretsProtection.CreateProtector(paths);
        SensitiveStringTypeConverter.Protector = protector;

        var encrypted = protector.Protect("configured-client-secret");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["McpServers:github:Transport"] = "http",
                ["McpServers:github:Url"] = "https://api.githubcopilot.com/mcp/",
                ["McpServers:github:OAuthClientId"] = "configured-client",
                ["McpServers:github:OAuthClientSecret"] = encrypted,
            })
            .Build();

        var bound = config.GetSection("McpServers")
            .Get<Dictionary<string, McpServerEntry>>() ?? [];

        Assert.Equal("configured-client-secret", bound["github"].OAuthClientSecret?.Value);
    }

    [Fact]
    public void Headers_bound_from_plaintext_values_pass_through_unchanged()
    {
        // Some test fixtures and migration paths may write plaintext Headers
        // directly. The SensitiveString converter must treat any value that
        // lacks the ENC: prefix as already-plaintext and leave it alone.
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        SensitiveStringTypeConverter.Protector = SecretsProtection.CreateProtector(paths);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["McpServers:test:Transport"] = "http",
                ["McpServers:test:Url"] = "https://example.com/mcp",
                ["McpServers:test:Headers:Authorization"] = "Bearer plaintext-token",
            })
            .Build();

        var bound = config.GetSection("McpServers")
            .Get<Dictionary<string, McpServerEntry>>() ?? [];

        Assert.Equal("Bearer plaintext-token", bound["test"].Headers!["Authorization"].Value);
    }

    // A null in the file gives a null in the map. The MCP SDK removes a variable with a null value from the
    // environment that the server inherits. A header has no such rule.
    [Fact]
    public void A_null_variable_reaches_the_transport_and_a_null_header_does_not()
    {
        var bound = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["docs:Headers:X"] = null,
                ["docs:Headers:Y"] = "y",
                ["docs:EnvironmentVariables:A"] = null,
                ["docs:EnvironmentVariables:B"] = "b",
            })
            .Build().GetSection("docs").Get<McpServerEntry>()!;

        Assert.Equal(["Y"], bound.Headers.ToRawValues()!.Keys);
        Assert.Equal(new Dictionary<string, string?> { ["A"] = null, ["B"] = "b" }, bound.EnvironmentVariables.ToRawNullableValues());
    }
}

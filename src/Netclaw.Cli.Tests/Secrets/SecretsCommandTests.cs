// -----------------------------------------------------------------------
// <copyright file="SecretsCommandTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Netclaw.Cli.Secrets;
using Netclaw.Configuration;
using Netclaw.Configuration.Secrets;
using Netclaw.Tests.Utilities;
using Xunit;

namespace Netclaw.Cli.Tests.Secrets;

public sealed class SecretsCommandTests : IDisposable
{
    private readonly DisposableTempDir _dir = new();
    private readonly NetclawPaths _paths;

    public SecretsCommandTests()
    {
        _paths = new NetclawPaths(_dir.Path);
        _paths.EnsureDirectoriesExist();
    }

    public void Dispose()
    {
        _dir.Dispose();
    }

    [Fact]
    public void Set_a_provider_token_expiry_stores_it_unencrypted_and_says_so()
    {
        using var output = new StringWriter();

        var exitCode = SecretsCommand.Run(
            ["secrets", "set", "Providers.copilot.OAuthTokenExpiry", "2026-06-01T01:00:00+00:00"], _paths, output);

        Assert.Equal(0, exitCode);
        Assert.Contains("not encrypted", output.ToString(), StringComparison.Ordinal);
        using var document = JsonDocument.Parse(File.ReadAllText(_paths.SecretsPath));
        Assert.Equal("2026-06-01T01:00:00+00:00",
            document.RootElement.GetProperty("Providers").GetProperty("copilot").GetProperty("OAuthTokenExpiry").GetString());
    }

    [Fact]
    public void Set_a_provider_token_expiry_that_is_not_a_date_leaves_secrets_json_unchanged()
    {
        File.WriteAllText(_paths.SecretsPath, """{"Slack":{"BotToken":"xoxb-1"}}""");
        var before = File.ReadAllBytes(_paths.SecretsPath);
        using var output = new StringWriter();

        var exitCode = SecretsCommand.Run(
            ["secrets", "set", "Providers.copilot.OAuthTokenExpiry", "soon"], _paths, output);

        Assert.Equal(1, exitCode);
        Assert.Contains("must be an ISO 8601 date", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(_paths.SecretsPath));
    }

    [Theory]
    [InlineData("set")]
    [InlineData("add")]
    public void Run_ColonDelimitedPath_UpsertsNestedSecretAndRemovesLiteralCollision(string subcommand)
    {
        File.WriteAllText(_paths.SecretsPath,
            """
            {
              "Discord": {
                "BotToken": "old-token"
              },
              "Discord:BotToken": "literal-collision"
            }
            """);

        using var output = new StringWriter();

        var exitCode = SecretsCommand.Run(["secrets", subcommand, "Discord:BotToken", "new-token"], _paths, output);

        Assert.Equal(0, exitCode);
        Assert.Contains("Set Discord.BotToken", output.ToString());

        var encryptedJson = File.ReadAllText(_paths.SecretsPath);
        Assert.DoesNotContain("\"Discord:BotToken\"", encryptedJson, StringComparison.Ordinal);

        new ConfigurationBuilder()
            .AddJsonFile(_paths.SecretsPath, optional: false, reloadOnChange: false)
            .Build();

        var protector = SecretsProtection.CreateProtector(_paths);
        var decryptedJson = SecretsFileWriter.DecryptJsonLeaves(encryptedJson, protector);
        using var document = JsonDocument.Parse(decryptedJson);

        Assert.Equal("new-token", document.RootElement.GetProperty("Discord").GetProperty("BotToken").GetString());
        Assert.False(document.RootElement.TryGetProperty("Discord:BotToken", out _));
    }

    // A restore by hand can leave both forms. The set must repair the file and keep each other secret.
    [Theory]
    [InlineData("Providers:openai", "ApiKey")]
    [InlineData("providers:OPENAI", "apiKey")]
    public void Set_removes_only_the_second_form_of_the_same_secret(string literalKey, string leaf)
    {
        File.WriteAllText(_paths.SecretsPath, $$"""{ "Providers": { "openai": { "ApiKey": "old" } }, "{{literalKey}}": { "{{leaf}}": "old2", "OAuthRefreshToken": "kept" } }""");

        Assert.Equal(0, SecretsCommand.Run(["secrets", "set", "Providers.openai.ApiKey", "new"], _paths, TextWriter.Null));

        var stored = SecretsFileWriter.DecryptJsonLeaves(File.ReadAllText(_paths.SecretsPath), SecretsProtection.CreateProtector(_paths));
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(stored));
        var openai = new ConfigurationBuilder().AddJsonStream(stream).Build().GetSection("Providers:openai");
        Assert.Equal("new", openai["ApiKey"]);
        Assert.Equal("kept", openai["OAuthRefreshToken"]);
    }

    // Two webhooks in the older list form. The daemon must still read the second one.
    [Fact]
    public void Set_a_value_in_a_list_keeps_the_other_items()
    {
        File.WriteAllText(_paths.SecretsPath, """{ "Notifications": { "Webhooks": [ { "Url": "https://a.example.test" }, { "Url": "https://b.example.test" } ] } }""");

        Assert.Equal(0, SecretsCommand.Run(["secrets", "set", "Notifications.Webhooks.0.Url", "https://new.example.test"], _paths, TextWriter.Null));

        var stored = SecretsFileWriter.DecryptJsonLeaves(File.ReadAllText(_paths.SecretsPath), SecretsProtection.CreateProtector(_paths));
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(stored));
        var urls = new ConfigurationBuilder().AddJsonStream(stream).Build().GetSection("Notifications:Webhooks").GetChildren().Select(static webhook => webhook["Url"]);
        Assert.Equal(["https://new.example.test", "https://b.example.test"], urls);
    }
}

// -----------------------------------------------------------------------
// <copyright file="ConfigSourceCommandTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Netclaw.Cli.Config;
using Netclaw.Cli.Daemon;
using Netclaw.Configuration;
using Netclaw.Tests.Utilities;
using Xunit;

namespace Netclaw.Cli.Tests.Config;

/// <summary>
/// <c>netclaw config show</c> and <c>get</c> render the daemon report. With no daemon they fail
/// and never read netclaw.json, which is the false-answer class that the report removes.
/// </summary>
public sealed class ConfigSourceCommandTests : IDisposable
{
    private readonly DisposableTempDir _dir = new();
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();

    private static readonly ConfigSourceReport.Entry FileEntry = new()
    {
        Key = "Slack:Enabled",
        Value = "true",
        Source = ConfigValueSource.File,
        ShadowedSources = [],
    };

    private static readonly ConfigSourceReport.Entry EnvSecretEntry = new()
    {
        Key = "Slack:BotToken",
        Value = null,
        Source = ConfigValueSource.Environment,
        EnvironmentVariable = "NETCLAW_Slack__BotToken",
        IsSecret = true,
        IsReadOnly = true,
        ShadowedSources = [ConfigValueSource.Secrets],
    };

    public void Dispose()
    {
        _output.Dispose();
        _error.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public async Task Show_prints_a_table_with_secret_placeholder_env_variable_and_shadow_marker()
    {
        var api = CreateDaemonApi(request => request.RequestUri!.AbsolutePath == "/api/config"
            ? Json(new ConfigSourceReport.Response { Entries = [EnvSecretEntry, FileEntry] })
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        var exitCode = await RunAsync(api, "config", "show");

        Assert.Equal(0, exitCode);
        var lines = _output.ToString().Split(Environment.NewLine);
        var tokenLine = Assert.Single(lines, line => line.StartsWith("Slack:BotToken", StringComparison.Ordinal));
        Assert.Contains(ConfigSourceCommand.SecretPlaceholder, tokenLine, StringComparison.Ordinal);
        Assert.Contains("env (NETCLAW_Slack__BotToken) *", tokenLine, StringComparison.Ordinal);
        var enabledLine = Assert.Single(lines, line => line.StartsWith("Slack:Enabled", StringComparison.Ordinal));
        Assert.Contains("true", enabledLine, StringComparison.Ordinal);
        Assert.EndsWith("netclaw.json", enabledLine.TrimEnd(), StringComparison.Ordinal);
        Assert.Contains("A lower layer also sets this key", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Show_json_prints_the_report_dto()
    {
        var api = CreateDaemonApi(_ => Json(new ConfigSourceReport.Response { Entries = [EnvSecretEntry] }));

        var exitCode = await RunAsync(api, "config", "show", "--json");

        Assert.Equal(0, exitCode);
        using var document = JsonDocument.Parse(_output.ToString());
        var entry = Assert.Single(document.RootElement.GetProperty("entries").EnumerateArray());
        Assert.Equal("Slack:BotToken", entry.GetProperty("key").GetString());
        Assert.Equal("Environment", entry.GetProperty("source").GetString());
        Assert.Equal("NETCLAW_Slack__BotToken", entry.GetProperty("environmentVariable").GetString());
        Assert.Equal(JsonValueKind.Null, entry.GetProperty("value").ValueKind);
        Assert.Equal("Secrets", Assert.Single(entry.GetProperty("shadowedSources").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task Get_prints_one_entry_and_escapes_the_key_in_the_route()
    {
        string? requested = null;
        var api = CreateDaemonApi(request =>
        {
            requested = request.RequestUri!.AbsolutePath;
            return Json(EnvSecretEntry);
        });

        var exitCode = await RunAsync(api, "config", "get", "Slack:BotToken");

        Assert.Equal(0, exitCode);
        Assert.Equal("/api/config/Slack%3ABotToken", requested);
        var text = _output.ToString();
        Assert.Contains("Value:    <secret>", text, StringComparison.Ordinal);
        Assert.Contains("Source:   env (NETCLAW_Slack__BotToken)", text, StringComparison.Ordinal);
        Assert.Contains("Shadows:  secrets.json", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_json_prints_the_entry()
    {
        var api = CreateDaemonApi(_ => Json(FileEntry));

        var exitCode = await RunAsync(api, "config", "get", "Slack:Enabled", "--json");

        Assert.Equal(0, exitCode);
        using var document = JsonDocument.Parse(_output.ToString());
        Assert.Equal("true", document.RootElement.GetProperty("value").GetString());
        Assert.Equal("File", document.RootElement.GetProperty("source").GetString());
    }

    [Fact]
    public async Task Get_of_a_key_that_no_layer_sets_exits_non_zero()
    {
        var api = CreateDaemonApi(_ => Json(new ConfigSourceReport.KeyNotFound { Key = "Slack:Missing", Error = "No configuration layer sets 'Slack:Missing'." }, HttpStatusCode.NotFound));

        var exitCode = await RunAsync(api, "config", "get", "Slack:Missing");

        Assert.Equal(1, exitCode);
        Assert.Contains("'Slack:Missing' is not set", _error.ToString(), StringComparison.Ordinal);
        Assert.Empty(_output.ToString());
    }

    [Fact]
    public async Task Get_against_a_daemon_without_the_route_reports_a_version_mismatch_not_an_unset_key()
    {
        var api = CreateDaemonApi(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var exitCode = await RunAsync(api, "config", "get", "Slack:Enabled");

        Assert.Equal(1, exitCode);
        Assert.Contains("does not serve /api/config yet", _error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("is not set", _error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("show")]
    [InlineData("get")]
    public async Task Unreachable_daemon_fails_loudly_and_does_not_read_netclaw_json(string subcommand)
    {
        // A local file that a fallback would read. The command must not print its value.
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        File.WriteAllText(paths.NetclawConfigPath, """{ "Slack": { "Enabled": "LOCAL-FILE-VALUE" } }""");
        var api = CreateDaemonApi(_ => throw new HttpRequestException("connection refused"));

        var exitCode = subcommand == "show"
            ? await RunAsync(api, "config", "show")
            : await RunAsync(api, "config", "get", "Slack:Enabled");

        Assert.Equal(1, exitCode);
        var error = _error.ToString();
        Assert.Contains("Daemon unavailable: could not reach the daemon", error, StringComparison.Ordinal);
        Assert.Contains(ConfigSourceCommand.UnavailableHint, error, StringComparison.Ordinal);
        Assert.DoesNotContain("LOCAL-FILE-VALUE", _output + error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Operator_refusal_is_reported()
    {
        var api = CreateDaemonApi(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));

        var exitCode = await RunAsync(api, "config", "show");

        Assert.Equal(1, exitCode);
        Assert.Contains("requires Operator authority", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Help_and_usage_errors_do_not_contact_the_daemon()
    {
        var calls = 0;
        DaemonApi Factory()
        {
            calls++;
            throw new InvalidOperationException("the daemon must not be contacted");
        }

        Assert.Equal(0, await ConfigSourceCommand.RunAsync(["config", "show", "--help"], Factory, _output, _error));
        Assert.Equal(1, await ConfigSourceCommand.RunAsync(["config", "get"], Factory, _output, _error));
        Assert.Equal(1, await ConfigSourceCommand.RunAsync(["config", "show", "--bogus"], Factory, _output, _error));
        Assert.Equal(0, calls);
    }

    private Task<int> RunAsync(DaemonApi api, params string[] args)
        => ConfigSourceCommand.RunAsync(args, () => api, _output, _error);

    private DaemonApi CreateDaemonApi(Func<HttpRequestMessage, HttpResponseMessage> handler)
    {
        var paths = new NetclawPaths(Path.Combine(_dir.Path, $"api-{Guid.NewGuid():N}"));
        paths.EnsureDirectoriesExist();
        return new DaemonApi(
            new FakeHttpClientFactory(handler),
            new ConfigurationBuilder().Build(),
            paths,
            DaemonApiTestDependencies.CreateProofProtector(),
            TimeProvider.System);
    }

    private static HttpResponseMessage Json<T>(T body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                Encoding.UTF8,
                "application/json"),
        };
}

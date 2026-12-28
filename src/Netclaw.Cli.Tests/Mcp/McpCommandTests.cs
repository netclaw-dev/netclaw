// -----------------------------------------------------------------------
// <copyright file="McpCommandTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Netclaw.Cli.Config;
using Netclaw.Cli.Daemon;
using Netclaw.Cli.Mcp;
using Netclaw.Configuration;
using Netclaw.Tests.Utilities;
using Xunit;

namespace Netclaw.Cli.Tests.Mcp;

public sealed class McpCommandTests : IDisposable
{
    private readonly DisposableTempDir _dir = new();
    private readonly NetclawPaths _paths;
    private readonly StringWriter _output = new();

    public McpCommandTests()
    {
        _paths = new NetclawPaths(_dir.Path);
        _paths.EnsureDirectoriesExist();
    }

    public void Dispose()
    {
        _output.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public async Task Add_StdioServer_WritesConfig()
    {
        var args = new[] { "mcp", "add", "--transport", "stdio", "memorizer", "--", "npx", "-y", "@memorizer/mcp" };
        var exitCode = await McpCommand.RunAsync(args, _paths, output: _output);

        Assert.Equal(0, exitCode);

        var config = ReadConfigFile(_paths.NetclawConfigPath);
        Assert.True(config.RootElement.TryGetProperty("McpServers", out var servers));
        Assert.True(servers.TryGetProperty("memorizer", out var entry));
        Assert.Equal("stdio", entry.GetProperty("Transport").GetString());
        Assert.Equal("npx", entry.GetProperty("Command").GetString());
    }

    [Fact]
    public async Task Add_HttpServer_WritesConfig()
    {
        var args = new[] { "mcp", "add", "--transport", "http", "textforge", "https://textforge.net/mcp" };
        var exitCode = await McpCommand.RunAsync(args, _paths, output: _output);

        Assert.Equal(0, exitCode);

        var config = ReadConfigFile(_paths.NetclawConfigPath);
        Assert.True(config.RootElement.TryGetProperty("McpServers", out var servers));
        Assert.True(servers.TryGetProperty("textforge", out var entry));
        Assert.Equal("http", entry.GetProperty("Transport").GetString());
        Assert.Equal("https://textforge.net/mcp", entry.GetProperty("Url").GetString());
    }

    [Fact]
    public async Task Add_WithEnvVar_WritesSecretsFile()
    {
        var args = new[] { "mcp", "add", "--transport", "stdio", "--env", "API_KEY=secret123", "myserver", "--", "dotnet", "run" };
        var exitCode = await McpCommand.RunAsync(args, _paths, output: _output);

        Assert.Equal(0, exitCode);

        // Check secrets.json has the env var
        Assert.True(File.Exists(_paths.SecretsPath));
        var secrets = ReadConfigFile(_paths.SecretsPath);
        Assert.True(secrets.RootElement.TryGetProperty("McpServers", out var mcpSecrets));
        Assert.True(mcpSecrets.TryGetProperty("myserver", out var serverSecrets));
        Assert.True(serverSecrets.TryGetProperty("EnvironmentVariables", out var envVars));
        var encrypted = envVars.GetProperty("API_KEY").GetString();
        Assert.StartsWith("ENC:", encrypted);

        // Loader should transparently decrypt encrypted values
        var loaded = McpCommand.LoadMcpServers(_paths);
        Assert.Equal("secret123", loaded["myserver"].EnvironmentVariables?["API_KEY"].Value);
    }

    [Fact]
    public async Task Add_WithHeader_WritesSecretsFile()
    {
        var args = new[] { "mcp", "add", "--transport", "http", "--header", "Authorization: Bearer tok-123", "myapi", "https://api.example.com/mcp" };
        var exitCode = await McpCommand.RunAsync(args, _paths, output: _output);

        Assert.Equal(0, exitCode);

        var secrets = ReadConfigFile(_paths.SecretsPath);
        Assert.True(secrets.RootElement.TryGetProperty("McpServers", out var mcpSecrets));
        Assert.True(mcpSecrets.TryGetProperty("myapi", out var serverSecrets));
        Assert.True(serverSecrets.TryGetProperty("Headers", out var headers));
        var encrypted = headers.GetProperty("Authorization").GetString();
        Assert.StartsWith("ENC:", encrypted);

        // Loader should transparently decrypt encrypted values
        var loaded = McpCommand.LoadMcpServers(_paths);
        Assert.Equal("Bearer tok-123", loaded["myapi"].Headers?["Authorization"].Value);
    }

    [Fact]
    public async Task Add_WithOAuthClientSecret_WritesOnlyEncryptedSecretAndReloadsIt()
    {
        const string clientSecret = "confidential-client-secret";
        var args = new[]
        {
            "mcp", "add", "--transport", "http",
            "--client-id", "confidential-client",
            "--client-secret", clientSecret,
            "github", "https://api.githubcopilot.com/mcp/",
        };

        var exitCode = await McpCommand.RunAsync(args, _paths, output: _output);

        Assert.Equal(0, exitCode);
        var config = ReadConfigFile(_paths.NetclawConfigPath);
        var configEntry = config.RootElement.GetProperty("McpServers").GetProperty("github");
        Assert.Equal("confidential-client", configEntry.GetProperty("OAuthClientId").GetString());
        Assert.False(configEntry.TryGetProperty("OAuthClientSecret", out _));

        var secrets = ReadConfigFile(_paths.SecretsPath);
        var encrypted = secrets.RootElement
            .GetProperty("McpServers")
            .GetProperty("github")
            .GetProperty("OAuthClientSecret")
            .GetString();
        Assert.StartsWith("ENC:", encrypted);
        Assert.DoesNotContain(clientSecret, File.ReadAllText(_paths.SecretsPath), StringComparison.Ordinal);

        var loaded = McpCommand.LoadMcpServers(_paths);
        Assert.Equal(clientSecret, loaded["github"].OAuthClientSecret?.Value);
        Assert.DoesNotContain("OAuthClientSecret", JsonSerializer.Serialize(loaded["github"]), StringComparison.Ordinal);
        Assert.DoesNotContain(clientSecret, _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Add_WithOAuthClientSecretWithoutClientId_RejectsBeforePersistence()
    {
        var configBefore = File.Exists(_paths.NetclawConfigPath)
            ? File.ReadAllText(_paths.NetclawConfigPath)
            : null;
        var secretsBefore = File.Exists(_paths.SecretsPath)
            ? File.ReadAllText(_paths.SecretsPath)
            : null;

        var exitCode = await McpCommand.RunAsync(
            [
                "mcp", "add", "--transport", "http",
                "--client-secret", "orphan-secret",
                "github", "https://api.githubcopilot.com/mcp/",
            ],
            _paths,
            output: _output);

        Assert.Equal(1, exitCode);
        Assert.Equal(configBefore, File.Exists(_paths.NetclawConfigPath) ? File.ReadAllText(_paths.NetclawConfigPath) : null);
        Assert.Equal(secretsBefore, File.Exists(_paths.SecretsPath) ? File.ReadAllText(_paths.SecretsPath) : null);
        Assert.DoesNotContain("orphan-secret", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Add_PublicClientReplacement_RemovesPriorProfileSecrets()
    {
        var confidentialExitCode = await McpCommand.RunAsync(
            [
                "mcp", "add", "--transport", "http",
                "--client-id", "confidential-client",
                "--client-secret", "old-client-secret",
                "github", "https://old.example/mcp",
            ],
            _paths,
            output: _output);
        var otherExitCode = await McpCommand.RunAsync(
            [
                "mcp", "add", "--transport", "http",
                "--header", "Authorization: Bearer keep-this",
                "other", "https://other.example/mcp",
            ],
            _paths,
            output: _output);

        var replacementExitCode = await McpCommand.RunAsync(
            [
                "mcp", "add", "--transport", "http",
                "--client-id", "public-client",
                "github", "https://new.example/mcp",
            ],
            _paths,
            output: _output);
        var getExitCode = await McpCommand.RunAsync(
            ["mcp", "get", "github"],
            _paths,
            output: _output);

        Assert.Equal(0, confidentialExitCode);
        Assert.Equal(0, otherExitCode);
        Assert.Equal(0, replacementExitCode);
        Assert.Equal(0, getExitCode);

        var config = ReadConfigFile(_paths.NetclawConfigPath);
        var configEntry = config.RootElement.GetProperty("McpServers").GetProperty("github");
        Assert.Equal("public-client", configEntry.GetProperty("OAuthClientId").GetString());
        Assert.Equal("https://new.example/mcp", configEntry.GetProperty("Url").GetString());

        var secrets = ReadConfigFile(_paths.SecretsPath);
        var secretServers = secrets.RootElement.GetProperty("McpServers");
        Assert.False(secretServers.TryGetProperty("github", out _));
        Assert.True(secretServers.TryGetProperty("other", out _));

        var loaded = McpCommand.LoadMcpServers(_paths);
        Assert.Null(loaded["github"].OAuthClientSecret);
        Assert.DoesNotContain("Client secret: configured", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Add_SecretWriteFailure_RestoresPriorPublicConfiguration()
    {
        var initialExitCode = await McpCommand.RunAsync(
            ["mcp", "add", "--transport", "http", "github", "https://old.example/mcp"],
            _paths,
            output: _output);
        Assert.Equal(0, initialExitCode);

        var configBefore = File.ReadAllText(_paths.NetclawConfigPath);
        const string secretsBefore = """{ "Slack": { "BotToken": "ENC:stored" } }""";
        File.WriteAllText(_paths.SecretsPath, secretsBefore);
        // No process can lock a folder, so the write of the secrets fails.
        File.Delete(_paths.SecretsPath + ".lock");
        Directory.CreateDirectory(_paths.SecretsPath + ".lock");
        var linkTarget = Path.Combine(_dir.Path, "dotfiles-netclaw.json");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_paths.NetclawConfigPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(_paths.NetclawConfigPath, linkTarget);
            File.CreateSymbolicLink(_paths.NetclawConfigPath, linkTarget);
        }

        var exception = await Assert.ThrowsAsync<IOException>(() => McpCommand.RunAsync(
            [
                "mcp", "add", "--transport", "http",
                "--client-id", "new-client",
                "--client-secret", "new-secret",
                "github", "https://new.example/mcp",
            ],
            _paths,
            output: _output));

        Assert.Contains("restored the prior configuration", exception.Message, StringComparison.Ordinal);
        Assert.Equal(configBefore, File.ReadAllText(_paths.NetclawConfigPath));
        Assert.Equal(secretsBefore, File.ReadAllText(_paths.SecretsPath));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(linkTarget, new FileInfo(_paths.NetclawConfigPath).LinkTarget);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_paths.NetclawConfigPath));
        }
    }

    [Fact]
    public void Load_ignores_the_leftover_secrets_of_a_removed_server()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """{ "McpServers": { "github": { "Command": "npx" } } }""");
        File.WriteAllText(_paths.SecretsPath, """{ "McpServers": { "removed": { "Headers": { "Authorization": "ENC:cannot-be-decrypted" } } } }""");

        Assert.Equal(["github"], McpCommand.LoadMcpServers(_paths).Keys);
    }

    // The daemon starts with each of these values, so a command must read them too.
    [Theory]
    [InlineData(""" "Command": "npx", "Enabled": "false" """, "{}", "npx False")]
    [InlineData(""" "Command": "npx", "Arguments": [8080] """, "{}", "npx 8080 True")]
    [InlineData(""" "Command": "npx" """, """{ "EnvironmentVariables": { "PORT": 8080 } }""", "npx PORT=8080 True")]
    [InlineData(""" "Command": "npx" """, """{ "EnvironmentVariables": "", "Headers": [], "OAuthClientSecret": null }""", "npx True")]
    [InlineData(""" "Command": "npx" """, "null", "npx True")]
    // A command shows the plain fields, so a secret in one of them must stay in secrets.json.
    [InlineData(""" "Command": "npx" """, """{ "Arguments": ["--api-key", "k"], "EnvironmentVariables": { "A": "b" } }""", "npx A=b True")]
    public void Load_reads_the_values_that_the_daemon_accepts(string entry, string secrets, string expected)
    {
        File.WriteAllText(_paths.NetclawConfigPath, $$"""{ "McpServers": { "github": { {{entry}} } } }""");
        File.WriteAllText(_paths.SecretsPath, $$"""{ "McpServers": { "github": {{secrets}} } }""");

        var server = McpCommand.LoadMcpServers(_paths)["github"];

        IEnumerable<string?> read =
        [
            server.Command, .. server.Arguments ?? [],
            .. (server.EnvironmentVariables ?? []).Select(static pair => $"{pair.Key}={pair.Value.Value}"),
            server.Enabled.ToString(),
        ];
        Assert.Equal(expected, string.Join(' ', read));
    }

    // ── Fail-closed defaults for new MCP servers ──

    [Fact]
    public async Task Add_WritesEmptyGrantsAndApprovalDefaultsAcrossAudiences()
    {
        var args = new[] { "mcp", "add", "--transport", "http", "notion", "https://mcp.notion.com/mcp" };
        var exitCode = await McpCommand.RunAsync(args, _paths, output: _output);

        Assert.Equal(0, exitCode);

        var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var profiles = doc.RootElement.GetProperty("Tools").GetProperty("AudienceProfiles");

        // Personal: no per-tool grants (all tools pass), Auto approval
        var personal = profiles.GetProperty("Personal");
        var hasPersonalGrants = personal.TryGetProperty("McpServerToolGrants", out var pg)
            && pg.ValueKind == JsonValueKind.Object
            && pg.TryGetProperty("notion", out _);
        Assert.False(hasPersonalGrants);
        Assert.Equal("Auto", personal
            .GetProperty("ApprovalPolicy")
            .GetProperty("McpServerDefaults")
            .GetProperty("notion")
            .GetString());

        // Team/Public: empty grants, Approval/Deny
        foreach (var audience in new[] { "Team", "Public" })
        {
            var profile = profiles.GetProperty(audience);
            var grants = profile.GetProperty("McpServerToolGrants").GetProperty("notion");
            Assert.Equal(JsonValueKind.Array, grants.ValueKind);
            Assert.Equal(0, grants.GetArrayLength());

            var approvalMode = profile
                .GetProperty("ApprovalPolicy")
                .GetProperty("McpServerDefaults")
                .GetProperty("notion")
                .GetString();

            var expected = audience == "Public" ? "Deny" : "Approval";
            Assert.Equal(expected, approvalMode);
        }

        var output = _output.ToString();
        Assert.Contains("Personal grants all tools", output);
        Assert.Contains("netclaw mcp permissions", output);
        Assert.Contains("Personal=Auto", output);
        Assert.Contains("Public=Deny", output);
    }

    [Fact]
    public async Task Add_WithGrantAll_SkipsGrantsButWritesApprovalDefaults()
    {
        var args = new[] { "mcp", "add", "--grant-all", "--transport", "stdio", "trusted", "--", "/usr/local/bin/trusted" };
        var exitCode = await McpCommand.RunAsync(args, _paths, output: _output);

        Assert.Equal(0, exitCode);

        var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var profiles = doc.RootElement.GetProperty("Tools").GetProperty("AudienceProfiles");

        foreach (var audience in new[] { "Personal", "Team", "Public" })
        {
            var profile = profiles.GetProperty(audience);

            // No grants written — either missing section or missing key.
            var hasGrants = profile.TryGetProperty("McpServerToolGrants", out var grants)
                && grants.ValueKind == JsonValueKind.Object
                && grants.TryGetProperty("trusted", out _);
            Assert.False(hasGrants);

            var approvalMode = profile
                .GetProperty("ApprovalPolicy")
                .GetProperty("McpServerDefaults")
                .GetProperty("trusted")
                .GetString();
            var expected = audience switch
            {
                "Personal" => "Auto",
                "Public" => "Deny",
                _ => "Approval"
            };
            Assert.Equal(expected, approvalMode);
        }

        Assert.Contains("legacy null-grants behavior", _output.ToString());
    }

    [Fact]
    public async Task Add_DoesNotMutateExistingServers()
    {
        // Pre-populate an existing server manually, with null grants.
        var initial = new Dictionary<string, object>
        {
            ["configVersion"] = 1,
            ["McpServers"] = new Dictionary<string, object>
            {
                ["old-server"] = new Dictionary<string, object>
                {
                    ["Transport"] = "stdio",
                    ["Command"] = "npx",
                    ["Enabled"] = true
                }
            }
        };
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.NetclawConfigPath)!);
        File.WriteAllText(_paths.NetclawConfigPath, JsonSerializer.Serialize(initial));

        var args = new[] { "mcp", "add", "--transport", "http", "new-server", "https://new.example/mcp" };
        var exitCode = await McpCommand.RunAsync(args, _paths, output: _output);

        Assert.Equal(0, exitCode);

        var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var profiles = doc.RootElement.GetProperty("Tools").GetProperty("AudienceProfiles");

        // Personal: no per-tool grants written for new-server (all tools pass)
        var personalProfile = profiles.GetProperty("Personal");
        var hasPersonalGrants = personalProfile.TryGetProperty("McpServerToolGrants", out var personalGrants)
            && personalGrants.ValueKind == JsonValueKind.Object
            && personalGrants.TryGetProperty("new-server", out _);
        Assert.False(hasPersonalGrants);
        var personalApproval = personalProfile
            .GetProperty("ApprovalPolicy")
            .GetProperty("McpServerDefaults");
        Assert.False(personalApproval.TryGetProperty("old-server", out _));
        Assert.True(personalApproval.TryGetProperty("new-server", out _));

        // Team/Public: empty grants written, old-server untouched
        foreach (var audience in new[] { "Team", "Public" })
        {
            var profile = profiles.GetProperty(audience);

            Assert.True(profile.TryGetProperty("McpServerToolGrants", out var grants));
            Assert.False(grants.TryGetProperty("old-server", out _));
            Assert.True(grants.TryGetProperty("new-server", out _));

            var approvalDefaults = profile
                .GetProperty("ApprovalPolicy")
                .GetProperty("McpServerDefaults");
            Assert.False(approvalDefaults.TryGetProperty("old-server", out _));
            Assert.True(approvalDefaults.TryGetProperty("new-server", out _));
        }
    }

    [Fact]
    public async Task Add_CreatesApprovalPolicySectionWhenMissing()
    {
        var initial = new Dictionary<string, object>
        {
            ["configVersion"] = 1,
            ["Tools"] = new Dictionary<string, object>
            {
                ["AudienceProfiles"] = new Dictionary<string, object>
                {
                    ["Personal"] = new Dictionary<string, object>
                    {
                        // No ApprovalPolicy section yet.
                        ["McpServersMode"] = "All"
                    }
                }
            }
        };
        Directory.CreateDirectory(Path.GetDirectoryName(_paths.NetclawConfigPath)!);
        File.WriteAllText(_paths.NetclawConfigPath, JsonSerializer.Serialize(initial));

        var args = new[] { "mcp", "add", "--transport", "http", "notion", "https://mcp.notion.com/mcp" };
        var exitCode = await McpCommand.RunAsync(args, _paths, output: _output);

        Assert.Equal(0, exitCode);

        var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var personal = doc.RootElement
            .GetProperty("Tools")
            .GetProperty("AudienceProfiles")
            .GetProperty("Personal");

        Assert.True(personal.TryGetProperty("ApprovalPolicy", out var approvalPolicy));
        Assert.Equal(
            "Auto",
            approvalPolicy.GetProperty("McpServerDefaults").GetProperty("notion").GetString());

        // Pre-existing property should still be there.
        Assert.Equal("All", personal.GetProperty("McpServersMode").GetString());
    }

    // ── Add-time unconditional OAuth hint ──
    //
    // The daemon owns OAuth discovery (RFC 9728/8414, via McpOAuthClientRegistrar).
    // The CLI does not probe the endpoint; it prints an unconditional hint for any
    // HTTP/SSE server added without an explicit Authorization header.

    [Theory]
    [InlineData("stdio")]
    [InlineData("http-with-header")]
    public async Task Add_DoesNotPrintOAuthHint_ForStdioOrExplicitAuthorizationHeader(string scenario)
    {
        var args = scenario is "stdio"
            ? new[] { "mcp", "add", "--transport", "stdio", "local", "--", "npx", "-y", "@local/mcp" }
            : new[] { "mcp", "add", "--transport", "http", "--header", "Authorization: Bearer test-token", "myapi", "https://api.example.com/mcp" };

        var exitCode = await McpCommand.RunAsync(args, _paths, output: _output);

        Assert.Equal(0, exitCode);

        var output = _output.ToString();
        Assert.DoesNotContain("Next steps:", output);
        Assert.DoesNotContain("netclaw mcp auth", output);
        Assert.Contains("Next: run `netclaw mcp permissions`", output);
    }

    [Fact]
    public async Task Add_HttpServerWithoutAuthorizationHeader_PrintsUnconditionalAuthHint()
    {
        var args = new[] { "mcp", "add", "--transport", "http", "plain", "https://plain.example/mcp" };
        var exitCode = await McpCommand.RunAsync(args, _paths, output: _output);

        Assert.Equal(0, exitCode);

        var output = _output.ToString();
        Assert.Contains("Next steps:", output);
        Assert.Contains("If this server requires OAuth, authorize first: netclaw mcp auth plain", output);
        Assert.Contains("Then grant tools: netclaw mcp permissions", output);
    }

    [Fact]
    public async Task Add_WithAuthFlag_NoDaemon_PrintsFallbackHint()
    {
        var args = new[] { "mcp", "add", "--auth", "--transport", "http", "notion", "https://mcp.notion.com/mcp" };
        var exitCode = await McpCommand.RunAsync(args, _paths, output: _output);

        Assert.Equal(0, exitCode);

        var output = _output.ToString();
        Assert.Contains("Next steps:", output);
        Assert.Contains("authorize first: netclaw mcp auth notion", output);
        Assert.Contains("--auth: daemon API not available. Run `netclaw mcp auth notion` once the daemon is running.", output);
    }

    [Fact]
    public async Task Add_WithAuthFlag_DaemonRejects_PropagatesAuthErrorForAddedServer()
    {
        var args = new[] { "mcp", "add", "--auth", "--transport", "http", "notion", "https://mcp.notion.com/mcp" };
        var daemonApi = CreateDaemonApi(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/mcp/oauth/start/notion" => new HttpResponseMessage(HttpStatusCode.Forbidden),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var exitCode = await McpCommand.RunAsync(
            args, _paths, daemonApi, output: _output);

        // The auth flow must target the added server ('notion'), not the '--auth'
        // flag position — a wrong name would print "MCP server '--auth' not found."
        Assert.Equal(1, exitCode);
        Assert.Contains("HTTP 403 Forbidden", _output.ToString());
        Assert.Contains("notion", _output.ToString());
    }

    [Fact]
    public async Task Add_WithAuthFlag_OnStdio_Ignored()
    {
        var args = new[] { "mcp", "add", "--auth", "--transport", "stdio", "local", "--", "npx", "-y", "@local/mcp" };
        var exitCode = await McpCommand.RunAsync(args, _paths, output: _output);

        Assert.Equal(0, exitCode);

        var output = _output.ToString();
        Assert.Contains("--auth ignored: OAuth is only for HTTP/SSE servers.", output);
        Assert.Contains("netclaw mcp permissions", output);
    }

    [Fact]
    public async Task List_NoServers_ShowsEmptyMessage()
    {
        await McpCommand.RunAsync(["mcp", "list"], _paths, output: _output);

        Assert.Contains("No MCP servers configured", _output.ToString());
    }

    [Fact]
    public async Task List_ShowsConfiguredServersWithDaemonReportedStatus()
    {
        await McpCommand.RunAsync(
            ["mcp", "add", "--transport", "stdio", "memorizer", "--", "npx", "-y", "@memorizer/mcp"],
            _paths, output: _output);

        var daemonApi = CreateDaemonApi(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/mcp/statuses" => FakeHttpMessageHandler.JsonResponse(new
            {
                memorizer = new
                {
                    state = "Connected",
                    toolCount = 4,
                    error = (string?)null,
                }
            }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        var listOutput = new StringWriter();
        var exitCode = await McpCommand.RunAsync(["mcp", "list"], _paths, daemonApi, listOutput);
        var output = listOutput.ToString();

        Assert.Equal(0, exitCode);
        Assert.Contains("memorizer", output);
        Assert.Contains("stdio", output);
        Assert.Contains("connected (4 tools)", output);
    }

    [Fact]
    public async Task List_ShowsDaemonReportedDegradedServerAsNotResponding()
    {
        await McpCommand.RunAsync(
            ["mcp", "add", "--transport", "stdio", "memorizer", "--", "npx", "-y", "@memorizer/mcp"],
            _paths, output: _output);

        var daemonApi = CreateDaemonApi(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/mcp/statuses" => FakeHttpMessageHandler.JsonResponse(new
            {
                memorizer = new
                {
                    state = "Connected",
                    toolCount = 4,
                    error = "Catalog refresh failed 3 time(s) in a row: timed out after 15s",
                    degraded = true,
                }
            }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        using var listOutput = new StringWriter();
        var exitCode = await McpCommand.RunAsync(["mcp", "list"], _paths, daemonApi, listOutput);
        var output = listOutput.ToString();

        Assert.Equal(0, exitCode);
        Assert.Contains("connected but not responding (4 cached tools)", output);
        Assert.Contains("timed out after 15s", output);
    }

    [Fact]
    public async Task List_WithoutDaemon_ShowsExplicitUnavailableStatus()
    {
        await McpCommand.RunAsync(
            ["mcp", "add", "--transport", "stdio", "memorizer", "--", "npx", "-y", "@memorizer/mcp"],
            _paths, output: _output);

        var listOutput = new StringWriter();
        var exitCode = await McpCommand.RunAsync(["mcp", "list"], _paths, output: listOutput);
        var output = listOutput.ToString();

        Assert.Equal(1, exitCode);
        Assert.Contains("Live MCP status unavailable", output);
        Assert.Contains("status unavailable", output);
        Assert.DoesNotContain("unreachable", output);
    }

    [Fact]
    public async Task List_WhenDaemonDoesNotTrackServer_ShowsRestartHint()
    {
        await McpCommand.RunAsync(
            ["mcp", "add", "--transport", "http", "textforge", "https://textforge.net/mcp"],
            _paths, output: _output);

        var daemonApi = CreateDaemonApi(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/mcp/statuses" => FakeHttpMessageHandler.JsonResponse(new { }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        var listOutput = new StringWriter();
        var exitCode = await McpCommand.RunAsync(["mcp", "list"], _paths, daemonApi, listOutput);
        var output = listOutput.ToString();

        Assert.Equal(0, exitCode);
        Assert.Contains("status unavailable", output);
        Assert.Contains("restart daemon to load this config", output);
    }

    [Fact]
    public async Task List_DisabledServer_ShowsDisabledStatus()
    {
        await McpCommand.RunAsync(
            ["mcp", "add", "--transport", "stdio", "memorizer", "--", "npx", "-y", "@memorizer/mcp"],
            _paths, output: _output);
        await McpCommand.RunAsync(
            ["mcp", "disable", "memorizer"], _paths, output: _output);

        var listOutput = new StringWriter();
        await McpCommand.RunAsync(["mcp", "list"], _paths, output: listOutput);
        var output = listOutput.ToString();

        Assert.Contains("memorizer", output);
        Assert.Contains("disabled", output);
    }

    [Fact]
    public async Task Get_ShowsServerDetails()
    {
        await McpCommand.RunAsync(
            ["mcp", "add", "--transport", "stdio", "memorizer", "--", "npx", "-y", "@memorizer/mcp"],
            _paths, output: _output);

        var getOutput = new StringWriter();
        await McpCommand.RunAsync(["mcp", "get", "memorizer"], _paths, output: getOutput);
        var output = getOutput.ToString();

        Assert.Contains("Name:", output);
        Assert.Contains("memorizer", output);
        Assert.Contains("Transport:", output);
        Assert.Contains("stdio", output);
    }

    [Fact]
    public async Task Get_NotFound_ReturnsError()
    {
        var exitCode = await McpCommand.RunAsync(
            ["mcp", "get", "nonexistent"], _paths, output: _output);

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task Remove_DeletesFromConfig()
    {
        await McpCommand.RunAsync(
            ["mcp", "add", "--transport", "stdio", "memorizer", "--", "npx", "-y", "@memorizer/mcp"],
            _paths, output: _output);

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "remove", "memorizer"], _paths, output: _output);

        Assert.Equal(0, exitCode);

        // Verify it's gone
        var servers = McpCommand.LoadMcpServers(_paths);
        Assert.Empty(servers);
    }

    [Fact]
    public async Task Add_NameDifferingOnlyByCase_UpdatesTheExistingEntry()
    {
        await McpCommand.RunAsync(["mcp", "add", "git", "--", "echo", "hi"], _paths, output: _output);

        var exitCode = await McpCommand.RunAsync(["mcp", "add", "Git", "--", "echo", "hi2"], _paths, output: _output);

        Assert.Equal(0, exitCode);
        var config = ReadConfigFile(_paths.NetclawConfigPath);
        var servers = config.RootElement.GetProperty("McpServers");
        var entry = Assert.Single(servers.EnumerateObject());
        Assert.Equal("git", entry.Name);
        Assert.Equal("echo", entry.Value.GetProperty("Command").GetString());
        Assert.Equal("hi2", entry.Value.GetProperty("Arguments")[0].GetString());

        // The file the next command loads must not carry two keys that differ only by case.
        var loaded = new ConfigurationBuilder().AddJsonFile(_paths.NetclawConfigPath).Build();
        Assert.Equal("echo", loaded["McpServers:git:Command"]);
    }

    [Fact]
    public async Task Remove_WrongCase_RemovesTheConfiguredServer()
    {
        await McpCommand.RunAsync(["mcp", "add", "git", "--", "echo", "hi"], _paths, output: _output);
        _output.GetStringBuilder().Clear();

        var exitCode = await McpCommand.RunAsync(["mcp", "remove", "GIT"], _paths, output: _output);

        Assert.Equal(0, exitCode);
        Assert.Contains("Removed MCP server 'git'", _output.ToString());
        Assert.Empty(ReadConfigFile(_paths.NetclawConfigPath).RootElement.GetProperty("McpServers").EnumerateObject());
    }

    [Fact]
    public async Task Disable_WrongCase_TogglesTheConfiguredServer()
    {
        await McpCommand.RunAsync(["mcp", "add", "git", "--", "echo", "hi"], _paths, output: _output);
        _output.GetStringBuilder().Clear();

        var exitCode = await McpCommand.RunAsync(["mcp", "disable", "Git"], _paths, output: _output);

        Assert.Equal(0, exitCode);
        Assert.Contains("Disabled MCP server 'git'", _output.ToString());
        var servers = ReadConfigFile(_paths.NetclawConfigPath).RootElement.GetProperty("McpServers");
        Assert.False(Assert.Single(servers.EnumerateObject()).Value.GetProperty("Enabled").GetBoolean());
    }

    [Fact]
    public async Task Get_WrongCase_ShowsTheConfiguredServer()
    {
        await McpCommand.RunAsync(["mcp", "add", "git", "--", "echo", "hi"], _paths, output: _output);
        _output.GetStringBuilder().Clear();

        var exitCode = await McpCommand.RunAsync(["mcp", "get", "GIT"], _paths, output: _output);

        Assert.Equal(0, exitCode);
        Assert.Contains("Name:       git", _output.ToString());
    }

    [Fact]
    public async Task Auth_WrongCase_ResolvesTheNameBeforeNeedingTheDaemon()
    {
        await McpCommand.RunAsync(["mcp", "add", "git", "--", "echo", "hi"], _paths, output: _output);
        _output.GetStringBuilder().Clear();

        var exitCode = await McpCommand.RunAsync(["mcp", "auth", "Git"], _paths, output: _output);

        Assert.Equal(1, exitCode);
        Assert.Contains("DaemonApi not available", _output.ToString());
        Assert.DoesNotContain("not found", _output.ToString());
    }

    [Fact]
    public async Task TwoServersDifferingOnlyByCase_AreRefusedAndTheFileIsKept()
    {
        // The daemon refuses this file, and so does `netclaw` before a command starts.
        const string Config = """{"McpServers":{"git":{"Transport":"stdio","Command":"echo"},"Git":{"Transport":"stdio","Command":"echo"}}}""";
        File.WriteAllText(_paths.NetclawConfigPath, Config);

        var error = await Assert.ThrowsAsync<JsonException>(
            () => McpCommand.RunAsync(["mcp", "remove", "Git"], _paths, output: _output));

        Assert.Contains("'McpServers:Git:Transport'", error.Message, StringComparison.Ordinal);
        Assert.Equal(Config, File.ReadAllText(_paths.NetclawConfigPath));
    }

    [Fact]
    public async Task Remove_NotFound_ReturnsError()
    {
        var exitCode = await McpCommand.RunAsync(
            ["mcp", "remove", "nonexistent"], _paths, output: _output);

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task Disable_TogglesEnabled()
    {
        await McpCommand.RunAsync(
            ["mcp", "add", "--transport", "stdio", "memorizer", "--", "npx", "-y", "@memorizer/mcp"],
            _paths, output: _output);

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "disable", "memorizer"], _paths, output: _output);

        Assert.Equal(0, exitCode);

        var servers = McpCommand.LoadMcpServers(_paths);
        Assert.False(servers["memorizer"].Enabled);
    }

    [Theory]
    [InlineData("stdio", "npx", "Command")]
    [InlineData("http", "https://mcp.example.test/mcp", "Url")]
    public async Task Add_WritesNoNullFields(string transport, string target, string targetKey)
    {
        Assert.Equal(0, await McpCommand.RunAsync(
            ["mcp", "add", "--transport", transport, "memorizer", target], _paths, output: _output));

        using var config = JsonDocument.Parse(File.ReadAllText(_paths.NetclawConfigPath));
        var entry = config.RootElement.GetProperty("McpServers").GetProperty("memorizer");
        Assert.Equal(["Transport", targetKey, "Enabled"], entry.EnumerateObject().Select(static property => property.Name));
    }

    // A toggle changes one value and keeps each key in the spelling of a hand-written entry. A later
    // `mcp add` must still see that the server is disabled.
    [Fact]
    public async Task Toggle_ChangesOnlyTheEnabledKey()
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "McpServers": { "memorizer": { "transport": "http", "url": "https://mcp.example.test/mcp", "enabled": true } }
            }
            """);

        Assert.Equal(0, await McpCommand.RunAsync(["mcp", "disable", "memorizer"], _paths, output: _output));

        using (var config = JsonDocument.Parse(File.ReadAllText(_paths.NetclawConfigPath)))
        {
            var entry = config.RootElement.GetProperty("McpServers").GetProperty("memorizer");
            Assert.Equal(["enabled", "transport", "url"], entry.EnumerateObject().Select(static property => property.Name).Order(StringComparer.Ordinal));
            Assert.Equal("http", entry.GetProperty("transport").GetString());
            Assert.Equal("https://mcp.example.test/mcp", entry.GetProperty("url").GetString());
        }

        Assert.Equal(0, await McpCommand.RunAsync(
            ["mcp", "add", "--transport", "http", "memorizer", "https://other.example.test/mcp"], _paths, output: _output));
        Assert.False(McpCommand.LoadMcpServers(_paths)["memorizer"].Enabled);
    }

    [Fact]
    public async Task Enable_TogglesEnabled()
    {
        await McpCommand.RunAsync(
            ["mcp", "add", "--transport", "stdio", "memorizer", "--", "npx", "-y", "@memorizer/mcp"],
            _paths, output: _output);
        await McpCommand.RunAsync(
            ["mcp", "disable", "memorizer"], _paths, output: _output);

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "enable", "memorizer"], _paths, output: _output);

        Assert.Equal(0, exitCode);

        var servers = McpCommand.LoadMcpServers(_paths);
        Assert.True(servers["memorizer"].Enabled);
    }

    [Fact]
    public async Task ReadPasteRedirectAsync_InvalidUrl_AllowsRetryUntilSuccess()
    {
        var lines = new Queue<string?>([
            "not-a-url",
            "http://127.0.0.1:5199/api/mcp/oauth/callback?code=auth-code&state=flow-state&iss=https%3A%2F%2Fauth.example"
        ]);

        var submissions = 0;
        var output = new StringWriter();

        var result = await McpCommand.ReadPasteRedirectAsync(
            output,
            _ => Task.FromResult(lines.Dequeue()),
            (code, state, iss, _) =>
            {
                submissions++;
                Assert.Equal("auth-code", code);
                Assert.Equal("flow-state", state);
                // The MCP SDK validates iss per RFC 9207. Dropping it here makes every
                // headless authorization fail against a server that advertises it.
                Assert.Equal("https://auth.example", iss);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            },
            CancellationToken.None);

        Assert.True(result);
        Assert.Equal(1, submissions);
        Assert.Contains("Invalid redirect URL", output.ToString());
    }

    [Fact]
    public async Task ReadPasteRedirectAsync_RejectedRedirect_AllowsRetry()
    {
        var lines = new Queue<string?>([
            "http://127.0.0.1:5199/api/mcp/oauth/callback?code=bad-code&state=flow-state",
            "http://127.0.0.1:5199/api/mcp/oauth/callback?code=good-code&state=flow-state"
        ]);

        var submissions = 0;
        var output = new StringWriter();

        var result = await McpCommand.ReadPasteRedirectAsync(
            output,
            _ => Task.FromResult(lines.Dequeue()),
            (code, _, _, _) =>
            {
                submissions++;
                var status = code == "bad-code"
                    ? HttpStatusCode.BadRequest
                    : HttpStatusCode.OK;
                return Task.FromResult(new HttpResponseMessage(status));
            },
            CancellationToken.None);

        Assert.True(result);
        Assert.Equal(2, submissions);
        Assert.Contains("Redirect URL was rejected", output.ToString());
    }

    [Fact]
    public void TryReadRedirectUri_DecodesTheUriThatTheDaemonSent()
    {
        const string authorizationUrl =
            "https://provider.example/oauth2/authorize?client_id=public-client"
            + "&redirect_uri=http%3a%2f%2f127.0.0.1%3a5199%2fapi%2fmcp%2foauth%2fcallback&state=abc";

        Assert.True(McpCommand.TryReadRedirectUri(authorizationUrl, out var redirectUri));
        Assert.Equal("http://127.0.0.1:5199/api/mcp/oauth/callback", redirectUri);
    }

    [Theory]
    [InlineData("https://provider.example/oauth2/authorize?client_id=public-client&state=abc")]
    [InlineData("not a url")]
    public void TryReadRedirectUri_NoRedirectParameter_ReturnsFalse(string authorizationUrl)
    {
        Assert.False(McpCommand.TryReadRedirectUri(authorizationUrl, out _));
    }

    [Fact]
    public void TryEmitOsc52Copy_StringWriter_ReturnsFalse()
    {
        var output = new StringWriter();

        var copied = McpCommand.TryEmitOsc52Copy(output, "https://example.com/oauth");

        Assert.False(copied);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public async Task Auth_EmptyErrorBodyFallsBackToHttpStatusAndReason()
    {
        await McpCommand.RunAsync(
            ["mcp", "add", "--transport", "http", "oauth", "https://mcp.example/mcp"],
            _paths,
            output: _output);
        var daemonApi = CreateDaemonApi(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/mcp/oauth/start/oauth" => new HttpResponseMessage(HttpStatusCode.Forbidden),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var output = new StringWriter();

        var exitCode = await McpCommand.RunAsync(["mcp", "auth", "oauth"], _paths, daemonApi, output);

        Assert.Equal(1, exitCode);
        Assert.Contains("HTTP 403 Forbidden", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Error: \n", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadMcpError_MalformedBodyFallsBackToHttpStatusAndReason()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("not-json", Encoding.UTF8, "text/plain"),
        };

        var message = await McpCommand.ReadMcpErrorAsync(response);

        Assert.Equal("HTTP 502 Bad Gateway", message);
    }

    [Fact]
    public async Task Tools_Revoke_AllMcpServersMode_WritesDenyOverrideNotGrantAllowlist()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """
        { "configVersion": 1, "Tools": { "AudienceProfiles": { "Personal": { "McpServersMode": "All" } } } }
        """);
        var daemonApi = ToolsDaemonApi("dropbox", "copy", "delete");

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "tools", "dropbox", "--revoke", "delete", "--audience", "personal"],
            _paths, daemonApi, _output);

        Assert.Equal(0, exitCode);
        using var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var personal = doc.RootElement.GetProperty("Tools").GetProperty("AudienceProfiles").GetProperty("Personal");
        Assert.Equal(
            "Deny",
            personal.GetProperty("ApprovalPolicy").GetProperty("ToolOverrides").GetProperty("dropbox/delete").GetString());
        Assert.False(personal.TryGetProperty("McpServerToolGrants", out _));
    }

    [Fact]
    public async Task Tools_Revoke_PersonalProfileWithoutModes_UsesTheAllDefaultLikeTheDaemon()
    {
        // Issue #2362: an unset McpServersMode on Personal is All, not an empty allowlist.
        File.WriteAllText(_paths.NetclawConfigPath, """
        {
          "configVersion": 1,
          "Security": { "DeploymentPosture": "Personal" },
          "Tools": { "AudienceProfiles": { "Personal": { "ApprovalPolicy": { "McpServerDefaults": { "dropbox": "Auto" } } } } }
        }
        """);
        var daemonApi = ToolsDaemonApi("dropbox", "copy", "delete");

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "tools", "dropbox", "--revoke", "delete", "--audience", "personal"],
            _paths, daemonApi, _output);

        Assert.Equal(0, exitCode);
        using var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var personal = doc.RootElement.GetProperty("Tools").GetProperty("AudienceProfiles").GetProperty("Personal");
        Assert.Equal(
            "Deny",
            personal.GetProperty("ApprovalPolicy").GetProperty("ToolOverrides").GetProperty("dropbox/delete").GetString());
        Assert.False(personal.TryGetProperty("McpServerToolGrants", out _));
    }

    // An existing key in another case must be replaced. Two keys that differ only by case make
    // the next config load fail.
    [Fact]
    public async Task Tools_Revoke_ReplacesAnExistingOverrideKeyInAnotherCase()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """
        {
          "configVersion": 1,
          "Tools": { "AudienceProfiles": { "Personal": { "McpServersMode": "All",
            "ApprovalPolicy": { "ToolOverrides": { "Dropbox/Delete": "Approval", "dropbox__DELETE": "Approval" } } } } }
        }
        """);
        var daemonApi = ToolsDaemonApi("dropbox", "copy", "delete");

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "tools", "dropbox", "--revoke", "delete", "--audience", "personal"],
            _paths, daemonApi, _output);

        Assert.Equal(0, exitCode);
        using var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var overrides = doc.RootElement.GetProperty("Tools").GetProperty("AudienceProfiles").GetProperty("Personal")
            .GetProperty("ApprovalPolicy").GetProperty("ToolOverrides");
        var property = Assert.Single(overrides.EnumerateObject());
        Assert.Equal("dropbox/delete", property.Name);
        Assert.Equal("Deny", property.Value.GetString());
    }

    [Fact]
    public async Task Tools_Grant_RemovesAnExistingDenyOverrideKeyInAnotherCase()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """
        {
          "configVersion": 1,
          "Tools": { "AudienceProfiles": { "Personal": { "McpServersMode": "All",
            "ApprovalPolicy": { "ToolOverrides": { "Dropbox/Delete": "Deny", "other": "Auto" } } } } }
        }
        """);
        var daemonApi = ToolsDaemonApi("dropbox", "copy", "delete");

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "tools", "dropbox", "--grant", "delete", "--audience", "personal"],
            _paths, daemonApi, _output);

        Assert.Equal(0, exitCode);
        using var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var overrides = doc.RootElement.GetProperty("Tools").GetProperty("AudienceProfiles").GetProperty("Personal")
            .GetProperty("ApprovalPolicy").GetProperty("ToolOverrides");
        Assert.Equal(["other"], overrides.EnumerateObject().Select(static p => p.Name));
    }

    [Fact]
    public async Task Tools_InvalidToolsSection_StopsWithAnError()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """
        { "configVersion": 1, "Tools": { "AudienceProfiles": { "Team": { "AllowedTools": "file_read" } } } }
        """);
        var daemonApi = ToolsDaemonApi("dropbox", "copy");

        var exitCode = await McpCommand.RunAsync(["mcp", "tools", "dropbox"], _paths, daemonApi, _output);

        Assert.Equal(1, exitCode);
        Assert.Contains("could not load the Tools configuration", _output.ToString());
    }

    [Fact]
    public async Task Tools_Grant_AllMcpServersMode_ClearsDenyOverride()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """
        {
          "configVersion": 1,
          "Tools": { "AudienceProfiles": { "Personal": {
            "McpServersMode": "All",
            "ApprovalPolicy": { "ToolOverrides": { "dropbox/delete": "Deny" } }
          } } }
        }
        """);
        var daemonApi = ToolsDaemonApi("dropbox", "copy", "delete");

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "tools", "dropbox", "--grant", "delete", "--audience", "personal"],
            _paths, daemonApi, _output);

        Assert.Equal(0, exitCode);
        using var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var overrides = doc.RootElement.GetProperty("Tools").GetProperty("AudienceProfiles")
            .GetProperty("Personal").GetProperty("ApprovalPolicy").GetProperty("ToolOverrides");
        Assert.False(overrides.TryGetProperty("dropbox/delete", out _));
    }

    [Fact]
    public async Task Tools_Grant_AllMcpServersMode_ClearsAliasDenyOverride()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """
        {
          "configVersion": 1,
          "Tools": { "AudienceProfiles": { "Personal": {
            "McpServersMode": "All",
            "ApprovalPolicy": { "ToolOverrides": { "dropbox__delete": "Deny" } }
          } } }
        }
        """);
        var daemonApi = ToolsDaemonApi("dropbox", "copy", "delete");

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "tools", "dropbox", "--grant", "delete", "--audience", "personal"],
            _paths, daemonApi, _output);

        Assert.Equal(0, exitCode);
        using var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var overrides = doc.RootElement.GetProperty("Tools").GetProperty("AudienceProfiles")
            .GetProperty("Personal").GetProperty("ApprovalPolicy").GetProperty("ToolOverrides");
        Assert.False(overrides.TryGetProperty("dropbox/delete", out _));
        Assert.False(overrides.TryGetProperty("dropbox__delete", out _));
    }

    [Fact]
    public async Task Tools_Grant_AllMcpServersMode_PreservesApprovalOverride()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """
        {
          "configVersion": 1,
          "Tools": { "AudienceProfiles": { "Personal": {
            "McpServersMode": "All",
            "ApprovalPolicy": { "ToolOverrides": { "dropbox/copy": "Approval" } }
          } } }
        }
        """);
        var daemonApi = ToolsDaemonApi("dropbox", "copy", "delete");

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "tools", "dropbox", "--grant", "copy", "--audience", "personal"],
            _paths, daemonApi, _output);

        Assert.Equal(0, exitCode);
        using var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var overrides = doc.RootElement.GetProperty("Tools").GetProperty("AudienceProfiles")
            .GetProperty("Personal").GetProperty("ApprovalPolicy").GetProperty("ToolOverrides");
        Assert.Equal("Approval", overrides.GetProperty("dropbox/copy").GetString());
    }

    [Theory]
    [InlineData("--audience", "team")]
    [InlineData]
    public async Task Tools_Snapshot_KeepsTheGrantsOfOtherServers(params string[] audience)
    {
        File.WriteAllText(_paths.NetclawConfigPath, """
        {
          "configVersion": 1,
          "Tools": { "AudienceProfiles": { "Team": {
            "McpServersMode": "Allowlist",
            "AllowedMcpServers": [ "dropbox", "github" ],
            "McpServerToolGrants": { "github": [ "read_issue" ], "Dropbox": [ "old" ] }
          } } }
        }
        """);
        var daemonApi = ToolsDaemonApi("dropbox", "copy", "delete");

        var exitCode = await McpCommand.RunAsync(["mcp", "tools", "dropbox", "--snapshot", .. audience], _paths, daemonApi, _output);

        Assert.Equal(0, exitCode);
        // The daemon permits each tool of an allowed server that has no grant entry.
        var grants = ConfigFileHelper.LoadToolConfig(_paths).AudienceProfiles.Team.McpServerToolGrants!;
        Assert.Equal(["dropbox: copy, delete", "github: read_issue"], grants
            .Select(static grant => $"{grant.Key.ToLowerInvariant()}: {string.Join(", ", grant.Value)}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Tools_Snapshot_AllMcpServersMode_IsRejected()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """
        { "configVersion": 1, "Tools": { "AudienceProfiles": { "Personal": { "McpServersMode": "All" } } } }
        """);
        var daemonApi = ToolsDaemonApi("dropbox", "copy", "delete");

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "tools", "dropbox", "--snapshot", "--audience", "personal"],
            _paths, daemonApi, _output);

        Assert.Equal(1, exitCode);
        Assert.Contains("All MCP server mode", _output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tools_Grant_AllMcpServersMode_OverServerDefaultDeny_WritesApprovalOverride()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """
        {
          "configVersion": 1,
          "Tools": { "AudienceProfiles": { "Personal": {
            "McpServersMode": "All",
            "ApprovalPolicy": { "McpServerDefaults": { "dropbox": "Deny" } }
          } } }
        }
        """);
        var daemonApi = ToolsDaemonApi("dropbox", "copy", "delete");

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "tools", "dropbox", "--grant", "copy", "--audience", "personal"],
            _paths, daemonApi, _output);

        Assert.Equal(0, exitCode);
        using var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var overrides = doc.RootElement.GetProperty("Tools").GetProperty("AudienceProfiles")
            .GetProperty("Personal").GetProperty("ApprovalPolicy").GetProperty("ToolOverrides");
        Assert.Equal("Approval", overrides.GetProperty("dropbox/copy").GetString());
    }

    private static string TeamProfileJson(string teamBody) => $$"""
        { "configVersion": 1, "Tools": { "AudienceProfiles": { "Team": { {{teamBody}} } } } }
        """;

    private static List<string> ReadStrings(JsonElement array)
        => array.EnumerateArray().Select(e => e.GetString()!).ToList();

    [Fact]
    public async Task Tools_Grant_ServerNotAllowed_AddsServerToAllowListAndSaysSo()
    {
        File.WriteAllText(_paths.NetclawConfigPath, TeamProfileJson("""
            "McpServerToolGrants": { "dropbox": [] }
            """));

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "tools", "dropbox", "--grant", "copy", "--audience", "team"],
            _paths, ToolsDaemonApi("dropbox", "copy", "delete", "move"), _output);

        Assert.Equal(0, exitCode);
        using var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var team = doc.RootElement.GetProperty("Tools").GetProperty("AudienceProfiles").GetProperty("Team");
        Assert.Equal(["dropbox"], ReadStrings(team.GetProperty("AllowedMcpServers")));
        Assert.Equal(["copy"], ReadStrings(team.GetProperty("McpServerToolGrants").GetProperty("dropbox")));
        Assert.Contains("Also allowed server 'dropbox' for Team.", _output.ToString());
    }

    [Fact]
    public async Task Tools_Grant_ServerNotAllowedAndNoGrantsEntry_GrantsOnlyTheNamedTool()
    {
        // No entry means "every tool" once the audience allows the server, so allowing it for
        // one grant must start from nothing instead of from the full tool list.
        File.WriteAllText(_paths.NetclawConfigPath, TeamProfileJson(""));

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "tools", "dropbox", "--grant", "copy", "--audience", "team"],
            _paths, ToolsDaemonApi("dropbox", "copy", "delete", "move"), _output);

        Assert.Equal(0, exitCode);
        using var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var team = doc.RootElement.GetProperty("Tools").GetProperty("AudienceProfiles").GetProperty("Team");
        Assert.Equal(["copy"], ReadStrings(team.GetProperty("McpServerToolGrants").GetProperty("dropbox")));
        Assert.Equal(["dropbox"], ReadStrings(team.GetProperty("AllowedMcpServers")));
    }

    [Fact]
    public async Task Tools_Grant_ServerAlreadyAllowed_LeavesAllowListAndPrintsNoExtraLine()
    {
        // The existing entry differs only by case. The runtime ignores case, so it counts.
        File.WriteAllText(_paths.NetclawConfigPath, TeamProfileJson("""
            "AllowedMcpServers": [ "Dropbox", "other" ],
            "McpServerToolGrants": { "dropbox": [ "copy" ] }
            """));

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "tools", "dropbox", "--grant", "delete", "--audience", "team"],
            _paths, ToolsDaemonApi("dropbox", "copy", "delete"), _output);

        Assert.Equal(0, exitCode);
        using var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var team = doc.RootElement.GetProperty("Tools").GetProperty("AudienceProfiles").GetProperty("Team");
        Assert.Equal(["Dropbox", "other"], ReadStrings(team.GetProperty("AllowedMcpServers")));
        Assert.DoesNotContain("Also allowed", _output.ToString());
    }

    [Fact]
    public async Task Tools_Grant_PersonalInAllMode_DoesNotWriteAnAllowList()
    {
        File.WriteAllText(_paths.NetclawConfigPath, """
        { "configVersion": 1, "Tools": { "AudienceProfiles": { "Personal": { "McpServersMode": "All" } } } }
        """);

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "tools", "dropbox", "--grant", "copy", "--audience", "personal"],
            _paths, ToolsDaemonApi("dropbox", "copy", "delete"), _output);

        Assert.Equal(0, exitCode);
        using var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var personal = doc.RootElement.GetProperty("Tools").GetProperty("AudienceProfiles").GetProperty("Personal");
        Assert.False(personal.TryGetProperty("AllowedMcpServers", out _));
        Assert.DoesNotContain("Also allowed", _output.ToString());
    }

    [Fact]
    public async Task Tools_Revoke_LastGrantedTool_KeepsTheServerAllowedAndSaysSo()
    {
        File.WriteAllText(_paths.NetclawConfigPath, TeamProfileJson("""
            "AllowedMcpServers": [ "dropbox" ],
            "McpServerToolGrants": { "dropbox": [ "copy" ] }
            """));

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "tools", "dropbox", "--revoke", "copy", "--audience", "team"],
            _paths, ToolsDaemonApi("dropbox", "copy", "delete"), _output);

        Assert.Equal(0, exitCode);
        using var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var team = doc.RootElement.GetProperty("Tools").GetProperty("AudienceProfiles").GetProperty("Team");
        Assert.Equal(["dropbox"], ReadStrings(team.GetProperty("AllowedMcpServers")));
        Assert.Equal(0, team.GetProperty("McpServerToolGrants").GetProperty("dropbox").GetArrayLength());
        Assert.Contains("No tools remain granted. Server 'dropbox' stays in the Team AllowedMcpServers list.", _output.ToString());
    }

    [Fact]
    public async Task Tools_View_LeavesAConfigWithGrantsButNoAllowListUntouched()
    {
        // A 0.27.1 home can hold grants for a server the audience never allowed. Reading it
        // does not repair it; only an explicit --grant does.
        var original = TeamProfileJson("""
            "McpServerToolGrants": { "dropbox": [ "copy" ] }
            """);
        File.WriteAllText(_paths.NetclawConfigPath, original);

        var exitCode = await McpCommand.RunAsync(
            ["mcp", "tools", "dropbox"],
            _paths, ToolsDaemonApi("dropbox", "copy", "delete"), _output);

        Assert.Equal(0, exitCode);
        Assert.Equal(original, File.ReadAllText(_paths.NetclawConfigPath));
    }

    private DaemonApi ToolsDaemonApi(string serverName, params string[] tools)
    {
        var body = JsonSerializer.Serialize(tools);
        return CreateDaemonApi(request => request.RequestUri!.AbsolutePath == $"/api/mcp/tools/{serverName}"
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static JsonDocument ReadConfigFile(string path)
    {
        return JsonDocument.Parse(File.ReadAllText(path));
    }

    private DaemonApi CreateDaemonApi(Func<HttpRequestMessage, HttpResponseMessage> handler)
    {
        var configuration = new ConfigurationBuilder().Build();
        var paths = new NetclawPaths(Path.Combine(_dir.Path, Guid.NewGuid().ToString("N")));
        paths.EnsureDirectoriesExist();

        return new DaemonApi(new FakeHttpClientFactory(handler), paths, DaemonApiTestDependencies.CreateProofProtector(), TimeProvider.System);
    }

}

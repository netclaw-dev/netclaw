// -----------------------------------------------------------------------
// <copyright file="ProviderCommandTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using Netclaw.Cli.Config;
using Netclaw.Cli.Provider;
using Netclaw.Configuration;
using Netclaw.Configuration.Secrets;
using Netclaw.Providers;
using Netclaw.Providers.OAuth;
using Netclaw.Tests.Utilities;
using Xunit;

namespace Netclaw.Cli.Tests.Provider;

public sealed class ProviderCommandTests : IDisposable
{
    private readonly DisposableTempDir _dir = new();
    private readonly NetclawPaths _paths;
    private readonly StringWriter _output = new();

    public ProviderCommandTests()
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
    public async Task List_NoProviders_ShowsEmptyMessage()
    {
        await ProviderCommand.RunAsync(["provider", "list"], _paths, output: _output);

        Assert.Contains("No providers configured", _output.ToString());
    }

    [Fact]
    public async Task List_WithProviders_ShowsFormattedTable()
    {
        // Arrange: add a provider manually
        WriteConfig(new Dictionary<string, object>
        {
            ["configVersion"] = 1,
            ["Providers"] = new Dictionary<string, object>
            {
                ["my-ollama"] = new Dictionary<string, object>
                {
                    ["Type"] = "ollama",
                    ["Endpoint"] = "http://my-gpu-server:11434",
                    ["AuthMethod"] = "None"
                }
            }
        });

        await ProviderCommand.RunAsync(["provider", "list"], _paths, output: _output);
        var output = _output.ToString();

        Assert.Contains("my-ollama", output);
        Assert.Contains("ollama", output);
        Assert.Contains("http://my-gpu-server:11434", output);
    }

    [Fact]
    public async Task Add_OllamaProvider_WritesConfig()
    {
        var exitCode = await ProviderCommand.RunAsync(
            ["provider", "add", "my-ollama", "ollama", "--endpoint", "http://my-gpu-server:11434"],
            _paths, output: _output);

        Assert.Equal(0, exitCode);

        var config = ReadConfigFile(_paths.NetclawConfigPath);
        Assert.True(config.RootElement.TryGetProperty("Providers", out var providers));
        Assert.True(providers.TryGetProperty("my-ollama", out var entry));
        Assert.Equal("ollama", entry.GetProperty("Type").GetString());
        Assert.Equal("http://my-gpu-server:11434", entry.GetProperty("Endpoint").GetString());
    }

    [Theory]
    [InlineData("localhost:8080")]
    [InlineData("ftp://host/models")]
    [InlineData("/v1")]
    public async Task Add_EndpointThatIsNotAnAbsoluteHttpUrl_FailsInOneLineAndWritesNothing(string endpoint)
    {
        var exitCode = await ProviderCommand.RunAsync(
            ["provider", "add", "noscheme", "openai-compatible", "--endpoint", endpoint],
            _paths, output: _output);

        Assert.Equal(1, exitCode);
        Assert.Equal(
            $"Error: Endpoint '{endpoint}' is not an absolute http or https URL. Use a form like http://localhost:8080.",
            _output.ToString().Trim());
        Assert.False(File.Exists(_paths.NetclawConfigPath));
    }

    [Theory]
    [InlineData("http://localhost:8080")]
    [InlineData("https://llm.example.com/v1")]
    public async Task Add_AbsoluteHttpEndpoint_IsAccepted(string endpoint)
    {
        var exitCode = await ProviderCommand.RunAsync(
            ["provider", "add", "local", "openai-compatible", "--endpoint", endpoint],
            _paths, output: _output);

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task Add_NameDifferingOnlyByCase_ReplacesTheExistingEntry()
    {
        await ProviderCommand.RunAsync(
            ["provider", "add", "local", "ollama", "--endpoint", "http://one:11434"], _paths, output: _output);

        var exitCode = await ProviderCommand.RunAsync(
            ["provider", "add", "Local", "ollama", "--endpoint", "http://two:11434"], _paths, output: _output);

        Assert.Equal(0, exitCode);
        var providers = ReadConfigFile(_paths.NetclawConfigPath).RootElement.GetProperty("Providers");
        var entry = Assert.Single(providers.EnumerateObject());
        Assert.Equal("local", entry.Name);
        Assert.Equal("http://two:11434", entry.Value.GetProperty("Endpoint").GetString());
    }

    [Fact]
    public async Task Remove_WrongCase_RemovesTheConfiguredProvider()
    {
        await ProviderCommand.RunAsync(
            ["provider", "add", "local", "ollama", "--endpoint", "http://one:11434"], _paths, output: _output);
        _output.GetStringBuilder().Clear();

        var exitCode = await ProviderCommand.RunAsync(["provider", "remove", "LOCAL"], _paths, output: _output);

        Assert.Equal(0, exitCode);
        Assert.Contains("Removed provider 'local'", _output.ToString());
        Assert.Empty(ReadConfigFile(_paths.NetclawConfigPath).RootElement.GetProperty("Providers").EnumerateObject());
    }

    [Fact]
    public async Task Rename_WrongCase_RenamesTheConfiguredProvider()
    {
        await ProviderCommand.RunAsync(
            ["provider", "add", "local", "ollama", "--endpoint", "http://one:11434"], _paths, output: _output);
        _output.GetStringBuilder().Clear();

        var exitCode = await ProviderCommand.RunAsync(["provider", "rename", "LOCAL", "renamed"], _paths, output: _output);

        Assert.Equal(0, exitCode);
        Assert.Contains("Renamed provider 'local' to 'renamed'", _output.ToString());
        Assert.Equal("renamed", Assert.Single(ReadConfigFile(_paths.NetclawConfigPath).RootElement.GetProperty("Providers").EnumerateObject()).Name);
    }

    [Fact]
    public async Task Add_ApiKeyProvider_WritesConfigAndSecrets()
    {
        var exitCode = await ProviderCommand.RunAsync(
            ["provider", "add", "my-openrouter", "openrouter", "--api-key", "sk-or-test-123"],
            _paths, output: _output);

        Assert.Equal(0, exitCode);

        // Verify config
        var config = ReadConfigFile(_paths.NetclawConfigPath);
        Assert.True(config.RootElement.TryGetProperty("Providers", out var providers));
        Assert.True(providers.TryGetProperty("my-openrouter", out var entry));
        Assert.Equal("openrouter", entry.GetProperty("Type").GetString());
        Assert.Equal("ApiKey", entry.GetProperty("AuthMethod").GetString());

        // Verify secrets
        var secrets = ReadConfigFile(_paths.SecretsPath);
        Assert.True(secrets.RootElement.TryGetProperty("Providers", out var secretProviders));
        Assert.True(secretProviders.TryGetProperty("my-openrouter", out var secretEntry));
        var encrypted = secretEntry.GetProperty("ApiKey").GetString();
        Assert.StartsWith("ENC:", encrypted);

        // Verify provider loader decrypts back to usable plaintext
        var loaded = ProviderCommand.LoadProviders(_paths);
        Assert.Equal("sk-or-test-123", loaded["my-openrouter"].ApiKey?.Value);
    }

    [Fact]
    public async Task Add_OpenAiCompatibleWithApiKey_PersistsBearerKeyWithoutRequiringAuthMethod()
    {
        // The endpoint is credential-optional, so no AuthMethod is written — but the
        // key must still land in secrets.json and round-trip to the runtime, which
        // sends it as a Bearer header whenever it is present.
        var exitCode = await ProviderCommand.RunAsync(
            ["provider", "add", "my-vllm", "openai-compatible",
                "--endpoint", "http://my-gpu-server:8000/v1", "--api-key", "sk-gateway-test-123"],
            _paths, output: _output);

        Assert.Equal(0, exitCode);

        var config = ReadConfigFile(_paths.NetclawConfigPath);
        var entry = config.RootElement.GetProperty("Providers").GetProperty("my-vllm");
        Assert.Equal("openai-compatible", entry.GetProperty("Type").GetString());
        Assert.Equal("http://my-gpu-server:8000/v1", entry.GetProperty("Endpoint").GetString());

        // A supplied key is recorded descriptively so `provider list` reports it.
        Assert.Equal("ApiKey", entry.GetProperty("AuthMethod").GetString());

        var secrets = ReadConfigFile(_paths.SecretsPath);
        var encrypted = secrets.RootElement
            .GetProperty("Providers").GetProperty("my-vllm")
            .GetProperty("ApiKey").GetString();
        Assert.StartsWith("ENC:", encrypted);

        var loaded = ProviderCommand.LoadProviders(_paths);
        Assert.Equal("sk-gateway-test-123", loaded["my-vllm"].ApiKey?.Value);
    }

    [Fact]
    public async Task Add_OpenAiCompatibleWithoutApiKey_StaysUnauthenticated()
    {
        // Regression guard: the credential-free path must keep working after the
        // descriptor started offering an optional Bearer key.
        var exitCode = await ProviderCommand.RunAsync(
            ["provider", "add", "my-llamacpp", "openai-compatible",
                "--endpoint", "http://my-gpu-server:8080"],
            _paths, output: _output);

        Assert.Equal(0, exitCode);

        var loaded = ProviderCommand.LoadProviders(_paths);
        Assert.True(loaded["my-llamacpp"].ApiKey.IsNullOrEmpty());
        Assert.Equal(AuthMethod.None, loaded["my-llamacpp"].AuthMethod);
    }

    [Fact]
    public async Task Add_CredentialOptionalProviderWithAuthApiKeyButNoKey_FailsLoudly()
    {
        // --auth api-key is an explicit request for key auth. Writing a
        // credential-free entry would report success while the gateway answers 401.
        WriteConfig(new Dictionary<string, object>
        {
            ["configVersion"] = 1,
            ["Providers"] = new Dictionary<string, object>
            {
                ["existing"] = new Dictionary<string, object> { ["Type"] = "ollama" }
            }
        });
        WriteSecrets(new Dictionary<string, object>
        {
            ["Providers"] = new Dictionary<string, object>
            {
                ["existing"] = new Dictionary<string, object> { ["ApiKey"] = "existing-secret" }
            }
        });
        var configBefore = File.ReadAllText(_paths.NetclawConfigPath);
        var secretsBefore = File.ReadAllText(_paths.SecretsPath);

        var exitCode = await ProviderCommand.RunAsync(
            ["provider", "add", "my-vllm", "openai-compatible",
                "--endpoint", "http://my-gpu-server:8000/v1", "--auth", "api-key"],
            _paths, output: _output);

        Assert.Equal(1, exitCode);
        Assert.Contains("requires --api-key", _output.ToString());
        Assert.False(File.Exists(_paths.NetclawConfigPath)
            && ReadConfigFile(_paths.NetclawConfigPath).RootElement
                .TryGetProperty("Providers", out var providers)
            && providers.TryGetProperty("my-vllm", out _));
        Assert.Equal(configBefore, File.ReadAllText(_paths.NetclawConfigPath));
        Assert.Equal(secretsBefore, File.ReadAllText(_paths.SecretsPath));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Add_WithBlankApiKey_LeavesConfigAndSecretsUnchanged(string apiKey)
    {
        WriteConfig(new Dictionary<string, object>
        {
            ["configVersion"] = 1,
            ["Providers"] = new Dictionary<string, object>
            {
                ["existing"] = new Dictionary<string, object> { ["Type"] = "ollama" }
            }
        });
        WriteSecrets(new Dictionary<string, object>
        {
            ["Providers"] = new Dictionary<string, object>
            {
                ["existing"] = new Dictionary<string, object> { ["ApiKey"] = "existing-secret" }
            }
        });
        var configBefore = File.ReadAllText(_paths.NetclawConfigPath);
        var secretsBefore = File.ReadAllText(_paths.SecretsPath);

        var exitCode = await ProviderCommand.RunAsync(
            ["provider", "add", "my-vllm", "openai-compatible", "--api-key", apiKey],
            _paths, output: _output);

        Assert.Equal(1, exitCode);
        Assert.Contains("cannot be empty or whitespace", _output.ToString());
        Assert.Equal(configBefore, File.ReadAllText(_paths.NetclawConfigPath));
        Assert.Equal(secretsBefore, File.ReadAllText(_paths.SecretsPath));
    }

    [Fact]
    public async Task Add_EndpointOnlyProviderWithApiKey_ReturnsErrorBeforePersistence()
    {
        WriteConfig(new Dictionary<string, object> { ["configVersion"] = 1 });
        WriteSecrets(new Dictionary<string, object> { ["Providers"] = new Dictionary<string, object>() });
        var configBefore = File.ReadAllText(_paths.NetclawConfigPath);
        var secretsBefore = File.ReadAllText(_paths.SecretsPath);

        var exitCode = await ProviderCommand.RunAsync(
            ["provider", "add", "local", "ollama", "--api-key", "unexpected-key"],
            _paths, output: _output);

        Assert.Equal(1, exitCode);
        Assert.Contains("does not support API key auth", _output.ToString());
        Assert.Equal(configBefore, File.ReadAllText(_paths.NetclawConfigPath));
        Assert.Equal(secretsBefore, File.ReadAllText(_paths.SecretsPath));
    }

    [Fact]
    public void OpenAiCompatibleDescriptor_OffersOptionalApiKeyAndStaysCredentialOptional()
    {
        var descriptor = ProviderCommand.CreateDefaultRegistry().Get("openai-compatible");

        Assert.IsType<Netclaw.Providers.OptionalApiKeyAuth>(descriptor.Auth);
        Assert.True(descriptor.Auth.IsCredentialOptional());
        Assert.True(descriptor.Auth.OffersOptionalApiKey());
        Assert.Equal(
            [AuthMethod.None, AuthMethod.ApiKey],
            descriptor.Auth.SupportedAuthMethods);
    }

    [Fact]
    public void OllamaDescriptor_RemainsEndpointOnlyWithoutOptionalKey()
    {
        // Ollama has no gateway story: it must not grow a key prompt.
        var descriptor = ProviderCommand.CreateDefaultRegistry().Get("ollama");

        Assert.IsType<Netclaw.Providers.EndpointOnlyAuth>(descriptor.Auth);
        Assert.True(descriptor.Auth.IsCredentialOptional());
        Assert.False(descriptor.Auth.OffersOptionalApiKey());
    }

    [Fact]
    public async Task Add_WithAuthApiKeyFlag_SucceedsForApiKeyProvider()
    {
        var exitCode = await ProviderCommand.RunAsync(
            ["provider", "add", "my-openai", "openai", "--auth", "api-key", "--api-key", "sk-openai-test-123"],
            _paths, output: _output);

        Assert.Equal(0, exitCode);

        var config = ReadConfigFile(_paths.NetclawConfigPath);
        var provider = config.RootElement.GetProperty("Providers").GetProperty("my-openai");
        Assert.Equal("ApiKey", provider.GetProperty("AuthMethod").GetString());
    }

    [Fact]
    public void ShouldDefaultToOAuthDevice_ReturnsTrueForOpenAiWithoutExplicitCredentialChoice()
    {
        var result = ProviderCommand.ShouldDefaultToOAuthDevice(
            "openai",
            apiKey: null,
            requestedAuthMethod: null,
            [AuthMethod.OAuthDevice, AuthMethod.OAuthPkce, AuthMethod.ApiKey]);

        Assert.True(result);
    }

    [Theory]
    [InlineData("openai", "sk-test", null)]
    [InlineData("openai", null, AuthMethod.ApiKey)]
    [InlineData("anthropic", null, null)]
    public void ShouldDefaultToOAuthDevice_ReturnsFalseWhenChoiceIsNotImplicitOpenAiOAuth(
        string providerType,
        string? apiKey,
        AuthMethod? requestedAuthMethod)
    {
        var result = ProviderCommand.ShouldDefaultToOAuthDevice(
            providerType,
            apiKey,
            requestedAuthMethod,
            [AuthMethod.OAuthDevice, AuthMethod.OAuthPkce, AuthMethod.ApiKey]);

        Assert.False(result);
    }

    [Fact]
    public async Task Add_WithUnknownAuthMethod_ReturnsError()
    {
        var exitCode = await ProviderCommand.RunAsync(
            ["provider", "add", "my-openai", "openai", "--auth", "bogus-auth"],
            _paths, output: _output);

        Assert.Equal(1, exitCode);
        Assert.Contains("Unknown auth method", _output.ToString());
    }

    [Fact]
    public async Task Add_InvalidType_ReturnsError()
    {
        var exitCode = await ProviderCommand.RunAsync(
            ["provider", "add", "my-provider", "unknown-type"],
            _paths, output: _output);

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task Add_OAuthOnlyProvider_WithoutAuthFlag_RefusesAndGuides()
    {
        // GitHub Copilot supports only OAuthDevice. Without --auth oauth-device
        // we must not silently write an entry with no credentials — fail loudly
        // and tell the operator how to authenticate.
        var exitCode = await ProviderCommand.RunAsync(
            ["provider", "add", "my-copilot", "github-copilot"],
            _paths, output: _output);

        Assert.Equal(1, exitCode);
        var output = _output.ToString();
        Assert.Contains("--auth oauth-device", output);
        Assert.Contains("requires OAuth device flow", output);

        // No partial entry written to netclaw.json
        Assert.False(File.Exists(_paths.NetclawConfigPath)
            && ReadConfigFile(_paths.NetclawConfigPath).RootElement
                .TryGetProperty("Providers", out var providers)
            && providers.TryGetProperty("my-copilot", out _));
    }

    [Fact]
    public void BuildGitHubCopilotVendorOptions_ExplicitEnterpriseHost_ReturnsMinimalOptions()
    {
        var writer = new StringWriter();

        var ok = ProviderCommand.TryBuildGitHubCopilotVendorOptions(
            "github-copilot",
            "https://example.ghe.com",
            "https://api.example.ghe.com",
            includeAmbientEnvironment: false,
            writer,
            out var vendorOptions,
            out var authOptions);

        Assert.True(ok, writer.ToString());
        Assert.NotNull(vendorOptions);
        Assert.Equal("https://example.ghe.com", vendorOptions!["GitHubHost"]);
        Assert.Equal("https://api.example.ghe.com", vendorOptions["GitHubApiBase"]);
        Assert.DoesNotContain("CopilotApiBase", vendorOptions.Keys);
        Assert.DoesNotContain("CopilotTokenExchangePath", vendorOptions.Keys);
        Assert.Equal(new Uri("https://example.ghe.com"), authOptions!.GitHubHost);
    }

    [Fact]
    public void BuildGitHubCopilotVendorOptions_RejectsGitHubOptionsForOtherProviders()
    {
        var writer = new StringWriter();

        var ok = ProviderCommand.TryBuildGitHubCopilotVendorOptions(
            "openrouter",
            "https://example.ghe.com",
            null,
            includeAmbientEnvironment: false,
            writer,
            out _,
            out _);

        Assert.False(ok);
        Assert.Contains("github-copilot", writer.ToString());
    }

    [Fact]
    public void BuildGitHubCopilotVendorOptions_AmbientEnvironmentRequiresOptIn()
    {
        var previous = Environment.GetEnvironmentVariable("COPILOT_GH_HOST");
        try
        {
            Environment.SetEnvironmentVariable("COPILOT_GH_HOST", "example.ghe.com");
            var writer = new StringWriter();

            var noAmbient = ProviderCommand.TryBuildGitHubCopilotVendorOptions(
                "github-copilot",
                null,
                null,
                includeAmbientEnvironment: false,
                writer,
                out var noAmbientVendorOptions,
                out _);
            var ambient = ProviderCommand.TryBuildGitHubCopilotVendorOptions(
                "github-copilot",
                null,
                null,
                includeAmbientEnvironment: true,
                writer,
                out var ambientVendorOptions,
                out _);

            Assert.True(noAmbient, writer.ToString());
            Assert.Null(noAmbientVendorOptions);
            Assert.True(ambient, writer.ToString());
            Assert.Equal("https://example.ghe.com", ambientVendorOptions!["GitHubHost"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("COPILOT_GH_HOST", previous);
        }
    }

    [Fact]
    public async Task Remove_UnreferencedProvider_Succeeds()
    {
        // Arrange: add a provider
        await ProviderCommand.RunAsync(
            ["provider", "add", "my-ollama", "ollama", "--endpoint", "http://localhost:11434"],
            _paths, output: _output);

        // Act
        var exitCode = await ProviderCommand.RunAsync(
            ["provider", "remove", "my-ollama"],
            _paths, output: _output);

        Assert.Equal(0, exitCode);

        // Verify it's gone
        var providers = ProviderCommand.LoadProviders(_paths);
        Assert.Empty(providers);
    }

    [Fact]
    public async Task Remove_ReferencedProvider_ReturnsError()
    {
        // Arrange: add provider and assign it to main model role
        await ProviderCommand.RunAsync(
            ["provider", "add", "my-ollama", "ollama", "--endpoint", "http://localhost:11434"],
            _paths, output: _output);

        // Write a model reference pointing to this provider
        var config = JsonSerializer.Deserialize<Dictionary<string, object>>(
            File.ReadAllText(_paths.NetclawConfigPath))!;
        config["Models"] = new Dictionary<string, object>
        {
            ["Main"] = new Dictionary<string, object>
            {
                ["Provider"] = "my-ollama",
                ["ModelId"] = "qwen3:30b"
            }
        };
        File.WriteAllText(_paths.NetclawConfigPath,
            JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }));

        // Act
        var exitCode = await ProviderCommand.RunAsync(
            ["provider", "remove", "my-ollama"],
            _paths, output: _output);

        Assert.Equal(1, exitCode);
        var output = _output.ToString();
        Assert.Contains("Cannot remove", output);
        Assert.Contains("Main", output);
    }

    private void WriteNamedModels(string mainProvider, string? fallbackProvider = null, string? compactionProvider = null)
    {
        var providers = new Dictionary<string, object>();
        foreach (var name in new[] { mainProvider, fallbackProvider, compactionProvider, "spare" })
        {
            if (name is not null)
                providers[name] = new Dictionary<string, object> { ["Type"] = "ollama", ["Endpoint"] = "http://localhost:11434" };
        }

        var definitions = new Dictionary<string, object>
        {
            ["main-model"] = new Dictionary<string, object> { ["Provider"] = mainProvider, ["ModelId"] = "qwen3:30b" }
        };
        var roles = new Dictionary<string, object> { ["Main"] = "main-model" };
        if (fallbackProvider is not null)
        {
            definitions["fallback-model"] = new Dictionary<string, object> { ["Provider"] = fallbackProvider, ["ModelId"] = "qwen3:8b" };
            roles["Fallback"] = "fallback-model";
        }

        if (compactionProvider is not null)
        {
            definitions["compaction-model"] = new Dictionary<string, object> { ["Provider"] = compactionProvider, ["ModelId"] = "qwen3:4b" };
            roles["Compaction"] = "compaction-model";
        }

        WriteConfig(new Dictionary<string, object>
        {
            ["configVersion"] = 1,
            ["Providers"] = providers,
            ["Models"] = new Dictionary<string, object> { ["Definitions"] = definitions, ["Roles"] = roles }
        });
    }

    [Fact]
    public async Task Remove_ProviderBoundToMainByNamedRoles_ReturnsError()
    {
        WriteNamedModels("my-ollama");

        var exitCode = await ProviderCommand.RunAsync(["provider", "remove", "my-ollama"], _paths, output: _output);

        Assert.Equal(1, exitCode);
        var output = _output.ToString();
        Assert.Contains("Cannot remove provider 'my-ollama' — referenced by model role(s): Main", output);
        Assert.Contains("Run `netclaw model set` to reassign these roles first", output);
        Assert.True(ProviderCommand.LoadProviders(_paths).ContainsKey("my-ollama"));
    }

    [Fact]
    public async Task Remove_ProviderBoundOnlyToFallbackAndCompactionByNamedRoles_ReturnsError()
    {
        WriteNamedModels("main-host", fallbackProvider: "fallback-host", compactionProvider: "compaction-host");

        Assert.Equal(1, await ProviderCommand.RunAsync(["provider", "remove", "fallback-host"], _paths, output: _output));
        Assert.Equal(1, await ProviderCommand.RunAsync(["provider", "remove", "compaction-host"], _paths, output: _output));

        var output = _output.ToString();
        Assert.Contains("referenced by model role(s): Fallback", output);
        Assert.Contains("referenced by model role(s): Compaction", output);
    }

    [Fact]
    public async Task Remove_ProviderUnusedByNamedRoles_Succeeds()
    {
        WriteNamedModels("my-ollama");

        var exitCode = await ProviderCommand.RunAsync(["provider", "remove", "spare"], _paths, output: _output);

        Assert.Equal(0, exitCode);
        Assert.False(ProviderCommand.LoadProviders(_paths).ContainsKey("spare"));
        Assert.True(ProviderCommand.LoadProviders(_paths).ContainsKey("my-ollama"));
    }

    [Fact]
    public void TryGetReferencingModelRoleEntries_NamedRoles_ReturnsRoleAndDefinitionModelId()
    {
        WriteNamedModels("my-ollama", fallbackProvider: "other");

        Assert.True(ProviderCommand.TryGetReferencingModelRoleEntries("my-ollama", _paths, out var entries, out var error));

        Assert.Null(error);
        Assert.Equal([("Main", "qwen3:30b")], entries);
    }

    [Fact]
    public void TryGetReferencingModelRoleEntries_MatchesProviderNameCaseInsensitively()
    {
        WriteNamedModels("my-ollama");

        Assert.True(ProviderCommand.TryGetReferencingModelRoleEntries("MY-Ollama", _paths, out var entries, out _));

        Assert.Equal([("Main", "qwen3:30b")], entries);
    }

    [Fact]
    public async Task Remove_UnresolvableModelsSection_RefusesWithConfigurationError()
    {
        // A Models section mixing both shapes cannot be resolved, so the guard cannot prove the
        // provider is unused. It must refuse rather than guess.
        WriteConfig(new Dictionary<string, object>
        {
            ["configVersion"] = 1,
            ["Providers"] = new Dictionary<string, object>
            {
                ["my-ollama"] = new Dictionary<string, object> { ["Type"] = "ollama" }
            },
            ["Models"] = new Dictionary<string, object>
            {
                ["Main"] = new Dictionary<string, object> { ["Provider"] = "my-ollama", ["ModelId"] = "m" },
                ["Roles"] = new Dictionary<string, object> { ["Main"] = "x" }
            }
        });

        var exitCode = await ProviderCommand.RunAsync(["provider", "remove", "my-ollama"], _paths, output: _output);

        Assert.Equal(1, exitCode);
        var output = _output.ToString();
        Assert.Contains("Cannot remove provider 'my-ollama': the Models section in netclaw.json cannot be resolved", output);
        Assert.Contains("mixes legacy inline roles", output);
        Assert.Contains("`netclaw model set main <provider> <model-id>` repairs it", output);
        Assert.Contains("edit the Models section in netclaw.json by hand", output);
        Assert.True(ProviderCommand.LoadProviders(_paths).ContainsKey("my-ollama"));
    }

    [Fact]
    public async Task Remove_UnknownProvider_IsNotFoundBeforeTheModelRoleGuard()
    {
        // Models has no Main, so the resolver's default Main (local-ollama) applies. A provider that
        // was never configured must report "not found", not "referenced by Main".
        WriteConfig(new Dictionary<string, object>
        {
            ["configVersion"] = 1,
            ["Providers"] = new Dictionary<string, object>
            {
                ["other"] = new Dictionary<string, object> { ["Type"] = "ollama" }
            },
            ["Models"] = new Dictionary<string, object>
            {
                ["Fallback"] = new Dictionary<string, object> { ["Provider"] = "other", ["ModelId"] = "m" }
            }
        });

        var exitCode = await ProviderCommand.RunAsync(["provider", "remove", "local-ollama"], _paths, output: _output);

        Assert.Equal(1, exitCode);
        Assert.Contains("Provider 'local-ollama' not found.", _output.ToString());
        Assert.DoesNotContain("referenced by", _output.ToString());
    }

    [Fact]
    public async Task Remove_NotFound_ReturnsError()
    {
        var exitCode = await ProviderCommand.RunAsync(
            ["provider", "remove", "nonexistent"],
            _paths, output: _output);

        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task LoadProviders_MergesConfigAndSecrets()
    {
        // Arrange: set up config and secrets separately
        WriteConfig(new Dictionary<string, object>
        {
            ["configVersion"] = 1,
            ["Providers"] = new Dictionary<string, object>
            {
                ["my-anthropic"] = new Dictionary<string, object>
                {
                    ["Type"] = "anthropic",
                    ["Endpoint"] = "https://api.anthropic.com",
                    ["AuthMethod"] = "ApiKey"
                }
            }
        });

        WriteSecrets(new Dictionary<string, object>
        {
            ["Providers"] = new Dictionary<string, object>
            {
                ["my-anthropic"] = new Dictionary<string, object>
                {
                    ["ApiKey"] = "sk-ant-test"
                }
            }
        });

        var providers = ProviderCommand.LoadProviders(_paths);

        Assert.Single(providers);
        Assert.True(providers.ContainsKey("my-anthropic"));
        Assert.Equal("anthropic", providers["my-anthropic"].Type);
        Assert.Equal("sk-ant-test", providers["my-anthropic"].ApiKey?.Value);
    }

    [Theory]
    [InlineData(AuthMethod.ApiKey, null)]
    [InlineData(AuthMethod.ApiKey, "   ")]
    [InlineData(AuthMethod.None, "unexpected-key")]
    public void WriteProvider_RejectsInconsistentApiKeyStateBeforePersistence(
        AuthMethod authMethod,
        string? apiKey)
    {
        WriteConfig(new Dictionary<string, object> { ["configVersion"] = 1 });
        WriteSecrets(new Dictionary<string, object> { ["Providers"] = new Dictionary<string, object>() });
        var configBefore = File.ReadAllText(_paths.NetclawConfigPath);
        var secretsBefore = File.ReadAllText(_paths.SecretsPath);

        Assert.Throws<ArgumentException>(() => ProviderCredentialWriter.WriteProvider(
            _paths,
            "my-vllm",
            "openai-compatible",
            authMethod,
            endpoint: "https://gateway.example.test/v1",
            oauthResult: null,
            apiKey));

        Assert.Equal(configBefore, File.ReadAllText(_paths.NetclawConfigPath));
        Assert.Equal(secretsBefore, File.ReadAllText(_paths.SecretsPath));
    }

    [Fact]
    public void WriteProvider_AuthenticationChangesRemoveStaleSecrets()
    {
        var protector = new NullSecretsProtector();
        ProviderCredentialWriter.WriteProvider(
            _paths,
            "local",
            "openai-compatible",
            AuthMethod.ApiKey,
            endpoint: "https://gateway.example.test/v1",
            oauthResult: null,
            apiKey: "old-api-key",
            protector: protector);

        ProviderCredentialWriter.WriteProvider(
            _paths,
            "local",
            "openai",
            AuthMethod.OAuthDevice,
            endpoint: "https://api.openai.com",
            oauthResult: new OAuthDeviceFlowResult(
                new SensitiveString("oauth-token"),
                null,
                null,
                null),
            apiKey: null,
            protector: protector);

        using (var oauthSecrets = ReadConfigFile(_paths.SecretsPath))
        {
            var provider = oauthSecrets.RootElement.GetProperty("Providers").GetProperty("local");
            Assert.False(provider.TryGetProperty("ApiKey", out _));
            Assert.Equal("oauth-token", provider.GetProperty("OAuthAccessToken").GetString());
        }

        ProviderCredentialWriter.WriteProvider(
            _paths,
            "local",
            "ollama",
            AuthMethod.None,
            endpoint: "http://localhost:11434",
            oauthResult: null,
            apiKey: null,
            protector: protector);

        using var noneSecrets = ReadConfigFile(_paths.SecretsPath);
        Assert.False(noneSecrets.RootElement.GetProperty("Providers").TryGetProperty("local", out _));
    }

    // The credentials screen has the same rule: a new key replaces the old key and the sign-in, and nothing else.
    // The other secrets of another provider type are of no use to the new one.
    [Theory]
    [InlineData("openai-compatible", "sk-new", "ApiKey,VendorOptions")]
    [InlineData("openai-compatible", null, "VendorOptions")]
    [InlineData("openrouter", "sk-new", "ApiKey")]
    public async Task Add_OverAProvider_KeepsItsOtherSecrets(string type, string? apiKey, string expectedSecrets)
    {
        WriteConfig(new Dictionary<string, object>
        {
            ["Providers"] = new Dictionary<string, object>
            {
                ["my-vllm"] = new Dictionary<string, object> { ["Type"] = "openai-compatible", ["Endpoint"] = "https://gateway.example.test/v1" }
            }
        });
        WriteSecrets(new Dictionary<string, object>
        {
            ["Providers"] = new Dictionary<string, object>
            {
                ["my-vllm"] = new Dictionary<string, object>
                {
                    ["ApiKey"] = "sk-old",
                    ["OAuthAccessToken"] = "old-sign-in",
                    ["OAuthRefreshToken"] = "old-refresh",
                    ["OAuthAccountId"] = "old-account",
                    ["OAuthTokenExpiry"] = "2026-06-01T00:00:00.0000000+00:00",
                    ["VendorOptions"] = new Dictionary<string, object> { ["Tenant"] = "kept" }
                }
            }
        });
        string[] key = apiKey is null ? [] : ["--api-key", apiKey];

        Assert.Equal(0, await ProviderCommand.RunAsync(
            ["provider", "add", "my-vllm", type, "--endpoint", "https://gateway.example.test/v1", .. key], _paths, output: _output));

        using var secrets = ReadConfigFile(_paths.SecretsPath);
        var stored = secrets.RootElement.GetProperty("Providers").GetProperty("my-vllm");
        Assert.Equal(expectedSecrets.Split(','), stored.EnumerateObject().Select(static secret => secret.Name).Order());
        if (stored.TryGetProperty("VendorOptions", out var vendorOptions))
            Assert.Equal("kept", ConfigFileHelper.DecryptIfEncrypted(_paths, vendorOptions.GetProperty("Tenant").GetString()));

        Assert.Equal(apiKey, ProviderCommand.LoadProviders(_paths)["my-vllm"].ApiKey?.Value);
    }

    // The daemon reads no secret from this entry, so there is nothing to keep.
    [Fact]
    public async Task Add_OverSecretsThatAreText_ReplacesThem()
    {
        File.WriteAllText(_paths.SecretsPath, """{ "Providers": { "my-vllm": "text" } }""");

        Assert.Equal(0, await ProviderCommand.RunAsync(
            ["provider", "add", "my-vllm", "openai-compatible", "--endpoint", "https://gateway.example.test/v1", "--api-key", "sk-new"], _paths, output: _output));

        Assert.Equal("sk-new", ProviderCommand.LoadProviders(_paths)["my-vllm"].ApiKey?.Value);
    }

    // The key files can be lost. Then this command is the repair, so a secret that nobody can read must not stop it.
    [Fact]
    public async Task Add_WithSecretsThatCannotBeDecrypted_SavesTheNewKey()
    {
        File.WriteAllText(_paths.SecretsPath, """{ "Providers": { "my-vllm": { "ApiKey": "ENC:lost" } }, "Slack": { "BotToken": "ENC:lost" } }""");

        Assert.Equal(0, await ProviderCommand.RunAsync(
            ["provider", "add", "my-vllm", "openai-compatible", "--endpoint", "https://gateway.example.test/v1", "--api-key", "sk-new"], _paths, output: _output));

        Assert.Equal("sk-new", ProviderCommand.LoadProviders(_paths)["my-vllm"].ApiKey?.Value);
        Assert.Contains("\"BotToken\": \"ENC:lost\"", File.ReadAllText(_paths.SecretsPath), StringComparison.Ordinal);
    }

    [Fact]
    public void LoadProviders_LegacyOpenAiCompatibleApiKey_SelectsApiKeyAuth()
    {
        WriteConfig(new Dictionary<string, object>
        {
            ["configVersion"] = 1,
            ["Providers"] = new Dictionary<string, object>
            {
                ["local"] = new Dictionary<string, object>
                {
                    ["Type"] = "openai-compatible",
                    ["Endpoint"] = "https://gateway.example.test/v1"
                }
            }
        });
        WriteSecrets(new Dictionary<string, object>
        {
            ["Providers"] = new Dictionary<string, object>
            {
                ["local"] = new Dictionary<string, object> { ["ApiKey"] = "legacy-key" }
            }
        });

        var providers = ProviderCommand.LoadProviders(_paths);

        Assert.Equal(AuthMethod.ApiKey, providers["local"].AuthMethod);
        Assert.Equal("legacy-key", providers["local"].ApiKey?.Value);
    }

    [Fact]
    public void WriteProvider_OAuth_MergesMultipleProviders()
    {
        var registry = ProviderCommand.CreateDefaultRegistry();
        var protector = new NullSecretsProtector();

        ProviderCredentialWriter.WriteProvider(
            _paths,
            "openai-codex",
            "openai",
            AuthMethod.OAuthDevice,
            endpoint: null,
            oauthResult: new OAuthDeviceFlowResult(
                new SensitiveString("openai-access-token"),
                new SensitiveString("openai-refresh-token"),
                DateTimeOffset.UtcNow.AddHours(1),
                new SensitiveString("openai-account")),
            apiKey: null,
            registry,
            protector);

        ProviderCredentialWriter.WriteProvider(
            _paths,
            "my-copilot",
            "github-copilot",
            AuthMethod.OAuthDevice,
            endpoint: null,
            oauthResult: new OAuthDeviceFlowResult(
                new SensitiveString("copilot-access-token"),
                null,
                DateTimeOffset.UtcNow.AddHours(1),
                null),
            apiKey: null,
            registry,
            protector);

        using var config = ReadConfigFile(_paths.NetclawConfigPath);
        var configProviders = config.RootElement.GetProperty("Providers");
        Assert.True(configProviders.TryGetProperty("openai-codex", out _));
        Assert.True(configProviders.TryGetProperty("my-copilot", out _));

        using var secrets = ReadConfigFile(_paths.SecretsPath);
        var secretProviders = secrets.RootElement.GetProperty("Providers");
        Assert.Equal("openai-access-token",
            secretProviders.GetProperty("openai-codex").GetProperty("OAuthAccessToken").GetString());
        Assert.Equal("copilot-access-token",
            secretProviders.GetProperty("my-copilot").GetProperty("OAuthAccessToken").GetString());

        var loaded = ProviderCommand.LoadProviders(_paths);
        Assert.Equal("openai-access-token", loaded["openai-codex"].OAuthAccessToken?.Value);
        Assert.Equal("copilot-access-token", loaded["my-copilot"].OAuthAccessToken?.Value);
    }

    [Fact]
    public void LoadProviders_DecryptsEncryptedOAuthTokenExpiry()
    {
        WriteConfig(new Dictionary<string, object>
        {
            ["configVersion"] = 1,
            ["Providers"] = new Dictionary<string, object>
            {
                ["my-openai"] = new Dictionary<string, object>
                {
                    ["Type"] = "openai",
                    ["Endpoint"] = "https://api.openai.com",
                    ["AuthMethod"] = "OAuthDevice"
                }
            }
        });

        var protector = SecretsProtection.CreateProtector(_paths);
        var expiry = DateTimeOffset.Parse("2026-03-05T00:00:00+00:00").ToString("o");

        WriteSecrets(new Dictionary<string, object>
        {
            ["Providers"] = new Dictionary<string, object>
            {
                ["my-openai"] = new Dictionary<string, object>
                {
                    ["OAuthAccessToken"] = protector.Protect("oauth-access-token"),
                    ["OAuthAccountId"] = protector.Protect("account-123"),
                    ["OAuthTokenExpiry"] = protector.Protect(expiry)
                }
            }
        });

        var providers = ProviderCommand.LoadProviders(_paths);

        Assert.True(providers.ContainsKey("my-openai"));
        Assert.Equal("account-123", providers["my-openai"].OAuthAccountId?.Value);
        Assert.NotNull(providers["my-openai"].OAuthTokenExpiry);
        Assert.Equal(DateTimeOffset.Parse(expiry), providers["my-openai"].OAuthTokenExpiry!.Value);
    }

    [Fact]
    public void WriteProvider_with_oauth_writes_the_expiry_to_secrets_json_and_not_to_netclaw_json()
    {
        var expiry = DateTimeOffset.Parse("2026-07-01T00:00:00+00:00");

        ProviderCredentialWriter.WriteProvider(
            _paths, "my-copilot", "github-copilot", AuthMethod.OAuthDevice, endpoint: null,
            oauthResult: new OAuthDeviceFlowResult(new SensitiveString("access"), null, expiry),
            apiKey: null, protector: SecretsProtection.CreateProtector(_paths));

        using var config = ReadConfigFile(_paths.NetclawConfigPath);
        Assert.False(config.RootElement.GetProperty("Providers").GetProperty("my-copilot").TryGetProperty("OAuthTokenExpiry", out _));
        using var secrets = ReadConfigFile(_paths.SecretsPath);
        var secretEntry = secrets.RootElement.GetProperty("Providers").GetProperty("my-copilot");
        Assert.Equal(expiry, DateTimeOffset.Parse(secretEntry.GetProperty("OAuthTokenExpiry").GetString()!));
        Assert.StartsWith("ENC:", secretEntry.GetProperty("OAuthAccessToken").GetString(), StringComparison.Ordinal);
        Assert.Equal(expiry, ProviderCommand.LoadProviders(_paths)["my-copilot"].OAuthTokenExpiry);
    }

    [Fact]
    public void LoadProviders_prefers_the_secrets_json_expiry_and_a_null_hides_the_retired_key()
    {
        var stored = DateTimeOffset.Parse("2026-07-01T00:00:00+00:00");
        var retired = new Dictionary<string, object> { ["Type"] = "github-copilot", ["OAuthTokenExpiry"] = "2026-01-01T00:00:00+00:00" };
        WriteConfig(new Dictionary<string, object>
        {
            ["configVersion"] = 1,
            ["Providers"] = new Dictionary<string, object>
            {
                ["has-value"] = retired,
                ["has-null"] = retired,
                ["has-none"] = retired,
            }
        });
        WriteSecrets(new Dictionary<string, object>
        {
            ["Providers"] = new Dictionary<string, object>
            {
                ["has-value"] = new Dictionary<string, object> { ["OAuthAccessToken"] = "a", ["OAuthTokenExpiry"] = stored.ToString("o") },
                ["has-null"] = new Dictionary<string, object?> { ["OAuthAccessToken"] = "a", ["OAuthTokenExpiry"] = null },
                ["has-none"] = new Dictionary<string, object> { ["OAuthAccessToken"] = "a" },
            }
        });

        var providers = ProviderCommand.LoadProviders(_paths);

        Assert.Equal(stored, providers["has-value"].OAuthTokenExpiry);
        Assert.Null(providers["has-null"].OAuthTokenExpiry);
        Assert.Equal(DateTimeOffset.Parse("2026-01-01T00:00:00+00:00"), providers["has-none"].OAuthTokenExpiry);
    }

    [Fact]
    public void LoadProviders_with_an_expiry_that_is_not_a_date_fails_loudly()
    {
        WriteConfig(new Dictionary<string, object>
        {
            ["configVersion"] = 1,
            ["Providers"] = new Dictionary<string, object>
            {
                ["my-copilot"] = new Dictionary<string, object> { ["Type"] = "github-copilot" }
            }
        });
        WriteSecrets(new Dictionary<string, object>
        {
            ["Providers"] = new Dictionary<string, object>
            {
                ["my-copilot"] = new Dictionary<string, object> { ["OAuthAccessToken"] = "a", ["OAuthTokenExpiry"] = "soon" }
            }
        });

        var failure = Assert.Throws<InvalidDataException>(() => ProviderCommand.LoadProviders(_paths));

        Assert.Contains("Providers:my-copilot:OAuthTokenExpiry", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WriteProvider_with_an_API_key_removes_the_old_oauth_expiry()
    {
        OAuthTokenPersistence.PersistTokens(
            _paths, "main",
            new OAuthDeviceFlowResult(new SensitiveString("access"), null, DateTimeOffset.Parse("2026-07-01T00:00:00+00:00")),
            new NullSecretsProtector());

        ProviderCredentialWriter.WriteProvider(
            _paths, "main", "openai-compatible", AuthMethod.ApiKey, endpoint: "http://localhost:1",
            oauthResult: null, apiKey: "key", protector: new NullSecretsProtector());

        using var secrets = ReadConfigFile(_paths.SecretsPath);
        var entry = secrets.RootElement.GetProperty("Providers").GetProperty("main");
        Assert.False(entry.TryGetProperty("OAuthTokenExpiry", out _));
        Assert.Equal("key", entry.GetProperty("ApiKey").GetString());
    }

    [Fact]
    public async Task Rename_moves_the_oauth_expiry_and_Remove_deletes_it()
    {
        var expiry = DateTimeOffset.Parse("2026-07-01T00:00:00+00:00");
        WriteConfig(new Dictionary<string, object>
        {
            ["configVersion"] = 1,
            ["Providers"] = new Dictionary<string, object>
            {
                ["my-copilot"] = new Dictionary<string, object> { ["Type"] = "github-copilot", ["AuthMethod"] = "OAuthDevice" }
            }
        });
        OAuthTokenPersistence.PersistTokens(
            _paths, "my-copilot", new OAuthDeviceFlowResult(new SensitiveString("access"), null, expiry), new NullSecretsProtector());

        var renamed = await ProviderCommand.RunAsync(["provider", "rename", "my-copilot", "work-copilot"], _paths, output: _output);

        Assert.Equal(0, renamed);
        Assert.Null(OAuthTokenPersistence.LoadTokens(_paths, "my-copilot"));
        Assert.Equal(expiry, OAuthTokenPersistence.LoadTokens(_paths, "work-copilot")!.ExpiresAt);

        var removed = await ProviderCommand.RunAsync(["provider", "remove", "work-copilot"], _paths, output: _output);

        Assert.Equal(0, removed);
        Assert.Null(OAuthTokenPersistence.LoadTokens(_paths, "work-copilot"));
    }

    [Fact]
    public async Task Rename_CascadesToModelRoles()
    {
        // End-to-end testing surfaced that the old "config-key-only" behavior
        // left dangling Models.*.Provider references and forced users to fix
        // each role by hand. Rename now cascades to any role that points at
        // the old name in the same atomic write.
        WriteConfig(new Dictionary<string, object>
        {
            ["configVersion"] = 1,
            ["Providers"] = new Dictionary<string, object>
            {
                ["openai-compatible"] = new Dictionary<string, object>
                {
                    ["Type"] = "openai-compatible",
                    ["Endpoint"] = "http://localhost:8000"
                }
            },
            ["Models"] = new Dictionary<string, object>
            {
                ["Main"] = new Dictionary<string, object>
                {
                    ["Provider"] = "openai-compatible",
                    ["ModelId"] = "Qwen/Qwen3.6-35B-A3B-FP8"
                }
            }
        });

        await ProviderCommand.RunAsync(
            ["provider", "rename", "openai-compatible", "my-test-provider"],
            _paths,
            output: _output);

        var output = _output.ToString();
        Assert.Contains("Renamed provider 'openai-compatible' to 'my-test-provider'.", output);
        Assert.Contains("Reassigned model role(s): Main", output);

        // Config file: Models.Main.Provider now points at the new name.
        using var doc = ReadConfigFile(_paths.NetclawConfigPath);
        var main = doc.RootElement.GetProperty("Models").GetProperty("Main");
        Assert.Equal("my-test-provider", main.GetProperty("Provider").GetString());
        Assert.Equal("Qwen/Qwen3.6-35B-A3B-FP8", main.GetProperty("ModelId").GetString());
    }

    [Fact]
    public async Task Rename_WithNoModelRefs_ReportsRenameOnly()
    {
        // A clean rename with no model roles referencing the provider should
        // not print any "Reassigned …" follow-up — that's noise.
        WriteConfig(new Dictionary<string, object>
        {
            ["configVersion"] = 1,
            ["Providers"] = new Dictionary<string, object>
            {
                ["my-vllm"] = new Dictionary<string, object> { ["Type"] = "openai-compatible" }
            }
        });

        await ProviderCommand.RunAsync(
            ["provider", "rename", "my-vllm", "lab-a100"],
            _paths,
            output: _output);

        var output = _output.ToString();
        Assert.Contains("Renamed provider 'my-vllm' to 'lab-a100'.", output);
        Assert.DoesNotContain("Reassigned", output);
    }

    [Fact]
    public void TryGetReferencingModelRoleEntries_LegacyInlineRoles_ReturnsRoleAndModelId()
    {
        WriteConfig(new Dictionary<string, object>
        {
            ["configVersion"] = 1,
            ["Models"] = new Dictionary<string, object>
            {
                ["Main"] = new Dictionary<string, object>
                {
                    ["Provider"] = "my-vllm",
                    ["ModelId"] = "Qwen/Qwen3-30B"
                },
                ["Fallback"] = new Dictionary<string, object>
                {
                    ["Provider"] = "my-ollama",
                    ["ModelId"] = "qwen3:30b"
                }
            }
        });

        Assert.True(ProviderCommand.TryGetReferencingModelRoleEntries("my-vllm", _paths, out var entries, out _));

        Assert.Single(entries);
        Assert.Equal("Main", entries[0].Role);
        Assert.Equal("Qwen/Qwen3-30B", entries[0].ModelId);
    }

    private void WriteConfig(Dictionary<string, object> data)
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
    }

    private void WriteSecrets(Dictionary<string, object> data)
    {
        File.WriteAllText(_paths.SecretsPath,
            JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static JsonDocument ReadConfigFile(string path)
    {
        return JsonDocument.Parse(File.ReadAllText(path));
    }
}

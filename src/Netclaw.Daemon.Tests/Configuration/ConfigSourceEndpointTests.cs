// -----------------------------------------------------------------------
// <copyright file="ConfigSourceEndpointTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Netclaw.Actors.Channels;
using Netclaw.Configuration;
using Netclaw.Daemon.Configuration;
using Netclaw.Daemon.Security;
using Netclaw.Tests.Utilities;
using Xunit;

namespace Netclaw.Daemon.Tests.Configuration;

[Collection(ConfigSourceEnvironmentCollection.Name)]
public sealed class ConfigSourceEndpointTests : IDisposable
{
    private const string SecretCanary = "CANARY-endpoint-secret-91b2";
    private readonly DisposableTempDir _dir = new();
    private readonly NetclawPaths _paths;

    public ConfigSourceEndpointTests()
    {
        _paths = new NetclawPaths(_dir.Path);
        _paths.EnsureDirectoriesExist();
        File.WriteAllText(_paths.NetclawConfigPath, """{ "Tools": { "AudienceProfiles": { "SrcRpt": { "AllowedTools": { "Name": "from-file", "a/b": "slash-value" } } } } }""");
        File.WriteAllText(_paths.SecretsPath, $$"""{ "Tools": { "AudienceProfiles": { "SrcRpt": { "AllowedTools": { "Hook": "{{SecretCanary}}" } } } } }""");
    }

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Operator_reads_the_report_and_one_key()
    {
        await using var app = await CreateAppAsync();
        var client = app.GetTestClient();
        var ct = TestContext.Current.CancellationToken;

        var response = await client.GetAsync("/api/config", ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain(SecretCanary, body, StringComparison.Ordinal);
        var report = await response.Content.ReadFromJsonAsync<ConfigSourceReport.Response>(ct);
        Assert.Contains(report!.Entries, e => e.Key == "Tools:AudienceProfiles:SrcRpt:AllowedTools:Hook" && e.IsHidden && e.Value is null);

        var entry = await client.GetFromJsonAsync<ConfigSourceReport.Entry>("/api/config/entry?key=Tools%3AAudienceProfiles%3ASrcRpt%3AAllowedTools%3AName", ct);
        Assert.Equal("from-file", entry!.Value);
        Assert.Equal(ConfigValueSource.File, entry.Source);
    }

    [Fact]
    public async Task Operator_gets_404_with_a_body_for_a_key_that_no_layer_sets()
    {
        await using var app = await CreateAppAsync();
        var ct = TestContext.Current.CancellationToken;

        var response = await app.GetTestClient().GetAsync("/api/config/entry?key=Tools%3AAudienceProfiles%3ASrcRpt%3AAllowedTools%3AMissing", ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var notFound = await response.Content.ReadFromJsonAsync<ConfigSourceReport.KeyNotFound>(ct);
        Assert.Equal("Tools:AudienceProfiles:SrcRpt:AllowedTools:Missing", notFound!.Key);
    }

    [Fact]
    public async Task Operator_reads_a_key_that_contains_a_slash()
    {
        await using var app = await CreateAppAsync();
        var ct = TestContext.Current.CancellationToken;

        var entry = await app.GetTestClient().GetFromJsonAsync<ConfigSourceReport.Entry>(
            "/api/config/entry?key=" + Uri.EscapeDataString("Tools:AudienceProfiles:SrcRpt:AllowedTools:a/b"), ct);

        Assert.Equal("Tools:AudienceProfiles:SrcRpt:AllowedTools:a/b", entry!.Key);
        Assert.Equal("slash-value", entry.Value);
    }

    [Fact]
    public async Task Entry_without_a_key_is_a_bad_request()
    {
        await using var app = await CreateAppAsync();

        var response = await app.GetTestClient().GetAsync("/api/config/entry", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/config")]
    [InlineData("/api/config/entry?key=Tools%3AAudienceProfiles%3ASrcRpt%3AAllowedTools%3AName")]
    public async Task Unauthenticated_caller_gets_401(string path)
    {
        // No loopback address and no credential: no scheme authenticates the caller.
        await using var app = await CreateAppAsync(spoofLoopback: false);

        var response = await app.GetTestClient().GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("from-file", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/api/config")]
    [InlineData("/api/config/entry?key=Tools%3AAudienceProfiles%3ASrcRpt%3AAllowedTools%3AName")]
    public async Task Authenticated_caller_without_operator_classification_is_refused(string path)
    {
        await using var app = await CreateAppAsync();
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add(NonOperatorAuthHandler.HeaderName, NonOperatorAuthHandler.HeaderValue);

        var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("from-file", body, StringComparison.Ordinal);
    }

    private async Task<WebApplication> CreateAppAsync(bool spoofLoopback = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        var layers = new NetclawConfigurationLayers();
        builder.Configuration.AddNetclawDaemonSources(_paths, layers);
        builder.Services.AddSingleton(layers);
        builder.Services.AddSingleton<ClaimsPrincipalMapper>();
        builder.Services.AddSingleton(new DaemonConfig());
        builder.Services
            .AddAuthentication("TestAuthSelector")
            .AddPolicyScheme("TestAuthSelector", "non-operator or loopback", options =>
            {
                options.ForwardDefaultSelector = ctx =>
                    ctx.Request.Headers.ContainsKey(NonOperatorAuthHandler.HeaderName)
                        ? NonOperatorAuthHandler.SchemeName
                        : LoopbackAuthenticationHandler.SchemeName;
            })
            .AddScheme<AuthenticationSchemeOptions, NonOperatorAuthHandler>(NonOperatorAuthHandler.SchemeName, _ => { })
            .AddScheme<AuthenticationSchemeOptions, LoopbackAuthenticationHandler>(LoopbackAuthenticationHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization();

        var app = builder.Build();
        // The test server has no remote address. The loopback scheme grants Operator only to loopback.
        if (spoofLoopback)
        {
            app.Use(async (ctx, next) =>
            {
                ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
                await next(ctx);
            });
        }
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapConfigSourceEndpoints();

        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    /// <summary>An authenticated principal without the Operator claim, like a paired device with no grant.</summary>
    private sealed class NonOperatorAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "NonOperatorTest";
        public const string HeaderName = "X-Test-NonOperator";
        public const string HeaderValue = "ok";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(HeaderName, out var value) || value != HeaderValue)
                return Task.FromResult(AuthenticateResult.NoResult());

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "device-user")], SchemeName);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
        }
    }
}

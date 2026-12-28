// -----------------------------------------------------------------------
// <copyright file="McpOAuthCredentialStoreTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Authentication;
using Netclaw.Configuration;
using Netclaw.Configuration.Secrets;
using Netclaw.Daemon.Mcp;
using Netclaw.Tests.Utilities;
using Netclaw.Tools;
using Xunit;

namespace Netclaw.Daemon.Tests.Mcp;

public sealed class McpOAuthCredentialStoreTests : IDisposable
{
    private static readonly McpServerName ServerName = new("test-server");
    private static readonly McpOAuthClientIdentity ConfiguredClient = new(
        "static-client",
        clientSecret: null,
        dynamicClientRegistration: false);
    private const string Resource = "https://mcp.example.com/tools?tenant=one";
    private readonly DisposableTempDir _dir = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 7, 22, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task AuthorizationCandidateStaysLocalUntilPublication()
    {
        var paths = Paths();
        var store = CreateStore(paths);
        var active = await PublishStaticAsync(store, "active-access", "active-refresh");
        var candidate = store.CreateTokenCache(ServerName, Resource, ConfiguredClient, true);

        await candidate.StoreTokensAsync(Tokens("candidate-access", "candidate-refresh"), CancellationToken.None);

        Assert.Equal("candidate-access", (await candidate.GetTokensAsync(CancellationToken.None))?.AccessToken);
        Assert.Equal("active-access", store.GetActiveForTests(ServerName)?.AccessToken.Value);
        Assert.DoesNotContain("candidate-access", File.ReadAllText(paths.SecretsPath), StringComparison.Ordinal);
        store.Discard(candidate);
        Assert.Equal("active-access", (await active.GetTokensAsync(CancellationToken.None))?.AccessToken);
    }

    [Fact]
    public async Task PublishedCandidatePersistsRefreshesAndSurvivesRestart()
    {
        var paths = Paths();
        var store = CreateStore(paths);
        var candidate = store.CreateTokenCache(ServerName, Resource, ConfiguredClient, true);
        await candidate.StoreTokensAsync(Tokens("authorized", "first-refresh"), CancellationToken.None);
        store.Publish(candidate, CancellationToken.None);

        await candidate.StoreTokensAsync(Tokens("refreshed", "rotated-refresh"), CancellationToken.None);

        var restarted = CreateStore(paths).GetActiveForTests(ServerName);
        Assert.Equal("refreshed", restarted?.AccessToken.Value);
        Assert.Equal("rotated-refresh", restarted?.RefreshToken?.Value);
    }

    [Fact]
    public async Task RecordUnderAnotherLetterCaseLoadsAndIsReplaced()
    {
        var paths = Paths();
        await PublishStaticAsync(CreateStore(paths), "first-access", "first-refresh");
        var json = File.ReadAllText(paths.SecretsPath);
        var camelCase = char.ToLowerInvariant(McpOAuthCredentialStore.SectionKey[0]) + McpOAuthCredentialStore.SectionKey[1..];
        File.WriteAllText(paths.SecretsPath, json.Replace(McpOAuthCredentialStore.SectionKey, camelCase, StringComparison.Ordinal));

        var store = CreateStore(paths);
        Assert.Equal("first-access", store.GetActiveForTests(ServerName)?.AccessToken.Value);
        await PublishStaticAsync(store, "second-access", "second-refresh");

        // The daemon refuses a file with two spellings of one key.
        new ConfigurationBuilder().AddNetclawJsonFile(paths.SecretsPath).Build();
        Assert.Equal("second-access", CreateStore(paths).GetActiveForTests(ServerName)?.AccessToken.Value);
    }

    [Fact]
    public async Task TokensOfAServerWhoseNameChangedLetterCaseSurviveARestart()
    {
        var paths = Paths();
        await PublishStaticAsync(CreateStore(paths), "first-access", "first-refresh");
        var json = File.ReadAllText(paths.SecretsPath);
        var older = $"\"{ServerName.Value.ToUpperInvariant()}\"";
        File.WriteAllText(paths.SecretsPath, json.Replace($"\"{ServerName.Value}\"", older, StringComparison.Ordinal));
        Assert.Contains(older, File.ReadAllText(paths.SecretsPath), StringComparison.Ordinal);

        await PublishStaticAsync(CreateStore(paths), "second-access", "second-refresh");

        Assert.Equal("second-access", CreateStore(paths).GetActiveForTests(ServerName)?.AccessToken.Value);
    }

    [Fact]
    public async Task ConfiguredSecretFeedsSdkCacheWithoutBecomingTokenRecordAuthority()
    {
        var paths = Paths();
        var store = CreateStore(paths);
        var candidate = store.CreateTokenCache(
            ServerName,
            Resource,
            new McpOAuthClientIdentity(
                "configured-client",
                new SensitiveString("first-configured-secret"),
                dynamicClientRegistration: false),
            true);

        await candidate.StoreTokensAsync(Tokens("authorized", "refresh-token"), CancellationToken.None);
        store.Publish(candidate, CancellationToken.None);

        Assert.Null(store.GetActiveForTests(ServerName)?.ClientSecret);
        Assert.Equal(
            "first-configured-secret",
            (await candidate.GetTokensAsync(CancellationToken.None))?.ClientSecret);

        var restarted = CreateStore(paths).CreateTokenCache(
            ServerName,
            Resource,
            new McpOAuthClientIdentity(
                "configured-client",
                new SensitiveString("replacement-configured-secret"),
                dynamicClientRegistration: false),
            false);
        Assert.Equal(
            "replacement-configured-secret",
            (await restarted.GetTokensAsync(CancellationToken.None))?.ClientSecret);
    }

    [Fact]
    public void ConfidentialClientIdentityRejectsWhitespace()
    {
        Assert.Throws<ArgumentException>(() => new McpOAuthClientIdentity(
            " ",
            new SensitiveString("orphan-secret"),
            dynamicClientRegistration: false));
        Assert.Throws<ArgumentException>(() => new McpOAuthClientIdentity(
            "configured-client",
            new SensitiveString(" "),
            dynamicClientRegistration: false));
    }

    [Fact]
    public async Task CommitFailureLeavesActiveStateUntouched()
    {
        var paths = Paths();
        Directory.CreateDirectory(paths.SecretsPath);
        var store = CreateStore(paths);
        var candidate = store.CreateTokenCache(ServerName, Resource, ConfiguredClient, true);
        await candidate.StoreTokensAsync(Tokens("not-published", null), CancellationToken.None);

        // A directory standing where the file should be surfaces as IOException on Unix and
        // UnauthorizedAccessException on Windows, and the latter derives from SystemException
        // rather than IOException. Either way the replace failed, which is what this asserts.
        var failure = Assert.ThrowsAny<Exception>(() => store.Publish(candidate, CancellationToken.None));
        Assert.True(
            failure is IOException or UnauthorizedAccessException,
            $"Expected a file-access failure, got {failure.GetType().FullName}: {failure.Message}");

        Assert.Null(store.GetActiveForTests(ServerName));
        Assert.False(candidate.Published);
    }

    [Fact]
    public async Task OmittedRefreshTokenRetainsMatchingClientToken()
    {
        var store = CreateStore();
        var active = await PublishStaticAsync(store, "old-access", "keep-refresh");

        await active.StoreTokensAsync(Tokens("new-access", null), CancellationToken.None);

        Assert.Equal("keep-refresh", store.GetActiveForTests(ServerName)?.RefreshToken?.Value);
    }

    [Fact]
    public async Task ExplicitAuthorizationSupersedesRefreshThatFinishesFirst()
    {
        var store = CreateStore();
        var active = await PublishStaticAsync(store, "old-access", "old-refresh");
        var candidate = store.CreateTokenCache(ServerName, Resource, ConfiguredClient, true);
        await active.StoreTokensAsync(Tokens("raced-access", "raced-refresh"), CancellationToken.None);
        await candidate.StoreTokensAsync(Tokens("authorized-access", null), CancellationToken.None);

        store.Publish(candidate, CancellationToken.None);

        var committed = store.GetActiveForTests(ServerName);
        Assert.Equal("authorized-access", committed?.AccessToken.Value);
        Assert.Equal("raced-refresh", committed?.RefreshToken?.Value);
    }

    [Fact]
    public async Task OrdinaryCandidatePersistsRotatedTokenBeforePublication()
    {
        var paths = Paths();
        var store = CreateStore(paths);
        var active = await PublishStaticAsync(store, "seed", "seed-refresh");
        var candidate = store.CreateTokenCache(ServerName, Resource, ConfiguredClient, false);

        await candidate.StoreTokensAsync(Tokens("rotated", "rotated-refresh"), CancellationToken.None);
        store.Discard(candidate);

        Assert.Equal("rotated", CreateStore(paths).GetActiveForTests(ServerName)?.AccessToken.Value);
        Assert.Equal("rotated", (await active.GetTokensAsync(CancellationToken.None))?.AccessToken);
    }

    [Fact]
    public async Task RetiredWriterRotationPersistsItsRefreshToken()
    {
        var paths = Paths();
        var store = CreateStore(paths);
        var retired = await PublishStaticAsync(store, "generation-one", "refresh-one");
        var current = store.CreateTokenCache(ServerName, Resource, ConfiguredClient, false);
        store.Publish(current, CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(1));

        // The old connection finishes a refresh after the replacement was published. The
        // provider already consumed refresh-one, so refresh-two is the only live token.
        await retired.StoreTokensAsync(Tokens("generation-two", "refresh-two"), CancellationToken.None);

        var committed = CreateStore(paths).GetActiveForTests(ServerName);
        Assert.Equal("generation-two", committed?.AccessToken.Value);
        Assert.Equal("refresh-two", committed?.RefreshToken?.Value);
        Assert.Equal("refresh-two", (await current.GetTokensAsync(CancellationToken.None))?.RefreshToken);
    }

    [Fact]
    public async Task RetiredWriterOfSupersededRegistrationCannotOverwriteCredentials()
    {
        var store = CreateStore();
        var retired = await PublishDynamicAsync(store);
        var reauthorized = store.CreateTokenCache(ServerName, Resource, null, true);
        store.AdoptClientIdentity(reauthorized, new McpOAuthClientIdentity(
            "new-client",
            new SensitiveString("new-secret"),
            dynamicClientRegistration: true));
        await reauthorized.StoreTokensAsync(Tokens("new-access", "new-refresh"), CancellationToken.None);
        store.Publish(reauthorized, CancellationToken.None);

        await Assert.ThrowsAsync<McpOAuthRetiredCredentialWriterException>(async () =>
            await retired.StoreTokensAsync(Tokens("stale", "stale-refresh"), CancellationToken.None));

        Assert.Equal("new-access", store.GetActiveForTests(ServerName)?.AccessToken.Value);
        Assert.Equal("new-refresh", store.GetActiveForTests(ServerName)?.RefreshToken?.Value);
    }

    [Fact]
    public async Task OrdinaryCandidateReadsRefreshTokenRotatedByLiveConnection()
    {
        var store = CreateStore();
        var active = await PublishStaticAsync(store, "seed", "seed-refresh");
        var candidate = store.CreateTokenCache(ServerName, Resource, ConfiguredClient, false);

        await active.StoreTokensAsync(Tokens("latest", "latest-refresh"), CancellationToken.None);

        var read = await candidate.GetTokensAsync(CancellationToken.None);
        Assert.Equal("latest", read?.AccessToken);
        Assert.Equal("latest-refresh", read?.RefreshToken);
    }

    [Fact]
    public async Task OlderGrantFromStaleCandidateDoesNotReplaceNewerGrant()
    {
        var store = CreateStore();
        var active = await PublishStaticAsync(store, "seed", "seed-refresh");
        var candidate = store.CreateTokenCache(ServerName, Resource, ConfiguredClient, false);
        var candidateObtainedAt = _time.GetUtcNow();
        _time.Advance(TimeSpan.FromMinutes(1));
        await active.StoreTokensAsync(Tokens("latest", "latest-refresh"), CancellationToken.None);

        await candidate.StoreTokensAsync(
            Tokens("older-candidate", "candidate-refresh", candidateObtainedAt), CancellationToken.None);

        // Access token and refresh token come from one grant, the newer one.
        var committed = store.GetActiveForTests(ServerName);
        Assert.Equal("latest", committed?.AccessToken.Value);
        Assert.Equal("latest-refresh", committed?.RefreshToken?.Value);
    }

    [Fact]
    public async Task PublishedConnectionThatMissedANewerGrantDoesNotReplaceIt()
    {
        var store = CreateStore();
        var published = await PublishStaticAsync(store, "seed", "seed-refresh");
        var publishedObtainedAt = _time.GetUtcNow();
        var candidate = store.CreateTokenCache(ServerName, Resource, ConfiguredClient, false);
        _time.Advance(TimeSpan.FromMinutes(1));
        await candidate.StoreTokensAsync(Tokens("candidate-access", "candidate-refresh"), CancellationToken.None);

        // The published connection read the record before the candidate wrote, and stores
        // an older grant afterwards.
        await published.StoreTokensAsync(
            Tokens("published-access", "published-refresh", publishedObtainedAt), CancellationToken.None);

        var committed = store.GetActiveForTests(ServerName);
        Assert.Equal("candidate-access", committed?.AccessToken.Value);
        Assert.Equal("candidate-refresh", committed?.RefreshToken?.Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshOfRetiredConnectionCannotReplaceExplicitReauthorizationWithSameClient(bool refreshIsNewer)
    {
        var store = CreateStore();
        var retired = await PublishStaticAsync(store, "old-access", "old-refresh");
        _time.Advance(TimeSpan.FromMinutes(1));
        var reauthorized = store.CreateTokenCache(ServerName, Resource, ConfiguredClient, true);
        await reauthorized.StoreTokensAsync(Tokens("new-access", "new-refresh"), CancellationToken.None);
        store.Publish(reauthorized, CancellationToken.None);
        var refreshObtainedAt = _time.GetUtcNow() + (refreshIsNewer ? TimeSpan.FromMinutes(1) : -TimeSpan.FromSeconds(30));

        await Assert.ThrowsAsync<McpOAuthRetiredCredentialWriterException>(async () =>
            await retired.StoreTokensAsync(
                Tokens("old-access-2", "old-refresh-2", refreshObtainedAt), CancellationToken.None));

        var committed = store.GetActiveForTests(ServerName);
        Assert.Equal("new-access", committed?.AccessToken.Value);
        Assert.Equal("new-refresh", committed?.RefreshToken?.Value);
        Assert.Equal("old-access", (await retired.GetTokensAsync(CancellationToken.None))?.AccessToken);
    }

    [Fact]
    public async Task RefreshOfRetiredConnectionCannotReplaceDynamicReauthorizationThatReusedRegistration()
    {
        var store = CreateStore();
        var retired = await PublishDynamicAsync(store);
        _time.Advance(TimeSpan.FromMinutes(1));

        // Reauthorization without a configured identity reuses the stored registration.
        var reauthorized = store.CreateTokenCache(ServerName, Resource, null, true);
        Assert.Equal("dynamic-client", reauthorized.Identity?.ClientId);
        await reauthorized.StoreTokensAsync(Tokens("new-access", "new-refresh"), CancellationToken.None);
        store.Publish(reauthorized, CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(1));

        await Assert.ThrowsAsync<McpOAuthRetiredCredentialWriterException>(async () =>
            await retired.StoreTokensAsync(Tokens("old-access-2", "old-refresh-2"), CancellationToken.None));

        Assert.Equal("new-refresh", store.GetActiveForTests(ServerName)?.RefreshToken?.Value);
    }

    [Fact]
    public async Task CacheDoesNotAdoptActiveTokensOfAnotherClient()
    {
        var store = CreateStore();
        var original = await PublishStaticAsync(store, "original-access", "original-refresh");
        var other = store.CreateTokenCache(
            ServerName,
            Resource,
            new McpOAuthClientIdentity("other-client", clientSecret: null, dynamicClientRegistration: false),
            false);

        await other.StoreTokensAsync(Tokens("other-access", "other-refresh"), CancellationToken.None);

        Assert.Equal("other-client", store.GetActiveForTests(ServerName)?.ClientId);
        Assert.Equal("original-access", (await original.GetTokensAsync(CancellationToken.None))?.AccessToken);
    }

    [Fact]
    public async Task ExplicitCandidateKeepsItsOwnTokensWhenActiveRecordChanges()
    {
        var store = CreateStore();
        var active = await PublishStaticAsync(store, "active-access", "active-refresh");
        var unauthorized = store.CreateTokenCache(ServerName, Resource, ConfiguredClient, true);
        var candidate = store.CreateTokenCache(ServerName, Resource, ConfiguredClient, true);
        await candidate.StoreTokensAsync(Tokens("candidate-access", "candidate-refresh"), CancellationToken.None);

        await active.StoreTokensAsync(Tokens("refreshed-access", "refreshed-refresh"), CancellationToken.None);

        Assert.Null(await unauthorized.GetTokensAsync(CancellationToken.None));
        Assert.Equal("candidate-access", (await candidate.GetTokensAsync(CancellationToken.None))?.AccessToken);
    }

    [Fact]
    public async Task DynamicClientIdentityAndSecretSurviveRestart()
    {
        var paths = Paths();
        var store = CreateStore(paths);
        var candidate = store.CreateTokenCache(ServerName, Resource, null, true);
        store.AdoptClientIdentity(candidate, new McpOAuthClientIdentity(
            "dynamic-client",
            new SensitiveString("dynamic-secret"),
            dynamicClientRegistration: true));
        await candidate.StoreTokensAsync(Tokens("access", "refresh"), CancellationToken.None);
        store.Publish(candidate, CancellationToken.None);

        var restarted = CreateStore(paths);
        var restored = restarted.GetIdentity(
            restarted.CreateTokenCache(ServerName, Resource, null, false));

        Assert.NotNull(restored);
        Assert.Equal("dynamic-client", restored.ClientId);
        Assert.Equal("dynamic-secret", restored.ClientSecret?.Value);
        Assert.True(restored.DynamicClientRegistration);
    }

    [Fact]
    public async Task RawSecretsFileDoesNotContainOAuthSecrets()
    {
        var paths = Paths();
        var protector = SecretsProtection.CreateProtector(paths);
        var store = new McpOAuthCredentialStore(
            paths, _time, protector, NullLogger<McpOAuthCredentialStore>.Instance);
        var candidate = store.CreateTokenCache(ServerName, Resource, null, true);
        store.AdoptClientIdentity(candidate, new McpOAuthClientIdentity(
            "dynamic-client",
            new SensitiveString("client-secret-must-not-leak"),
            dynamicClientRegistration: true));
        await candidate.StoreTokensAsync(
            Tokens("access-must-not-leak", "refresh-must-not-leak"), CancellationToken.None);
        store.Publish(candidate, CancellationToken.None);

        var raw = File.ReadAllText(paths.SecretsPath);
        Assert.DoesNotContain("access-must-not-leak", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("refresh-must-not-leak", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("client-secret-must-not-leak", raw, StringComparison.Ordinal);
        Assert.Contains("ENC:", raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LegacyMetadataFileRemainsUntouched()
    {
        var paths = Paths();
        var metadataPath = Path.Combine(paths.ConfigDirectory, "mcp-oauth-metadata.json");
        var original = Encoding.UTF8.GetBytes("{\n  \"legacy\": true\n}\n");
        File.WriteAllBytes(metadataPath, original);

        await PublishStaticAsync(CreateStore(paths), "access", "refresh");

        Assert.Equal(original, File.ReadAllBytes(metadataPath));
    }

    [Theory]
    [InlineData("HTTPS://MCP.EXAMPLE.COM:443/tools?tenant=one#fragment")]
    [InlineData("https://mcp.example.com/tools?tenant=one")]
    public async Task EquivalentResourceSpellingsReturnCredentials(string equivalent)
    {
        var store = CreateStore();
        await PublishStaticAsync(store, "access", "refresh");

        var cache = store.CreateTokenCache(ServerName, equivalent, null, false);

        Assert.Equal("access", (await cache.GetTokensAsync(CancellationToken.None))?.AccessToken);
    }

    [Fact]
    public async Task ChangedResourceWithholdsTokensAndDynamicIdentity()
    {
        var store = CreateStore();
        await PublishDynamicAsync(store);

        var cache = store.CreateTokenCache(ServerName, "https://other.example/mcp", null, false);

        Assert.Null(await cache.GetTokensAsync(CancellationToken.None));
        Assert.Null(store.GetIdentity(cache));
        Assert.True(store.RequiresAuthorization(ServerName, "https://other.example/mcp"));
        Assert.Equal("access", store.GetActiveForTests(ServerName)?.AccessToken.Value);
    }

    [Fact]
    public void StaticClientIdRemainsAuthoritativeAfterResourceChange()
    {
        var store = CreateStore();
        var cache = store.CreateTokenCache(
            ServerName,
            "https://other.example/mcp",
            new McpOAuthClientIdentity(
                "configured-client",
                clientSecret: null,
                dynamicClientRegistration: false),
            false);

        var identity = store.GetIdentity(cache);
        Assert.NotNull(identity);
        Assert.Equal("configured-client", identity.ClientId);
        Assert.False(identity.DynamicClientRegistration);
    }

    [Fact]
    public async Task ExactLegacyResourceMatchMigratesCredentialsBeforeUse()
    {
        var paths = Paths();
        WriteLegacyCredentials(paths, Resource);
        var store = CreateStore(paths);

        var cache = store.CreateTokenCache(ServerName, Resource, null, false);

        Assert.Equal("legacy-access", (await cache.GetTokensAsync(CancellationToken.None))?.AccessToken);
        var identity = store.GetIdentity(cache);
        Assert.NotNull(identity);
        Assert.Equal("legacy-client", identity.ClientId);
        Assert.True(identity.DynamicClientRegistration);
        var migrated = store.GetActiveForTests(ServerName);
        Assert.Equal(Resource, migrated?.ResourceIdentity);

        // Retained, not erased: an endpoint corrected later still has something to match
        // against, and a rollback to a release that reads this field keeps its binding.
        Assert.Equal(Resource, migrated?.McpServerUrl);
        var restartedStore = CreateStore(paths);
        var restarted = restartedStore.CreateTokenCache(ServerName, Resource, null, false);
        Assert.Equal("legacy-client", restartedStore.GetIdentity(restarted)?.ClientId);
    }

    [Fact]
    public void LegacyMigrationFailureExposesNoCredentials()
    {
        var paths = Paths();
        WriteLegacyCredentials(paths, Resource);
        var store = new McpOAuthCredentialStore(
            paths,
            _time,
            new ThrowingProtectSecretsProtector(),
            NullLogger<McpOAuthCredentialStore>.Instance);

        Assert.Throws<InvalidOperationException>(
            () => store.CreateTokenCache(ServerName, Resource, null, false));

        Assert.Null(store.GetActiveForTests(ServerName)?.ResourceIdentity);
        Assert.Contains("legacy-access", File.ReadAllText(paths.SecretsPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnexpiredLegacyCredentialWithoutObtainedAtIsNotReportedExpired()
    {
        // Legacy records predate ObtainedAt, so it deserializes as 0001-01-01. Measuring
        // the lifetime from there yields ~6.4e10 seconds, which saturates the int
        // conversion and makes the SDK treat a perfectly good token as long expired —
        // sending the operator back through authorization on every upgrade.
        var paths = Paths();
        var expiresAt = _time.GetUtcNow().AddDays(30);
        WriteLegacyCredentials(paths, Resource, expiresAt, refreshToken: null);
        var store = CreateStore(paths);

        var cache = store.CreateTokenCache(ServerName, Resource, null, false);
        var tokens = await cache.GetTokensAsync(CancellationToken.None);

        Assert.NotNull(tokens);
        Assert.Equal("legacy-access", tokens!.AccessToken);
        Assert.NotNull(tokens.ExpiresIn);
        Assert.InRange(tokens.ExpiresIn!.Value, 1, (int)TimeSpan.FromDays(31).TotalSeconds);
        Assert.Equal(_time.GetUtcNow(), tokens.ObtainedAt);

        // Netclaw's own view has to agree with the SDK's, or status and behavior diverge.
        Assert.False(store.RequiresAuthorization(ServerName, Resource));
    }

    [Theory]
    // Trailing slash and path case describe the same endpoint as Resource.
    [InlineData("https://mcp.example.com/tools/?tenant=one")]
    [InlineData("https://mcp.example.com/TOOLS?tenant=one")]
    public async Task LegacyResourceEquivalentToConfiguredEndpointMigrates(string legacyResource)
    {
        var paths = Paths();
        WriteLegacyCredentials(paths, legacyResource);
        var store = CreateStore(paths);

        var cache = store.CreateTokenCache(ServerName, Resource, null, false);

        Assert.Equal("legacy-access", (await cache.GetTokensAsync(CancellationToken.None))?.AccessToken);
        Assert.Equal(Resource, store.GetActiveForTests(ServerName)?.ResourceIdentity);
    }

    [Theory]
    // A different host, scheme, or port is a different audience — never migrate.
    [InlineData("https://other.example.com/tools?tenant=one")]
    [InlineData("http://mcp.example.com/tools?tenant=one")]
    [InlineData("https://mcp.example.com:8443/tools?tenant=one")]
    // Narrowing origin -> path is allowed; widening path -> sibling path is not.
    [InlineData("https://mcp.example.com/other?tenant=one")]
    // The query can select a tenant, so a different one is a different resource.
    [InlineData("https://mcp.example.com/tools?tenant=two")]
    [InlineData("https://mcp.example.com/tools")]
    // A bare origin cannot be distinguished from a pre-repoint configured URL, so it is
    // not bound to an endpoint whose query may select a tenant.
    [InlineData("https://mcp.example.com")]
    public async Task LegacyResourceFromADifferentAudienceFailsClosed(string legacyResource)
    {
        var paths = Paths();
        WriteLegacyCredentials(paths, legacyResource);
        var store = CreateStore(paths);

        var cache = store.CreateTokenCache(ServerName, Resource, null, false);

        Assert.Null(await cache.GetTokensAsync(CancellationToken.None));
        Assert.Null(store.GetIdentity(cache));
        Assert.Contains("legacy-access", File.ReadAllText(paths.SecretsPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LegacyBareOriginMigratesToAPathEndpointWithoutAQuery()
    {
        // The narrowing that providers actually produce: the authorization server declares
        // the origin as the protected resource, the MCP endpoint sits on a path beneath it,
        // and nothing about the binding is tenant-scoped.
        const string endpoint = "https://mcp.example.com/tools";
        var paths = Paths();
        WriteLegacyCredentials(paths, "https://mcp.example.com");
        var store = CreateStore(paths);

        var cache = store.CreateTokenCache(ServerName, endpoint, null, false);

        Assert.Equal("legacy-access", (await cache.GetTokensAsync(CancellationToken.None))?.AccessToken);
        Assert.Equal(
            McpOAuthCredentialStore.CanonicalizeResource(endpoint),
            store.GetActiveForTests(ServerName)?.ResourceIdentity);
    }

    [Fact]
    public void UnreadableSecretsFileLeavesTheDaemonStartable()
    {
        // LoadDurableState runs in a singleton constructor and decrypts the whole secrets
        // file. Throwing here would take down every channel, webhook, and schedule over a
        // credential that only costs a reauthorization.
        var paths = Paths();
        File.WriteAllText(paths.SecretsPath, "{ this is not valid json");

        var store = CreateStore(paths);

        Assert.Null(store.GetActiveForTests(ServerName));
    }

    // A read-only config folder cannot hold a lock file, and a read does not need one.
    [Fact]
    public async Task TokensLoadWithoutALockFile()
    {
        var paths = Paths();
        await PublishStaticAsync(CreateStore(paths), "access", "refresh");
        File.Delete(paths.SecretsPath + ".lock");

        Assert.Equal("access", CreateStore(paths).GetActiveForTests(ServerName)?.AccessToken.Value);
        Assert.False(File.Exists(paths.SecretsPath + ".lock"));
    }

    // The encrypted text must never go to a server as the token.
    [Fact]
    public void ATokenThatCannotBeDecryptedIsNotUsed()
    {
        var paths = Paths();
        File.WriteAllText(paths.SecretsPath, """{ "McpOAuthTokens": { "test-server": { "AccessToken": "ENC:lost" } } }""");

        var store = new McpOAuthCredentialStore(
            paths, _time, SecretsProtection.CreateProtector(paths), NullLogger<McpOAuthCredentialStore>.Instance);

        Assert.Null(store.GetActiveForTests(ServerName));
    }

    [Fact]
    public async Task ForgettingARejectedClientIdentityKeepsTokensAndForcesReregistration()
    {
        var paths = Paths();
        var store = CreateStore(paths);
        await PublishDynamicAsync(store);

        store.ForgetClientIdentity(ServerName, Resource, CancellationToken.None);

        // The identity is gone, so the next authorization registers afresh instead of
        // reusing an id the server has already refused.
        Assert.Null(store.GetIdentity(store.CreateTokenCache(ServerName, Resource, null, true)));
        var active = store.GetActiveForTests(ServerName);
        Assert.Null(active?.ClientId);
        Assert.False(active?.DynamicClientRegistration);

        // Tokens are not collateral damage; only the client identity was rejected.
        Assert.Equal("access", active?.AccessToken.Value);
        Assert.Equal("refresh", active?.RefreshToken?.Value);

        Assert.Null(CreateStore(paths).GetActiveForTests(ServerName)?.ClientId);
    }

    [Fact]
    public async Task NewDynamicIdentityDoesNotInheritOldRefreshToken()
    {
        var store = CreateStore();
        await PublishDynamicAsync(store);
        store.ForgetClientIdentity(ServerName, Resource, CancellationToken.None);
        var replacement = store.CreateTokenCache(ServerName, Resource, null, true);
        store.AdoptClientIdentity(replacement, new McpOAuthClientIdentity(
            "new-client",
            new SensitiveString("new-secret"),
            dynamicClientRegistration: true));
        await replacement.StoreTokensAsync(Tokens("new-access", null), CancellationToken.None);

        store.Publish(replacement, CancellationToken.None);

        Assert.Null(store.GetActiveForTests(ServerName)?.RefreshToken);
    }

    private async Task<McpOAuthTokenCache> PublishStaticAsync(
        McpOAuthCredentialStore store,
        string accessToken,
        string? refreshToken)
    {
        var cache = store.CreateTokenCache(ServerName, Resource, ConfiguredClient, false);
        await cache.StoreTokensAsync(Tokens(accessToken, refreshToken), CancellationToken.None);
        store.Publish(cache, CancellationToken.None);
        return cache;
    }

    private async Task<McpOAuthTokenCache> PublishDynamicAsync(McpOAuthCredentialStore store)
    {
        var cache = store.CreateTokenCache(ServerName, Resource, null, true);
        store.AdoptClientIdentity(cache, new McpOAuthClientIdentity(
            "dynamic-client",
            new SensitiveString("dynamic-secret"),
            dynamicClientRegistration: true));
        await cache.StoreTokensAsync(Tokens("access", "refresh"), CancellationToken.None);
        store.Publish(cache, CancellationToken.None);
        return cache;
    }

    private TokenContainer Tokens(
        string accessToken,
        string? refreshToken,
        DateTimeOffset? obtainedAt = null) => new()
    {
        AccessToken = accessToken,
        RefreshToken = refreshToken,
        TokenType = "Bearer",
        Scope = "read write",
        ExpiresIn = 3600,
        ObtainedAt = obtainedAt ?? _time.GetUtcNow(),
    };

    private NetclawPaths Paths()
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        return paths;
    }

    /// <summary>
    /// A pre-ResourceIdentity record exactly as older releases wrote it: no
    /// <c>ObtainedAt</c>, no <c>TokenType</c>, no provenance flag. Pass
    /// <paramref name="expiresAt"/> to cover the shape that carries an expiry, which is
    /// where the missing <c>ObtainedAt</c> becomes load-bearing.
    /// </summary>
    private static void WriteLegacyCredentials(
        NetclawPaths paths,
        string resource,
        DateTimeOffset? expiresAt = null,
        string? refreshToken = "legacy-refresh")
    {
        var expiry = expiresAt is { } value
            ? $"""
                  "ExpiresAt": "{value:O}",
              """
            : string.Empty;
        var refresh = refreshToken is null
            ? string.Empty
            : $"""
                  "RefreshToken": "{refreshToken}",
              """;
        File.WriteAllText(paths.SecretsPath, $$"""
            {
              "McpOAuthTokens": {
                "test-server": {
                  "AccessToken": "legacy-access",
            {{refresh}}{{expiry}}
                  "ClientId": "legacy-client",
                  "McpServerUrl": "{{resource}}"
                }
              }
            }
            """);
    }

    private McpOAuthCredentialStore CreateStore(NetclawPaths? paths = null)
        => new(
            paths ?? Paths(),
            _time,
            new NullSecretsProtector(),
            NullLogger<McpOAuthCredentialStore>.Instance);

    private sealed class ThrowingProtectSecretsProtector : ISecretsProtector
    {
        public string Protect(string plaintext) => throw new InvalidOperationException("secrets write failed");

        public string Unprotect(string ciphertext) => ciphertext;
    }

    public void Dispose() => _dir.Dispose();
}

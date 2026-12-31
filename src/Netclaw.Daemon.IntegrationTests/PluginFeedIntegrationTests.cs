// -----------------------------------------------------------------------
// <copyright file="PluginFeedIntegrationTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Microsoft.Extensions.Logging.Abstractions;
using Netclaw.Actors.Skills;
using Netclaw.Actors.Tools;
using Netclaw.Configuration;
using Netclaw.Configuration.Feeds;
using Netclaw.Daemon.Services;
using Netclaw.Security;
using Netclaw.Security.Skills;
using Netclaw.SkillClient;
using Netclaw.Tests.Utilities;
using Netclaw.Tools;
using Xunit;

namespace Netclaw.Daemon.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class PluginFeedIntegrationTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Two_fresh_homes_match_the_local_RFC_feed_and_read_the_published_reference()
    {
        var url = Environment.GetEnvironmentVariable("NETCLAW_PLUGIN_TEST_URL");
        if (string.IsNullOrEmpty(url))
        {
            Assert.Skip("Set NETCLAW_PLUGIN_TEST_URL to the local Skill Server base URL.");
            return;
        }

        var origin = new Uri(url);
        Assert.True(origin.IsLoopback && origin.UserInfo.Length == 0 && origin.Scheme is "http" or "https");
        var names = Assert.IsType<string>(Environment.GetEnvironmentVariable("NETCLAW_PLUGIN_TEST_NAMES")).Split(',');
        var key = Environment.GetEnvironmentVariable("NETCLAW_PLUGIN_TEST_KEY");
        var feed = new SkillFeedSource { Name = "local", Url = url, ApiKey = key is null ? null : new SensitiveString(key) };
        var token = TestContext.Current.CancellationToken;
        using var http = FeedRequestHandler.CreateClient(feed, new HttpClientHandler { AllowAutoRedirect = false });
        using var legacy = new SkillServerClient(http);
        var index = Assert.IsType<RfcSkillIndex>(await legacy.GetRfcIndexAsync(token));
        Assert.Equal(names.Order(), index.Skills.Select(skill => skill.Name).Order());

        using var homes = new DisposableTempDir();
        foreach (var home in new[] { "one", "two" })
        {
            var paths = new NetclawPaths(Path.Combine(homes.Path, home));
            paths.EnsureDirectoriesExist();
            var registry = new SkillRegistry();
            var scanner = new NoOpSkillContentScanner();
            var service = new ServerFeedSkillSyncService(new SkillFeedsConfig { Feeds = [feed] }, paths, registry,
                new SkillIndexPublisher(registry, new SkillIndexContextLayer(), static (_, _) => true),
                TimeProvider.System, scanner, NullLogger<ServerFeedSkillSyncService>.Instance, []);
            var result = await service.SyncAsync(token);
            var row = Assert.Single(result.Sources);
            Assert.True(result.Inventory.Succeeded && row.FailedCount + row.RejectedCount == 0, row.Error);
            Assert.Equal(0, result.Inventory.RejectedCount);
            Assert.Equal(names.Order(), registry.GetAll().Select(skill => skill.Name).Order());

            var receipt = SkillSyncState.Read(paths.ServerFeedSyncStatePath(feed.Name));
            var installed = receipt.Plugins.Values.SelectMany(p => p.Members).Concat(receipt.Skills)
                .ToDictionary(pair => pair.Key, pair => "sha256:" + pair.Value.Sha256);
            Assert.Equal(index.Skills.ToDictionary(skill => skill.Name, skill => skill.Digest), installed);
            foreach (var plugin in receipt.Plugins)
                output.WriteLine($"{home} {plugin.Key} {plugin.Value.Generation} {plugin.Value.Revision}");
            foreach (var skill in installed)
                output.WriteLine($"{home} {skill.Key} {skill.Value}");

            if (!names.Contains("inspect"))
                continue;

            Assert.Contains(receipt.Plugins.Values, plugin => plugin.Members.ContainsKey("inspect"));
            var resource = Environment.GetEnvironmentVariable("NETCLAW_PLUGIN_TEST_RESOURCE") ?? "references/guide.md";
            var expected = Assert.IsType<string>(Environment.GetEnvironmentVariable("NETCLAW_PLUGIN_TEST_TEXT"));
            var text = await new SkillReadResourceTool(registry, scanner).ExecuteAsync(
                ToolInput.Create("SkillName", "inspect", "ResourcePath", resource),
                TestToolExecutionContext.CreateUnboundWithoutApproval(TrustAudience.Personal).Invocation, token);
            Assert.StartsWith("path: ", text, StringComparison.Ordinal);
            Assert.Equal(expected, text.Split('\n', 2)[1].TrimEnd('\r', '\n'));
        }
    }
}

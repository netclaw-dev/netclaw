// -----------------------------------------------------------------------
// <copyright file="ServerFeedSkillSyncServiceTests.Plugins.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Net;
using System.Text;
using System.Text.Json;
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

namespace Netclaw.Daemon.Tests.Services;

public sealed partial class ServerFeedSkillSyncServiceTests
{
    private const string IndexUrl = BaseUrl + ".well-known/agent-skills/index.json";
    private const string Reference = "references/guide.md";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Plugin_update_keeps_whole_revisions_across_interruption_restart_rollback_and_withdrawal()
    {
        using var second = new DisposableTempDir();
        var other = new NetclawPaths(second.Path);
        var feeds = new SkillFeedsConfig { Feeds = [new SkillFeedSource { Name = "team", Url = BaseUrl }] };
        MergedSkillScanResult? duringUpdate = null;
        var feed = new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/B/explain.zip")
            {
                duringUpdate = SkillScanner.ScanAndMerge(other.SkillsDirectory, feeds.ResolveEnabledSources(other), []);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("invalid"u8.ToArray()) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var agent = AgentMarkdown("reviewer", "Reviews", "Review.");
        AddNativeSubAgentResponses(feed, "reviewer", "1.0.0", agent, SkillSyncHelpers.ComputeSha256(agent));

        async Task<SkillRegistry> Restart(NetclawPaths paths, bool expectFailure = false)
        {
            var registry = new SkillRegistry();
            var service = new ServerFeedSkillSyncService(feeds, paths, registry,
                new SkillIndexPublisher(registry, new SkillIndexContextLayer(), static (_, _) => true),
                TimeProvider.System, new NoOpSkillContentScanner(), NullLogger<ServerFeedSkillSyncService>.Instance,
                [], () => feed);
            var result = await service.SyncAsync(Token);
            var row = Assert.Single(result.Sources);
            Assert.Equal(expectFailure ? 1 : 0, row.FailedCount);
            Assert.Equal(expectFailure, row.Error is not null);
            Assert.True(result.Inventory.Succeeded);
            Assert.Equal(0, result.Inventory.RejectedCount);
            Assert.Equal(agent, File.ReadAllText(Path.Combine(paths.ServerFeedAgentDirectory("team"), "reviewer.md")));
            return registry;
        }

        Publish(feed, 1, "A");
        var first = await Restart(_paths);
        await CheckRevision(first, "A");
        await CheckRevision(await Restart(other), "A");
        var oldPath = first.GetByName("inspect")!.SkillDirectory;

        Publish(feed, 2, "B", "interrupted");
        await CheckRevision(await Restart(other, expectFailure: true), "A");
        Assert.NotNull(duringUpdate);
        Assert.Empty(duringUpdate.Issues);
        Assert.Equal(["diagnose", "inspect", "other-inspect", "standalone"],
            duringUpdate.AcceptedSkills.Select(s => s.Name).Order());
        Publish(feed, 2, "B");
        await CheckRevision(await Restart(_paths), "B");
        await CheckRevision(first, "A");

        feed.AddErrorResponse(IndexUrl, HttpStatusCode.ServiceUnavailable);
        await CheckRevision(await Restart(other, expectFailure: true), "A");
        Publish(feed, 2, "B");
        var current = (await Restart(other)).GetByName("inspect")!;
        File.WriteAllText(Path.Combine(current.SkillDirectory, Reference), "edited");
        await CheckRevision(await Restart(other), "B");
        Assert.Equal("inspect A", File.ReadAllText(Path.Combine(oldPath, Reference)));

        Publish(feed, 3, "A");
        await CheckRevision(await Restart(other), "A");
        Publish(feed, 2, "B");
        await CheckRevision(await Restart(other, expectFailure: true), "A");
        feed.AddJsonResponse(IndexUrl, new { skills = new[] { Standalone(feed, "extra", type: "skill-md") } });
        var legacy = await Restart(other);
        Assert.NotNull(legacy.GetByName("standalone"));
        Assert.NotNull(legacy.GetByName("extra"));
        Assert.NotNull(legacy.GetByName("inspect"));

        Publish(feed, 4, "A", "withdrawn");
        Assert.Equal(["other-inspect", "standalone"], (await Restart(other)).GetAll().Select(s => s.Name).Order());
        Publish(feed, 3, "A");
        Assert.Null((await Restart(other, expectFailure: true)).GetByName("inspect"));
    }

    [Fact]
    public async Task Only_changed_groups_require_a_second_index_and_a_race_preserves_the_last_revision()
    {
        var replies = new Queue<object>();
        var requests = 0;
        var feed = new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsoluteUri != IndexUrl)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            requests++;
            return FakeHttpMessageHandler.JsonResponse(replies.Dequeue());
        });
        var service = CreateService(feed);
        var legacy = new { skills = new[] { Standalone(feed) } };
        var first = Snapshot(feed, 1, "A");
        var next = Snapshot(feed, 2, "B");

        async Task<int> Pass(params object[] indexes)
        {
            requests = 0;
            foreach (var index in indexes)
                replies.Enqueue(index);
            var row = Assert.Single((await service.SyncAsync(Token)).Sources);
            Assert.Equal(indexes.Length, requests);
            return row.FailedCount;
        }

        Assert.Equal(0, await Pass(legacy));
        Assert.Equal(0, await Pass(first, first));
        Assert.Equal(0, await Pass(first));
        Assert.Equal(1, await Pass(next, Snapshot(feed, 3, "A")));
        await CheckRevision(_skillRegistry, "A");
        Assert.Equal(1, await Pass(next, legacy));
        await CheckRevision(_skillRegistry, "A");
        Assert.Equal(0, await Pass(next, next));
        await CheckRevision(_skillRegistry, "B");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_plugin_cannot_claim_a_legacy_skill_or_a_stale_directory(bool installed)
    {
        var feed = new FakeHttpMessageHandler();
        var service = CreateService(feed);
        var path = Path.Combine(_paths.ServerFeedDirectory("team"), "inspect");
        if (installed)
        {
            // The legacy RFC client drops plugin metadata but receives the same ZIP and digest.
            var legacy = JsonSerializer.Deserialize<RfcSkillIndex>(JsonSerializer.Serialize(Snapshot(feed, 1, "A")))!;
            feed.AddJsonResponse(IndexUrl, new { skills = legacy.Skills.Where(skill => skill.Name == "inspect") });
            await RunSyncAsync(service);
            Assert.Equal(path, _skillRegistry.GetByName("inspect")!.SkillDirectory);
        }
        else
        {
            Directory.CreateDirectory(path);
        }

        Publish(feed, 1, "A");
        var row = Assert.Single((await service.SyncAsync(Token)).Sources);
        Assert.Equal(1, row.FailedCount);
        Assert.True(Directory.Exists(path));
        Assert.Empty(SkillSyncState.Read(_paths.ServerFeedSyncStatePath("team")).Plugins);
    }

    [Fact]
    public async Task An_extra_member_is_excluded_offline_and_sync_restores_the_complete_inventory()
    {
        var feed = new FakeHttpMessageHandler();
        Publish(feed, 1, "A");
        var service = CreateService(feed);
        await RunSyncAsync(service);
        var root = Directory.GetParent(_skillRegistry.GetByName("inspect")!.SkillDirectory)!.FullName;
        Directory.CreateDirectory(Path.Combine(root, "extra"));
        File.WriteAllText(Path.Combine(root, "extra", "SKILL.md"), "---\nname: extra\ndescription: Extra\n---\nExtra.");

        var feeds = new SkillFeedsConfig { Feeds = [new SkillFeedSource { Name = "team", Url = BaseUrl }] };
        var offline = SkillScanner.ScanAndMerge(_paths.SkillsDirectory, feeds.ResolveEnabledSources(_paths), []);
        Assert.Single(offline.Issues);
        Assert.Equal(["diagnose", "inspect", "other-inspect", "standalone"], offline.AcceptedSkills.Select(s => s.Name).Order());

        var repaired = await service.SyncAsync(Token);
        Assert.Equal(0, repaired.Inventory.RejectedCount);
        await CheckRevision(_skillRegistry, "A");
    }

    [Theory]
    [InlineData("unsupported-type")]
    [InlineData("partial-response")]
    [InlineData("standalone-alias")]
    [InlineData("empty-active")]
    [InlineData("changed-digest")]
    [InlineData("missing-marker")]
    [InlineData("missing-member")]
    [InlineData("mixed-generation")]
    [InlineData("name-conflict")]
    [InlineData("wrong-frontmatter")]
    [InlineData("no-revision")]
    [InlineData("unsafe-link")]
    public async Task Invalid_plugin_snapshot_cannot_replace_a_previous_group(string fault)
    {
        var sent = new List<Uri>();
        var feed = new FakeHttpMessageHandler(request =>
        {
            sent.Add(request.RequestUri!);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var feeds = new SkillFeedsConfig
        {
            Feeds = [new SkillFeedSource { Name = "team", Url = BaseUrl, ApiKey = new SensitiveString("fixture") }]
        };
        var service = CreateService(feeds, feed, new NoOpSkillContentScanner(), TimeProvider.System);
        Publish(feed, 1, "A");
        await RunSyncAsync(service);
        if (fault == "unsupported-type")
            feed.AddJsonResponse(IndexUrl, new { skills = new[] { Standalone(feed, type: "bundle") } });
        else if (fault == "partial-response")
            feed.AddResponse(IndexUrl, HttpStatusCode.PartialContent, """{"skills":[]}""", "application/json");
        else if (fault == "standalone-alias")
            feed.AddJsonResponse(IndexUrl, new { skills = new[] { Standalone(feed, "standalone", "inspect") } });
        else if (fault == "changed-digest")
            Publish(feed, 1, "A", fault);
        else
            Publish(feed, 2, "B", fault);
        var source = Assert.Single((await service.SyncAsync(Token)).Sources);
        Assert.True(source.FailedCount > 0);
        Assert.All(sent, uri => Assert.Equal("skillserver.test", uri.Host));
        await CheckRevision(_skillRegistry, "A");
    }

    private static async Task CheckRevision(SkillRegistry registry, string label)
    {
        Assert.Equal(new[] { label == "A" ? "diagnose" : "explain", "inspect", "other-inspect", "standalone" },
            registry.GetAll().Select(s => s.Name).Order());
        var scanner = new NoOpSkillContentScanner();
        var load = new SkillLoadTool(registry, scanner, new NoPrompts());
        var read = new SkillReadResourceTool(registry, scanner);
        var context = TestToolExecutionContext.CreateUnbound(new TestToolExecutionContextOptions { Audience = TrustAudience.Personal });
        foreach (var name in new[] { "inspect", "other-inspect" })
        {
            var text = name + " " + (name == "inspect" ? label : "alias");
            Assert.True(registry.TryResolveSlashCommand("/" + name, out var skill, out _));
            Assert.Equal(name, Path.GetFileName(skill!.SkillDirectory));
            Assert.Contains(text, await load.ExecuteAsync(ToolInput.Create("Name", name), context, Token), StringComparison.Ordinal);
            var resource = await read.ExecuteAsync(ToolInput.Create("SkillName", name, "ResourcePath", Reference), context, Token);
            Assert.Equal(text, resource.Split('\n', 2)[1]);
        }
    }

    private static void Publish(FakeHttpMessageHandler feed, int generation, string label, string fault = "")
        => feed.AddJsonResponse(IndexUrl, Snapshot(feed, generation, label, fault));

    private static object Snapshot(FakeHttpMessageHandler feed, int generation, string label, string fault = "")
    {
        string[] names = fault is "empty-active" or "withdrawn" or "no-revision"
            ? [] : ["inspect", label == "A" ? "diagnose" : "explain"];
        var skills = new List<object> { Standalone(feed) };
        var revision = "sha256:" + SkillSyncHelpers.ComputeSha256(label);
        var alias = "sha256:" + SkillSyncHelpers.ComputeSha256("alias");
        void Add(string name, string id, string version, int number, string digest)
        {
            var declared = fault == "wrong-frontmatter" && name == "inspect" ? "other-inspect" : name;
            var text = fault == "changed-digest" && name == "inspect" ? "changed" : $"{name} {version}";
            var main = Encoding.UTF8.GetBytes($"---\nname: {declared}\ndescription: A fixture\n---\n\n{text}");
            var archive = BuildArchive(("SKILL.md", main, 0), (Reference, Encoding.UTF8.GetBytes(text), 0));
            var url = BaseUrl + version + "/" + name + ".zip";
            if (fault != "interrupted" || name != "explain")
                feed.AddByteResponse(url, archive);
            skills.Add(new
            {
                name, type = "archive", description = "A fixture", pluginId = id, pluginRevision = digest,
                url = fault == "unsafe-link" && name == "inspect" ? "https://elsewhere.test/file" : url,
                generation = number, digest = "sha256:" + SkillSyncHelpers.ComputeSha256(archive)
            });
        }
        if (names.Length > 0)
        {
            Add("inspect", "tools", label, generation, revision);
            if (fault != "missing-member")
                Add(names[1], "tools", label, fault == "mixed-generation" ? 1 : generation, revision);
        }
        if (fault != "missing-marker")
            Add("other-inspect", "second", "alias", 1, alias);
        if (fault == "name-conflict")
            skills.Add(new { name = "INSPECT", url = "/standalone", digest = revision });
        object group = fault == "no-revision"
            ? new { pluginId = "tools", generation, names = Array.Empty<string>() }
            : new { pluginId = "tools", generation, revision = fault == "withdrawn" ? null : revision, names };
        var pluginGroups = new List<object> { group };
        if (fault != "missing-marker")
            pluginGroups.Add(new { pluginId = "second", generation = 1, revision = alias, names = new[] { "other-inspect" } });
        return new { skills, pluginGroups };
    }

    private static object Standalone(FakeHttpMessageHandler feed, string name = "standalone",
        string? declared = null, string? type = null)
    {
        var content = $"---\nname: {declared ?? name}\ndescription: Independent\n---\n\nStandalone.";
        var url = BaseUrl + name;
        feed.AddStringResponse(url, content);
        var digest = "sha256:" + SkillSyncHelpers.ComputeSha256(content);
        return type is null ? new { name, url, digest } : new { name, url, digest, type };
    }

    private sealed class NoPrompts : IMcpPromptSkillLoader
    {
        public ValueTask<McpPromptSkillLoadResult> LoadAsync(McpPromptSkillSource source,
            IReadOnlyDictionary<string, string>? arguments, ToolInvocationContext context, CancellationToken cancellationToken)
            => throw new InvalidOperationException("A file skill cannot load an MCP prompt.");
    }
}

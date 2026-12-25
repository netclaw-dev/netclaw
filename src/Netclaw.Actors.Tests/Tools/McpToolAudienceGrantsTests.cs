// -----------------------------------------------------------------------
// <copyright file="McpToolAudienceGrantsTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Microsoft.Extensions.AI;
using Netclaw.Actors.Authorization;
using Netclaw.Actors.Channels;
using Netclaw.Actors.Tools;
using Netclaw.Configuration;
using Netclaw.Security;
using Netclaw.Tests.Utilities;
using Netclaw.Tools;
using Xunit;

namespace Netclaw.Actors.Tests.Tools;

public sealed class McpToolAudienceGrantsTests
{
    private static readonly EffectivePolicyDefaults Defaults = new(
        DeploymentPosture.Personal,
        TrustAudience.Personal,
        ShellExecutionMode.HostAllowed,
        UsedStrictFallback: false);

    // ── IsMcpToolAllowed (via ToolAccessPolicy.IsToolExposed) ──

    [Fact]
    public void NullGrants_AllToolsExposed()
    {
        var config = CreateConfigWithTeamServer("memorizer");
        // McpServerToolGrants is null by default
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));
        var tool = CreateMcpTool("memorizer", "store");

        Assert.True(policy.IsToolExposed(tool, TeamContext()));
    }

    [Fact]
    public void EmptyGrantList_NoToolsExposed()
    {
        var config = CreateConfigWithTeamServer("memorizer");
        config.AudienceProfiles.Team.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["memorizer"] = []
        };
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));
        var tool = CreateMcpTool("memorizer", "store");

        Assert.False(policy.IsToolExposed(tool, TeamContext()));
    }

    [Fact]
    public void GrantedTool_IsExposed()
    {
        var config = CreateConfigWithTeamServer("memorizer");
        config.AudienceProfiles.Team.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["memorizer"] = ["search_memories", "get"]
        };
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));

        Assert.True(policy.IsToolExposed(CreateMcpTool("memorizer", "search_memories"), TeamContext()));
        Assert.True(policy.IsToolExposed(CreateMcpTool("memorizer", "get"), TeamContext()));
    }

    [Fact]
    public void UngrantedTool_IsBlocked()
    {
        var config = CreateConfigWithTeamServer("memorizer");
        config.AudienceProfiles.Team.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["memorizer"] = ["search_memories", "get"]
        };
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));

        Assert.False(policy.IsToolExposed(CreateMcpTool("memorizer", "store"), TeamContext()));
        Assert.False(policy.IsToolExposed(CreateMcpTool("memorizer", "delete"), TeamContext()));
    }

    // With an exact match, the list limits nothing and each tool is open. The list of allowed servers has no
    // letter case, so the two must agree.
    [Theory]
    [InlineData("Memorizer", "memorizer")]
    [InlineData("memorizer", "MEMORIZER")]
    public void GrantsLimitTheServerInAnyLetterCase(string server, string grantKey)
    {
        var config = CreateConfigWithTeamServer(server);
        config.AudienceProfiles.Team.McpServerToolGrants = new Dictionary<string, List<string>> { [grantKey] = ["get"] };
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));

        Assert.True(policy.IsToolExposed(CreateMcpTool(server, "get"), TeamContext()));
        Assert.False(policy.IsToolExposed(CreateMcpTool(server, "store"), TeamContext()));
    }

    [Fact]
    public void ServerNotInGrants_AllToolsExposed()
    {
        var config = CreateConfigWithTeamServer("memorizer", "github");
        config.AudienceProfiles.Team.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["memorizer"] = ["search_memories"]
        };
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));

        // github has no entry in grants → all tools pass
        Assert.True(policy.IsToolExposed(CreateMcpTool("github", "create_issue"), TeamContext()));
    }

    [Fact]
    public void ServerBlocked_ToolBlockedRegardlessOfGrants()
    {
        var config = CreateConfigWithTeamServer("memorizer");
        // memorizer is allowed for Team, but github is NOT
        config.AudienceProfiles.Team.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["github"] = ["create_issue"]
        };
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));

        // github server is not in AllowedMcpServers → blocked at server level
        Assert.False(policy.IsToolExposed(CreateMcpTool("github", "create_issue"), TeamContext()));
    }

    [Fact]
    public void DifferentAudiences_SeeDifferentTools()
    {
        var config = new ToolConfig { ShellMode = ShellExecutionMode.HostAllowed };
        config.AudienceProfiles.Team.AllowedMcpServers.Add("memorizer");
        config.AudienceProfiles.Team.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["memorizer"] = ["search_memories", "get"]
        };
        // Personal has McpServersMode=All by default, no grants → sees everything
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));

        var storeTool = CreateMcpTool("memorizer", "store");

        // Team can't see store
        Assert.False(policy.IsToolExposed(storeTool, TeamContext()));
        // Personal can see store (no grants = all tools)
        Assert.True(policy.IsToolExposed(storeTool, PersonalContext()));
    }

    // ── AuthorizeInvocation deny reason ──

    [Fact]
    public void AuthorizeInvocation_DeniesWithCorrectReason_WhenToolNotGranted()
    {
        var config = CreateConfigWithTeamServer("memorizer");
        config.AudienceProfiles.Team.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["memorizer"] = ["search_memories"]
        };
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));

        var decision = policy.AuthorizeInvocation(
            CreateMcpTool("memorizer", "store"),
            CreateExecutionContext(TrustAudience.Team));

        Assert.IsType<AuthorizationDecision.Denied>(decision);
        Assert.Equal("mcp_tool_not_allowed_for_audience_profile", decision.DenyReason);
    }

    [Fact]
    public void AuthorizeInvocation_AllowsGrantedTool()
    {
        var config = CreateConfigWithTeamServer("memorizer");
        config.AudienceProfiles.Team.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["memorizer"] = ["search_memories"]
        };
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));

        var decision = policy.AuthorizeInvocation(
            CreateMcpTool("memorizer", "search_memories"),
            CreateExecutionContext(TrustAudience.Team));

        Assert.IsType<AuthorizationDecision.Allowed>(decision);
    }

    [Fact]
    public void AuthorizeInvocation_ServerDeny_TakesPrecedenceOverToolDeny()
    {
        var config = new ToolConfig { ShellMode = ShellExecutionMode.HostAllowed };
        // Team has no AllowedMcpServers → server-level deny
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));

        var decision = policy.AuthorizeInvocation(
            CreateMcpTool("memorizer", "search_memories"),
            CreateExecutionContext(TrustAudience.Team));

        Assert.IsType<AuthorizationDecision.Denied>(decision);
        Assert.Equal("mcp_server_not_allowed_for_audience_profile", decision.DenyReason);
    }

    // ── search_tools filtering ──

    [Fact]
    public async Task SearchTools_ExcludesToolsBlockedByGrants()
    {
        var registry = new ToolRegistry();
        registry.Register(CreateMcpTool("memorizer", "search_memories", "Find stored memories"));
        registry.Register(CreateMcpTool("memorizer", "store", "Store a value"));
        registry.Register(CreateMcpTool("memorizer", "delete", "Delete a memory"));

        var config = CreateConfigWithTeamServer("memorizer");
        config.AudienceProfiles.Team.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["memorizer"] = ["search_memories"]
        };

        var tool = new SearchToolsTool(
            registry,
            new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([])));

        var result = await tool.ExecuteAsync(
            ToolInput.Create("Query", "memor"),
            CreateExecutionContext(TrustAudience.Team),
            CancellationToken.None);

        Assert.Contains("search_memories", result);
        Assert.DoesNotContain("memorizer__store", result);
        Assert.DoesNotContain("memorizer__delete", result);
    }

    [Fact]
    public async Task Hidden_tools_do_not_consume_the_visible_search_result_cap()
    {
        var registry = new ToolRegistry();
        for (var i = 0; i < 12; i++)
            registry.Register(CreateMcpTool("memorizer", $"archive_hidden_{i}", "Archive records"));
        registry.Register(CreateMcpTool("memorizer", "archive_visible", "Archive records"));

        var config = CreateConfigWithTeamServer("memorizer");
        config.AudienceProfiles.Team.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["memorizer"] = ["archive_visible"]
        };
        var tool = new SearchToolsTool(
            registry,
            new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([])));

        var result = await tool.ExecuteAsync(
            ToolInput.Create("Query", "archive"),
            CreateExecutionContext(TrustAudience.Team),
            CancellationToken.None);

        Assert.Contains("memorizer__archive_visible", result);
        Assert.DoesNotContain("archive_hidden", result);
    }

    [Fact]
    public async Task Server_catalog_counts_only_tools_visible_to_the_current_audience()
    {
        var registry = new ToolRegistry();
        registry.Register(CreateMcpTool("memorizer", "search_memories", "Find stored memories"));
        registry.Register(CreateMcpTool("memorizer", "store", "Store a value"));
        registry.Register(CreateMcpTool("memorizer", "delete", "Delete a memory"));

        var config = CreateConfigWithTeamServer("memorizer");
        config.AudienceProfiles.Team.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["memorizer"] = ["search_memories"]
        };
        var tool = new SearchToolsTool(
            registry,
            new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([])));

        var result = await tool.ExecuteAsync(
            ToolInput.Create("Query", "servers"),
            CreateExecutionContext(TrustAudience.Team),
            CancellationToken.None);

        Assert.Contains("memorizer (1 tools)", result);
        Assert.DoesNotContain("memorizer (3 tools)", result);
    }

    // ── FilterExposedTools (session hot path) ──

    [Fact]
    public void FilterExposedTools_RemovesToolsBlockedByGrants()
    {
        var registry = new ToolRegistry();
        var granted = CreateMcpTool("memorizer", "search_memories");
        var blocked = CreateMcpTool("memorizer", "store");
        registry.Register(granted);
        registry.Register(blocked);

        var config = CreateConfigWithTeamServer("memorizer");
        config.AudienceProfiles.Team.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["memorizer"] = ["search_memories"]
        };
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));

        var trustContext = new EffectiveTrustContext(
            DeploymentPosture.Personal,
            TrustAudience.Team,
            TrustAudience.Team,
            TrustAudience.Team,
            TrustBoundary.TrustedInstance,
            PrincipalClassification.TrustedInternal,
            TransportAuthenticity.Verified,
            PayloadTaint.Trusted,
            null, null, false, false, null);

        var aiTools = new[] { granted.ToAITool(), blocked.ToAITool() };
        var filtered = policy.FilterExposedTools(aiTools, registry, trustContext);

        Assert.Single(filtered);
        // FilterExposedTools surfaces the AIFunction wrapper that goes to the LLM,
        // which uses the Anthropic-safe sanitized alias (server__tool).
        Assert.Equal("memorizer__search_memories", ((AIFunction)filtered[0]).Name);
    }

    // ── load_tool denial ──

    [Fact]
    public async Task LoadTool_HiddenAndMissingToolsHaveTheSameResult()
    {
        var registry = new ToolRegistry();
        registry.Register(CreateMcpTool("memorizer", "search_memories"));
        registry.Register(CreateMcpTool("memorizer", "store"));

        var config = CreateConfigWithTeamServer("memorizer");
        config.AudienceProfiles.Team.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["memorizer"] = ["search_memories"]
        };
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));
        var tool = new LoadToolTool(registry, policy);

        var hiddenResult = await tool.ExecuteAsync(
            ToolInput.Create("Name", "memorizer/store"),
            CreateExecutionContext(TrustAudience.Team),
            CancellationToken.None);

        var missingRegistry = new ToolRegistry();
        missingRegistry.Register(CreateMcpTool("memorizer", "search_memories"));
        var missingTool = new LoadToolTool(missingRegistry, policy);
        var missingResult = await missingTool.ExecuteAsync(
            ToolInput.Create("Name", "memorizer/store"),
            CreateExecutionContext(TrustAudience.Team),
            CancellationToken.None);

        Assert.Equal(missingResult, hiddenResult);
        Assert.DoesNotContain("not available", hiddenResult, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LoadTool_AllowsGrantedTool()
    {
        var registry = new ToolRegistry();
        registry.Register(CreateMcpTool("memorizer", "search_memories"));

        var config = CreateConfigWithTeamServer("memorizer");
        config.AudienceProfiles.Team.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["memorizer"] = ["search_memories"]
        };
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));
        var tool = new LoadToolTool(registry, policy);

        var result = await tool.ExecuteAsync(
            ToolInput.Create("Name", "memorizer/search_memories"),
            CreateExecutionContext(TrustAudience.Team),
            CancellationToken.None);

        // load_tool now returns the LLM-facing alias so the model can
        // call the tool back using the same form Anthropic surfaces in
        // its tool definitions.
        Assert.Equal("memorizer__search_memories", result);
    }

    [Fact]
    public async Task Loading_deferred_tool_does_not_bypass_invocation_approval()
    {
        var registry = new ToolRegistry();
        var deferredTool = CreateMcpTool("memorizer", "store");
        registry.Register(deferredTool);

        var config = new ToolConfig { ShellMode = ShellExecutionMode.HostAllowed };
        config.AudienceProfiles.Personal.ApprovalPolicy = new ToolApprovalConfig
        {
            ToolOverrides = new Dictionary<string, ToolApprovalMode>(StringComparer.Ordinal)
            {
                ["memorizer/store"] = ToolApprovalMode.Approval
            }
        };
        var policy = new ToolAccessPolicy(new NetclawPaths(),
            config,
            Defaults,
            new ShellCommandPolicy(),
            new ToolPathPolicy([]));

        var loadedName = await new LoadToolTool(registry, policy).ExecuteAsync(
            ToolInput.Create("Name", "memorizer/store"),
            CreateExecutionContext(TrustAudience.Personal),
            CancellationToken.None);
        var decision = policy.AuthorizeInvocation(
            deferredTool,
            CreateExecutionContext(TrustAudience.Personal));

        Assert.Equal("memorizer__store", loadedName);
        Assert.True(decision.NeedsApproval);
    }

    [Fact]
    public void LoadTool_without_policy_is_rejected()
    {
        var registry = new ToolRegistry();
        registry.Register(CreateMcpTool("memorizer", "search_memories"));

        Assert.Throws<ArgumentNullException>(() => new LoadToolTool(registry, null!));
    }

    // ── Public audience ──

    [Fact]
    public void PublicAudience_WithGrants_OnlyExposesGrantedTools()
    {
        var config = new ToolConfig { ShellMode = ShellExecutionMode.HostAllowed };
        config.AudienceProfiles.Public.AllowedMcpServers.Add("memorizer");
        config.AudienceProfiles.Public.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["memorizer"] = ["search_memories"]
        };
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));

        Assert.True(policy.IsToolExposed(
            CreateMcpTool("memorizer", "search_memories"),
            TrustAudience.Public));
        Assert.False(policy.IsToolExposed(
            CreateMcpTool("memorizer", "store"),
            TrustAudience.Public));
    }

    // ── Multiple servers with independent grants ──

    [Fact]
    public void MultipleServers_GrantsAreIndependent()
    {
        var config = CreateConfigWithTeamServer("memorizer", "github");
        config.AudienceProfiles.Team.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["memorizer"] = ["search_memories"],
            ["github"] = ["create_issue", "list_issues"]
        };
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));

        // memorizer grants don't affect github
        Assert.True(policy.IsToolExposed(CreateMcpTool("github", "create_issue"), TeamContext()));
        Assert.True(policy.IsToolExposed(CreateMcpTool("github", "list_issues"), TeamContext()));
        Assert.False(policy.IsToolExposed(CreateMcpTool("github", "delete_repo"), TeamContext()));

        // github grants don't affect memorizer
        Assert.True(policy.IsToolExposed(CreateMcpTool("memorizer", "search_memories"), TeamContext()));
        Assert.False(policy.IsToolExposed(CreateMcpTool("memorizer", "store"), TeamContext()));
    }

    // ── Config deserialization round-trip ──

    [Fact]
    public void McpServerToolGrants_DeserializesFromJson()
    {
        var json = """
        {
            "ShellMode": "HostAllowed",
            "AudienceProfiles": {
                "Team": {
                    "McpServersMode": "Allowlist",
                    "AllowedMcpServers": ["memorizer"],
                    "McpServerToolGrants": {
                        "memorizer": ["search_memories", "get"]
                    }
                }
            }
        }
        """;

        var config = System.Text.Json.JsonSerializer.Deserialize<ToolConfig>(json,
            new System.Text.Json.JsonSerializerOptions
            {
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            });

        Assert.NotNull(config);
        Assert.NotNull(config.AudienceProfiles.Team.McpServerToolGrants);
        Assert.True(config.AudienceProfiles.Team.McpServerToolGrants.ContainsKey("memorizer"));
        Assert.Equal(["search_memories", "get"], config.AudienceProfiles.Team.McpServerToolGrants["memorizer"]);

        // Verify it actually enforces correctly when wired through the policy
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));
        Assert.True(policy.IsToolExposed(CreateMcpTool("memorizer", "search_memories"), TeamContext()));
        Assert.False(policy.IsToolExposed(CreateMcpTool("memorizer", "store"), TeamContext()));
    }

    [Theory]
    [InlineData(ToolApprovalMode.Auto, false)]
    [InlineData(ToolApprovalMode.Approval, true)]
    public void AllMcpServersMode_NewTool_InheritsServerDefault(
        ToolApprovalMode serverDefault,
        bool needsApproval)
    {
        var config = new ToolConfig { ShellMode = ShellExecutionMode.HostAllowed };
        config.AudienceProfiles.Personal.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["dropbox"] = ["copy"]
        };
        config.AudienceProfiles.Personal.ApprovalPolicy = new ToolApprovalConfig
        {
            McpServerDefaults = new Dictionary<string, ToolApprovalMode>(StringComparer.Ordinal)
            {
                ["dropbox"] = serverDefault
            }
        };
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));
        var newTool = CreateMcpTool("dropbox", "get_upload_url");

        Assert.True(policy.IsToolExposed(newTool, PersonalContext()));
        Assert.Equal(
            needsApproval,
            policy.AuthorizeInvocation(newTool, CreateExecutionContext(TrustAudience.Personal)).NeedsApproval);
    }

    [Fact]
    public void FilterExposedTools_HidesDenyOverrideAndKeepsNewTool()
    {
        var registry = new ToolRegistry();
        var deniedTool = CreateMcpTool("dropbox", "delete");
        var newTool = CreateMcpTool("dropbox", "get_upload_url");
        registry.Register(deniedTool);
        registry.Register(newTool);

        var config = new ToolConfig { ShellMode = ShellExecutionMode.HostAllowed };
        config.AudienceProfiles.Personal.McpServerToolGrants = new Dictionary<string, List<string>>
        {
            ["dropbox"] = ["delete"]
        };
        config.AudienceProfiles.Personal.ApprovalPolicy = new ToolApprovalConfig
        {
            ToolOverrides = new Dictionary<string, ToolApprovalMode>(StringComparer.Ordinal)
            {
                ["dropbox/delete"] = ToolApprovalMode.Deny
            }
        };
        var policy = new ToolAccessPolicy(new NetclawPaths(), config, Defaults, new ShellCommandPolicy(), new ToolPathPolicy([]));

        var filtered = policy.FilterExposedTools(
            [deniedTool.ToAITool(), newTool.ToAITool()],
            registry,
            PersonalTrustContext());

        var exposed = Assert.Single(filtered);
        Assert.Equal("dropbox__get_upload_url", ((AIFunction)exposed).Name);
    }

    // ── Helpers ──

    private static EffectiveTrustContext PersonalTrustContext() => new(
        DeploymentPosture.Personal,
        TrustAudience.Personal,
        TrustAudience.Personal,
        TrustAudience.Personal,
        TrustBoundary.TrustedInstance,
        PrincipalClassification.TrustedInternal,
        TransportAuthenticity.Verified,
        PayloadTaint.Trusted,
        null, null, false, false, null);

    private static McpToolAdapter CreateMcpTool(string serverName, string toolName, string? description = null)
    {
        var func = AIFunctionFactory.Create(() => "result", toolName, description ?? toolName);
        return new McpToolAdapter(func, serverName, toolName);
    }

    private static ToolConfig CreateConfigWithTeamServer(params string[] servers)
    {
        var config = new ToolConfig { ShellMode = ShellExecutionMode.HostAllowed };
        foreach (var server in servers)
            config.AudienceProfiles.Team.AllowedMcpServers.Add(server);
        return config;
    }

    private static ToolExecutionContext CreateExecutionContext(TrustAudience audience)
    {
        return TestToolExecutionContext.CreateBound("slack/thread-1", null, new TestToolExecutionContextOptions
        {
            Audience = audience,
            Boundary = TrustBoundary.TrustedInstance,
            ChannelType = "slack"
        });
    }

    private static ToolInvocationContext TeamContext() => CreateExecutionContext(TrustAudience.Team).Invocation;
    private static ToolInvocationContext PersonalContext() => CreateExecutionContext(TrustAudience.Personal).Invocation;
}

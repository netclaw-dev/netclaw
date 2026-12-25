// -----------------------------------------------------------------------
// <copyright file="SubAgentSpawnerTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Actor;
using Akka.Hosting;
using Akka.Hosting.TestKit;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Netclaw.Actors.Authorization.Consent;
using Netclaw.Actors.Channels;
using Netclaw.Actors.SubAgents;
using Netclaw.Actors.Sessions;
using Netclaw.Actors.Tests.Memory;
using Netclaw.Actors.Tools;
using Netclaw.Configuration;
using Netclaw.Security;
using Netclaw.Tests.Utilities;
using Netclaw.Tools;
using Xunit;
using static Netclaw.Actors.SubAgents.SubAgentProtocol;

namespace Netclaw.Actors.Tests.SubAgents;

public sealed class SubAgentSpawnerTests : TestKit, IAsyncDisposable
{
    private readonly TestSessionTempDirectory _parentSessionDir =
        TestSessionTempDirectory.Create("netclaw-spawner-session-");
    private readonly TestSessionTempDirectory _testProjectDir =
        TestSessionTempDirectory.Create("netclaw-spawner-project-");

    public SubAgentSpawnerTests(ITestOutputHelper output) : base(output: output) { }

    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
    {
        // No hosting or persistence needed; the probe stands in for the child actor.
    }

    // TestKit stops the actor system only after AfterAllAsync returns, and it fails
    // the test when AfterAllAsync takes more than 5 seconds. Delete the directories
    // after TestKit has disposed, and not in AfterAllAsync.
    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        try
        {
            await base.DisposeAsync();
        }
        finally
        {
            await _parentSessionDir.DisposeAsync();
            await _testProjectDir.DisposeAsync();
        }
    }

    [Fact]
    public async Task Spawn_async_propagates_parent_resolved_cwd_on_run_message()
    {
        var environment = ShellExecutionEnvironment.CreatePowerShell(
            @"C:\Program Files\PowerShell\7\pwsh.exe",
            ShellSyntaxTree.PwshDialect.PowerShell7);
        var toolRegistry = new ToolRegistry();
        toolRegistry.Register(new FakeNetclawTool("inspect_context", "ok"));
        toolRegistry.Register(new FakeNetclawTool(FileReadTool.ToolName, "ok"));

        var spawner = new SubAgentSpawner(
            new SingleClientProvider(new FakeChatClient()),
            toolRegistry,
            new ToolAccessPolicy(new NetclawPaths(),
                new ToolConfig(),
                new EffectivePolicyDefaults(
                    DeploymentPosture.Personal,
                    TrustAudience.Personal,
                    ShellExecutionMode.HostAllowed,
                    UsedStrictFallback: false),
                new ShellCommandPolicy(environment),
                new ToolPathPolicy(environment, [])),
            approvalService: null,
            new StaticSystemPromptProvider("You are a summarizer."),
            new WorkingContextSnapshotProvider(
                new GitWorkingContextInspector(TimeProvider.System),
                NullLogger<WorkingContextSnapshotProvider>.Instance,
                environment),
            NullLogger<SubAgentSpawner>.Instance, new SessionConfig());

        var context = TestToolExecutionContext.CreateBound("console/subagent-parent", _parentSessionDir.Path, new TestToolExecutionContextOptions
        {
            Audience = TrustAudience.Personal,
            ProjectDirectory = _testProjectDir.Path,
            SpawnChildActor = AcceptStart,
        });

        var profile = new SubAgentProfile
        {
            Name = "summarizer",
            Description = "Summarize content",
            SystemPrompt = "You are a summarizer.",
            ToolNames = ["inspect_context"],
            Visibility = SubAgentVisibility.UserFacing
        };

        var run = (await StartAsync(spawner, profile, "Summarize the repo.", context.Invocation)).Execution;
        var bound = Assert.IsType<ToolSessionScope.Bound>(run.Scope.Authority.Session);
        Assert.Equal(_parentSessionDir.Path, bound.SessionDirectory);
        Assert.Equal(_testProjectDir.Path, run.Scope.Authority.ProjectDirectory);
        Assert.Equal(_testProjectDir.Path, run.Scope.Authority.InheritedCwd);
        Assert.Same(environment, run.Scope.InitialWorkingSnapshot.ShellEnvironment);
    }

    [Theory]
    [InlineData(ChannelType.Headless)]
    [InlineData(ChannelType.Reminder)]
    [InlineData(ChannelType.Webhook)]
    public async Task Spawn_async_does_not_bridge_approval_for_non_interactive_parent(ChannelType channelType)
    {
        var spawner = CreateSpawner();
        var context = TestToolExecutionContext.CreateBound(
            "automation/subagent-parent",
            Path.GetTempPath(),
            new TestToolExecutionContextOptions
            {
                Audience = TrustAudience.Personal,
                ChannelType = channelType.ToWireValue(),
                InteractiveApproval = new InteractiveApprovalCapability.Unavailable(),
                SpawnChildActor = AcceptStart
            });

        var run = (await StartAsync(spawner, CreateProfile(), "Inspect the system.", context.Invocation)).Execution;
        Assert.IsType<InteractiveApprovalCapability.Unavailable>(run.Scope.Authority.InteractiveApproval);
    }

    [Fact]
    public async Task Spawn_async_preserves_approval_bridge_for_interactive_parent()
    {
        var approvalBridge = new ConsentCapableBridge();
        var spawner = CreateSpawner();
        var context = TestToolExecutionContext.CreateBound(
            "interactive/subagent-parent",
            Path.GetTempPath(),
            new TestToolExecutionContextOptions
            {
                Audience = TrustAudience.Personal,
                ChannelType = ChannelType.Tui.ToWireValue(),
                InteractiveApproval = new InteractiveApprovalCapability.Available(approvalBridge),
                SpawnChildActor = AcceptStart
            });

        var run = (await StartAsync(spawner, CreateProfile(), "Inspect the system.", context.Invocation)).Execution;
        var available = Assert.IsType<InteractiveApprovalCapability.Available>(
            run.Scope.Authority.InteractiveApproval);
        Assert.Same(approvalBridge, available.Bridge);
    }

    [Fact]
    public async Task Spawn_async_ignores_definition_tool_metadata_for_runtime_tool_resolution()
    {
        var toolRegistry = new ToolRegistry();
        toolRegistry.Register(new FakeNetclawTool("inspect_context", "ok"));
        toolRegistry.Register(new FakeNetclawTool(FileReadTool.ToolName, "ok"));

        var spawner = new SubAgentSpawner(
            new SingleClientProvider(new FakeChatClient()),
            toolRegistry,
            new ToolAccessPolicy(new NetclawPaths(),
                new ToolConfig(),
                new EffectivePolicyDefaults(
                    DeploymentPosture.Personal,
                    TrustAudience.Personal,
                    ShellExecutionMode.HostAllowed,
                    UsedStrictFallback: false),
                new ShellCommandPolicy(),
                new ToolPathPolicy([])),
            approvalService: null,
            new StaticSystemPromptProvider("You are a summarizer."),
            new WorkingContextSnapshotProvider(
                new GitWorkingContextInspector(TimeProvider.System),
                NullLogger<WorkingContextSnapshotProvider>.Instance),
            NullLogger<SubAgentSpawner>.Instance, new SessionConfig());

        var context = TestToolExecutionContext.CreateBound("console/subagent-parent", _parentSessionDir.Path, new TestToolExecutionContextOptions
        {
            Audience = TrustAudience.Personal,
            SpawnChildActor = AcceptStart,
        });

        var profile = new SubAgentProfile
        {
            Name = "summarizer",
            Description = "Summarize content",
            SystemPrompt = "You are a summarizer.",
            ToolNames = ["not_registered"],
            Visibility = SubAgentVisibility.UserFacing
        };

        var prepared = await StartAsync(spawner, profile, "Summarize the repo.", context.Invocation);

        // The registered tools are inspect_context and file_read. The profile names neither.
        Assert.Equal(2, prepared.ToolCount);
    }

    [Fact]
    public async Task Spawn_async_returns_only_unconfirmed_git_changes_as_observed()
    {
        await using var spawnerContextDir = TestSessionTempDirectory.Create("netclaw-spawner-");
        var projectDirectory = spawnerContextDir.Path;
        var confirmedPath = Path.GetFullPath(Path.Join(projectDirectory, "src", "Confirmed.cs"));
        var observedPath = Path.GetFullPath(Path.Join(projectDirectory, "src", "Observed.cs"));
        var initialSnapshot = new WorkingContextSnapshot
        {
            WorkingContext = WorkingContext.Empty.WithProjectDirectory(projectDirectory),
            Git = new GitWorkingContextInspection.Available(GitSnapshot(projectDirectory))
        };
        var snapshots = new Queue<WorkingContextSnapshot>(
        [
            new WorkingContextSnapshot
            {
                WorkingContext = WorkingContext.Empty.WithProjectDirectory(projectDirectory),
                Git = new GitWorkingContextInspection.Available(
                    GitSnapshot(projectDirectory, "src/Confirmed.cs", "src/Observed.cs"))
            }
        ]);
        var spawner = CreateSpawner(new SequenceWorkingContextSnapshotProvider(snapshots));
        var childResult = SuccessfulResult() with
        {
            Completion = new ChildRunCompletion.Completed(new WorkingContextDelta
            {
                ProjectDirectory = projectDirectory,
                ConfirmedChangedFiles = [confirmedPath]
            })
        };

        var result = await spawner.EnrichWorkingContextResultAsync(
            childResult, initialSnapshot, TrustAudience.Personal, TestContext.Current.CancellationToken);

        Assert.Equal([confirmedPath], result.WorkingContext!.ConfirmedChangedFiles);
        Assert.Equal([observedPath], result.WorkingContext.ObservedChangedFiles);
    }

    [Fact]
    public async Task Spawned_sub_agent_bills_its_llm_calls_to_session_metrics()
    {
        // Full-wiring regression guard for #1597: a sub-agent spawned through the real
        // SubAgentSpawner must record its LLM-call tokens to the ISessionMetrics handed
        // to the spawner. Unlike the actor-level tests, this exercises the
        // spawner -> CreateProps -> actor pass-through, so dropping the metrics argument
        // anywhere along that chain fails here. The test materializes
        // the spawner-built Props into a real SubAgentActor (a probe stand-in would
        // bypass CreateProps entirely and hide a broken pass-through).
        var toolRegistry = new ToolRegistry();
        toolRegistry.Register(new FakeNetclawTool("inspect_context", "ok"));
        toolRegistry.Register(new FakeNetclawTool(FileReadTool.ToolName, "ok"));

        var metrics = new RecordingSessionMetrics();
        var chatClient = new FakeChatClient
        {
            UsageOverride = new UsageDetails { InputTokenCount = 175, OutputTokenCount = 60 }
        };

        var spawner = new SubAgentSpawner(
            new SingleClientProvider(chatClient),
            toolRegistry,
            new ToolAccessPolicy(new NetclawPaths(),
                new ToolConfig(),
                new EffectivePolicyDefaults(
                    DeploymentPosture.Personal,
                    TrustAudience.Personal,
                    ShellExecutionMode.HostAllowed,
                    UsedStrictFallback: false),
                new ShellCommandPolicy(),
                new ToolPathPolicy([])),
            approvalService: null,
            new StaticSystemPromptProvider("You are a summarizer."),
            new WorkingContextSnapshotProvider(
                new GitWorkingContextInspector(TimeProvider.System),
                NullLogger<WorkingContextSnapshotProvider>.Instance),
            NullLogger<SubAgentSpawner>.Instance,
            sessionMetrics: metrics, sessionConfig: new SessionConfig());

        var context = TestToolExecutionContext.CreateBound("console/subagent-parent", _parentSessionDir.Path, new TestToolExecutionContextOptions
        {
            Audience = TrustAudience.Personal,
            SpawnChildActor = AcceptStart,
        });

        var profile = new SubAgentProfile
        {
            Name = "summarizer",
            Description = "Summarize content",
            SystemPrompt = "You are a summarizer.",
            ToolNames = ["inspect_context"],
            Visibility = SubAgentVisibility.UserFacing
        };

        var prepared = await StartAsync(spawner, profile, "Summarize the repo.", context.Invocation);
        var parent = CreateTestProbe("metrics-parent");
        Sys.ActorOf(prepared.Props, prepared.ActorName).Tell(prepared.Execution, parent.Ref);
        var result = await parent.ExpectMsgAsync<SubAgentResult>(cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Success, $"Expected success but got: {result.Output}");
        // One text-only LLM call → exactly one usage record, carrying the fake's tokens.
        var call = Assert.Single(metrics.TokenUsageCalls);
        Assert.Equal((175L, 60L), call);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuthorityRegression_Child_spawner_retains_team_file_authority(bool legacy)
    {
        using var directory = new DisposableTempDir();
        var paths = new NetclawPaths(directory.Path);
        paths.EnsureDirectoriesExist();
        var parentRoot = Path.Combine(paths.SessionsDirectory, "parent");
        var storage = legacy
            ? SessionStoragePaths.CreateLegacy(parentRoot, paths.SessionLogsDirectory, "parent", ManagedTemporaryLayout.InsideSessionStorage.Instance)
            : SessionStoragePaths.CreateVersion2(new SessionStorageEnvelopeRoot(parentRoot), ManagedTemporaryLayout.InsideSessionStorage.Instance);
        Directory.CreateDirectory(storage.SessionDirectory.Value);
        Directory.CreateDirectory(Path.GetDirectoryName(storage.LogPath.Value)!);
        await File.WriteAllTextAsync(storage.LogPath.Value, "parent-marker", TestContext.Current.CancellationToken);
        var sibling = Path.Combine(paths.SessionsDirectory, "foreign", "hidden.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(sibling)!);
        await File.WriteAllTextAsync(sibling, "foreign-marker", TestContext.Current.CancellationToken);
        var config = new ToolConfig();
        var protectedPaths = new ToolPathPolicy([]);
        var pathPolicy = new PathAccessPolicy(config, paths, protectedPaths);
        var read = new FileReadTool(config, pathPolicy);
        var registry = new ToolRegistry();
        registry.Register(read);
        var spawner = new SubAgentSpawner(
            new SingleClientProvider(new FakeChatClient()), registry,
            new ToolAccessPolicy(paths, config,
                new EffectivePolicyDefaults(DeploymentPosture.Personal, TrustAudience.Personal, ShellExecutionMode.HostAllowed, UsedStrictFallback: false),
                new ShellCommandPolicy(), protectedPaths),
            approvalService: null,
            new StaticSystemPromptProvider("Read the supplied file."),
            new WorkingContextSnapshotProvider(new GitWorkingContextInspector(TimeProvider.System), NullLogger<WorkingContextSnapshotProvider>.Instance),
            NullLogger<SubAgentSpawner>.Instance, new SessionConfig());
        var parent = TestToolExecutionContext.CreateBoundWithStorage("slack/parent", storage, new TestToolExecutionContextOptions
        {
            Audience = TrustAudience.Team,
            Boundary = TrustBoundary.Team,
            ChannelType = "slack",
            SpawnChildActor = AcceptStart
        });
        var profile = new SubAgentProfile
        {
            Name = "reader", Description = "Read a file", SystemPrompt = "Read the supplied file.",
            ToolNames = ["file_read"], Visibility = SubAgentVisibility.UserFacing
        };
        var run = (await StartAsync(spawner, profile, "Read the supplied file.", parent.Invocation)).Execution;
        Assert.Equal(parent.Audience, run.Scope.Authority.Audience);
        Assert.Equal(parent.Boundary, run.Scope.Authority.Boundary);
        var childStorage = Assert.IsType<ToolSessionScope.Bound>(run.Scope.Authority.Session).Storage;
        Assert.Equal(storage.SessionDirectory, childStorage.SessionDirectory);
        Assert.Equal(storage.Binding, childStorage.Binding);
        foreach (var (target, allowed) in new[] { (storage.LogPath.Value, !legacy), (sibling, false), (childStorage.LogPath.Value, true) })
        {
            var child = new ToolExecutionContext(run.Scope.Authority, ToolExecutionTimeout.Default);
            var result = await read.ExecuteAsync(ToolInput.Create("Path", target), child, TestContext.Current.CancellationToken);
            Assert.Equal(allowed ? ToolInvocationOutcomeCategory.Success : ToolInvocationOutcomeCategory.AccessDenied, child.Receipt?.Category);
            Assert.DoesNotContain("foreign-marker", result);
        }
        Directory.CreateDirectory(childStorage.ArtifactDirectory.Value);
        var artifact = Path.Combine(childStorage.ArtifactDirectory.Value, "result.txt");
        await File.WriteAllTextAsync(artifact, "child-artifact", TestContext.Current.CancellationToken);
        var resultText = await read.ExecuteAsync(ToolInput.Create("Path", artifact), parent, TestContext.Current.CancellationToken);
        Assert.Contains("child-artifact", resultText);
    }

    [Fact]
    public async Task Spawn_async_gives_child_the_session_wide_no_progress_and_prefill_budgets()
    {
        var run = await SpawnAndCaptureRunAsync(CreateProfile());

        Assert.Equal(new SessionConfig().NoProgressTimeout, run.NoProgressTimeout);
        Assert.Equal(new SessionConfig().PrefillTimeout, run.PrefillTimeout);
    }

    [Fact]
    public async Task Spawn_async_gives_child_the_session_wide_inter_delta_budget_without_timeoutSeconds()
    {
        var run = await SpawnAndCaptureRunAsync(CreateProfile());

        Assert.Equal(new SessionConfig().FirstTokenTimeout, run.Timeout);
    }

    [Fact]
    public async Task Spawn_async_ignores_obsolete_timeoutSeconds_for_child_inter_delta_budget()
    {
        var profile = FileSubAgentDefinitionLoader.TryParseDefinition("agents/obsolete-timeout.md", """
            ---
            name: inspector
            description: Inspect the system
            tools: [inspect_context]
            timeoutSeconds: 900
            ---

            You are an inspector.
            """, NullLogger<FileSubAgentDefinitionLoader>.Instance);
        Assert.NotNull(profile);

        var run = await SpawnAndCaptureRunAsync(profile);

        Assert.Equal(new SessionConfig().FirstTokenTimeout, run.Timeout);
    }

    [Fact]
    public async Task Spawn_async_uses_non_default_session_inter_delta_budget_and_ignores_timeoutSeconds()
    {
        var profile = FileSubAgentDefinitionLoader.TryParseDefinition("agents/session-budget.md", """
            ---
            name: inspector
            description: Inspect the system
            tools: [inspect_context]
            timeoutSeconds: 900
            ---

            You are an inspector.
            """, NullLogger<FileSubAgentDefinitionLoader>.Instance);
        Assert.NotNull(profile);
        var sessionConfig = new SessionConfig { FirstTokenTimeout = TimeSpan.FromSeconds(37) };

        var run = await SpawnAndCaptureRunAsync(
            CreateSpawner(new WorkingContextSnapshotProvider(
                new GitWorkingContextInspector(TimeProvider.System),
                NullLogger<WorkingContextSnapshotProvider>.Instance), sessionConfig),
            profile);

        Assert.Equal(TimeSpan.FromSeconds(37), run.Timeout);
    }

    private async Task<RunSubAgent> SpawnAndCaptureRunAsync(SubAgentProfile profile)
        => await SpawnAndCaptureRunAsync(CreateSpawner(), profile);

    private async Task<RunSubAgent> SpawnAndCaptureRunAsync(SubAgentSpawner spawner, SubAgentProfile profile)
    {
        var context = TestToolExecutionContext.CreateBound("console/subagent-parent", _parentSessionDir.Path, new TestToolExecutionContextOptions
        {
            Audience = TrustAudience.Personal,
            ProjectDirectory = _testProjectDir.Path,
            SpawnChildActor = AcceptStart,
        });

        var prepared = await StartAsync(spawner, profile, "Inspect the system.", context.Invocation);
        return prepared.Execution;
    }

    // Plays the session owner: it accepts the start and keeps the prepared child for the assertions.
    private PreparedChildStart? _accepted;

    private Task<object> AcceptStart(object request, string actorName, CancellationToken cancellationToken)
    {
        _accepted = Assert.IsType<PreparedChildStart>(request);
        return Task.FromResult<object>(new ChildRunAcceptance(_accepted.RunId, _accepted.Execution.Scope.ScopeId));
    }

    private async Task<PreparedChildStart> StartAsync(
        SubAgentSpawner spawner, SubAgentProfile profile, string task, ToolInvocationContext context)
    {
        await spawner.StartRunAsync(profile, task, runtimeContext: null, context,
            TestContext.Current.CancellationToken, systemPromptOverlay: null);
        return Assert.IsType<PreparedChildStart>(_accepted);
    }

    private static SubAgentSpawner CreateSpawner()
        => CreateSpawner(new WorkingContextSnapshotProvider(
            new GitWorkingContextInspector(TimeProvider.System),
            NullLogger<WorkingContextSnapshotProvider>.Instance));

    private static SubAgentSpawner CreateSpawner(IWorkingContextSnapshotProvider workingContextSnapshots)
        => CreateSpawner(workingContextSnapshots, new SessionConfig());

    private static SubAgentSpawner CreateSpawner(IWorkingContextSnapshotProvider workingContextSnapshots, SessionConfig sessionConfig)
    {
        var toolRegistry = new ToolRegistry();
        toolRegistry.Register(new FakeNetclawTool("inspect_context", "ok"));
        toolRegistry.Register(new FakeNetclawTool(FileReadTool.ToolName, "ok"));

        return new SubAgentSpawner(
            new SingleClientProvider(new FakeChatClient()),
            toolRegistry,
            new ToolAccessPolicy(new NetclawPaths(),
                new ToolConfig(),
                new EffectivePolicyDefaults(
                    DeploymentPosture.Personal,
                    TrustAudience.Personal,
                    ShellExecutionMode.HostAllowed,
                    UsedStrictFallback: false),
                new ShellCommandPolicy(),
                new ToolPathPolicy([])),
            approvalService: null,
            new StaticSystemPromptProvider("You are an inspector."),
            workingContextSnapshots,
            NullLogger<SubAgentSpawner>.Instance, sessionConfig);
    }

    private static GitWorkingContextSnapshot GitSnapshot(string worktree, params string[] changedFiles) => new()
    {
        Worktree = worktree,
        CommonDirectory = Path.Join(worktree, ".git"),
        ChangedFiles = [.. changedFiles]
    };

    private static SubAgentProfile CreateProfile() => new()
    {
        Name = "inspector",
        Description = "Inspect the system",
        SystemPrompt = "You are an inspector.",
        ToolNames = ["inspect_context"],
        Visibility = SubAgentVisibility.UserFacing
    };

    private static SubAgentResult SuccessfulResult() => new()
    {
        Completion = new ChildRunCompletion.Completed(WorkingContextDelta.Empty),
        Output = "ok",
        AgentName = new AgentName("inspector")
    };

    private sealed class SequenceWorkingContextSnapshotProvider(Queue<WorkingContextSnapshot> snapshots)
        : IWorkingContextSnapshotProvider
    {
        public Task<WorkingContextSnapshot> CreateAsync(
            WorkingContext context,
            TrustAudience audience,
            CancellationToken cancellationToken)
            => Task.FromResult(snapshots.Dequeue());
    }

}

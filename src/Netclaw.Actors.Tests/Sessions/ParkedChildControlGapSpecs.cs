// -----------------------------------------------------------------------
// <copyright file="ParkedChildControlGapSpecs.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.RegularExpressions;
using Akka.Actor;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Netclaw.Actors.Channels;
using Netclaw.Actors.Jobs;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Sessions;
using Netclaw.Actors.SubAgents;
using Netclaw.Actors.Tests.Channels;
using Netclaw.Actors.Tests.Channels.TestHelpers;
using Netclaw.Channels;
using Netclaw.Channels.Slack;
using Netclaw.Configuration;
using Netclaw.Security;
using Netclaw.Tools;
using SlackNet.Blocks;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Tests.Sessions;

/// <summary>
/// The control gaps of a child run that waits for consent and that a background job turn started. The specs reproduce
/// an incident of 27 December 2026: two such runs waited, no person could cancel them, and spawn_agent was paused.
/// Each spec asserts the CURRENT behavior. A spec name that states a limit ("cannot", "waits") documents a defect, and
/// not a wanted rule. A repair changes that spec.
/// </summary>
public sealed class ParkedChildControlGapSpecs(ITestOutputHelper output) : ChildParkTestBase(output)
{
    private const string NotAvailable = "This child run is not available to the requester.";
    private const string Paused = "spawn_agent is paused";
    private const string ControlPrefix = "control:";
    private const string SlackPerson = "U-USER";
    private static readonly SlackChannelId SlackChannel = new("C-TEST");
    private static readonly SlackThreadTs SlackThread = new("1000.1");
    private static readonly Regex RunInNotice = new(@"\brun=(\S+)", RegexOptions.Compiled);

    /// <summary>
    /// DEFECT. A background job turn started the run. The run waits for consent. A person of the same session, audience,
    /// boundary, and channel asks for the status and the cancel. The session refuses both, and it refuses spawn_agent
    /// also. The refusal of spawn_agent tells the person to cancel a child, and the person cannot do that.
    /// </summary>
    [Fact]
    public async Task Person_turn_cannot_cancel_a_run_that_a_background_job_turn_started()
    {
        var id = new SessionId("gap/person-cancel");
        var journal = await JournalAsync();
        ScriptParentWithControl();
        var (first, second) = await ParkTwoJobRunsAsync(journal, id);

        await SendAsync(id, $"{ControlPrefix}person:{first.Run.RunId.Value}", AliceSource);
        await SendAsync(id, "spawn:child-a:more-work", AliceSource);
        await SettleNoticesAsync(journal, id);

        Assert.Contains(NotAvailable, ParentToolResult("person-status"), StringComparison.Ordinal);
        Assert.Contains(NotAvailable, ParentToolResult("person-cancel"), StringComparison.Ordinal);
        Assert.Contains(Paused, ParentToolResult("spawn-more-work"), StringComparison.Ordinal);
        Assert.Contains("or to cancel a child", ParentToolResult("spawn-more-work"), StringComparison.Ordinal);
        AssertStillOpen(journal, first, second);
    }

    /// <summary>
    /// DEFECT. The control rule permits a reminder turn and a later background job turn to cancel the run. But the
    /// child consent pause holds all automated input while the run waits. So the turn that has the right to end the wait
    /// does not start until the wait ends. The status question with the authority of the held input proves the right.
    /// </summary>
    [Theory]
    [InlineData("reminder")]
    [InlineData("background-job")]
    public async Task Automated_turn_that_may_cancel_the_run_waits_behind_the_pause_of_that_run(string requester)
    {
        var id = new SessionId($"gap/held-{requester}");
        var journal = await JournalAsync();
        ScriptParentWithControl();
        var (first, second) = await ParkTwoJobRunsAsync(journal, id);
        var text = $"{ControlPrefix}held:{first.Run.RunId.Value}";

        AssertAck(await AskManagerAsync<ISessionResponse>(new SendUserMessage
        {
            SessionId = id, Content = text,
            Source = requester == "reminder" ? Fire("cancel-the-children", FireMs) : JobSource("bg-job:canceller", ChannelType.SignalR)
        }));
        await BarrierAsync(id, first);
        await SettleNoticesAsync(journal, id);

        // The input is in the journal, but no turn takes it and the model never sees it.
        var held = await AwaitInputAdmittedAsync(journal, text);
        Assert.Equal(-1, ConsumedAt(journal, held.InputId));
        Assert.Empty(ParentRequestsWith(text));
        AssertStillOpen(journal, first, second);

        // The same authority can control the run. Only the pause stops it.
        var status = await ControlAsync(id, first, cancel: false, held.TurnContext);
        Assert.Contains("\"state\":\"parked\"", status, StringComparison.Ordinal);

        // After the last request closes, the held turn runs. That is too late to be an escape.
        AssertAck(await AnswerAsync(id, PromptsOf(first.Run.RunId)[0].CallId, Alice));
        AssertAck(await AnswerAsync(id, PromptsOf(second.Run.RunId)[0].CallId, Alice));
        await AwaitAssertAsync(() => Assert.Equal(1, TurnRuns(journal, held.InputId)), Deadline, cancellationToken: Cancellation);
    }

    /// <summary>
    /// A restart keeps the parked runs, the open requests, and the pause. Recovery logs each open request with its full
    /// call ID. DEFECT for a channel that lost the prompt: recovery does not emit a prompt again, so a new subscriber
    /// gets none, and the person still cannot cancel the run.
    /// </summary>
    [Fact]
    public async Task Restart_keeps_the_open_requests_and_the_pause_and_emits_no_prompt_again()
    {
        var id = new SessionId("gap/restart");
        var journal = await JournalAsync();
        ScriptParentWithControl();
        var (first, second) = await ParkTwoJobRunsAsync(journal, id);
        var calls = new[] { PromptsOf(first.Run.RunId)[0].CallId.Value, PromptsOf(second.Run.RunId)[0].CallId.Value };

        await StopAsync(await ResolveSessionAsync(id));
        var promptsBefore = Outputs<ToolInteractionRequest>().Count;
        var log = await RecoveryLogLinesAsync(id, "subagent-approval", () => JoinRecorderAsync(id));
        await SendAsync(id, $"{ControlPrefix}restarted:{first.Run.RunId.Value}", AliceSource);
        await SendAsync(id, "spawn:child-a:after-restart", AliceSource);
        await SettleNoticesAsync(journal, id);

        Assert.All(calls, call => Assert.Contains(log, line => line.Contains(call, StringComparison.Ordinal)));
        Assert.Equal(promptsBefore, Outputs<ToolInteractionRequest>().Count);
        Assert.Contains(NotAvailable, ParentToolResult("restarted-cancel"), StringComparison.Ordinal);
        Assert.Contains(Paused, ParentToolResult("spawn-after-restart"), StringComparison.Ordinal);
        AssertStillOpen(journal, first, second);
    }

    /// <summary>
    /// The one path in which a model can cancel the runs today. A slash command of a person starts a child while the
    /// session is paused. That child asks for consent, so the session admits a new approval notice. The notice turn has
    /// the session rule for control, and it runs during the pause. The model must decide to cancel. The same spec shows
    /// that a cancel leaves a clean session: one terminal record for each run, no open request, no pause, and one result
    /// notice for each run. The durable state was valid. Only the authority to end the runs was missing.
    /// </summary>
    [Fact]
    public async Task Approval_notice_turn_after_a_slash_start_can_cancel_the_runs_and_leaves_the_session_clean()
    {
        var id = new SessionId("gap/notice-escape");
        var journal = await JournalAsync();
        var cancelFromNotice = false;
        ScriptParentWithControl(() => Volatile.Read(ref cancelFromNotice));
        var (first, second) = await ParkTwoJobRunsAsync(journal, id);
        await StopAsync(await ResolveSessionAsync(id));
        await JoinRecorderAsync(id);
        PlanChild("park-slash", [Probe("p3")]);
        Volatile.Write(ref cancelFromNotice, true);

        await SendAsync(id, $"/{RoutedSkill} ask for consent [park-slash]", AliceSource);

        SubAgentRunId[] runs = [];
        await AwaitAssertAsync(() =>
        {
            runs = Accepted(journal, id).Select(accepted => accepted.Run.RunId).ToArray();
            Assert.Equal(3, runs.Length);
            Assert.All(runs, run => Assert.Single(TerminalsOf(journal, run)));
            Assert.All(runs, run => Assert.Single(ResultNoticesOf(journal, run)));
        }, Deadline, cancellationToken: Cancellation);
        await AwaitAssertAsync(() => Assert.All(runs, run => Assert.True(
            ConsumedAt(journal, ResultNoticesOf(journal, run)[0].InputId) >= 0)), Deadline, cancellationToken: Cancellation);
        await SettleNoticesAsync(journal, id);
        Assert.Equal(3, Outputs<ToolInteractionClosed>()
            .Where(closed => closed.Reason is ToolInteractionCloseReason.Withdrawn { Reason: WithdrawReason.CancelledByParent })
            .Select(closed => closed.CallId).Distinct().Count());
        Assert.StartsWith(ClosingNoticeHeading, ConsentNotices(journal, id)[^1].UserMessage.Content, StringComparison.Ordinal);
        Assert.Empty(ApprovalTool.Contexts);

        // The clean state survives a restart, and the pause is gone.
        await StopAsync(await ResolveSessionAsync(id));
        Assert.Empty(await RecoveryLogLinesAsync(id, "subagent-approval", () => JoinRecorderAsync(id)));
        await SendAsync(id, "spawn:child-a:after-cancel", AliceSource);
        await AwaitAssertAsync(() => Assert.Equal(4, Accepted(journal, id).Count), Deadline, cancellationToken: Cancellation);
    }

    /// <summary>
    /// The real Slack gateway, conversation, and binding with the real session. The rows:
    /// <list type="bullet">
    /// <item>deny: a click on the Deny button that Slack still shows from before the restart.</item>
    /// <item>approve_once: the same for the button of one approval.</item>
    /// </list>
    /// Before the restart, a click with a cut call ID gets the "expired" text. DEFECT: that text is false, because the
    /// session still holds the request. The cut click closes no request and changes no prompt. After the restart the
    /// binding is cold. The click with the full call ID closes the request in the session and redraws the prompt. The
    /// restart posts no prompt again.
    /// </summary>
    [Theory]
    [InlineData(ApprovalOptionKeys.Deny)]
    [InlineData(ApprovalOptionKeys.ApproveOnce)]
    public async Task Old_slack_button_with_the_full_call_id_closes_the_request_after_a_restart(string option)
    {
        var id = SessionIdFormat.Build(SlackChannel.Value, SlackThread.Value);
        var journal = await JournalAsync();
        ScriptParentWithControl();
        var slack = new RecordingSlackReplyClient();
        var gateway = await StartSlackAsync(slack);
        var (first, second) = await ParkTwoJobRunsAsync(journal, id, ChannelType.Slack);
        await AwaitAssertAsync(() => Assert.Equal(2, Buttons(slack, option).Count), Deadline, cancellationToken: Cancellation);
        var buttons = Buttons(slack, option);

        // Act 1: a click with a cut call ID, as the old button value held it.
        var full = PromptsOf(first.Run.RunId)[0].CallId.Value;
        gateway.Tell(Click(full[..^4], ApprovalOptionKeys.ApproveSession));
        await AwaitAssertAsync(() => Assert.Contains(slack.Posts, post => post.Text.Contains(
            "approval prompt has expired", StringComparison.Ordinal)), Deadline, cancellationToken: Cancellation);
        // A text answer does not name one of two prompts, so it closes none.
        gateway.Tell(SlackText("1000.3", "deny"));
        await AwaitAssertAsync(() => Assert.Contains(slack.Posts, post => post.Text.Contains(
            "Use the buttons on the prompt you mean", StringComparison.Ordinal)), Deadline, cancellationToken: Cancellation);
        await BarrierAsync(id, first);

        // Assert 1
        AssertStillOpen(journal, first, second);
        Assert.Empty(slack.Updates);

        // Act 2: the daemon restarts. The gateway, the binding, and the session start again from the journal.
        await StopActorAsync(gateway);
        await StopAsync(await ResolveSessionAsync(id));
        var promptPosts = slack.Posts.Count(HasButtons);
        gateway = Sys.ActorOf(SlackGatewayActor.CreateProps(SlackDependencies(slack)));
        foreach (var value in buttons)
        {
            Assert.True(ApprovalButtonValueCodec.TryDecode(value, out var callId, out var key, out _));
            gateway.Tell(Click(callId!, key!));
        }

        // Assert 2
        await AwaitAssertAsync(() =>
        {
            Assert.Equal(2, journal.Committed.OfType<ToolApprovalResolved>().Count());
            Assert.Equal(2, slack.Updates.Count);
            Assert.Single(TerminalsOf(journal, first.Run.RunId));
            Assert.Single(TerminalsOf(journal, second.Run.RunId));
        }, Deadline, cancellationToken: Cancellation);
        Assert.Equal(promptPosts, slack.Posts.Count(HasButtons));
        Assert.All(slack.Updates, update => Assert.DoesNotContain(update.Blocks ?? [], block => block is ActionsBlock));
        Assert.Equal(option == ApprovalOptionKeys.Deny ? 0 : 2, ApprovalTool.Contexts.Count);
        await SettleNoticesAsync(journal, id);
        await SendAsync(id, "spawn:child-a:after-answer", AliceSource);
        await AwaitAssertAsync(() => Assert.Equal(3, Accepted(journal, id).Count), Deadline, cancellationToken: Cancellation);
    }

    // Two runs of a background job turn wait for consent. The second run starts before the first run waits, because the
    // pause refuses a later start.
    private async Task<(ChildRunAccepted First, ChildRunAccepted Second)> ParkTwoJobRunsAsync(AcceptanceFault journal,
        SessionId id, ChannelType channel = ChannelType.SignalR)
    {
        PlanChild("park-one", [Probe("p1")]);
        PlanChild("park-two", [Probe("p2")]);
        await JoinRecorderAsync(id);
        ChildRunAccepted? second = null;
        var first = await StartAsync(id, "park-one", beforeChildRuns: async () =>
            second = await StartAsync(id, "park-two", "child-b", source: JobSource("bg-job:two", channel)),
            source: JobSource("bg-job:one", channel));
        await AwaitPromptsAsync(first.Run.RunId, 1);
        await AwaitPromptsAsync(second!.Run.RunId, 1);
        await AssertParkedAsync(journal, id, first, 1);
        await AssertParkedAsync(journal, id, second, 1);
        await SettleNoticesAsync(journal, id);
        Assert.Equal("background-job-system", first.Run.OriginalContext.RequesterSenderId?.Value);
        return (first, second);
    }

    private void AssertStillOpen(AcceptanceFault journal, params ChildRunAccepted[] runs)
    {
        Assert.Empty(journal.Committed.OfType<ToolApprovalResolved>());
        Assert.Empty(Outputs<ToolInteractionClosed>());
        Assert.All(runs, run => Assert.Empty(TerminalsOf(journal, run.Run.RunId)));
    }

    private async Task<string> ControlAsync(SessionId id, ChildRunAccepted run, bool cancel, TurnContextRecord requester)
        => await (await ResolveSessionAsync(id)).Ask<string>(new ChildRunControl(run.Run.RunId, cancel, requester), Deadline, Cancellation);

    // A "control:{label}:{runId}" message makes the model ask for the status and then the cancel of the run. When the
    // predicate is true, an open approval notice makes the model cancel each run that the notice lists.
    private void ScriptParentWithControl(Func<bool>? cancelFromNotice = null)
        => Clients.Parent.ResponseContentsSelector = request =>
        {
            foreach (var text in FreshUserTexts(request))
            {
                if (text.StartsWith(ControlPrefix, StringComparison.Ordinal))
                {
                    var parts = text.Split(':');
                    return [CheckRun($"{parts[1]}-status", parts[2], false), CheckRun($"{parts[1]}-cancel", parts[2], true)];
                }

                if (cancelFromNotice?.Invoke() == true && text.StartsWith(OpenNoticeHeading, StringComparison.Ordinal))
                    return [.. RunInNotice.Matches(text).Select((match, index) =>
                        CheckRun($"notice-cancel-{index}", match.Groups[1].Value, true))];
            }

            return ScriptedParentReply(request);
        };

    private static FunctionCallContent CheckRun(string callId, string runId, bool cancel) => new(callId, "check_agent_run",
        new Dictionary<string, object?> { ["runId"] = runId, ["cancel"] = cancel, ["_rationale"] = "Control the child run." });

    // The source that BackgroundJobManagerActor.DeliverResultToSession builds.
    private static MessageSource JobSource(string jobId, ChannelType channel) => new()
    {
        ChannelType = channel, SenderId = new SenderId("background-job-system"),
        MessageId = jobId, TurnId = new TurnId(jobId), BackgroundJobId = new BackgroundJobId(jobId),
        Audience = TrustAudience.Personal, Boundary = TrustBoundary.Personal,
        Principal = PrincipalClassification.VerifiedAutomation,
        Provenance = new SourceProvenance(TransportAuthenticity.LocalProcess, PayloadTaint.Trusted)
        {
            SourceKind = new SourceKind("background-job")
        },
        ReceivedAt = TimeProvider.System.GetUtcNow()
    };

    // A message of a person makes the binding, and its reply proves that the binding joined the session.
    private async Task<IActorRef> StartSlackAsync(RecordingSlackReplyClient slack)
    {
        var gateway = Sys.ActorOf(SlackGatewayActor.CreateProps(SlackDependencies(slack)));
        gateway.Tell(SlackText("1000.2", "Hello."));
        await AwaitAssertAsync(() => Assert.NotEmpty(slack.Posts), Deadline, cancellationToken: Cancellation);
        return gateway;
    }

    private async Task StopActorAsync(IActorRef actor)
    {
        var stopped = CreateTestProbe();
        stopped.Watch(actor);
        Sys.Stop(actor);
        await stopped.ExpectTerminatedAsync(actor, Deadline, cancellationToken: Cancellation);
    }

    private static bool HasButtons(SlackPostMessage post) => (post.Blocks ?? []).Any(static block => block is ActionsBlock);

    private static IReadOnlyList<string> Buttons(RecordingSlackReplyClient slack, string option) => slack.Posts
        .SelectMany(static post => post.Blocks ?? []).OfType<ActionsBlock>()
        .SelectMany(static block => block.Elements).OfType<Button>()
        .Select(static button => button.Value)
        .Where(value => ApprovalButtonValueCodec.TryDecode(value, out _, out var key, out _) && key == option)
        .ToArray();

    private static SlackApprovalResponse Click(string callId, string key) => new(SlackChannel, SlackThread,
        new ToolCallId(callId), key, new SenderId(SlackPerson), PromptMessageTs: new SlackEventTs("fake.ts"));

    private static SlackInboundMessage SlackText(string eventTs, string text) => new(
        Kind: SlackInboundKind.Message,
        EventId: new SlackEventId($"event-{eventTs}"),
        ChannelId: SlackChannel,
        ThreadTs: SlackThread,
        EventTs: new SlackEventTs(eventTs),
        UserId: new SlackUserId(SlackPerson),
        BotId: null,
        Text: text,
        Subtype: null,
        Hidden: false,
        IsDirectMessage: false);

    private SlackGatewayDependencies SlackDependencies(ISlackReplyClient replyClient) => new(
        Pipeline: Host.Services.GetRequiredService<ISessionPipeline>(),
        IngressGate: null,
        TimeProvider: TimeProvider.System,
        Options: new SlackChannelOptions
        {
            Enabled = true,
            MentionOnly = false,
            AllowedChannelIds = [SlackChannel.Value],
            BotToken = new SensitiveString("xoxb-test")
        },
        BotUserId: new SlackUserId("U-BOT"),
        DefaultChannelId: null,
        ChannelRegistry: TestChannelRegistries.SlackWithProcessingRenderer(replyClient),
        ReplyClient: replyClient,
        ContentScanner: new NullContentScanner(),
        ThreadHistoryFetcher: EmptyThreadHistoryFetcher.Instance,
        AudienceProfiles: TestSlackGatewayDeps.DefaultAudienceProfiles,
        ModelCapabilities: TestSlackGatewayDeps.DefaultTextOnlyModel,
        StorageResolver: new TestSessionStorageResolver(TestPaths),
        PromptInjectionDetector: SafePromptInjectionDetector.Instance);
}

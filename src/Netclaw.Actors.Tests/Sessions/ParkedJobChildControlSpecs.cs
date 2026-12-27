// -----------------------------------------------------------------------
// <copyright file="ParkedJobChildControlSpecs.cs" company="Petabridge, LLC">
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
/// The control of a child run that waits for consent and that a background job turn started. The specs come from an
/// incident of 27 December 2026: two such runs waited, no person could cancel them, and the pause refused each new
/// child. Any turn of the session can now read the status of such a run and cancel it.
/// Source: background-subagent-runs, "Every turn of the session controls a child run that a background job started".
/// </summary>
public sealed class ParkedJobChildControlSpecs(ITestOutputHelper output) : ChildParkTestBase(output)
{
    private const string NotAvailable = "This child run is not available to the requester.";
    private const string ControlPrefix = "control:";
    private const string SlackPerson = "U-USER";
    private static readonly SlackChannelId SlackChannel = new("C-TEST");
    private static readonly SlackThreadTs SlackThread = new("1000.1");
    private static readonly Regex RunInNotice = new(@"\brun=(\S+)", RegexOptions.Compiled);

    /// <summary>
    /// A background job turn started two runs, and both wait for consent. A person of the same session, audience,
    /// boundary, and channel reads the status and cancels both. The cancel closes the requests, ends the pause, and
    /// leaves a clean session, also after a restart.
    /// Planted bug: the owner check compares the sender or the principal of a job run.
    /// </summary>
    [Fact]
    public async Task Person_turn_cancels_the_runs_that_a_background_job_turn_started_and_the_pause_ends()
    {
        var id = new SessionId("job-control/person-cancel");
        var journal = await JournalAsync();
        ScriptParentWithControl();
        var (first, second) = await ParkTwoJobRunsAsync(journal, id);

        await SendAsync(id, $"{ControlPrefix}one:{first.Run.RunId.Value}", AliceSource);
        await SendAsync(id, $"{ControlPrefix}two:{second.Run.RunId.Value}", AliceSource);

        await AssertCancelledAndCleanAsync(journal, id, first.Run.RunId, second.Run.RunId);
        Assert.Contains($"\"run_id\":\"{first.Run.RunId.Value}\"", ParentToolResult("one-status"), StringComparison.Ordinal);
        Assert.Contains("\"reason\":\"cancelled_by_parent\"", ParentToolResult("one-cancel"), StringComparison.Ordinal);
        Assert.Contains("\"reason\":\"cancelled_by_parent\"", ParentToolResult("two-cancel"), StringComparison.Ordinal);
    }

    /// <summary>
    /// The session rule keeps four facts. A requester that differs in one of them gets the refusal, and the run still
    /// waits. The control: the same requester with no change reads the status.
    /// Planted bug: the rule drops one of the four facts for a job run.
    /// </summary>
    [Theory]
    [InlineData("session")]
    [InlineData("audience")]
    [InlineData("boundary")]
    [InlineData("channel")]
    [InlineData("webhook")]
    public async Task Requester_that_differs_in_a_kept_fact_cannot_control_a_job_run(string field)
    {
        var id = new SessionId($"job-control/denied-{field}");
        var journal = await JournalAsync();
        ScriptParentWithControl();
        var (first, second) = await ParkTwoJobRunsAsync(journal, id);
        await SendAsync(id, "Hello.", AliceSource);
        var alice = (await AwaitInputAdmittedAsync(journal, "Hello.")).TurnContext;
        var requester = field switch
        {
            "session" => alice with { SessionId = new SessionId("job-control/other") },
            "audience" => alice with { Audience = TrustAudience.Team },
            "boundary" => alice with { Boundary = TrustBoundary.Public },
            "channel" => alice with { ChannelType = ChannelType.Slack.ToWireValue() },
            // The source shape of WebhookExecutionActor. The webhook sender chose the event type "background-job".
            "webhook" => alice with
            {
                ChannelType = ChannelType.Webhook.ToWireValue(), RequesterSenderId = new SenderId("webhook:github"),
                RequesterPrincipal = PrincipalClassification.VerifiedAutomation, SourceKind = "background-job"
            },
            _ => throw new ArgumentOutOfRangeException(nameof(field), field, null)
        };

        var status = await ControlAsync(id, first, cancel: false, requester);
        var cancel = await ControlAsync(id, first, cancel: true, requester);

        Assert.Contains(NotAvailable, status, StringComparison.Ordinal);
        Assert.Contains(NotAvailable, cancel, StringComparison.Ordinal);
        AssertStillOpen(journal, first, second);
        Assert.Contains("\"state\":\"parked\"", await ControlAsync(id, first, cancel: false, alice), StringComparison.Ordinal);
    }

    /// <summary>
    /// The sender ID "background-job-system" alone does not make a job turn, and a webhook with the event type
    /// "background-job" has the authenticity Verified. A run that such a turn started keeps the six-fact rule, so a
    /// person cannot control it.
    /// Planted bug: the owner check reads the sender ID or the source kind only.
    /// </summary>
    [Theory]
    [InlineData("sender-only")]
    [InlineData("webhook")]
    public async Task Person_cannot_control_a_run_of_a_turn_that_only_looks_like_a_job_turn(string starter)
    {
        var id = new SessionId($"job-control/lookalike-{starter}");
        var journal = await JournalAsync();
        ScriptParentWithControl();
        PlanChild("park-lookalike", [Probe("p1")]);
        await JoinRecorderAsync(id);
        var job = JobSource("lookalike", ChannelType.SignalR);
        var run = await StartAsync(id, "park-lookalike", source: starter == "sender-only"
            ? job with { Provenance = new SourceProvenance(TransportAuthenticity.LocalProcess, PayloadTaint.Trusted) }
            : job with
            {
                SenderId = new SenderId("webhook:github"),
                Provenance = job.Provenance with { TransportAuthenticity = TransportAuthenticity.Verified }
            });
        await AwaitPromptsAsync(run.Run.RunId, 1);
        await AssertParkedAsync(journal, id, run, 1);
        await SettleNoticesAsync(journal, id);

        await SendAsync(id, $"{ControlPrefix}person:{run.Run.RunId.Value}", AliceSource);
        await SettleNoticesAsync(journal, id);

        Assert.Contains(NotAvailable, ParentToolResult("person-status"), StringComparison.Ordinal);
        Assert.Contains(NotAvailable, ParentToolResult("person-cancel"), StringComparison.Ordinal);
        AssertStillOpen(journal, run);
    }

    /// <summary>
    /// Designed behavior: the child consent pause holds all automated input while a run waits. A reminder turn and a
    /// later job turn have the right to control the run, but they do not start until the last request closes. So a
    /// person, or an approval notice turn, must end the wait. The status question with the authority of the held input
    /// proves that only the pause stops the turn.
    /// Planted bug: an automated turn runs during the pause.
    /// </summary>
    [Theory]
    [InlineData("reminder")]
    [InlineData("background-job")]
    public async Task Automated_turn_that_may_cancel_the_run_waits_behind_the_pause_of_that_run(string requester)
    {
        var id = new SessionId($"job-control/held-{requester}");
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

        // After the last request closes, the held turn runs once.
        AssertAck(await AnswerAsync(id, PromptsOf(first.Run.RunId)[0].CallId, Alice));
        AssertAck(await AnswerAsync(id, PromptsOf(second.Run.RunId)[0].CallId, Alice));
        await AwaitAssertAsync(() => Assert.Equal(1, TurnRuns(journal, held.InputId)), Deadline, cancellationToken: Cancellation);
    }

    /// <summary>
    /// A restart keeps the parked runs, the open requests, and the pause. Recovery logs each open request with its full
    /// call ID. By design it emits no prompt again, so a new subscriber gets none (durable-child-consent-wait, D6).
    /// </summary>
    [Fact]
    public async Task Restart_keeps_the_open_requests_and_the_pause_and_emits_no_prompt_again()
    {
        var id = new SessionId("job-control/restart");
        var journal = await JournalAsync();
        ScriptParentWithControl();
        var (first, second) = await ParkTwoJobRunsAsync(journal, id);
        var calls = new[] { PromptsOf(first.Run.RunId)[0].CallId.Value, PromptsOf(second.Run.RunId)[0].CallId.Value };

        await StopAsync(await ResolveSessionAsync(id));
        var promptsBefore = Outputs<ToolInteractionRequest>().Count;
        var log = await RecoveryLogLinesAsync(id, "subagent-approval", () => JoinRecorderAsync(id));
        await SendAsync(id, "spawn:child-a:after-restart", AliceSource);
        await SettleNoticesAsync(journal, id);

        Assert.All(calls, call => Assert.Contains(log, line => line.Contains(call, StringComparison.Ordinal)));
        Assert.Equal(promptsBefore, Outputs<ToolInteractionRequest>().Count);
        Assert.NotNull(ParentToolResult("spawn-after-restart"));
        Assert.Equal(2, Accepted(journal, id).Count);
        AssertStillOpen(journal, first, second);
    }

    /// <summary>
    /// A slash command of a person starts a child while the session is paused. That child asks for consent, so the
    /// session admits a new approval notice. The notice turn runs during the pause, and it has the session rule for each
    /// run of the session. Here the model cancels all three runs, and the session is clean after that.
    /// </summary>
    [Fact]
    public async Task Approval_notice_turn_after_a_slash_start_can_cancel_the_runs_and_leaves_the_session_clean()
    {
        var id = new SessionId("job-control/notice-escape");
        var journal = await JournalAsync();
        var cancelFromNotice = false;
        ScriptParentWithControl(() => Volatile.Read(ref cancelFromNotice));
        var (first, second) = await ParkTwoJobRunsAsync(journal, id);
        await StopAsync(await ResolveSessionAsync(id));
        await JoinRecorderAsync(id);
        PlanChild("park-slash", [Probe("p3")]);
        Volatile.Write(ref cancelFromNotice, true);

        await SendAsync(id, $"/{RoutedSkill} ask for consent [park-slash]", AliceSource);

        await AwaitAssertAsync(() => Assert.Equal(3, Accepted(journal, id).Count), Deadline, cancellationToken: Cancellation);
        await AssertCancelledAndCleanAsync(journal, id, Accepted(journal, id).Select(accepted => accepted.Run.RunId).ToArray());
    }

    /// <summary>
    /// The real Slack gateway, conversation, and binding with the real session. The rows:
    /// <list type="bullet">
    /// <item>deny: a click on the Deny button that Slack still shows from before the restart.</item>
    /// <item>approve_once: the same for the button of one approval.</item>
    /// </list>
    /// Before the restart, a click with a cut call ID gets a reply, but it closes no request and changes no prompt. After
    /// the restart the binding is cold. The click with the full call ID closes the request in the session and redraws the prompt. The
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
        var postsBefore = slack.Posts.Count;
        gateway.Tell(Click(full[..^4], ApprovalOptionKeys.ApproveSession));
        await AwaitAssertAsync(() => Assert.True(slack.Posts.Count > postsBefore), Deadline, cancellationToken: Cancellation);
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

    // The postcondition of a cancel of every run: one terminal record and one consumed result notice for each run, each
    // prompt withdrawn, and no parked call ran. The state survives a restart, and a new child can start.
    private async Task AssertCancelledAndCleanAsync(AcceptanceFault journal, SessionId id, params SubAgentRunId[] runs)
    {
        await AwaitAssertAsync(() => Assert.All(runs, run =>
        {
            Assert.Single(TerminalsOf(journal, run));
            Assert.True(ConsumedAt(journal, Assert.Single(ResultNoticesOf(journal, run)).InputId) >= 0);
        }), Deadline, cancellationToken: Cancellation);
        await SettleNoticesAsync(journal, id);
        Assert.Equal(runs.Length, Outputs<ToolInteractionClosed>()
            .Where(closed => closed.Reason is ToolInteractionCloseReason.Withdrawn { Reason: WithdrawReason.CancelledByParent })
            .Select(closed => closed.CallId).Distinct().Count());
        Assert.StartsWith(ClosingNoticeHeading, ConsentNotices(journal, id)[^1].UserMessage.Content, StringComparison.Ordinal);
        Assert.Empty(ApprovalTool.Contexts);

        await StopAsync(await ResolveSessionAsync(id));
        Assert.Empty(await RecoveryLogLinesAsync(id, "subagent-approval", () => JoinRecorderAsync(id)));
        await SendAsync(id, "spawn:child-a:after-cancel", AliceSource);
        await AwaitAssertAsync(() => Assert.Equal(runs.Length + 1, Accepted(journal, id).Count), Deadline, cancellationToken: Cancellation);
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

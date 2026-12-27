// -----------------------------------------------------------------------
// <copyright file="ChildDeliveryReminderLinkTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Netclaw.Actors.Channels;
using Netclaw.Actors.Hosting;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Reminders;
using Netclaw.Actors.Tests.Reminders;
using Netclaw.Configuration;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Tests.Sessions;

/// <summary>
/// Spec <c>netclaw-session</c>, "A child-delivery turn keeps the reminder link of the turn that started the child".
/// A reminder turn that calls <c>spawn_agent</c> posts only the acceptance. The real reply comes in a later
/// child-delivery turn, which has no input of its own. That turn must keep the reminder link, or a failed post of
/// the real reply stays invisible. The link must survive a journal replay and a snapshot restore, both while the
/// child runs and after the child-delivery turn.
/// </summary>
public abstract class ChildDeliveryReminderLinkTestBase : ChildLifetimeTestBase
{
    protected const string AlertTypeText = "reminder.delivery.failed";
    protected const string ReminderSlug = "check-pr";
    protected const string FireKey = "check-pr:1712000000000";

    internal readonly ReminderManagerActorTests.TestNotificationSink Alerts = new();

    protected ChildDeliveryReminderLinkTestBase(ITestOutputHelper output) : base(output)
    {
    }

    /// <summary>The session snapshots after every N-th journal event. Zero turns snapshots off.</summary>
    protected abstract int SnapshotInterval { get; }

    protected override void ConfigureSessionServices(IServiceCollection services)
    {
        base.ConfigureSessionServices(services);
        // The last registration wins.
        services.AddSingleton(new SessionConfig
        {
            IdleTimeout = TimeSpan.Zero,
            Tuning = new SessionTuning { SnapshotInterval = SnapshotInterval, TitleGenerationInterval = 0 }
        });
        services.AddSingleton<IOperationalNotificationSink>(Alerts);
    }

    protected int AlertCount => Alerts.Alerts.Count(a => a.Type == AlertTypeText);

    protected static async Task<TurnCompleted> NextTurnAsync(Akka.TestKit.TestProbe subscriber)
        => await subscriber.FishForMessageAsync<TurnCompleted>(_ => true, Deadline, cancellationToken: Cancellation);

    /// <summary>
    /// Restarts the session while the child runs. Recovery records the child as lost and starts the child-delivery
    /// turn at once, and the session does not replay <see cref="TurnCompleted"/> to a late subscriber. The gate
    /// holds the model call of that turn until the new subscriber joins.
    /// </summary>
    protected async Task<(Akka.TestKit.TestProbe Subscriber, TurnCompleted Delivery)> RestartIntoDeliveryTurnAsync(
        SessionId sessionId)
    {
        await StopSessionAsync(sessionId);
        var deliveryGate = NewGate();
        FakeChat.NextResponseGate = deliveryGate;
        try
        {
            var recovered = await JoinFullAsync(sessionId);
            deliveryGate.TrySetResult();
            return (recovered, await NextTurnAsync(recovered));
        }
        finally
        {
            deliveryGate.TrySetResult();
        }
    }

    protected void SendDeliveryFailed(SessionId sessionId, TurnNumber turn, DeliveryFailureKind kind)
        => SessionManager.Tell(new DeliveryFailed
        {
            SessionId = sessionId,
            TurnNumber = turn,
            ChannelType = ChannelType.Slack,
            FailureKind = kind,
            ErrorMessage = "Unauthorized"
        }, Akka.Actor.ActorRefs.NoSender);

    /// <summary>
    /// A person's message reaches the session after every earlier <see cref="DeliveryFailed"/>, because both use
    /// the same path. When its turn completes, the session handled the earlier reports.
    /// </summary>
    protected async Task AwaitSessionHandledEarlierMessagesAsync(SessionId sessionId, Akka.TestKit.TestProbe subscriber)
    {
        await SendRequesterAsync(sessionId, "Barrier message");
        await NextTurnAsync(subscriber);
    }

    protected async Task<OperationalAlert> AwaitExactlyOneAlertAsync(SessionId sessionId, Akka.TestKit.TestProbe subscriber)
    {
        await AwaitAssertAsync(() => Assert.NotEqual(0, AlertCount), Deadline, cancellationToken: Cancellation);
        await AwaitSessionHandledEarlierMessagesAsync(sessionId, subscriber);
        return Assert.Single(Alerts.Alerts, a => a.Type == AlertTypeText);
    }

    /// <summary>
    /// The reminder turn calls <c>spawn_agent</c>. The child waits on the returned gate, so the reminder turn
    /// completes first and records only the acceptance.
    /// </summary>
    protected async Task<(Akka.TestKit.TestProbe Subscriber, TurnCompleted Accepting, TaskCompletionSource ChildGate)>
        StartChildFromReminderAsync(SessionId sessionId)
    {
        var childGate = NewGate();
        Clients.Child.NextResponseGate = childGate;
        FakeChat.ToolCallsOnFirstCall = [Spawn("spawn-1", "child-a")];
        var subscriber = await JoinFullAsync(sessionId);
        await SendReminderAsync(sessionId, FireKey);
        var accepting = await NextTurnAsync(subscriber);
        Assert.Equal(new ReminderId(FireKey), accepting.SourceReminderId);
        Assert.Single(accepting.OpenChildRunIds);
        return (subscriber, accepting, childGate);
    }
}

public sealed class ChildDeliveryReminderLinkTests : ChildDeliveryReminderLinkTestBase
{
    public ChildDeliveryReminderLinkTests(ITestOutputHelper output) : base(output)
    {
    }

    protected override int SnapshotInterval => 0;

    [Fact]
    public async Task A_failed_post_of_the_child_result_of_a_reminder_turn_raises_one_alert()
    {
        // Arrange
        var sessionId = new SessionId("boundary/child-result-reminder-live");
        var (subscriber, accepting, childGate) = await StartChildFromReminderAsync(sessionId);
        try
        {
            childGate.TrySetResult();
            var delivery = await NextTurnAsync(subscriber);
            Assert.Equal(accepting.TurnNumber.Value + 1, delivery.TurnNumber.Value);
            Assert.Empty(delivery.OpenChildRunIds);
            // The output of the child-delivery turn does not change. Only the journal record keeps the link.
            Assert.Null(delivery.SourceReminderId);

            // Act
            SendDeliveryFailed(sessionId, delivery.TurnNumber, DeliveryFailureKind.TransportFailure);

            // Assert
            var alert = await AwaitExactlyOneAlertAsync(sessionId, subscriber);
            Assert.Equal(ReminderSlug, alert.Source);
            Assert.Equal(sessionId.Value, alert.Context!["sessionId"]);
        }
        finally
        {
            childGate.TrySetResult();
        }
    }

    [Fact]
    public async Task A_failed_post_of_the_child_result_of_a_person_turn_raises_no_alert()
    {
        // Arrange: a person started the child, so the child result has no reminder link.
        var sessionId = new SessionId("boundary/child-result-person-live");
        var childGate = NewGate();
        Clients.Child.NextResponseGate = childGate;
        FakeChat.ToolCallsOnFirstCall = [Spawn("spawn-1", "child-a")];
        var subscriber = await JoinFullAsync(sessionId);
        try
        {
            await SendRequesterAsync(sessionId, "Start the child run.");
            await NextTurnAsync(subscriber);
            childGate.TrySetResult();
            var delivery = await NextTurnAsync(subscriber);

            // Act
            SendDeliveryFailed(sessionId, delivery.TurnNumber, DeliveryFailureKind.TransportFailure);
            await AwaitSessionHandledEarlierMessagesAsync(sessionId, subscriber);

            // Assert
            Assert.Equal(0, AlertCount);
        }
        finally
        {
            childGate.TrySetResult();
        }
    }

    [Fact]
    public async Task A_spent_retry_budget_on_the_child_result_of_a_reminder_turn_raises_one_alert()
    {
        // Arrange: the child result of a spawn_agent child is an ordinary turn, so a retryable kind retries.
        // A retry turn has no input and no child, so it must keep the link of the turn that it repeats.
        var sessionId = new SessionId("boundary/child-result-reminder-retry-budget");
        var (subscriber, _, childGate) = await StartChildFromReminderAsync(sessionId);
        try
        {
            childGate.TrySetResult();
            var current = await NextTurnAsync(subscriber);

            // Act: the channel rejects the child result and each of the two retry replies.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var callsBefore = FakeChat.CallCount;
                SendDeliveryFailed(sessionId, current.TurnNumber, DeliveryFailureKind.ContentRejected);
                current = await NextTurnAsync(subscriber);
                Assert.True(FakeChat.CallCount > callsBefore, "The session did not retry on the main model.");
                Assert.Equal(0, AlertCount);
            }

            SendDeliveryFailed(sessionId, current.TurnNumber, DeliveryFailureKind.ContentRejected);

            // Assert: the session gave up, so the operator hears about it once.
            var alert = await AwaitExactlyOneAlertAsync(sessionId, subscriber);
            Assert.Equal(ReminderSlug, alert.Source);
        }
        finally
        {
            childGate.TrySetResult();
        }
    }

    [Fact]
    public async Task A_child_that_the_session_recovered_from_its_journal_keeps_the_reminder_link()
    {
        // Arrange: the session stops while the child runs. Recovery replays the acceptance event, records the
        // child as lost, and starts the child-delivery turn at once.
        var sessionId = new SessionId("boundary/child-result-reminder-journal-replay");
        var (_, _, childGate) = await StartChildFromReminderAsync(sessionId);
        try
        {
            var (recovered, delivery) = await RestartIntoDeliveryTurnAsync(sessionId);
            Assert.Empty(delivery.OpenChildRunIds);

            // Act
            SendDeliveryFailed(sessionId, delivery.TurnNumber, DeliveryFailureKind.TransportFailure);

            // Assert
            var alert = await AwaitExactlyOneAlertAsync(sessionId, recovered);
            Assert.Equal(ReminderSlug, alert.Source);
        }
        finally
        {
            childGate.TrySetResult();
        }
    }

    [Fact]
    public async Task A_child_delivery_turn_that_the_session_replayed_keeps_the_reminder_link()
    {
        // Arrange: the journal holds the child-delivery turn. Replay must read the link from that record.
        var sessionId = new SessionId("boundary/child-result-reminder-turn-replay");
        var (subscriber, _, childGate) = await StartChildFromReminderAsync(sessionId);
        try
        {
            childGate.TrySetResult();
            var delivery = await NextTurnAsync(subscriber);
            await StopSessionAsync(sessionId);
            var recovered = await JoinFullAsync(sessionId);

            // Act
            SendDeliveryFailed(sessionId, delivery.TurnNumber, DeliveryFailureKind.TransportFailure);

            // Assert
            var alert = await AwaitExactlyOneAlertAsync(sessionId, recovered);
            Assert.Equal(ReminderSlug, alert.Source);
        }
        finally
        {
            childGate.TrySetResult();
        }
    }

    // --- The link belongs to the turn that STARTED the child, not to the latest recorded turn ---

    [Fact]
    public async Task A_person_turn_between_the_reminder_start_and_the_child_result_does_not_move_the_link()
    {
        // Arrange: a reminder starts the child. A person speaks while the child runs, so the latest recorded turn
        // is a person turn when the child result arrives.
        var sessionId = new SessionId("boundary/child-result-person-between");
        var (subscriber, _, childGate) = await StartChildFromReminderAsync(sessionId);
        try
        {
            await SendRequesterAsync(sessionId, "A person speaks while the child runs.");
            var person = await NextTurnAsync(subscriber);
            Assert.Null(person.SourceReminderId);
            childGate.TrySetResult();
            var delivery = await NextTurnAsync(subscriber);
            Assert.Empty(delivery.OpenChildRunIds);

            // Act
            SendDeliveryFailed(sessionId, delivery.TurnNumber, DeliveryFailureKind.TransportFailure);

            // Assert: the child result still belongs to the reminder.
            var alert = await AwaitExactlyOneAlertAsync(sessionId, subscriber);
            Assert.Equal(ReminderSlug, alert.Source);
        }
        finally
        {
            childGate.TrySetResult();
        }
    }

    [Fact]
    public async Task A_reminder_turn_between_the_person_start_and_the_child_result_does_not_move_the_link()
    {
        // Arrange: a person starts the child. A reminder fires while the child runs, so the latest recorded turn
        // is a reminder turn when the child result arrives.
        var sessionId = new SessionId("boundary/child-result-reminder-between");
        var childGate = NewGate();
        Clients.Child.NextResponseGate = childGate;
        FakeChat.ToolCallsOnFirstCall = [Spawn("spawn-1", "child-a")];
        var subscriber = await JoinFullAsync(sessionId);
        try
        {
            await SendRequesterAsync(sessionId, "Start the child run.");
            var start = await NextTurnAsync(subscriber);
            Assert.Single(start.OpenChildRunIds);
            await SendReminderAsync(sessionId, FireKey);
            var reminder = await NextTurnAsync(subscriber);
            Assert.Equal(new ReminderId(FireKey), reminder.SourceReminderId);
            childGate.TrySetResult();
            var delivery = await NextTurnAsync(subscriber);
            Assert.Empty(delivery.OpenChildRunIds);

            // Act
            SendDeliveryFailed(sessionId, delivery.TurnNumber, DeliveryFailureKind.TransportFailure);
            await AwaitSessionHandledEarlierMessagesAsync(sessionId, subscriber);

            // Assert: the child result belongs to the person, so the reminder gets no alert.
            Assert.Equal(0, AlertCount);
        }
        finally
        {
            childGate.TrySetResult();
        }
    }

    // --- A child that a turn without an input starts keeps the link ---
    // A retry turn cannot start a child: a tool call in a retry turn fails with "Tool batch dispatch requires
    // admitted turn authority" (the guard is on dev, too). So the child-delivery turn is the only turn with no input
    // that starts a child, and this test is the proof for the inherited link.

    [Fact]
    public async Task A_child_that_a_child_delivery_turn_started_keeps_the_reminder_link()
    {
        // Arrange: the reminder turn starts child 1. The child-delivery turn of child 1 starts child 2.
        // Plan of the main model: call 1 starts child 1, call 2 is the acceptance, call 3 is the delivery turn
        // and starts child 2, call 4 is its acceptance.
        var sessionId = new SessionId("boundary/child-result-nested");
        foreach (var startsChild in new[] { true, false, true, false })
            FakeChat.PlannedToolCallDecisions.Enqueue(startsChild);
        FakeChat.AfterToolCallResponse = _ => FakeChat.ToolCallsOnFirstCall = [Spawn("spawn-2", "child-a")];
        var (subscriber, _, firstGate) = await StartChildFromReminderAsync(sessionId);
        var secondGate = NewGate();
        try
        {
            await AwaitChildCallsAsync(1);
            Clients.Child.NextResponseGate = secondGate;
            firstGate.TrySetResult();
            var firstDelivery = await NextTurnAsync(subscriber);
            Assert.Single(firstDelivery.OpenChildRunIds);
            secondGate.TrySetResult();
            var secondDelivery = await NextTurnAsync(subscriber);
            Assert.Empty(secondDelivery.OpenChildRunIds);

            // Act
            SendDeliveryFailed(sessionId, secondDelivery.TurnNumber, DeliveryFailureKind.TransportFailure);

            // Assert: child 2 has no input of its own to name the reminder, so it must inherit the link of child 1.
            var alert = await AwaitExactlyOneAlertAsync(sessionId, subscriber);
            Assert.Equal(ReminderSlug, alert.Source);
        }
        finally
        {
            firstGate.TrySetResult();
            secondGate.TrySetResult();
        }
    }

    // --- One fire, two replies, two alerts (spec: at most one alert for each recorded turn) ---

    [Fact]
    public async Task One_fire_raises_one_alert_for_the_acceptance_post_and_one_for_the_result_post()
    {
        // Arrange: the reminder turn posts the acceptance, and the child-delivery turn posts the result.
        // The operator needs both facts, so the session does not merge the two reports.
        var sessionId = new SessionId("boundary/child-result-two-alerts");
        var (subscriber, accepting, childGate) = await StartChildFromReminderAsync(sessionId);
        try
        {
            // Act: the acceptance post fails.
            SendDeliveryFailed(sessionId, accepting.TurnNumber, DeliveryFailureKind.TransportFailure);
            await AwaitAssertAsync(() => Assert.Equal(1, AlertCount), Deadline, cancellationToken: Cancellation);

            // Act: the result post fails.
            childGate.TrySetResult();
            var delivery = await NextTurnAsync(subscriber);
            SendDeliveryFailed(sessionId, delivery.TurnNumber, DeliveryFailureKind.TransportFailure);
            await AwaitAssertAsync(() => Assert.Equal(2, AlertCount), Deadline, cancellationToken: Cancellation);
            await AwaitSessionHandledEarlierMessagesAsync(sessionId, subscriber);

            // Assert: two alerts for one fire, one for each reply. A repeat report for the same turn adds none.
            Assert.Equal(2, AlertCount);
            Assert.All(Alerts.Alerts.Where(a => a.Type == AlertTypeText), a => Assert.Equal(ReminderSlug, a.Source));
        }
        finally
        {
            childGate.TrySetResult();
        }
    }

    // --- A new input during the retry of a child-delivery turn ends the link, and the session says so ---

    [Fact]
    public async Task A_new_input_during_the_retry_of_a_child_result_writes_a_warning_and_raises_no_alert()
    {
        // Arrange: the channel rejects the child result, and the retry turn waits on the main model.
        var sessionId = new SessionId("boundary/child-result-retry-cleared");
        var (subscriber, _, childGate) = await StartChildFromReminderAsync(sessionId);
        var retryGate = NewGate();
        try
        {
            childGate.TrySetResult();
            var delivery = await NextTurnAsync(subscriber);
            var callsBefore = FakeChat.CallCount;
            FakeChat.NextResponseGate = retryGate;
            SendDeliveryFailed(sessionId, delivery.TurnNumber, DeliveryFailureKind.ContentRejected);
            await AwaitAssertAsync(
                () => Assert.True(FakeChat.CallCount > callsBefore, "The session did not start the retry turn."),
                Deadline, cancellationToken: Cancellation);

            // Act: a person speaks during the retry. The session buffers the input, and that input ends the retry link.
            await EventFilter.Warning(contains: $"ended the delivery retry of turn {delivery.TurnNumber} for reminder {FireKey}")
                .ExpectAsync(1, async () => await SendRequesterAsync(sessionId, "A person speaks during the retry."),
                    cancellationToken: Cancellation);
            retryGate.TrySetResult();
            await NextTurnAsync(subscriber);
            await NextTurnAsync(subscriber);

            // Assert: the Warning is the only signal. The person is in the thread, so the session raises no alert.
            Assert.Equal(0, AlertCount);
        }
        finally
        {
            childGate.TrySetResult();
            retryGate.TrySetResult();
        }
    }

    [Fact]
    public async Task A_new_input_during_the_retry_of_a_person_turn_writes_no_warning()
    {
        // Arrange: a person turn has no reminder link. The channel rejects its reply, and the retry turn waits on the main model.
        var sessionId = new SessionId("boundary/person-turn-retry-cleared");
        var subscriber = await JoinFullAsync(sessionId);
        var retryGate = NewGate();
        try
        {
            await SendRequesterAsync(sessionId, "A person speaks.");
            var person = await NextTurnAsync(subscriber);
            Assert.Null(person.SourceReminderId);
            var callsBefore = FakeChat.CallCount;
            FakeChat.NextResponseGate = retryGate;
            SendDeliveryFailed(sessionId, person.TurnNumber, DeliveryFailureKind.ContentRejected);
            await AwaitAssertAsync(
                () => Assert.True(FakeChat.CallCount > callsBefore, "The session did not start the retry turn."),
                Deadline, cancellationToken: Cancellation);

            // Act: a second input arrives during the retry. The session buffers it, and no link ends.
            await EventFilter.Warning(contains: "ended the delivery retry")
                .ExpectAsync(0, async () => await SendRequesterAsync(sessionId, "The person speaks again during the retry."),
                    cancellationToken: Cancellation);
            retryGate.TrySetResult();
            await NextTurnAsync(subscriber);
            await NextTurnAsync(subscriber);

            // Assert: there was no link to end, so the session raises no alert.
            Assert.Equal(0, AlertCount);
        }
        finally
        {
            retryGate.TrySetResult();
        }
    }

    private async Task AwaitChildCallsAsync(int count)
        => await AwaitAssertAsync(
            () => Assert.True(Clients.Child.CallCount >= count, $"The child model made {Clients.Child.CallCount} of {count} calls."),
            Deadline, cancellationToken: Cancellation);
}

/// <summary>
/// The same link after a snapshot restore. With a snapshot after every journal event, the snapshot of the reminder
/// turn holds the accepted child, and the session does not replay the acceptance event.
/// </summary>
public sealed class ChildDeliveryReminderLinkSnapshotTests : ChildDeliveryReminderLinkTestBase
{
    public ChildDeliveryReminderLinkSnapshotTests(ITestOutputHelper output) : base(output)
    {
    }

    protected override int SnapshotInterval => 1;

    [Fact]
    public async Task A_child_that_the_session_restored_from_a_snapshot_keeps_the_reminder_link()
    {
        // Arrange
        var sessionId = new SessionId("boundary/child-result-reminder-snapshot");
        var (_, _, childGate) = await StartChildFromReminderAsync(sessionId);
        try
        {
            var (recovered, delivery) = await RestartIntoDeliveryTurnAsync(sessionId);

            // Act
            SendDeliveryFailed(sessionId, delivery.TurnNumber, DeliveryFailureKind.TransportFailure);

            // Assert
            var alert = await AwaitExactlyOneAlertAsync(sessionId, recovered);
            Assert.Equal(ReminderSlug, alert.Source);
        }
        finally
        {
            childGate.TrySetResult();
        }
    }

    [Fact]
    public async Task A_child_delivery_turn_that_the_session_restored_from_a_snapshot_keeps_the_reminder_link()
    {
        // Arrange: the child-delivery turn saves a snapshot. The restored session does not replay that turn.
        var sessionId = new SessionId("boundary/child-result-reminder-turn-snapshot");
        var (subscriber, _, childGate) = await StartChildFromReminderAsync(sessionId);
        try
        {
            childGate.TrySetResult();
            var delivery = await NextTurnAsync(subscriber);
            await StopSessionAsync(sessionId);
            var recovered = await JoinFullAsync(sessionId);

            // Act
            SendDeliveryFailed(sessionId, delivery.TurnNumber, DeliveryFailureKind.TransportFailure);

            // Assert
            var alert = await AwaitExactlyOneAlertAsync(sessionId, recovered);
            Assert.Equal(ReminderSlug, alert.Source);
        }
        finally
        {
            childGate.TrySetResult();
        }
    }
}

/// <summary>
/// PR 2515 review, Should-fix 2. A reminder turn runs under the Team audience. Here the first probe tool asks for an
/// approval in that audience too, so the notice turn of a reminder child parks on an approval.
/// </summary>
public sealed class ChildDeliveryReminderLinkApprovalTests : ChildDeliveryReminderLinkTestBase
{
    public ChildDeliveryReminderLinkApprovalTests(ITestOutputHelper output) : base(output)
    {
    }

    protected override int SnapshotInterval => 0;

    protected override void ConfigureTools(ToolConfig toolConfig)
        => toolConfig.AudienceProfiles.Team.ApprovalPolicy = new ToolApprovalConfig
        {
            ToolOverrides = new Dictionary<string, ToolApprovalMode> { [FirstTool] = ToolApprovalMode.Approval }
        };

    /// <summary>
    /// PR 2515 review, Should-fix 2. A reminder starts a child. The notice turn of the child asks for an approval and
    /// parks. A new actor instance takes the approval: the daemon restarts, or the recovered session passivates when
    /// idle. The re-driven notice turn must keep the reminder link of the noticed run, so a failed post of its reply
    /// raises one alert.
    /// Failure on 268ffc1de: the list of noticed runs is actor-local, and the re-drive does not rebuild it. The turn
    /// records no reminder link, so the session raises no alert.
    /// </summary>
    [Theory]
    [InlineData("live")]
    [InlineData("passivate")]
    [InlineData("restart")]
    public async Task A_notice_turn_that_a_new_actor_re_drives_after_an_approval_keeps_the_reminder_link(string stop)
    {
        // Arrange: the notice turn asks for an approval of the first probe tool.
        var sessionId = new SessionId($"boundary/child-notice-approval-redrive-{stop}");
        const string NoticeCallId = "notice-probe";
        var (subscriber, _, childGate) = await StartChildFromReminderAsync(sessionId);
        FakeChat.ResponseContentsSelector = request =>
            request[^1].Role == Microsoft.Extensions.AI.ChatRole.User
            && request[^1].Text.StartsWith("Child run ended.", StringComparison.Ordinal)
                ? [Probe(NoticeCallId, FirstTool)]
                : null;
        try
        {
            childGate.TrySetResult();
            var approval = await subscriber.FishForMessageAsync<ToolInteractionRequest>(
                request => request.CallId.Value == NoticeCallId, Deadline, cancellationToken: Cancellation);
            Assert.Equal(0, First.Runs);

            // A new actor instance holds the parked approval. A live wait keeps the actor in Processing, so an idle
            // passivation needs a recovered actor first (the pattern of ApprovalRehydrationTests). The passivated
            // actor then gives the approval to a third instance.
            // Control: "live" keeps the first actor, so the same assertions pass on the live path.
            var recovered = subscriber;
            if (stop != "live")
            {
                await StopSessionAsync(sessionId);
                recovered = await JoinFullAsync(sessionId);
            }

            if (stop == "passivate")
            {
                var session = await ResolveSessionAsync(sessionId);
                var stopped = CreateTestProbe();
                stopped.Watch(session);
                session.Tell(Akka.Actor.ReceiveTimeout.Instance, Akka.Actor.ActorRefs.NoSender);
                await stopped.ExpectTerminatedAsync(session, Deadline, cancellationToken: Cancellation);
                recovered = await JoinFullAsync(sessionId);
            }

            // Act: the person approves, the notice turn ends, and the post of its reply fails.
            Assert.IsType<CommandAck>(await ApproveAsync(sessionId, approval.CallId));
            var delivery = await NextTurnAsync(recovered);
            Assert.Equal(1, First.Runs);
            SendDeliveryFailed(sessionId, delivery.TurnNumber, DeliveryFailureKind.TransportFailure);

            // Assert: the notice turn kept the reminder link of the run that it reports.
            var alert = await AwaitExactlyOneAlertAsync(sessionId, recovered);
            Assert.Equal(ReminderSlug, alert.Source);
        }
        finally
        {
            childGate.TrySetResult();
        }
    }
}

/// <summary>
/// Review of 5e4cbb287, item 2: replay and live code must give the same noticed runs. A reminder turn drains the result
/// notice of run X at the end of tool batch 1, so X becomes a noticed run of that turn. A later fire of another
/// reminder joins the turn at the end of tool batch 2, and the next model call fails. The close of the failed turn
/// names only that fire. Live code clears X when the next turn starts. Replay restores X from the tool batch and never
/// clears it, so a person turn that parks an approval and then a restart re-drives the approval with the reminder link
/// of X.
/// The noticed runs are actor-local, so the spec reads their closest effect: the reminder link that the journal records
/// for the re-driven person turn.
/// </summary>
public sealed class NoticedRunReplayTests : ChildDeliveryReminderLinkTestBase
{
    private const string SweepFire = "sweep:1712000001000";
    private const string PulseFire = "pulse:1712000002000";
    private const string SweepText = "Sweep run.";
    private const string PulseText = "Pulse run.";
    private const string PersonText = "Run the person probe.";

    public NoticedRunReplayTests(ITestOutputHelper output) : base(output)
    {
    }

    protected override int SnapshotInterval => 0;

    private const string LaterPulseFire = "pulse:1712000003000";
    private const string LaterPulseText = "Pulse run, later fire.";
    private int _failed;

    // A reminder turn runs under the Team audience. The first probe tool asks for an approval there too, so a later
    // reminder turn can park.
    protected override void ConfigureTools(ToolConfig toolConfig)
        => toolConfig.AudienceProfiles.Team.ApprovalPolicy = new ToolApprovalConfig
        {
            ToolOverrides = new Dictionary<string, ToolApprovalMode> { [FirstTool] = ToolApprovalMode.Approval }
        };

    /// <summary>
    /// Planted bug: a close that names only a fire keeps the noticed runs on replay, and the replay of the next tool
    /// batch only adds runs. The re-driven person turn then takes the reminder link of X. The live control shows the
    /// expected result: the person turn records no reminder link.
    /// </summary>
    [Theory]
    [InlineData("live")]
    [InlineData("restart")]
    public async Task A_failed_reminder_turn_leaves_no_noticed_run_for_a_re_driven_person_turn(string stop)
    {
        // Arrange: a reminder turn starts child X, and a later reminder turn takes the notice of X and fails.
        var sessionId = new SessionId($"boundary/noticed-run-replay-{stop}");
        var (subscriber, _, childGate) = await StartChildFromReminderAsync(sessionId);
        ScriptReplayTurns();

        try
        {
            await FailSweepTurnAfterTheNoticeOfXAsync(sessionId, subscriber, childGate);

            // Act: a person turn parks an approval. The session restarts, or not, and the person approves.
            await SendRequesterAsync(sessionId, PersonText);
            var approval = await subscriber.FishForMessageAsync<ToolInteractionRequest>(
                request => request.CallId.Value == "person-probe", Deadline, cancellationToken: Cancellation);
            await RestartIfAsync(stop, sessionId);
            Assert.IsType<CommandAck>(await ApproveAsync(sessionId, approval.CallId));
            await AwaitAssertAsync(() => Assert.Equal(1, First.Runs), Deadline, cancellationToken: Cancellation);

            // Assert: the person turn records no reminder link, as on the live path.
            var personTurn = await FirstTurnRecordedAfterAsync(sessionId, PersonText);
            Assert.Null(personTurn.SourceReminderId);
        }
        finally
        {
            childGate.TrySetResult();
        }
    }

    /// <summary>
    /// Round 3 review, case A. The failed reminder turn closes fire P1 of the pulse reminder. Later, fire P2 of the same
    /// reminder comes as a plain admission, not as a replacement: the session is idle and admits P2 in its own write.
    /// No other admission and no other close comes between the two events. P2 starts its own turn, and that turn
    /// parks an approval. After a restart, the re-driven turn of P2 must not take the reminder link of X.
    /// The person admission of the spec above ends the replay lookahead, so the turn of P2 is the next turn here.
    /// Planted bug: replay reads "close of a fire of R, then an admission of a fire of R" as one replacement. It then
    /// keeps X as a noticed run of the turn of P2, and the re-drive records the reminder link of X.
    /// </summary>
    [Theory]
    [InlineData("live")]
    [InlineData("restart")]
    public async Task A_later_plain_fire_of_the_closed_reminder_does_not_keep_the_noticed_run(string stop)
    {
        // Arrange: a reminder turn starts child X, and a later reminder turn takes the notice of X and fails.
        var sessionId = new SessionId($"boundary/noticed-run-later-fire-{stop}");
        var (subscriber, _, childGate) = await StartChildFromReminderAsync(sessionId);
        ScriptReplayTurns();

        try
        {
            var pulse = await FailSweepTurnAfterTheNoticeOfXAsync(sessionId, subscriber, childGate);

            // Act: P2 of the pulse reminder arrives at an idle session. Its turn parks an approval. The session
            // restarts, or not, and the person approves.
            await SendAsync(sessionId, LaterPulseText, ReminderSource(LaterPulseFire));
            var approval = await subscriber.FishForMessageAsync<ToolInteractionRequest>(
                request => request.CallId.Value == "later-pulse-probe", Deadline, cancellationToken: Cancellation);

            // Precondition: the admission of P2 is the next admission or close after the close of P1. It is a plain
            // admission, because the close of P1 is in an earlier write.
            var events = await ReadJournalAsync(sessionId);
            var closeAt = events.Single(entry => entry.Payload is InputClosed closed && closed.InputIds.Contains(pulse.InputId)).SequenceNr;
            var next = events.First(entry => entry.SequenceNr > closeAt && entry.Payload is InputAdmitted or InputClosed);
            var later = Assert.IsType<InputAdmitted>(next.Payload);
            Assert.Equal(LaterPulseText, later.UserMessage.Content);
            Assert.Equal(LaterPulseFire, later.SourceMessageId);

            await RestartIfAsync(stop, sessionId);
            Assert.IsType<CommandAck>(await ApproveAsync(sessionId, approval.CallId));
            await AwaitAssertAsync(() => Assert.Equal(1, First.Runs), Deadline, cancellationToken: Cancellation);

            // Assert: the turn of P2 does not take the reminder link of X.
            var laterTurn = await FirstTurnRecordedAfterAsync(sessionId, LaterPulseText);
            Assert.NotEqual(new ReminderId(FireKey), laterTurn.SourceReminderId);
        }
        finally
        {
            childGate.TrySetResult();
        }
    }

    private void ScriptReplayTurns()
        => FakeChat.ResponseContentsSelector = request =>
        {
            if (LastUserText(request) == SweepText && !HasCallId(request, "sweep-1"))
                return [Probe("sweep-1", SecondTool)];
            if (HasResultId(request, "sweep-1") && !HasCallId(request, "sweep-2"))
                return [Probe("sweep-2", SecondTool)];
            if (HasResultId(request, "sweep-2") && Interlocked.Exchange(ref _failed, 1) == 0)
                throw new IOException("The model call after tool batch 2 fails.");
            if (LastUserText(request) == PersonText && !HasCallId(request, "person-probe"))
                return [Probe("person-probe", FirstTool)];
            if (LastUserText(request) == LaterPulseText && !HasCallId(request, "later-pulse-probe"))
                return [Probe("later-pulse-probe", FirstTool)];
            return null;
        };

    /// <summary>
    /// A sweep fire starts a reminder turn. X ends during model call 1, so its result notice waits and joins at the end
    /// of tool batch 1. Fire P1 of the pulse reminder arrives during model call 2 and joins at the end of tool batch 2.
    /// Model call 3 fails. The method checks that tool batch 2 consumed the notice of X and that the close of the
    /// failed turn names only P1. It returns the admission of P1.
    /// </summary>
    private async Task<InputAdmitted> FailSweepTurnAfterTheNoticeOfXAsync(
        SessionId sessionId, Akka.TestKit.TestProbe subscriber, TaskCompletionSource childGate)
    {
        var firstCall = NewGate();
        FakeChat.NextResponseGate = firstCall;
        await SendAsync(sessionId, SweepText, ReminderSource(SweepFire));
        await AwaitAssertAsync(() => Assert.Null(FakeChat.NextResponseGate), Deadline, cancellationToken: Cancellation);
        childGate.TrySetResult();
        await AwaitAssertAsync(async () => Assert.NotNull(ResultNotice(await ReadJournalAsync(sessionId))),
            Deadline, cancellationToken: Cancellation);
        var secondCall = NewGate();
        FakeChat.NextResponseGate = secondCall;
        firstCall.TrySetResult();
        await AwaitAssertAsync(() => Assert.Null(FakeChat.NextResponseGate), Deadline, cancellationToken: Cancellation);
        await SendAsync(sessionId, PulseText, ReminderSource(PulseFire));
        secondCall.TrySetResult();
        await subscriber.FishForMessageAsync<ErrorOutput>(_ => true, Deadline, cancellationToken: Cancellation);

        var afterFailure = await ReadJournalAsync(sessionId);
        var notice = ResultNotice(afterFailure)!;
        var pulse = Admitted(afterFailure, PulseText);
        Assert.Contains(afterFailure.Select(static entry => entry.Payload).OfType<ToolBatchStarted>(),
            batch => batch.ConsumedInputIds.Contains(notice.InputId));
        var close = Assert.Single(afterFailure.Select(static entry => entry.Payload).OfType<InputClosed>(),
            evt => evt.InputIds.Contains(pulse.InputId));
        Assert.Equal([pulse.InputId], close.InputIds);
        return pulse;
    }

    private async Task RestartIfAsync(string stop, SessionId sessionId)
    {
        if (stop != "restart")
            return;
        await StopSessionAsync(sessionId);
        await JoinFullAsync(sessionId);
    }

    // No other turn runs after the admission of the input, so the first turn record after it belongs to its turn.
    private async Task<TurnRecorded> FirstTurnRecordedAfterAsync(SessionId sessionId, string inputText)
    {
        TurnRecorded? turn = null;
        await AwaitAssertAsync(async () =>
        {
            var events = await ReadJournalAsync(sessionId);
            var admittedAt = events.Single(entry => entry.Payload is InputAdmitted admitted
                                                    && admitted.UserMessage.Content == inputText).SequenceNr;
            var after = events.Where(entry => entry.SequenceNr > admittedAt && entry.Payload is TurnRecorded).ToArray();
            Assert.NotEmpty(after);
            turn = (TurnRecorded)after[0].Payload;
        }, Deadline, cancellationToken: Cancellation);
        return turn!;
    }

    private static InputAdmitted? ResultNotice(IReadOnlyList<JournalEntry> events)
        => events.Select(static entry => entry.Payload).OfType<InputAdmitted>().FirstOrDefault(static admitted => admitted.ChildNotice is not null);

    private static InputAdmitted Admitted(IReadOnlyList<JournalEntry> events, string text)
        => Assert.Single(events.Select(static entry => entry.Payload).OfType<InputAdmitted>(),
            admitted => admitted.UserMessage.Content == text);

    private static bool HasCallId(IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> request, string callId)
        => request.SelectMany(static message => message.Contents.OfType<Microsoft.Extensions.AI.FunctionCallContent>())
            .Any(call => call.CallId == callId);

    private static bool HasResultId(IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> request, string callId)
        => request.SelectMany(static message => message.Contents.OfType<Microsoft.Extensions.AI.FunctionResultContent>())
            .Any(result => result.CallId == callId);
}

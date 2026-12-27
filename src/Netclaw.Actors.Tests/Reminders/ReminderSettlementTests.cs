// -----------------------------------------------------------------------
// <copyright file="ReminderSettlementTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Reminders;
using Netclaw.Actors.Reminders;
using Netclaw.Configuration;
using Xunit;

namespace Netclaw.Actors.Tests.Reminders;

/// <summary>
/// The pure rules of reminder settlement: the failure count, and the target of a settlement.
/// The failure count cases also kill the mutants of <see cref="ReminderSettlement.CountFailure"/>
/// (<c>scripts/run-mutation-gates.sh reminder-execution</c>).
/// </summary>
public sealed class ReminderSettlementTests
{
    private const int Threshold = ReminderManagerActor.FailurePauseThreshold;

    private static readonly DateTimeOffset Created = new(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = Created.AddHours(3);
    private static readonly DateTimeOffset FireAt = Created.AddHours(1);

    [Theory]
    [InlineData(ReminderScheduleType.Interval, 0)]
    [InlineData(ReminderScheduleType.Interval, Threshold - 2)]
    [InlineData(ReminderScheduleType.Cron, Threshold - 2)]
    [InlineData(ReminderScheduleType.OneShot, Threshold - 2)]
    public void A_failure_below_the_threshold_keeps_the_reminder_enabled(ReminderScheduleType type, int failuresBefore)
    {
        var counted = ReminderSettlement.CountFailure(Definition(type, failuresBefore), Now);

        Assert.False(counted.ThresholdReached);
        Assert.Equal(failuresBefore + 1, counted.Count);
        Assert.True(counted.Definition.Enabled);
        Assert.Null(counted.Definition.TerminalOutcome);
        Assert.Equal(Now.ToUnixTimeMilliseconds(), counted.Definition.UpdatedAtMs);
    }

    [Theory]
    [InlineData(ReminderScheduleType.Interval, Threshold - 1)]
    [InlineData(ReminderScheduleType.Cron, Threshold - 1)]
    // The rule is "at or above", so one more failure after the threshold gives the same result.
    [InlineData(ReminderScheduleType.Interval, Threshold)]
    public void A_series_at_the_threshold_is_saved_disabled_as_failed(ReminderScheduleType type, int failuresBefore)
    {
        var counted = ReminderSettlement.CountFailure(Definition(type, failuresBefore), Now);

        Assert.True(counted.ThresholdReached);
        Assert.Equal(failuresBefore + 1, counted.Count);
        Assert.False(counted.Definition.Enabled);
        Assert.Equal(ReminderTerminalOutcome.Failed, counted.Definition.TerminalOutcome);
    }

    [Fact]
    public void A_one_shot_at_the_threshold_stays_enabled_for_the_tombstone_step()
    {
        var counted = ReminderSettlement.CountFailure(Definition(ReminderScheduleType.OneShot, Threshold - 1), Now);

        Assert.True(counted.ThresholdReached);
        Assert.Equal(Threshold, counted.Count);
        Assert.True(counted.Definition.Enabled);
        Assert.Null(counted.Definition.TerminalOutcome);
    }

    [Fact]
    public void A_failure_below_the_threshold_does_not_enable_a_disabled_reminder()
    {
        var disabled = Definition(ReminderScheduleType.Interval, failuresBefore: 0) with
        {
            Enabled = false,
            TerminalOutcome = ReminderTerminalOutcome.Failed
        };

        var counted = ReminderSettlement.CountFailure(disabled, Now);

        Assert.False(counted.ThresholdReached);
        Assert.False(counted.Definition.Enabled);
        Assert.Equal(ReminderTerminalOutcome.Failed, counted.Definition.TerminalOutcome);
    }

    // ── The target of a settlement (design D5) ──

    [Fact]
    public void A_settlement_with_no_stored_definition_has_the_missing_target()
    {
        Assert.IsType<SettlementTarget.Missing>(ReminderSettlement.TargetOf(definition: null, EnvelopeDueAt(FireAt)));
    }

    [Fact]
    public void A_one_shot_whose_fire_time_is_the_due_time_of_the_occurrence_is_the_target_to_end()
    {
        var definition = Definition(ReminderScheduleType.OneShot, failuresBefore: 0);

        var target = ReminderSettlement.TargetOf(definition, EnvelopeDueAt(FireAt));

        Assert.Equal(new SettlementTarget.OneShot(definition), target);
        Assert.Same(definition, target.StoredDefinition);
    }

    [Fact]
    public void A_one_shot_with_another_fire_time_is_superseded()
    {
        var definition = Definition(ReminderScheduleType.OneShot, failuresBefore: 0);

        var target = ReminderSettlement.TargetOf(definition, EnvelopeDueAt(FireAt.AddMinutes(-10)));

        Assert.Equal(new SettlementTarget.Superseded(definition), target);
        Assert.Same(definition, target.StoredDefinition);
    }

    // The due time of a series occurrence never equals the first fire time of its definition, and a
    // series is never superseded: each occurrence belongs to the stored series.
    [Theory]
    [InlineData(ReminderScheduleType.Interval, 0)]
    [InlineData(ReminderScheduleType.Interval, 90)]
    [InlineData(ReminderScheduleType.Cron, 90)]
    public void A_recurring_definition_is_the_series_target_for_any_due_time(ReminderScheduleType type, int dueOffsetMinutes)
    {
        var definition = Definition(type, failuresBefore: 0);

        var target = ReminderSettlement.TargetOf(definition, EnvelopeDueAt(FireAt.AddMinutes(dueOffsetMinutes)));

        Assert.Equal(new SettlementTarget.Series(definition), target);
    }

    private static ReminderEnvelope<ReminderPayload> EnvelopeDueAt(DateTimeOffset due) => new(
        new ReminderEntity(ReminderManagerActor.ShardRegionName, ReminderManagerActor.EntityId),
        new ReminderKey("nightly-check"),
        due,
        ReminderDeadline.Infinite,
        new ReminderPayload { Id = new ReminderId("nightly-check") });

    private static ReminderDefinition Definition(ReminderScheduleType type, int failuresBefore) => new()
    {
        Id = new ReminderId("nightly-check"),
        Title = "Nightly check",
        Instructions = "Check the build.",
        Delivery = new ReminderDelivery { Kind = DeliveryKind.None },
        Schedule = new ReminderSchedule { Type = type, FireAt = FireAt },
        Audience = TrustAudience.Team,
        Boundary = TrustBoundary.Team,
        ConsecutiveFailures = failuresBefore,
        CreatedAt = Created,
        UpdatedAt = Created
    };
}

// -----------------------------------------------------------------------
// <copyright file="ReminderSettlementTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Actors.Reminders;
using Netclaw.Configuration;
using Xunit;

namespace Netclaw.Actors.Tests.Reminders;

/// <summary>
/// The failure count is the only stop condition of a reminder series, and it ends a one-shot into a tombstone.
/// These cases also kill the mutants of <see cref="ReminderSettlement.CountFailure"/>
/// (<c>scripts/run-mutation-gates.sh reminder-execution</c>).
/// </summary>
public sealed class ReminderSettlementTests
{
    private const int Threshold = ReminderManagerActor.FailurePauseThreshold;

    private static readonly DateTimeOffset Created = new(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = Created.AddHours(3);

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

    private static ReminderDefinition Definition(ReminderScheduleType type, int failuresBefore) => new()
    {
        Id = new ReminderId("nightly-check"),
        Title = "Nightly check",
        Instructions = "Check the build.",
        Delivery = new ReminderDelivery { Kind = DeliveryKind.None },
        Schedule = new ReminderSchedule { Type = type, FireAt = Created.AddHours(1) },
        Audience = TrustAudience.Team,
        Boundary = TrustBoundary.Team,
        ConsecutiveFailures = failuresBefore,
        CreatedAt = Created,
        UpdatedAt = Created
    };
}

// -----------------------------------------------------------------------
// <copyright file="TurnSilenceClockTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Microsoft.Extensions.Time.Testing;
using Netclaw.Actors.Sessions.Handlers;
using Xunit;

namespace Netclaw.Actors.Tests.Sessions;

/// <summary>
/// The check-in rule: an update ask after 5 minutes of silence and each 5 minutes after, tool withdrawal after
/// 20 minutes. Silence is time since the person saw output. A pending approval is not silence.
/// </summary>
public sealed class TurnSilenceClockTests
{
    private static readonly TimeSpan Status = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Withdraw = TimeSpan.FromMinutes(20);

    private const long CallId = 7;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-15T16:02:00Z"));

    private TurnSilenceClock Started()
    {
        var clock = new TurnSilenceClock(_time, Status, Withdraw);
        clock.StartTurn();
        return clock;
    }

    [Fact]
    public void No_update_ask_before_the_threshold()
    {
        var clock = Started();
        _time.Advance(Status - TimeSpan.FromSeconds(1));

        Assert.Equal(default, clock.Evaluate(approvalPending: false));
    }

    [Fact]
    public void An_update_ask_at_the_threshold_and_each_interval_after_it()
    {
        var clock = Started();

        _time.Advance(Status);
        Assert.True(clock.Evaluate(approvalPending: false).UpdateDue);
        Assert.False(clock.Evaluate(approvalPending: false).UpdateDue); // recorded as asked

        _time.Advance(Status - TimeSpan.FromSeconds(1));
        Assert.False(clock.Evaluate(approvalPending: false).UpdateDue);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(clock.Evaluate(approvalPending: false).UpdateDue);
    }

    [Fact]
    public void Visible_output_resets_silence()
    {
        var clock = Started();
        _time.Advance(TimeSpan.FromMinutes(4));
        clock.ObserveVisibleOutput();
        _time.Advance(TimeSpan.FromMinutes(4));

        Assert.Equal(default, clock.Evaluate(approvalPending: false));
    }

    [Fact]
    public void Update_asks_do_not_delay_withdrawal()
    {
        // Planted bug: an ask resets silence, so a model that ignores the asks never loses its tools.
        var clock = Started();
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(Status);
            var decision = clock.Evaluate(approvalPending: false);
            Assert.True(decision.UpdateDue);
            Assert.False(decision.Withdraw);
        }

        _time.Advance(Status);
        Assert.True(clock.Evaluate(approvalPending: false).Withdraw);
        Assert.True(clock.TakeWithdrawal(CallId, approvalPending: false));
    }

    [Fact]
    public void Withdrawal_is_taken_once()
    {
        var clock = Started();
        _time.Advance(Withdraw);
        clock.Evaluate(approvalPending: false);

        Assert.True(clock.TakeWithdrawal(CallId, approvalPending: false));
        Assert.False(clock.TakeWithdrawal(CallId + 1, approvalPending: false));
        _time.Advance(Withdraw);
        Assert.False(clock.Evaluate(approvalPending: false).Withdraw);
    }

    [Fact]
    public void Only_the_call_that_took_the_withdrawal_is_a_withdrawn_call()
    {
        var clock = Started();
        Assert.False(clock.IsWithdrawnCall(CallId));
        _time.Advance(Withdraw);
        clock.Evaluate(approvalPending: false);

        Assert.True(clock.TakeWithdrawal(CallId, approvalPending: false));

        Assert.True(clock.IsWithdrawnCall(CallId));
        Assert.False(clock.IsWithdrawnCall(CallId - 1));
        Assert.False(clock.IsWithdrawnCall(CallId + 1));
    }

    [Fact]
    public void A_request_that_did_not_take_the_withdrawal_is_not_a_withdrawn_call()
    {
        var clock = Started();
        _time.Advance(Withdraw - TimeSpan.FromSeconds(1));
        clock.Evaluate(approvalPending: false);

        Assert.False(clock.TakeWithdrawal(CallId, approvalPending: false));
        Assert.False(clock.IsWithdrawnCall(CallId));
    }

    [Fact]
    public void A_withdrawn_call_ends_with_its_turn()
    {
        var clock = Started();
        _time.Advance(Withdraw);
        clock.Evaluate(approvalPending: false);
        clock.TakeWithdrawal(CallId, approvalPending: false);

        clock.EndTurn();
        Assert.False(clock.IsWithdrawnCall(CallId));

        clock.StartTurn();
        Assert.False(clock.IsWithdrawnCall(CallId));
    }

    [Fact]
    public void Visible_output_before_the_request_cancels_a_pending_withdrawal()
    {
        var clock = Started();
        _time.Advance(Withdraw);
        Assert.True(clock.Evaluate(approvalPending: false).Withdraw);

        clock.ObserveVisibleOutput();

        Assert.False(clock.TakeWithdrawal(CallId, approvalPending: false));
    }

    [Fact]
    public void A_pending_approval_is_not_silence_and_resolution_restarts_from_zero()
    {
        var clock = Started();
        _time.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(default, clock.Evaluate(approvalPending: true));

        _time.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(default, clock.Evaluate(approvalPending: true));
        Assert.False(clock.TakeWithdrawal(CallId, approvalPending: true));
        Assert.False(clock.RequestUpdateForPerson(approvalPending: true));

        // Resolved: silence counts from this check, not from the turn start or the time before the prompt.
        Assert.Equal(default, clock.Evaluate(approvalPending: false));
        _time.Advance(Status - TimeSpan.FromSeconds(1));
        Assert.Equal(default, clock.Evaluate(approvalPending: false));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(clock.Evaluate(approvalPending: false).UpdateDue);
    }

    [Fact]
    public void A_withdrawal_that_was_pending_waits_while_an_approval_is_open()
    {
        var clock = Started();
        _time.Advance(Withdraw);
        Assert.True(clock.Evaluate(approvalPending: false).Withdraw);

        Assert.False(clock.TakeWithdrawal(CallId, approvalPending: true));
        // The approval resolved, which is output the person acted on, so the withdrawal no longer applies.
        Assert.False(clock.TakeWithdrawal(CallId, approvalPending: false));
    }

    [Fact]
    public void Person_input_asks_for_an_update_unless_output_came_in_the_last_minute()
    {
        var clock = Started();
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.False(clock.RequestUpdateForPerson(approvalPending: false));

        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.True(clock.RequestUpdateForPerson(approvalPending: false));
        Assert.False(clock.RequestUpdateForPerson(approvalPending: false)); // the ask is already recorded

        // The person request restarts the status cadence.
        _time.Advance(Status - TimeSpan.FromSeconds(1));
        Assert.False(clock.Evaluate(approvalPending: false).UpdateDue);
    }

    [Fact]
    public void An_ended_turn_makes_no_decision()
    {
        var clock = Started();
        clock.EndTurn();
        _time.Advance(Withdraw);

        Assert.Equal(default, clock.Evaluate(approvalPending: false));
        Assert.False(clock.RequestUpdateForPerson(approvalPending: false));
        Assert.False(clock.TakeWithdrawal(CallId, approvalPending: false));
    }

    [Fact]
    public void A_new_turn_clears_the_counts_and_the_spent_withdrawal()
    {
        var clock = Started();
        clock.ObserveToolCalls(3);
        _time.Advance(Withdraw);
        clock.Evaluate(approvalPending: false);
        clock.TakeWithdrawal(CallId, approvalPending: false);

        clock.StartTurn();

        Assert.Equal(0, clock.ToolCallCount);
        _time.Advance(Withdraw);
        Assert.True(clock.Evaluate(approvalPending: false).Withdraw);
    }

    [Fact]
    public void A_due_update_is_taken_once_by_the_next_request()
    {
        var clock = Started();
        Assert.Null(clock.TakeUpdateRequest(approvalPending: false));
        _time.Advance(Status);
        clock.Evaluate(approvalPending: false);

        Assert.Equal(CheckInUpdateReason.Silence, clock.TakeUpdateRequest(approvalPending: false));
        Assert.Null(clock.TakeUpdateRequest(approvalPending: false));
    }

    [Fact]
    public void Model_text_before_the_request_cancels_a_due_update()
    {
        var clock = Started();
        _time.Advance(Status);
        clock.Evaluate(approvalPending: false);

        clock.ObserveVisibleOutput();

        Assert.Null(clock.TakeUpdateRequest(approvalPending: false));
    }

    [Fact]
    public void Person_input_asks_with_its_own_reason()
    {
        var clock = Started();
        _time.Advance(TimeSpan.FromMinutes(2));

        Assert.True(clock.RequestUpdateForPerson(approvalPending: false));

        Assert.Equal(CheckInUpdateReason.PersonWrote, clock.TakeUpdateRequest(approvalPending: false));
    }

    [Fact]
    public void No_update_ask_goes_out_while_an_approval_is_open()
    {
        var clock = Started();
        _time.Advance(Status);
        clock.Evaluate(approvalPending: false);

        Assert.Null(clock.TakeUpdateRequest(approvalPending: true));
    }

    [Fact]
    public void Thresholds_are_validated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TurnSilenceClock(_time, TimeSpan.Zero, Withdraw));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TurnSilenceClock(_time, Withdraw, Status));
    }
}

// -----------------------------------------------------------------------
// <copyright file="TurnSilenceClock.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
namespace Netclaw.Actors.Sessions.Handlers;

/// <summary>
/// Owns the check-in decision for one parent session turn. Silence is the time since the person last saw output
/// from the turn. After <c>statusEvery</c> of silence the next model request asks the model for a short update in
/// plain words, and again after each further <c>statusEvery</c>. The model writes the update, so the person reads
/// model text, not a Netclaw status line. After <c>withdrawAfter</c> of silence the next model request has its tools
/// withdrawn. An ask does not reset silence; only output that the person sees does, so a model that ignores the asks
/// still reaches the withdrawal. Time while an approval is pending is not silence: the person sees the prompt and
/// controls the wait.
/// </summary>
internal sealed class TurnSilenceClock
{
    // A person who writes "hmm?" right after an update has the update. Skip the ask in that window.
    internal static readonly TimeSpan PersonRequestQuietWindow = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time;
    private readonly TimeSpan _statusEvery;
    private readonly TimeSpan _withdrawAfter;

    private DateTimeOffset _turnStart;
    private DateTimeOffset _lastVisible;
    private DateTimeOffset _lastAsk;
    private CheckInUpdateReason? _updateDue;
    private bool _approvalPending;
    private bool _withdrawPending;
    private bool _withdrawTaken;
    private long? _withdrawnCallId;

    public TurnSilenceClock(TimeProvider time, TimeSpan statusEvery, TimeSpan withdrawAfter)
    {
        if (statusEvery <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(statusEvery), statusEvery, "The status interval must be positive.");
        if (withdrawAfter < statusEvery)
            throw new ArgumentOutOfRangeException(nameof(withdrawAfter), withdrawAfter, "The withdrawal threshold must be at least the status interval.");
        _time = time;
        _statusEvery = statusEvery;
        _withdrawAfter = withdrawAfter;
    }

    public bool Active { get; private set; }

    public TimeSpan WithdrawAfter => _withdrawAfter;

    public int ToolCallCount { get; private set; }

    public TimeSpan Elapsed => _time.GetUtcNow() - _turnStart;

    public TimeSpan Silence => _time.GetUtcNow() - _lastVisible;

    public void StartTurn()
    {
        var now = _time.GetUtcNow();
        Active = true;
        _turnStart = _lastVisible = _lastAsk = now;
        _updateDue = null;
        _approvalPending = false;
        _withdrawPending = false;
        _withdrawTaken = false;
        _withdrawnCallId = null;
        ToolCallCount = 0;
    }

    public void EndTurn()
    {
        Active = false;
        _withdrawnCallId = null;
    }

    /// <summary>The person saw output: model text, an approval prompt, or a file. Silence starts again.</summary>
    public void ObserveVisibleOutput()
    {
        if (!Active)
            return;
        _lastVisible = _lastAsk = _time.GetUtcNow();
        _withdrawPending = false;
        _updateDue = null;
    }

    // The caller reads the approval state from its owner on each check, so a missed request or decision cannot
    // leave the clock paused. When the last approval resolves, silence starts again from zero.
    private void SyncApproval(bool approvalPending)
    {
        if (_approvalPending && !approvalPending)
            ObserveVisibleOutput();
        _approvalPending = approvalPending;
    }

    public void ObserveToolCalls(int count)
    {
        if (!Active)
            return;
        ToolCallCount += count;
    }

    /// <summary>
    /// The periodic check. A true <see cref="CheckInDecision.UpdateDue"/> means the check recorded a new ask for the
    /// next model request. An ask and a withdrawal stay pending until the next request or visible output.
    /// </summary>
    public CheckInDecision Evaluate(bool approvalPending)
    {
        if (!Active)
            return default;
        SyncApproval(approvalPending);
        if (_approvalPending)
            return default;

        var now = _time.GetUtcNow();
        if (!_withdrawTaken && now - _lastVisible >= _withdrawAfter)
            _withdrawPending = true;

        var updateDue = now - Latest(_lastVisible, _lastAsk) >= _statusEvery;
        if (updateDue)
        {
            _lastAsk = now;
            _updateDue ??= CheckInUpdateReason.Silence;
        }
        return new CheckInDecision(updateDue, _withdrawPending);
    }

    /// <summary>
    /// Person input joined the running turn. True means the next model request asks the model to answer the person.
    /// </summary>
    public bool RequestUpdateForPerson(bool approvalPending)
    {
        if (!Active)
            return false;
        SyncApproval(approvalPending);
        if (_approvalPending)
            return false;
        var now = _time.GetUtcNow();
        if (now - Latest(_lastVisible, _lastAsk) < PersonRequestQuietWindow)
            return false;
        _lastAsk = now;
        _updateDue = CheckInUpdateReason.PersonWrote;
        return true;
    }

    /// <summary>The reason to ask the next model request for an update, once. Null when no ask is due.</summary>
    public CheckInUpdateReason? TakeUpdateRequest(bool approvalPending)
    {
        if (!Active)
            return null;
        SyncApproval(approvalPending);
        if (_approvalPending)
            return null;
        var reason = _updateDue;
        _updateDue = null;
        return reason;
    }

    // <check-in-withdrawal>
    // The focused mutation gate covers this span. A wrong answer here either runs a tool call that the model made
    // after its tools were withdrawn, or removes the tools of a turn that is not silent.

    /// <summary>
    /// True once, for the model request that must run without tools. The clock records the call ID of that request,
    /// so that <see cref="IsWithdrawnCall"/> can stop its tool calls.
    /// </summary>
    public bool TakeWithdrawal(long callId, bool approvalPending)
    {
        if (!Active)
            return false;
        SyncApproval(approvalPending);
        if (_approvalPending || !_withdrawPending)
            return false;
        _withdrawPending = false;
        _withdrawTaken = true;
        _withdrawnCallId = callId;
        return true;
    }

    /// <summary>True when the response belongs to the request that had its tools withdrawn in this turn.</summary>
    public bool IsWithdrawnCall(long callId) => Active && _withdrawnCallId == callId;
    // </check-in-withdrawal>

    private static DateTimeOffset Latest(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
}

internal readonly record struct CheckInDecision(bool UpdateDue, bool Withdraw);

internal enum CheckInUpdateReason
{
    Silence,
    PersonWrote
}

/// <summary>The periodic check of the turn's silence clock. Local to the session actor; never persisted.</summary>
internal sealed class CheckInTick : Akka.Actor.INoSerializationVerificationNeeded
{
    public static readonly CheckInTick Instance = new();

    private CheckInTick() { }
}

/// <summary>Person-facing and model-facing text of the check-in rule.</summary>
internal static class CheckInMessages
{
    // Model-facing. Sent with one request only; it does not enter the history. The model writes the update, so the
    // person reads plain words about the work, not a Netclaw status line.
    public static string UpdateNudge(CheckInUpdateReason reason, TimeSpan silence)
    {
        var why = reason == CheckInUpdateReason.PersonWrote
            ? "The person wrote to you while you worked."
            : $"The person has seen no update from you for {FormatDuration(silence)}.";
        return why + " In this response, write one or two plain sentences for the person: what you found so far and "
               + "what you do next. Do not list tool calls. You can call tools in the same response.";
    }

    // Person-facing. The model ended a withdrawn-tools turn without text.
    public static string FallbackLine(TimeSpan withdrawAfter)
        => $"I stopped after {FormatDuration(withdrawAfter)} without an update, and I did not write a summary. "
           + "Reply in this thread to continue the work.";

    // Model-facing. Sent with the one request that has its tools withdrawn. It does not enter the history.
    public static string WithdrawNudge(TimeSpan withdrawAfter)
        => $"Netclaw paused your tools: the person has seen no update for {FormatDuration(withdrawAfter)}. "
           + "Do not call tools. Write your reply now:\n"
           + "- what you found so far\n"
           + "- what you did not finish\n"
           + "- what you need from the person to continue";

    internal static string FormatDuration(TimeSpan span)
    {
        var minutes = Math.Max(0, (int)span.TotalMinutes);
        if (minutes < 60)
            return $"{minutes} min";
        var hours = minutes / 60;
        var rest = minutes % 60;
        return rest == 0 ? $"{hours} h" : $"{hours} h {rest} min";
    }
}

// -----------------------------------------------------------------------
// <copyright file="TurnSilenceClock.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.RegularExpressions;
using Netclaw.Security;

namespace Netclaw.Actors.Sessions.Handlers;

/// <summary>
/// Owns the check-in decision for one parent session turn. Silence is the time since the person last saw output
/// from the turn. After <c>statusEvery</c> of silence the turn posts a Netclaw status line, and again after each
/// further <c>statusEvery</c>. After <c>withdrawAfter</c> of silence the next model request has its tools withdrawn.
/// A status line restarts the status cadence but does not reset silence, so status lines cannot delay withdrawal.
/// Time while an approval is pending is not silence: the person sees the prompt and controls the wait.
/// The state is actor-local and not durable. Process recovery starts a new clock.
/// </summary>
internal sealed class TurnSilenceClock
{
    // A person who writes "hmm?" right after an update has the update. Skip the status line in that window.
    internal static readonly TimeSpan PersonRequestQuietWindow = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time;
    private readonly TimeSpan _statusEvery;
    private readonly TimeSpan _withdrawAfter;

    private DateTimeOffset _turnStart;
    private DateTimeOffset _lastVisible;
    private DateTimeOffset _lastStatus;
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

    public string? LatestStep { get; private set; }

    public TimeSpan Elapsed => _time.GetUtcNow() - _turnStart;

    public void StartTurn()
    {
        var now = _time.GetUtcNow();
        Active = true;
        _turnStart = _lastVisible = _lastStatus = now;
        _approvalPending = false;
        _withdrawPending = false;
        _withdrawTaken = false;
        _withdrawnCallId = null;
        ToolCallCount = 0;
        LatestStep = null;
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
        _lastVisible = _lastStatus = _time.GetUtcNow();
        _withdrawPending = false;
    }

    // The caller reads the approval state from its owner on each check, so a missed request or decision cannot
    // leave the clock paused. When the last approval resolves, silence starts again from zero.
    private void SyncApproval(bool approvalPending)
    {
        if (_approvalPending && !approvalPending)
            ObserveVisibleOutput();
        _approvalPending = approvalPending;
    }

    public void ObserveToolCalls(int count, string? latestStep)
    {
        if (!Active)
            return;
        ToolCallCount += count;
        LatestStep = latestStep;
    }

    /// <summary>
    /// The periodic check. A true <see cref="CheckInDecision.PostStatus"/> records the status line as posted, so the
    /// caller must post it. A withdrawal stays pending until <see cref="TakeWithdrawal"/> or visible output.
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

        var postStatus = now - Latest(_lastVisible, _lastStatus) >= _statusEvery;
        if (postStatus)
            _lastStatus = now;
        return new CheckInDecision(postStatus, _withdrawPending);
    }

    /// <summary>
    /// Person input joined the running turn. True means post a status line now. The clock records it as posted.
    /// </summary>
    public bool RequestStatusForPerson(bool approvalPending)
    {
        if (!Active)
            return false;
        SyncApproval(approvalPending);
        if (_approvalPending)
            return false;
        var now = _time.GetUtcNow();
        if (now - Latest(_lastVisible, _lastStatus) < PersonRequestQuietWindow)
            return false;
        _lastStatus = now;
        return true;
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

internal readonly record struct CheckInDecision(bool PostStatus, bool Withdraw);

/// <summary>The periodic check of the turn's silence clock. Local to the session actor; never persisted.</summary>
internal sealed class CheckInTick : Akka.Actor.INoSerializationVerificationNeeded
{
    public static readonly CheckInTick Instance = new();

    private CheckInTick() { }
}

/// <summary>Person-facing and model-facing text of the check-in rule.</summary>
internal static partial class CheckInMessages
{
    internal const int MaxStepChars = 140;

    // Person-facing. Netclaw text, not model text. It never shows tool arguments or results.
    public static string StatusLine(TimeSpan elapsed, int toolCalls, string? latestStep)
    {
        var line = $"Still working: {FormatDuration(elapsed)} so far, {toolCalls} tool {(toolCalls == 1 ? "call" : "calls")}.";
        return latestStep is null ? line : $"{line} Latest step: {latestStep}";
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

    /// <summary>
    /// The latest step for a status line: the model's <c>_rationale</c> for the call, or the tool name. The
    /// rationale is model text for this audience, but it can quote a value from the work, so it passes the shared
    /// secret redactor before it reaches the channel.
    /// </summary>
    public static string LatestStep(string toolName, string? rationale)
    {
        if (string.IsNullOrWhiteSpace(rationale))
            return toolName;
        var flat = Whitespace().Replace(SecretOutputRedactor.Redact(rationale), " ").Trim();
        return flat.Length == 0 ? toolName : TextTruncation.EllipsisAppend(flat, MaxStepChars);
    }

    internal static string FormatDuration(TimeSpan span)
    {
        var minutes = Math.Max(0, (int)span.TotalMinutes);
        if (minutes < 60)
            return $"{minutes} min";
        var hours = minutes / 60;
        var rest = minutes % 60;
        return rest == 0 ? $"{hours} h" : $"{hours} h {rest} min";
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

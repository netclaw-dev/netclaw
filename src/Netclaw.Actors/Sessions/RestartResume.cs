// -----------------------------------------------------------------------
// <copyright file="RestartResume.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Actors.Channels;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Sessions.Handlers;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Sessions;

/// <summary>A restart reminder arrived. The record holds the actor-local facts that the durable state does not hold.</summary>
/// <param name="TurnRuns">A model turn or a compaction runs.</param>
/// <param name="ApprovalParked">An approval of the parent session is open.</param>
/// <param name="ConsentPaused">An open request of a child pauses automated input.</param>
/// <param name="Selected">The inputs that the running turn selected.</param>
/// <param name="Authorized">The held continuation inputs that an earlier restart reminder authorized.</param>
internal sealed record ResumeAfterRestart(
    SessionId SessionId, bool TurnRuns, bool ApprovalParked, bool ConsentPaused,
    IReadOnlyCollection<InputId> Selected, IReadOnlyCollection<InputId> Authorized, long NowMs);

/// <summary>What the session does with a restart reminder. The actor queues, persists, and then executes the outcome.</summary>
/// <param name="Queue">The inputs that wait in the queue for a later turn, in admission order.</param>
/// <param name="Events">The events to persist. The type permits no <see cref="InputAdmitted"/>: the reminder is not an input.</param>
/// <param name="Damaged">The inputs with an authority record that does not parse. They stay pending and never run (#2576).</param>
internal sealed record RestartResumeDecision(
    RestartResumeOutcome Outcome,
    IReadOnlyList<InputAdmitted> Queue,
    IReadOnlyList<ContinuationAuthorized> Events,
    IReadOnlyList<InputAdmitted> Damaged);

/// <summary>The one reply to a restart reminder, and the turn that it starts, if any.</summary>
internal closed record RestartResumeOutcome
{
    /// <summary>A turn runs already. The queued inputs run after it.</summary>
    internal sealed record WaitsForTurn : RestartResumeOutcome;

    /// <summary>No turn starts for this reminder.</summary>
    internal sealed record NothingToResume : RestartResumeOutcome;

    /// <summary>The first pending input has a damaged authority, so nothing runs.</summary>
    internal sealed record Refused(string Reason) : RestartResumeOutcome;

    /// <summary>One turn runs <paramref name="Leading"/> under <paramref name="Authority"/>. The inputs in
    /// <paramref name="Behind"/> join the queue when the turn has its inputs.</summary>
    internal sealed record StartsTurn(
        TurnContext Authority, IReadOnlyList<InputAdmitted> Leading, IReadOnlyList<InputAdmitted> Behind) : RestartResumeOutcome;
}

/// <summary>Decides which stored inputs a restart reminder resumes. It is a pure function of the state and the command.</summary>
internal static class RestartResume
{
    public static RestartResumeDecision Decide(SessionState state, ResumeAfterRestart command)
    {
        var pending = state.GetExecutablePendingInputs();

        // For example, the turn of an orphan notice that recovery started. The normal drain runs the queued inputs after
        // it, each under its own recorded source. The reminder resumes no leading input, so nothing refuses it (#2576).
        if (command.TurnRuns)
        {
            var (waiting, unreadable) = SessionInputFlow.SplitByAuthority(
                pending.Where(input => !command.Selected.Contains(input.InputId)));
            return new RestartResumeDecision(new RestartResumeOutcome.WaitsForTurn(), Inputs(waiting), [], unreadable);
        }

        // An open approval owns the next turn: the answer ends the wait, and the inputs that wait behind it are queued
        // already. A resume now would start a model turn while the tool batch is parked.
        if (command.ApprovalParked)
            return new RestartResumeDecision(new RestartResumeOutcome.NothingToResume(), [], [], []);

        // N1 (durable-child-park-recovery): an open parked request holds automated input and child notices, also the
        // continuation of an automation turn. The reminder starts no turn for them. They run after the last answer.
        // Recovery leaves a held continuation out of the queue, so this fresh reminder queues it (#2659 design D3), and
        // the journal keeps that authority for a recovery after a passivation.
        InputAdmitted[] continuations = [];
        IReadOnlyList<InputAdmitted> damaged = [];
        if (command.ConsentPaused)
        {
            (var held, pending, damaged) = ChildConsentPause.Split(pending);
            continuations = [.. held.Where(input => SessionInputFlow.IsContinuation(input) && !command.Selected.Contains(input.InputId))];
        }

        ContinuationAuthorized[] authorized = [.. continuations
            .Where(input => !command.Authorized.Contains(input.InputId))
            .Select(input => new ContinuationAuthorized { SessionId = command.SessionId, InputId = input.InputId, AuthorizedAtMs = command.NowMs })];
        if (pending.Count == 0)
            return new RestartResumeDecision(new RestartResumeOutcome.NothingToResume(), continuations, authorized, damaged);

        // One turn serves one requester. The resume takes the leading inputs of the first requester. The other inputs
        // wait in the queue and run in their own turns, in admission order.
        var leading = SessionExecutionLifetime.ValidateRestartResume(pending);
        if (leading.Context is not { } authority)
            return new RestartResumeDecision(
                new RestartResumeOutcome.Refused(leading.Reason ?? "invalid stored authority"), continuations, authorized, damaged);

        var (behind, broken) = SessionInputFlow.SplitByAuthority(pending.Skip(leading.ResumeCount));
        return new RestartResumeDecision(
            new RestartResumeOutcome.StartsTurn(authority, [.. pending.Take(leading.ResumeCount)], Inputs(behind)),
            continuations, authorized, [.. damaged, .. broken]);
    }

    private static InputAdmitted[] Inputs(IReadOnlyList<(InputAdmitted Input, TurnContext Authority)> parsed)
        => [.. parsed.Select(static pair => pair.Input)];
}

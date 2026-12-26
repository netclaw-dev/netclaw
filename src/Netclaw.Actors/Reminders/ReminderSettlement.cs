// -----------------------------------------------------------------------
// <copyright file="ReminderSettlement.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Reminders;

namespace Netclaw.Actors.Reminders;

/// <summary>
/// What the stored reminder is to the occurrence that a run settled (design D5). A settlement changes
/// only the definition that the occurrence belongs to.
/// </summary>
internal closed record SettlementTarget
{
    /// <summary>No definition is stored. A cancel deleted it during the run.</summary>
    public sealed record Missing : SettlementTarget;

    /// <summary>
    /// The stored one-shot is not the one that ran. Another save replaced the definition during the run,
    /// so the settlement must not change it.
    /// </summary>
    public sealed record Superseded(ReminderDefinition Definition) : SettlementTarget;

    /// <summary>The stored one-shot is the one that ran, so the settled occurrence can end it.</summary>
    public sealed record OneShot(ReminderDefinition Definition) : SettlementTarget;

    /// <summary>A recurring reminder. The settled occurrence is one of its series.</summary>
    public sealed record Series(ReminderDefinition Definition) : SettlementTarget;

    /// <summary>The stored definition, or null when no definition is stored.</summary>
    public ReminderDefinition? StoredDefinition => this switch
    {
        Missing => null,
        Superseded superseded => superseded.Definition,
        OneShot oneShot => oneShot.Definition,
        Series series => series.Definition,
    };
}

/// <summary>
/// The pure rules of reminder settlement. <see cref="ReminderManagerActor"/> owns the effects: it saves
/// the definition, settles the envelope, and sends the alerts.
/// </summary>
internal static class ReminderSettlement
{
    /// <summary>
    /// A stored reminder after one more counted failure.
    /// </summary>
    /// <param name="Definition">The definition to save. Its failure count includes this failure.</param>
    /// <param name="ThresholdReached">
    /// True when the count is at <see cref="ReminderManagerActor.FailurePauseThreshold"/> or above it.
    /// </param>
    internal readonly record struct CountedFailure(ReminderDefinition Definition, bool ThresholdReached)
    {
        public int Count => Definition.ConsecutiveFailures;
    }

    /// <summary>
    /// Names the target of a settlement. <paramref name="definition"/> is the definition that the store
    /// holds at settlement time, and <paramref name="envelope"/> is the occurrence that ran.
    /// </summary>
    internal static SettlementTarget TargetOf(ReminderDefinition? definition, ReminderEnvelope<ReminderPayload> envelope)
    {
        if (definition is null)
            return new SettlementTarget.Missing();

        if (definition.Schedule.Type != ReminderScheduleType.OneShot)
            return new SettlementTarget.Series(definition);

        return ReminderManagerActor.SettledOccurrenceIsCurrent(definition, envelope)
            ? new SettlementTarget.OneShot(definition)
            : new SettlementTarget.Superseded(definition);
    }

    /// <summary>
    /// Counts one failure against a stored reminder. An execution failure and a schedule failure share this
    /// count, so they share this rule.
    /// </summary>
    internal static CountedFailure CountFailure(ReminderDefinition definition, DateTimeOffset now)
    {
        var count = definition.ConsecutiveFailures + 1;
        var thresholdReached = count >= ReminderManagerActor.FailurePauseThreshold;

        // A one-shot that reaches the threshold ends into a tombstone. It is not saved as a disabled
        // definition, because its fire time is in the past and enable could never run it.
        var disables = thresholdReached && definition.Schedule.Type != ReminderScheduleType.OneShot;

        return new CountedFailure(
            definition with
            {
                ConsecutiveFailures = count,
                Enabled = disables ? false : definition.Enabled,
                TerminalOutcome = disables ? ReminderTerminalOutcome.Failed : definition.TerminalOutcome,
                UpdatedAtMs = now.ToUnixTimeMilliseconds()
            },
            thresholdReached);
    }
}

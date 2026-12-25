// -----------------------------------------------------------------------
// <copyright file="ReminderSettlement.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
namespace Netclaw.Actors.Reminders;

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

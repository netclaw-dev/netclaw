// -----------------------------------------------------------------------
// <copyright file="ReminderRunOutcome.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Actors.Channels;

namespace Netclaw.Actors.Reminders;

/// <summary>
/// How one reminder run ended. <see cref="ReminderExecutionActor"/> reports it, and
/// <see cref="ReminderManagerActor"/> settles the occurrence from it.
/// </summary>
internal closed record ReminderRunOutcome
{
    /// <summary>The run did its work. The occurrence is acknowledged.</summary>
    public sealed record Succeeded : ReminderRunOutcome;

    /// <summary>
    /// Authorization denied a tool call of the run. A denial is not a failure: it is deterministic, so a retry
    /// cannot help, and the model may have finished another way. The occurrence is acknowledged.
    /// </summary>
    public sealed record Denied(string Reason) : ReminderRunOutcome;

    /// <summary>
    /// The run failed, and the occurrence is retried. <paramref name="Reason"/> can be blank, because it can be
    /// the message of an exception. The history keeps it as it is, and the manager gives the alert a default text.
    /// </summary>
    public sealed record Failed(string Reason) : ReminderRunOutcome;

    /// <summary>
    /// Decides the outcome of a run whose session turn completed. <paramref name="output"/> holds what the turn
    /// did, and <paramref name="definition"/> holds the delivery policy.
    /// </summary>
    internal static ReminderRunOutcome OfCompletedTurn(ExecutionOutputAccumulator output, ReminderDefinition definition)
    {
        var notifyFailure = output.BuildNotifyFailureMessage(
            definition.Delivery.Kind == DeliveryKind.Channel,
            definition.DeliveryRequired);

        // A delivery failure is retried, also when another call was denied. A denied notification is a denial:
        // nothing was sent, but the retry would get the same denial.
        if (notifyFailure is not null && !output.NotifyDenied)
            return new Failed(notifyFailure);

        return output.DeniedCallMessage is { } denial ? new Denied(denial) : new Succeeded();
    }
}

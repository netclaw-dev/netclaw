// -----------------------------------------------------------------------
// <copyright file="SlackReminderTargetResolver.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Actors.Reminders;

namespace Netclaw.Channels.Slack;

/// <summary>
/// <see cref="IReminderTargetResolver"/> implementation that delegates to
/// <see cref="ISlackTargetResolver"/>. Lives in the Slack transport assembly
/// so <c>Netclaw.Actors</c> stays transport-agnostic.
/// </summary>
public sealed class SlackReminderTargetResolver(ISlackTargetResolver slackResolver) : IReminderTargetResolver
{
    public string Transport => "slack";

    public Task<ReminderTargetResolution> ResolveAsync(string target, CancellationToken ct = default)
        => slackResolver.ResolveAsync(target, ct);
}

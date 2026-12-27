// -----------------------------------------------------------------------
// <copyright file="IReminderTargetResolver.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
namespace Netclaw.Actors.Reminders;

/// <summary>
/// Result of the resolution of a reminder notification target that a user or an LLM supplies.
/// </summary>
public closed record ReminderTargetResolution
{
    /// <summary>The target is a channel. <paramref name="Id"/> is the canonical routing identifier of the transport.</summary>
    public sealed record Channel(string Id) : ReminderTargetResolution;

    /// <summary>The target is a user. <paramref name="Id"/> is the canonical routing identifier of the transport.</summary>
    public sealed record User(string Id) : ReminderTargetResolution;

    /// <summary>The resolver did not accept the target. The model reads <paramref name="Reason"/>.</summary>
    public sealed record Unresolved(string Reason) : ReminderTargetResolution;
}

/// <summary>
/// Resolves a user- or LLM-supplied reminder notification target
/// (channel name, user handle, or raw channel/user ID) into a canonical
/// identifier that can be persisted on a <see cref="ReminderDefinition"/>.
/// Keyed by <see cref="Transport"/> so multiple transports can be registered.
/// </summary>
public interface IReminderTargetResolver
{
    /// <summary>
    /// Transport identifier (e.g., "slack", "discord"). Used to dispatch
    /// resolution requests to the correct resolver at set_reminder time.
    /// </summary>
    string Transport { get; }

    Task<ReminderTargetResolution> ResolveAsync(string target, CancellationToken ct = default);
}

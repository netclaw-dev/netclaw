// -----------------------------------------------------------------------
// <copyright file="ApprovalClickPath.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Actors.Protocol;

namespace Netclaw.Actors.Tests.Channels.Contracts;

/// <summary>
/// One approval button, as the binding gave it to the reply client of the platform. <paramref name="Payload"/> is the
/// exact text that the platform keeps for the button and sends back on a click.
/// </summary>
public sealed record PostedApprovalButton(string Payload);

/// <summary>
/// The path of an approval button on one channel: the real channel posts the prompt, and a click goes back through the
/// real decode code of the channel. Only the connection to the platform is a fake.
/// </summary>
public abstract class ApprovalClickPath : IAsyncDisposable
{
    /// <summary>The session of the thread that holds the prompt.</summary>
    public abstract SessionId SessionId { get; }

    /// <summary>A person that the channel options permit.</summary>
    public abstract string PersonId { get; }

    /// <summary>The buttons of the posted prompt, in post order. The list is empty before the post.</summary>
    public abstract IReadOnlyList<PostedApprovalButton> GetPostedButtons();

    /// <summary>Asserts that the platform accepts the posted prompt. State each limit and its source.</summary>
    public abstract void AssertPlatformLimits();

    /// <summary>Sends the exact payload of <paramref name="button"/> as a click by <see cref="PersonId"/>.</summary>
    public abstract Task ClickAsync(PostedApprovalButton button, CancellationToken ct);

    public abstract ValueTask DisposeAsync();
}

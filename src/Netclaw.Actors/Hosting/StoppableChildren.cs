// -----------------------------------------------------------------------
// <copyright file="StoppableChildren.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Actor;
using Akka.Actor.Internal;
using Akka.Event;

namespace Netclaw.Actors.Hosting;

/// <summary>An idle child asks its parent for permission to stop.</summary>
public sealed record StopRequest : INoSerializationVerificationNeeded
{
    public static readonly StopRequest Instance = new();
}

/// <summary>
/// The parent answers a <see cref="StopRequest"/>. The child already received each message that the parent forwarded
/// before, and the parent holds each later one. The child stops, or it answers <see cref="StopWithdrawn"/>.
/// </summary>
public sealed record StopGranted : INoSerializationVerificationNeeded
{
    public static readonly StopGranted Instance = new();
}

/// <summary>The child received work after its <see cref="StopRequest"/>, so it does not stop.</summary>
public sealed record StopWithdrawn : INoSerializationVerificationNeeded
{
    public static readonly StopWithdrawn Instance = new();
}

/// <summary>
/// Forwards messages to named children, and lets an idle child stop without the loss of a message.
/// <para>
/// A child that stops by itself drops each message in its mailbox. <c>Context.Child</c> also returns that child until
/// it terminates, so its parent sends it more messages that nobody reads. The senders get no error. A child of this
/// class therefore asks first:
/// </para>
/// <code>
/// child  -> parent  StopRequest     the parent holds new messages for this child
/// parent -> child   StopGranted     the child handled each message before this one
/// child stops                       the parent forwards the held messages to a new child
/// child  -> parent  StopWithdrawn   or: the parent forwards the held messages to the same child
/// </code>
/// <para>
/// The parent calls <see cref="Grant"/> for <see cref="StopRequest"/>, and <see cref="Release"/> for
/// <see cref="StopWithdrawn"/> and <see cref="Terminated"/>. All calls run on the thread of the parent.
/// A child that fails, or that stops with no request, can still lose the messages in its mailbox.
/// </para>
/// <para>
/// The parent uses <see cref="SupervisorStrategy"/> for its children. A restart keeps the child, but it drops the
/// message that failed. When that message is <see cref="StopGranted"/>, the new instance does not know of the hold,
/// and no <see cref="StopWithdrawn"/> or <see cref="Terminated"/> ends it. A child that fails during a hold
/// therefore stops, and its held messages go to a new child.
/// </para>
/// </summary>
public sealed class StoppableChildren(IActorContext context)
{
    private readonly Dictionary<string, PendingStop> _pendingStops = new(StringComparer.Ordinal);
    private readonly ILoggingAdapter _log = context.GetLogger();

    /// <summary>The default strategy, except that a child with a pending stop does not restart.</summary>
    public SupervisorStrategy SupervisorStrategy => field ??= new StopDuringHold(this);

    /// <summary>
    /// Forwards <paramref name="message"/> to the child <paramref name="name"/>. The first message creates the child.
    /// </summary>
    public void Forward(string name, Func<Props> props, object message)
    {
        if (_pendingStops.TryGetValue(name, out var stop))
            stop.Held.Add(new HeldMessage(props, message, context.Sender));
        else
            GetOrCreate(name, props).Forward(message);
    }

    /// <summary>Returns the child <paramref name="name"/>. Creates and watches it when it does not exist.</summary>
    public IActorRef GetOrCreate(string name, Func<Props> props)
    {
        var child = context.Child(name);
        return child.IsNobody() ? context.Watch(context.ActorOf(props(), name)) : child;
    }

    /// <summary>Holds new messages for <paramref name="child"/> and lets it stop.</summary>
    public void Grant(IActorRef child)
    {
        var name = child.Path.Name;
        if (context.Child(name).Equals(child) && _pendingStops.TryAdd(name, new PendingStop(child)))
            child.Tell(StopGranted.Instance);
    }

    /// <summary>
    /// Ends the hold for <paramref name="child"/>. The held messages go, in order, to that child when it withdrew its
    /// request, or to a new child when it terminated.
    /// </summary>
    public void Release(IActorRef child)
    {
        var name = child.Path.Name;
        if (!_pendingStops.TryGetValue(name, out var stop) || !stop.Child.Equals(child))
            return;

        _pendingStops.Remove(name);
        if (stop.Held.Count > 0)
            _log.Info("child_stop_held_messages child={Child} count={Count}", name, stop.Held.Count);
        foreach (var held in stop.Held)
            GetOrCreate(name, held.Props).Tell(held.Message, held.Sender);
    }

    private bool Holds(IActorRef child)
        => _pendingStops.TryGetValue(child.Path.Name, out var stop) && stop.Child.Equals(child);

    // The parent handles the failure of a child on its own thread, so the read of the holds is safe.
    private sealed class StopDuringHold(StoppableChildren owner) : OneForOneStrategy(DefaultDecider)
    {
        public override void ProcessFailure(
            IActorContext context,
            bool restart,
            IActorRef child,
            Exception cause,
            ChildRestartStats stats,
            IReadOnlyCollection<ChildRestartStats> children)
        {
            if (restart && owner.Holds(child))
            {
                owner._log.Warning("child_failed_during_stop_hold child={Child}, the child stops", child.Path.Name);
                restart = false;
            }

            base.ProcessFailure(context, restart, child, cause, stats, children);
        }
    }

    private sealed record PendingStop(IActorRef Child)
    {
        public List<HeldMessage> Held { get; } = [];
    }

    private sealed record HeldMessage(Func<Props> Props, object Message, IActorRef Sender);
}

// -----------------------------------------------------------------------
// <copyright file="CursorGateJournal.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Collections.Immutable;
using Akka;
using Akka.Actor;
using Akka.Persistence;
using Akka.Persistence.Journal;
using Netclaw.Actors.Channels;

namespace Netclaw.Actors.Tests.Channels.TestHelpers;

/// <summary>
/// An in-memory journal that can hold each <see cref="CursorAdvanced"/> write. A test uses it to send messages to a
/// binding actor between the end of a turn and the durable cursor write. With no gate, it is the stock journal.
/// </summary>
public sealed class CursorGateJournal : MemoryJournal
{
    private Hold? _hold;

    /// <summary>
    /// Holds every later cursor write until <paramref name="Release"/> completes. The journal replies
    /// <see cref="Done"/>, and then sends each held <see cref="CursorAdvanced"/> to <paramref name="Observer"/>.
    /// </summary>
    public sealed record Hold(IActorRef Observer, Task Release) : INoSerializationVerificationNeeded;

    protected override bool ReceivePluginInternal(object message)
    {
        if (message is not Hold hold)
            return base.ReceivePluginInternal(message);

        _hold = hold;
        Sender.Tell(Done.Instance);
        return true;
    }

    protected override async Task<IImmutableList<Exception>> WriteMessagesAsync(
        IEnumerable<AtomicWrite> messages, CancellationToken cancellationToken)
    {
        var writes = messages.ToArray();
        var cursors = writes
            .SelectMany(write => (IEnumerable<IPersistentRepresentation>)write.Payload)
            .Select(persistent => persistent.Payload)
            .OfType<CursorAdvanced>()
            .ToArray();
        if (_hold is { } hold && cursors.Length > 0)
        {
            foreach (var cursor in cursors)
                hold.Observer.Tell(cursor);
            await hold.Release.WaitAsync(cancellationToken);
        }

        return await base.WriteMessagesAsync(writes, cancellationToken);
    }
}

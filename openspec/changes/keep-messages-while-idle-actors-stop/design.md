## Context

Three parents create a child on the first message and find it by name later:

| Parent | Child | Idle stop of the child |
|---|---|---|
| Session manager | Session | After the post-snapshot grace window |
| Conversation actor | Channel binding | After `SessionDeactivated` and a stream drain of 5 seconds at most |
| Channel gateway | Conversation actor | After its last binding child terminates |

A child that stops itself drops its mailbox. The parent also finds the stopped child by name until the child terminates. Thus the parent continues to send messages to it. The channel sends its input without a sender, so nobody sees the loss.

The grace window of 100 ms makes the loss rare at the session. It does not remove the loss, because the session decides alone.

## Goals / Non-Goals

**Goals:**

- No idle stop loses a message that a parent accepted.
- All three parents use one implementation.

**Non-Goals:**

- Recovery of a mailbox after an actor failure.
- Durable storage for held messages. Held messages are actor-local, as the mailbox is.

## Decisions

### The child asks its parent before it stops

```text
child  -> parent   StopRequest      the parent starts to hold new messages for this child
parent -> child    StopGranted      the child handled each message before this one
child stops                         the parent gives the held messages, in order, to a new child
child  -> parent   StopWithdrawn    or: the parent gives the held messages to the same child
```

Akka keeps the order of messages between two actors. Thus the child handled each forwarded message before it handles `StopGranted`. The child owns the decision to stop. The parent owns the held messages.

Positive example: a user writes after the session sends `StopRequest`. The parent holds the message. The session stops, and a new session answers.

Negative example: a user writes before the parent handles `StopRequest`. The session handles the message first. Then it answers `StopGranted` with `StopWithdrawn`, and no actor stops.

Alternatives:

- A longer grace window makes the loss more rare. It does not remove it.
- The parent can stash all messages. That holds messages of other children, and it runs the routing checks two times.

### A join starts the grace window again

A channel input reaches the session as a join and then a user message. A stop between the two gives the message to a new session without a subscriber. Thus a join cancels the request and starts the grace window again.

### A binding stays for a missing reply

The binding knows when it gave work to the session. It also knows when the next session output arrives. When `SessionDeactivated` arrives between the two, a new session does the work and replies through this binding. The binding answers `StopGranted` with `StopWithdrawn`.

An output can wait in the mailbox while the binding prepares a message. That output is older than the message, so it is not the reply. The binding puts a mark in its own mailbox directly before it gives work to the session. Only an output behind the mark counts. A mark after the work would be too late, because a session can answer at once.

The binding can stay although no reply comes. For example, a session only acknowledges a repeated reminder. Thus the binding joins the session again when it stays. The join starts a session when none exists, and that session later sends `SessionDeactivated`. The cost is one more idle period.

A closed ingress gate means that the daemon stops. No new session starts then, so the binding stops.

### The binding joins before an approval answer

A channel input always asserts the subscription again. An approval answer did not. A new session then ran the approved tool without a subscriber for the result. The binding now joins before each approval answer. A repeated join has no effect on a session that knows the subscriber.

An answer that the session refuses starts no work. The binding then waits only for the work that waited before the answer.

### A restart refuses an approval answer for a stopped session

A session that starts after the ingress gate closed gets no drain request. It would accept the answer and run the tool while the daemon stops. The binding owns this decision, because it knows its pipeline and the stop of its session. Both facts are actor-local.

Positive example: a turn waits for an approval when the gate closes. The binding sends the answer, so the turn can end.

Negative example: the drain stopped the session. A person clicks Approve, and the parent creates a new binding. The binding cannot open a pipeline. It posts the restart notice and sends no answer. The approval stays open in the journal.

## Failure modes and recovery

- The child fails between the request and the grant. The new incarnation has no stop decision, so it answers `StopWithdrawn`.
- The child terminates without an answer. The parent gives the held messages to a new child.
- The parent fails. Its children stop, and the held messages are lost with the parent's mailbox.
- The daemon starts to restart while a parent holds a message. The new binding cannot open a pipeline. It answers each waiting message with the restart notice, asks its parent, and then stops.
- A restart drain does not ask the parent. The ingress gate is closed at that time.

## Risks / Trade-offs

- [A message waits while a binding drains] → The drain has a limit of 5 seconds, and the message gets a reply.
- [A binding stays, and no output comes] → The binding stops with the next `SessionDeactivated`.
- [A join and its message arrive more than 100 ms apart] → The session can stop between them. The message stays, but its reply has no subscriber. This limit exists today.

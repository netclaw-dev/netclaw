## Why

An idle session stops itself, and its channel binding and conversation actor stop after it. A user message that arrives at that moment goes to an actor that no longer reads its mailbox. The user gets no reply and no error.

This change supports PRD-001 FR-001, FR-002, and FR-003, and PRD-009.

## What Changes

- An idle session asks its parent before it stops. The parent holds new messages for that session.
- When the session stops, the parent gives the held messages to a new session actor. When work reached the session first, the session stays and gets the held messages.
- A channel binding and a conversation actor use the same steps before they stop.
- A binding stays active when it gave work to the session and the session stopped before an answer. The new session replies through that binding.
- A binding joins the session again before it sends an approval answer. A new session then has a subscriber for the result.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `session-state-machine`: idle passivation keeps a message that arrives after the session commits to stop.
- `channel-binding-parity`: a binding or a conversation parent keeps a message that arrives while it stops. A binding stays for a missing reply.

## Impact

The change affects the session manager, `LlmSessionActor`, and the gateway, conversation, and binding actors of Slack, Discord, and Mattermost.

### In scope

- The idle stop of a session, a channel binding, and a conversation actor.

### Out of scope

- A session that stops because of a failure can still lose the messages in its mailbox.
- The SignalR session actor stops when its client disconnects. It does not use these steps.

### Security impact

The change does not move ingress checks or authorization decisions. A conversation actor checks and routes a message once, when the message arrives. The parent holds only the message that passed those checks.

### Operational impact

A message that arrives while a binding drains its streams waits for the drain. The drain has a limit of 5 seconds. The log line `child_stop_held_messages` shows each time that a parent kept messages.

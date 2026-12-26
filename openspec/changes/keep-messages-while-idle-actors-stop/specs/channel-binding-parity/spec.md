## MODIFIED Requirements

### Requirement: Channel binding lifetime follows session lifetime

Slack, Discord, and Mattermost bindings SHALL keep their session output
subscription while the session remains active. A binding SHALL NOT stop on an
independent idle timeout. After a binding receives committed
`SessionDeactivated`, it SHALL drain its session pipeline and stop, unless the
session still owes a reply. A conversation parent SHALL NOT have an independent
idle timeout. It SHALL stay active while any binding child remains and stop
after its last binding child terminates.

A session owes a reply when the binding gave it work and no session output
arrived after that work. Work is a user message, a trusted reminder turn, or an
approval answer. An output that arrived before the work SHALL NOT count as its
reply. In that case the binding SHALL stay active, because a
new session actor does the work and replies through the binding. The binding
SHALL stop with the next `SessionDeactivated`. A binding SHALL NOT stay for a
missing reply while the daemon stops.

The stop of a binding or of a conversation parent SHALL NOT lose a message that
its parent accepted. The parent SHALL hold a message for a child that stops, and
SHALL give the held messages, in order, to the child that lives after the stop.
The routing and ACL checks of a held message SHALL run once, when the message
arrives. When the daemon starts to restart before a new binding handles a held
message, that binding SHALL answer the message with the restart notice.

A binding SHALL assert its session output subscription before it sends an
approval answer. An approval answer that the session refuses is not work.

A session that starts after the daemon closed ingress gets no drain request, and
it would run an approved tool while the daemon stops. A binding with no session
pipeline, or with a stopped session, SHALL NOT send an approval answer while
ingress is closed. It SHALL post the restart notice and reject the answer. A
binding with a live session SHALL still send the answer.

#### Scenario: Binding stays active while its session remains active

- **GIVEN** a Slack, Discord, or Mattermost binding has an active session
- **WHEN** the former binding idle timeout would expire
- **THEN** the binding stays active
- **AND** it keeps its session output subscription

#### Scenario: Binding stops after committed session deactivation

- **GIVEN** a binding receives committed `SessionDeactivated`
- **AND** the session owes no reply
- **WHEN** its session pipeline drain completes
- **THEN** the binding stops
- **AND** it does not restart its pipeline for that deactivation

#### Scenario: Binding stays when the session owes a reply

- **GIVEN** a binding gave a user message to its session
- **WHEN** `SessionDeactivated` arrives before any output for that message
- **THEN** the binding stays active
- **AND** it posts the reply of the new session actor

#### Scenario: Old output does not hide a missing reply

- **GIVEN** a binding prepares a user message for its session
- **AND** the last output of the previous turn and `SessionDeactivated` arrive before the message is ready
- **WHEN** the binding gives the message to the session
- **THEN** the binding stays active for the reply

#### Scenario: Binding does not wait for a reply without end

- **GIVEN** a binding stayed for a reply that never comes
- **WHEN** the next session actor deactivates
- **THEN** the binding stops

#### Scenario: Daemon starts to restart while a message waits

- **GIVEN** a conversation parent holds a user message for a binding that drains
- **WHEN** the daemon closes ingress for a restart before the drain ends
- **THEN** the user receives the restart notice

#### Scenario: Message arrives while a binding drains

- **GIVEN** a binding drains its session pipeline before it stops
- **WHEN** two user messages arrive for the same thread
- **THEN** a new binding handles both messages in order after the old one terminates

#### Scenario: Approval answer reaches a session that stopped

- **GIVEN** a session stopped with a journaled approval outstanding
- **WHEN** a binding sends the approval answer
- **THEN** the new session actor has the binding as a subscriber before it handles the answer

#### Scenario: Approval answer arrives during a restart after the session stopped

- **GIVEN** the daemon closed ingress for a restart, and a session stopped with an open approval
- **WHEN** a person approves the tool
- **THEN** no session receives the answer, and the tool does not start
- **AND** the thread shows the restart notice

#### Scenario: Session refuses an approval answer

- **GIVEN** a binding sent an approval answer, and no other work waits for its reply
- **WHEN** the session refuses the answer and then deactivates
- **THEN** the binding stops

#### Scenario: Parent stays active while another binding child remains

- **GIVEN** a conversation parent has two binding children
- **WHEN** one child terminates after session deactivation
- **THEN** the parent remains active
- **AND** it keeps the other child

#### Scenario: Parent stops after its last binding child

- **GIVEN** a conversation parent has one binding child
- **WHEN** that child terminates after session deactivation
- **THEN** the parent stops

#### Scenario: Message arrives while a conversation parent stops

- **GIVEN** the last binding child of a conversation parent terminated
- **WHEN** a message arrives before the parent commits to stop
- **THEN** the parent stays active and handles the message

Use the [engineering glossary](../../../docs/spec/GLOSSARY.md) for shared terms.

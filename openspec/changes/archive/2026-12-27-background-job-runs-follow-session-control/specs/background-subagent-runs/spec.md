## MODIFIED Requirements

### Requirement: Child execution keeps the parent's authority

The system SHALL preserve the original requester, audience, and authority boundary for child tools, approvals, status, and cancellation. A child result SHALL NOT grant authority. A child worker SHALL remain ephemeral and SHALL NOT restart an uncertain external action after owner recovery. Status SHALL distinguish durable acceptance from terminal completion. The run owner's status response SHALL include the pending approval count. Other requesters SHALL NOT see that count, unless a requirement of this specification lets them control the run. An approval for a stale or unrelated run, call, requester, or attempt SHALL grant no authority.

The system SHALL persist cancellation intent before it acknowledges the intent. That acknowledgement SHALL NOT mean that the run is complete. The system SHALL report terminal cancellation only after the local dispatch confirms closure, and it SHALL start no new dispatch after closure. An uncertain external effect SHALL remain explicit.

#### Scenario: Child approval keeps the original requester

- **GIVEN** a child tool requires human approval
- **WHEN** the parent or an authorized requester resolves that approval
- **THEN** the decision applies only to that child call and its recorded requester
- **AND** a stale or unrelated decision grants no authority

#### Scenario: Recovery does not repeat an uncertain child action

- **GIVEN** an accepted child has an external action with no recorded terminal result
- **WHEN** the parent owner recovers
- **THEN** the system does not start the child again automatically
- **AND** the run reports an explicit non-success or uncertain state
- **AND** the run reports the reason `owner_restarted`, and it is not a success
- **AND** the confirmed changes of its last checkpoint still join the parent working context

#### Scenario: Status enforces run ownership

- **GIVEN** one requester owns a child run
- **AND** no requirement of this specification lets another requester control that run
- **WHEN** another requester asks for its status
- **THEN** the system denies that status request
- **AND** the owner can observe recorded progress and pending approval facts

#### Scenario: Accepted status is not terminal status

- **GIVEN** a child run has durable acceptance but no terminal result
- **WHEN** its owner requests status
- **THEN** the system reports a nonterminal state
- **AND** it does not report child completion

#### Scenario: Pending approval count is owner-only

- **GIVEN** an owned child run has one pending approval
- **WHEN** its owner requests status
- **THEN** the response includes a pending approval count of one
- **WHEN** that approval settles and the owner requests status again
- **THEN** the response includes a pending approval count of zero
- **AND** a non-owner that no requirement of this specification lets control the run cannot observe that count

#### Scenario: Stale approval does not grant authority

- **GIVEN** an approval refers to a stale run, call, requester, or attempt
- **WHEN** the system receives that approval
- **THEN** it rejects the approval as stale
- **AND** it dispatches no action under that approval

#### Scenario: Cancellation reports closure after local dispatch stops

- **GIVEN** an owner requests cancellation of an active child run
- **WHEN** the system persists cancellation intent
- **THEN** it acknowledges the intent without reporting terminal cancellation
- **WHEN** the local dispatch confirms closure
- **THEN** the system can report terminal cancellation
- **AND** it starts no new child dispatch after closure
- **AND** an uncertain external effect remains explicit

## ADDED Requirements

### Requirement: Every turn of the session controls a child run that a background job started

When the delivery turn of a background job started a child run, the session SHALL let any turn of the same session read the status of the run and cancel it. The session SHALL require the same session, the same audience, the same trust boundary, and the same channel type as the original context of the run. It SHALL ignore the sender ID and the principal classification of both turns.

The delivery turn of a background job is a turn whose recorded principal classification is `VerifiedAutomation`, whose recorded source kind is `background-job`, and whose recorded transport authenticity is `LocalProcess`. The background job manager sets all three. A turn that lacks one of the three SHALL NOT be a job delivery turn. The sender ID SHALL NOT make a turn a job delivery turn. A webhook sender can set the source kind to `background-job`, but the webhook path sets the transport authenticity `Verified`.

The rule SHALL apply to the turn that started the run only. A job delivery turn as the requester SHALL get no right from this requirement over a run that another turn started.

The decision belongs to the session actor that owns the run. The original context of the run is durable in the session journal. The context of the request is call-local to the tool batch that asks. The refusal text SHALL stay the same for a missing run and for a run of another requester.

#### Scenario: A person cancels a waiting child run that a background job turn started

- **GIVEN** the delivery turn of a background job in a Slack thread session started a child run
- **AND** the run waits for consent, so the session is paused
- **WHEN** a person turn of the same session, with the same audience, boundary, and channel type, asks for the status of the run and then asks to cancel it
- **THEN** the system returns the status and the pending approval count
- **AND** it records the end of the run and withdraws its open consent request
- **AND** the pause ends when no other child consent request is open
- **AND** a restart brings back neither the request nor the pause

#### Scenario: Another person controls a child run that a background job turn started

- **GIVEN** Alice started a background job, and its delivery turn started a child run in a shared channel session
- **WHEN** Bob, a person of the same session with the same audience, boundary, and channel type, asks to cancel the run
- **THEN** the system persists the cancellation intent

#### Scenario: A turn that differs in a kept fact cannot control the run

- **GIVEN** the delivery turn of a background job in session A started a child run
- **WHEN** a turn of session B, or a turn with another audience, another trust boundary, or another channel type asks for the status of the run or asks to cancel it
- **THEN** the system denies both requests with the not-available error
- **AND** it persists no cancellation intent, and an open consent request of the run stays open

#### Scenario: A webhook turn with the source kind background-job is not a job delivery turn

- **GIVEN** a webhook sender set the event type `background-job`, and the webhook turn started a child run
- **WHEN** a person turn of the same session asks for the status of the run or asks to cancel it
- **THEN** the system denies both requests with the not-available error

#### Scenario: The sender ID alone does not make a job delivery turn

- **GIVEN** a turn with the sender ID `background-job-system` and with no source kind `background-job` started a child run
- **WHEN** a person turn of the same session asks to cancel the run
- **THEN** the system denies the request with the not-available error

#### Scenario: A background job turn cannot control the run of a person

- **GIVEN** a person turn in a session started a child run
- **WHEN** the delivery turn of a background job in the same session asks for the status of the run or asks to cancel it
- **THEN** the system denies both requests with the not-available error
- **AND** it persists no cancellation intent

## Why

A background job delivery turn can start a child run. No person can read the status of that run or cancel it, because the requester rule compares the sender, and no person has the sender `background-job-system`. On 27 December 2026 two such runs waited for consent, and the child consent pause refused each new child of the session. The person could not end the wait.

Source: `docs/prd/PRD-001-netclaw-mvp.md` FR-017 (durable child delegation) and FR-011 (tool access). The owner decided on 27 December 2026: a run that a background job turn started follows the session rule that a run of a reminder turn has.

## What Changes

- Any turn of the same session, audience, trust boundary, and channel type can check and cancel a child run that a background job delivery turn started.
- A background job delivery turn has the principal `VerifiedAutomation`, the source kind `background-job`, and the transport authenticity `LocalProcess`. A turn that lacks one of the three keeps the six-fact rule, also when it carries the sender ID `background-job-system`.
- The rule covers the owner side only. A background job delivery turn gets no new right over a run that a person started.

In scope for the MVP: the control rule, its tests, its mutation gate, and its documents.

Out of scope for the MVP:

- an operator command that lists or cancels child runs
- a second post of a consent prompt after a restart (issue #1522)
- a change of the child consent pause, or a time limit for it
- a right of a background job delivery turn over the run of a person

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `background-subagent-runs`: add the requirement "Every turn of the session controls a child run that a background job started". Modify the requirement "Child execution keeps the parent's authority", so that its two ownership scenarios permit that rule. The open changes `reminder-turn-manages-own-children`, `child-approval-events-and-parent-pause`, `simplify-agent-coordination`, and `s2-child-result-notices` also hold a text of that requirement. Each of them must merge this text when it syncs.

## Impact

- Security: this is an authorization context change. In a shared channel session, any person can cancel a run that a background job turn started, also when another person started the job. Any person of the session can already answer the consent prompts of such a run. A cancel only reduces what runs, and it grants no tool authority.
- Operation: a person can end the wait and the pause of the session with no restart. The change needs no operator action.
- Code: `TurnContext.CanControlChildRunOf` gets one more side. `LlmSessionActor.ControlChild` and `HasSameRequester` do not change.
- Data: no change of persistence, configuration, or schema. The check reads facts that the run record already holds, so the rule also covers runs from before the change.
- Documents: `docs/architecture/tool-authorization.md`, `docs/spec/GLOSSARY.md`, and `TOOLING.md`.

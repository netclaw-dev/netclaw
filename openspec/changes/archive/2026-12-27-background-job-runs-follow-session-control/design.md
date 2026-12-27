## Context

See `proposal.md` for the reason. The term [requester](../../../../docs/spec/GLOSSARY.md#requester) and the child ownership rule are in the glossary and in `docs/architecture/tool-authorization.md` ("Child ownership").

`LlmSessionActor.ControlChild` answers `check_agent_run`. It compares the context of the request with the durable `OriginalContext` of the run through `TurnContext.CanControlChildRunOf`. Two turns must match on six facts. A reminder turn on either side, and an approval notice turn as the requester, need only four facts: session, audience, trust boundary, and channel type.

The delivery turn of a background job has the sender `background-job-system` and the principal `VerifiedAutomation`. No person matches those two facts. While the run waits for consent, the child consent pause also holds each automated turn. So only an approval notice turn could cancel the run, and a notice turn starts only for a new request or for the last close.

## Goals / Non-Goals

**Goals:**

- A person of the session can end a child run that a background job turn started.
- The rule stays one expression with one owner and no new data.

**Non-Goals:**

- No operator command, no second post of a prompt, and no change of the pause.
- No new right for a job delivery turn as the requester.
- No change of who can answer a consent prompt.

## Decisions

### D1. The run of a job delivery turn follows the session rule

Owner of the decision: `LlmSessionActor.ControlChild`. The run context is durable. The request context is call-local.

```text
schematic
CanControlChildRunOf(requester, owner):
    if requester is a reminder turn or an approval notice turn
       or owner is a reminder turn or a job delivery turn:
        return same session, audience, boundary, and channel type
    return requester.HasSameRequester(owner)
```

The pseudocode omits the legacy-run branch of `ControlChild`, which uses the same comparison.

Positive example: the delivery turn of a job in a Slack thread starts a child, and Bob of that thread cancels it. Negative example: Alice starts a child, and a job delivery turn of the same thread asks to cancel it. The session refuses.

Alternative: make the person who started the job the owner of the run. The job definition holds that sender. Rejected: automated output would act with the identity of a person, and a person who left the channel would lock the session again.

### D2. Three facts identify a job delivery turn

The facts are the principal `VerifiedAutomation`, the source kind `background-job`, and the transport authenticity `LocalProcess`. `BackgroundJobManagerActor` sets all three in code. A webhook sender can choose the source kind, but the webhook path sets `Verified`. The sender ID is not part of the check, because it is only a string. A record that lacks a fact is not a job delivery turn, so the check fails closed.

### D3. The owner side only

A job delivery turn carries the output of a process. A right over the run of a person would let that output cancel the work of a person. The incident does not need that right. The owner can decide it later.

### Failure modes and recovery

The cancel uses the current path. A waiting run records one terminal event, withdraws its requests, and ends the pause. A restart reads the same record. The rule reads recorded facts only, so a run that waited before the upgrade follows the rule after it.

### D4. The mutation gate covers the new side

The gate `child-control` extends its span over the new property. The gate `child-owner-and-report` takes the same target, so CI runs no more Stryker invocations.

## Risks / Trade-offs

- [In a shared channel session, any person can cancel a run that the job of another person started] -> The owner accepted the session as the unit of trust, as for a reminder. A cancel grants no authority.
- [A run of a webhook turn or of an approval notice turn keeps the six-fact rule, so no person can cancel it] -> Such a turn cannot open a consent prompt, so its run cannot pause the session. The change does not touch it.
- [Four open changes hold an older text of a modified requirement] -> The proposal names them. Each one merges this text when it syncs.

## Context

See proposal.md - Why. The requirement is in `specs/turn-loop-governance/spec.md`.

Current state before this change:

- `LlmSessionActor.EmitOutput` is the one exit for session output. It sends each output to the subscribers, the session log actor, and the memory observer.
- `EmitAndDispatchToolBatch` posts model text that comes with tool calls. Netclaw notices, for example `EmitApprovalNotice`, use a plain `TextOutput` on `OutputFilter.Text`.
- `ApplyPreparedModelRequest` is the one place where a model request starts. Both `ContextCall.Ready` and the working-context inspection path reach it.
- `EndTurnAfterIgnoredEscalation` ends a turn without a dispatch. It completes with the model text, or quietly with `QuietEnd` when the response has no text.
- `TurnStateTracker` owns count-based loop decisions. It has no time source.
- `OpenAiCompatibleChatClient` writes `tools` and ignores `ChatOptions.ToolMode`.
- `HeadlessChannel` appends each `TextOutput` to the JSON `response`. `SessionMemoryObserverActor` records it as `[assistant]`. `SessionLogActor` records it as `Assistant:`.

## Goals / Non-Goals

**Goals:**

- An update in plain words from the model during a long silent loop.
- A tool withdrawal that holds even when the model ignores the asks, and when a provider ignores the tool mode.
- One owner for the silence decision.
- No new persistence event and no new actor.

**Non-Goals:**

- A Netclaw status line during a silent turn. A first version posted one (`Still working: 22 min so far, 116 tool calls. Latest step: ...`). In live use it read as noise, and the latest-step text quoted private message content into the thread.
- A change to the Slack processing indicator (`assistant.threads.setStatus`).
- Recovery of the silence clock across a process restart.

## Decisions

### 1. A new actor-local `TurnSilenceClock` owns the silence decision

The clock lives in `Sessions/Handlers/`. `LlmSessionActor` owns one instance. Its data is actor-local and is not durable.

`TurnStateTracker` is not the owner. It decides from completed batches and has no time source. The clock takes `TimeProvider` and the two thresholds.

State:

- `turnStart`, `lastVisible`, `lastAsk`
- `approvalPending`, `updateDue` (a reason, or none), `toolCallCount`
- `withdrawPending`, `withdrawTaken`, `withdrawnCallId`

Operations:

- `StartTurn()` sets all times to now and clears the rest. `EndTurn()` makes the clock inactive and clears `withdrawnCallId`.
- `ObserveVisibleOutput()` sets `lastVisible` and `lastAsk` to now. It clears `withdrawPending` and `updateDue`.
- `Evaluate(approvalPending)` is the periodic check. It returns whether it recorded a new ask and whether a withdrawal is pending.
- `RequestUpdateForPerson(approvalPending)` records an ask for person input.
- `TakeUpdateRequest(approvalPending)` returns the ask reason once.
- `TakeWithdrawal(callId, approvalPending)` returns true once and records `withdrawnCallId`. `IsWithdrawnCall(callId)` answers for the response.

Each check gets the approval state from its owner (`SessionToolWorkflow`). When the state changes from pending to not pending, the clock counts that as visible output. The clock never keeps its own pause count, so a missed approval event cannot leave it paused or make it count a wait as silence.

Schematic flow. It omits authorization, persistence, and restart drain:

```
on CheckInTick (every 30 s while Processing or Compacting):
  sync approval state; if pending: return
  silence = now - lastVisible
  if silence >= WithdrawAfter and not withdrawTaken:
      withdrawPending = true             # applied at next model request
  if now - max(lastVisible, lastAsk) >= StatusEvery:
      updateDue ??= Silence; lastAsk = now   # does NOT touch lastVisible

on person input buffered into the running turn:
  if not automation and no output or ask in the last minute:
      updateDue = PersonWrote; lastAsk = now

on ApplyPreparedModelRequest(request, callId):
  if TakeWithdrawal(callId):
      request.Options.ToolMode = None
      request.Messages += WithdrawNudge    # model-facing, this request only
  else if TakeUpdateRequest() is reason:
      request.Messages += UpdateAsk(reason) # model-facing, this request only

on response where IsWithdrawnCall(callId) and kind is ToolCalls, ThinkingOnly, or Empty:
  EndTurnAfterWithdrawal()               # no dispatch, no retry, no next request
  if response had no text: EmitFallbackLine()
```

The clock holds `withdrawnCallId`, not the actor, so the stop decision is in a pure class. The focused mutation gate `check-in-withdrawal` tests that span with plain unit tests.

Alternative: decide only at each model request, with no timer. Then the clock cannot see an approval wait. It would count a 40-minute approval wait as silence and withdraw the tools after the person approves. The timer reads the approval state while the wait runs.

Alternative: extend `TurnStateTracker`. It would need a time source and timer callbacks, which mixes two kinds of decision in one type.

### 2. `EmitOutput` feeds the clock

`EmitOutput` calls `ObserveVisibleOutput` for `TextOutput` without the notice flag, a `TextDeltaOutput` with text, `FileOutput`, and `ToolInteractionRequest`. The fallback line uses the notice flag, so it does not reset silence. One hook point covers every present and future visible output.

### 3. Stage 1 is an ask to the model, not Netclaw text

The ask is a model-facing message in the request, written as `[system: ...]`, like the other session nudges. It goes into that one request only and does not enter the history.

Ask text after silence:

```
The person has seen no update from you for 5 min. In this response, write one or two plain sentences
for the person: what you found so far and what you do next. Do not list tool calls. You can call
tools in the same response.
```

After person input, the first sentence is "The person wrote to you while you worked."

The model keeps its tools, so it can write the update and continue the work in one response. `EmitAndDispatchToolBatch` posts the text with the calls, so the person reads it at once, and the text resets the silence.

An ask does not reset the silence. A model that ignores the asks gets one each 5 minutes and reaches the withdrawal at 20 minutes.

The embedded operating rules (`AGENTS.md`, `AGENTS.public.md`) say how to answer an ask, and ask for a progress note about every 10 tool calls, so an ask is often not necessary.

Trade-off: the ask reaches the model only at its next request. A single model call that takes minutes delays the update. Stage 2 still bounds the silence.

### 4. Person input that joins a running turn asks the model to answer

The buffer path ("Buffering user message") calls `RequestUpdateForPerson`. The clock records an ask unless visible output or an ask came in the last 60 seconds. The actor checks the principal of the input itself with `SessionToolWorkflow.IsAutomation`, and skips child notices. So automation input does not ask, and a person who writes into a reminder turn does.

The input itself joins the next request through the mid-loop drain. The ask tells the model that the person wrote, because in the live example the model read "hmm?" and kept calling tools.

### 5. The fallback line is a `TextOutput` with a new `Notice` flag

`TextOutput` gets `public bool Notice { get; init; }`. Default false. `SessionOutputDto` gets the optional wire field `notice`, mapped like `quietEnd`: a missing field reads as false.

Consumers:

- Slack, Discord, Mattermost, and the TUI render the text as they do today. No change.
- `HeadlessChannel` writes notice text to its log and to stderr in text mode. It does not append it to the JSON `response`.
- `SessionMemoryObserverActor` records `[netclaw] ...` and does not treat it as assistant text.
- `SessionLogActor` records `Netclaw: ...`.

Alternative: a new output type. Every channel would need a new render case, and a channel that misses it would show nothing. The flag keeps the visible path that works today.

### 6. Withdrawal keeps tool definitions and sets the tool mode to none

Some providers reject a request whose history has tool calls and whose request has no tool definitions. So the request keeps `Tools` and sets `ToolMode = ChatToolMode.None`.

`OpenAiCompatibleChatClient` maps `ChatToolMode.None` to `"tool_choice": "none"`. It writes no `tool_choice` for other modes, as before. Other providers use the Microsoft.Extensions.AI adapters, which map the mode.

The nudge goes into the request messages for that call only. Text:

```
Netclaw paused your tools: the person has seen no update for 20 min.
Do not call tools. Write your reply now:
- what you found so far
- what you did not finish
- what you need from the person to continue
```

### 7. The harness guarantees the stop

A response for the withdrawn call with tool calls, only thinking, or no content goes to `EndTurnAfterWithdrawal`. It shares the end path of `EndTurnAfterIgnoredEscalation`. No call runs, an empty reply gets no retry, and no other model request follows. This holds when a provider ignores `tool_choice`. The empty-reply retry would give the tools back, so the withdrawal path must take that case too.

With text, the text is the reply. With no text, the actor emits the fallback line (a notice) before the quiet completion:

```
I stopped after 20 min without an update, and I did not write a summary. Reply in this thread to continue the work.
```

`QuietEnd` stays true for that turn, so a channel posts no empty-turn fallback after the notice.

### 8. Thresholds are `SessionTuning` properties

- `CheckInStatusSeconds`, default 300
- `CheckInWithdrawSeconds`, default 1200

`SessionTuning` binds from `Session.Tuning`, so `netclaw-config.v1.schema.json` gets both properties with defaults. Validation fails at startup unless both values are positive and the withdrawal value is at least the status value. The tick interval is a fixed 30 seconds.

### 9. Scope of turns

- Parent turns in every channel: yes. A reminder turn gets asks and the withdrawal too.
- Child runs: no. The parent clock covers the time that a child runs.
- Process recovery: the clock is not durable. A recovered turn starts a new clock.

## Risks / Trade-offs

- [The model ignores the asks] → Stage 2 still applies at 20 minutes. The asks do not reset the silence.
- [A useful silent task stops at 20 minutes] → The model writes a report, and the person replies to continue. The model can avoid the stop with one short progress note.
- [An update arrives late during a slow model call] → The ask waits for the next request. Stage 2 bounds the total silence.
- [The model treats the withdrawal nudge as a reason to stop real work] → The nudge asks what is unfinished and what the person must supply. That keeps the next step clear.
- [A provider ignores `tool_choice: "none"`] → Decision 7 drops the calls. The person still gets the fallback line.
- [`Notice` reaches an older CLI over the hub] → The older CLI ignores the unknown field and shows the fallback text as it shows approval notices today.
- [The tick timer runs in every processing session] → One 30-second periodic timer for each processing session. The timer stops when the turn ends.

## Migration Plan

- No data migration. The schema gains two optional tuning properties with defaults.
- Rollback: revert the change. No persistent state depends on it.

## Open Questions

- The 5-minute and 20-minute defaults come from one week of local logs. Production data from the K8s instances can tune them later through `Session.Tuning`.
- How often models answer an ask. Count `turn_check_in_update_ask` against model text that follows it in the session logs.

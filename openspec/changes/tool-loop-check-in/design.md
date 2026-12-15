## Context

See proposal.md - Why. The requirement is in `specs/turn-loop-governance/spec.md`.

Current state:

- `LlmSessionActor.EmitOutput` is the one exit for session output. It sends each output to the subscribers, the session log actor, and the memory observer.
- `EmitAndDispatchToolBatch` posts model text that comes with tool calls. Netclaw notices, for example `EmitApprovalNotice`, use a plain `TextOutput` on `OutputFilter.Text`.
- `_input.MarkTextEmitted` runs only for streamed model text. A notice does not set it.
- `ApplyPreparedModelRequest` is the one place where a model request starts. Both `ContextCall.Ready` and the working-context inspection path reach it.
- `EndTurnAfterIgnoredEscalation` ends a turn without a dispatch. It completes with the model text, or quietly with `QuietEnd` when the response has no text.
- `TurnStateTracker` owns count-based loop decisions. It has no time source.
- `OpenAiCompatibleChatClient` writes `tools` and ignores `ChatOptions.ToolMode`.
- `HeadlessChannel` appends each `TextOutput` to the JSON `response`. `SessionMemoryObserverActor` records it as `[assistant]`. `SessionLogActor` records it as `Assistant:`.

## Goals / Non-Goals

**Goals:**

- A status line that does not depend on the model.
- A tool withdrawal that holds even when a provider ignores the tool mode.
- One owner for the silence decision.
- No new persistence event and no new actor.

**Non-Goals:**

- Model-written progress text. The withdrawal nudge asks for a report, but stage 1 is Netclaw text only.
- A change to the Slack processing indicator (`assistant.threads.setStatus`).
- Recovery of the silence clock across a process restart.

## Decisions

### 1. A new actor-local `TurnSilenceClock` owns the silence decision

The clock lives in `Sessions/Handlers/`. `LlmSessionActor` owns one instance. Its data is actor-local and is not durable.

`TurnStateTracker` is not the owner. It decides from completed batches and has no time source. A silence check must also run while one long model call or one long tool call is in flight, when no batch completes. The clock takes `TimeProvider` and the two thresholds.

State:

- `turnStart`, `lastVisible`, `lastStatus`, `pausedSince`
- `toolCallCount`, `latestStep`
- `withdrawPending`, `withdrawnCallId`

Operations:

- `StartTurn(now)` sets all times to `now` and clears the rest.
- `ObserveVisibleOutput(now)` sets `lastVisible` and `lastStatus` to `now`. It also clears `withdrawPending`.
- `PauseForApproval(now)` and `ResumeAfterApproval(now)`. Resume sets `lastVisible` and `lastStatus` to `now`, so the clock starts from zero (spec).
- `ObserveToolCalls(count, latestStep)`.
- `Evaluate(now)` returns `None`, `PostStatus`, or `Withdraw`.

Schematic flow. It omits authorization, persistence, and restart drain:

```
on CheckInTick (every 30 s while Processing):
  if clock.paused: return
  silence  = now - lastVisible
  sinceAny = now - max(lastVisible, lastStatus)
  if silence >= WithdrawAfter and not withdrawPending:
      withdrawPending = true            # applied at next model request
  if sinceAny >= StatusEvery:
      EmitStatusLine(); lastStatus = now  # does NOT touch lastVisible

on ApplyPreparedModelRequest(request):
  if withdrawPending:
      request.Options.ToolMode = None
      request.Messages += WithdrawNudge  # model-facing, transient
      withdrawnCallId = callId

on tool-call response for withdrawnCallId:
  EndTurnAfterIgnoredEscalation()      # no dispatch, no next request
  if response had no text: EmitFallbackLine()
```

Alternative: check silence only after each batch. A single 6-minute model call (seen on 14 December 2026 under load) would then get no status line. The timer covers that case.

Alternative: extend `TurnStateTracker`. It would need a time source and timer callbacks, which mixes two kinds of decision in one type.

### 2. `EmitOutput` feeds the clock

`EmitOutput` calls `ObserveVisibleOutput` for `TextOutput` without the notice flag, `FileOutput`, and `ToolInteractionRequest`. A status line uses the notice flag, so it does not reset silence. One hook point covers every present and future visible output.

Approval pause and resume hook the existing "Tool approval requested" and "Tool approval decision" sites. A turn that ends or a restart clears the pause.

### 3. The status line is a `TextOutput` with a new `Notice` flag

`TextOutput` gets `public bool Notice { get; init; }`. Default false. `SessionOutputDto` gets the optional wire field `notice`, mapped like `quietEnd`: a missing field reads as false.

Consumers:

- Slack, Discord, Mattermost, and the TUI render the text as they do today. No change.
- `HeadlessChannel` writes notice text to its log and to stderr in text mode. It does not append it to the JSON `response`.
- `SessionMemoryObserverActor` records `[netclaw] ...` and does not treat it as assistant text.
- `SessionLogActor` records `Netclaw: ...`.

The status line uses `OutputFilter.Text`, like `EmitApprovalNotice`.

Alternative: a new output type. Every channel would need a new render case, and a channel that misses it would show nothing. The flag keeps the visible path that works today.

Alternative: no flag. The headless `response` would then hold Netclaw text, and the observer would distill Netclaw text as assistant memory.

Status line text:

```
Still working: 12 min so far, 40 tool calls. Latest step: Check the latest Sdkbin releases.
```

`latestStep` is the `_rationale` of the latest call in the latest batch. The actor reads it from the call arguments in `EmitAndDispatchToolBatch`. It passes through `SecretOutputRedactor.Redact`, newlines collapse, and it truncates to 140 characters. Without a rationale, the line names the tool. Without any tool call yet, the line omits the latest step.

### 4. Person input that joins a running turn asks for a status line

The buffer path ("Buffering user message") calls `clock.RequestStatus(now)`. The clock posts at once unless visible output or a status line came in the last 60 seconds. Only person input counts. The actor uses the same principal check that resets the refused-repeat count. An automation input does not ask for a status line.

### 5. Withdrawal keeps tool definitions and sets the tool mode to none

Some providers reject a request whose history has tool calls and whose request has no tool definitions. So the request keeps `Tools` and sets `ToolMode = ChatToolMode.None`.

`OpenAiCompatibleChatClient` maps `ChatToolMode.None` to `"tool_choice": "none"`. It writes no `tool_choice` for other modes, as today. Other providers use the Microsoft.Extensions.AI adapters, which map the mode.

The nudge is model-facing and goes into the request messages for that call only. It does not enter the history. Text:

```
Netclaw paused your tools: the person has seen no update for 20 minutes.
Do not call tools. Write your reply now:
- what you found so far
- what you did not finish
- what you need from the person to continue
```

### 6. The harness guarantees the stop

The actor records `withdrawnCallId`. A tool-call response for that call goes to `EndTurnAfterIgnoredEscalation`. No call runs, and no other model request follows. This holds when a provider ignores `tool_choice`.

With text, the text is the reply. With no text, the actor emits the fallback line (a notice) before the quiet completion:

```
I stopped after 20 minutes without an update, and I did not write a summary. Reply in this thread to continue the work.
```

`QuietEnd` stays true for that turn, so a channel posts no empty-turn fallback after the notice.

### 7. Thresholds are `SessionTuning` properties

- `CheckInStatusSeconds`, default 300
- `CheckInWithdrawSeconds`, default 1200

`SessionTuning` binds from `Session.Tuning`, so `netclaw-config.v1.schema.json` gets both properties with defaults. Validation fails at startup unless both values are positive and the withdrawal value is at least the status value. The tick interval is a fixed 30 seconds.

### 8. Scope of turns

- Parent turns in every channel: yes. A reminder turn posts status lines to its channel.
- Child runs: no. The parent clock covers the time that a child runs.
- Process recovery: the clock is not durable. A recovered turn starts a new clock.

## Risks / Trade-offs

- [A useful silent task stops at 20 minutes] → The model writes a report, and the person replies to continue. The model can avoid the stop with one short progress note. The `netclaw-operations` skill tells it so.
- [A status line during a slow model call can look like a stuck agent] → The line says "Still working" and gives the latest step, which is better than silence.
- [The model treats the withdrawal nudge as a reason to stop real work] → The nudge asks what is unfinished and what the person must supply. That keeps the next step clear.
- [A provider ignores `tool_choice: "none"`] → Decision 6 drops the calls. The person still gets the fallback line.
- [Status line text in channel history adds noise] → At most one line each 5 minutes of silence, and none while text flows.
- [`Notice` reaches an older CLI over the hub] → The older CLI ignores the unknown field and shows the text as it shows approval notices today.
- [The tick timer runs in every processing session] → One 30-second single timer for each processing session, and the timer stops when the turn ends.

## Migration Plan

- No data migration. The schema gains two optional tuning properties with defaults.
- Rollback: revert the change. No persistent state depends on it.

## Open Questions

- The 5-minute and 20-minute defaults come from one week of local logs. Production data from the K8s instances can tune them later through `Session.Tuning`.

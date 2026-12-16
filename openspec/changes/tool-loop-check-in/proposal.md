## Why

PRD-001 FR-002 requires that user input produce a reply that the channel delivers. A long tool loop breaks that promise in practice. The session posts only text that the model writes, and some models write no text until the loop ends.

Live example, 15 December 2026, session `D0AC6CKBK5K/1797344182.611719`:

1. The person sent a message at 16:02 UTC.
2. The model made more than 107 tool rounds in 28 minutes. Every response had tool calls and no text.
3. No approval was pending. Each tool ran in about 20 ms. Each model call took 2 to 3 seconds.
4. At 16:23 the person sent "hmm?". The session gave it to the model at iteration 90. The model wrote "they're waiting for my response" in its reasoning, and then it called more tools.

Since 1 December 2026, the local instance had 21 stretches of 10 minutes or more with no post and no pending approval. Nothing failed. The person saw silence.

The recurrence guard does not catch this loop. The model read the same file region with different line ranges, so each call identity was new. `MaxToolIterationsPerTurn` has no ceiling by design.

Aaron's decision, 15 December 2026: first ask the model for an update, then withdraw the tools so the model must report.

A first version posted a Netclaw status line (`Still working: 22 min so far, 116 tool calls.`). It ran on the local daemon. In use the line read as noise, and its latest-step text quoted private message content into the thread. Aaron asked for an update in plain words from the model instead.

## What Changes

- The session measures **silence**: the time in a turn since the person last saw output from the turn.
- Output that the person sees resets silence. This output includes model text posted with tool calls, an approval prompt, and a file upload.
- Time while an approval is pending does not count as silence. The approval prompt is visible, and the person controls the wait.
- **Stage 1, update ask.** After 5 minutes of silence, the next model request asks the model for one or two plain sentences for the person: what it found and what it does next. The model can call tools in the same response. The ask repeats every 5 minutes of silence. It goes into one request only and does not enter the model history. Netclaw posts no status text.
- A person message that joins a running turn makes the next model request ask the model to answer the person.
- **Stage 2, withdraw tools.** After 20 minutes of silence, the next model request keeps the tool definitions but sets the tool mode to none. A model-facing nudge tells the model to stop, report what it found, and name the work that did not finish. An ask does not reset this budget, so a model that ignores the asks still reaches this stage.
- If that response has text, the text is the reply and the turn completes. If it has tool calls, no call runs. If it has no text, the session posts a Netclaw fallback line, so the person never sees only silence. The person can reply to continue.
- The self-hosted OpenAI-compatible client maps the "none" tool mode to `tool_choice: "none"`. It ignores tool mode today.

In scope:

- Parent session turns in all channels, also reminder and webhook turns.
- The silence measurement, the update ask, the tool withdrawal, the nudge, the fallback line, and the provider mapping.
- Two `Session.Tuning` settings for the thresholds, with schema entries and startup validation.
- A `notice` flag on text output, so that a consumer of model text can keep the fallback line apart.
- Progress-note guidance in the embedded operating rules.
- Specs, the `netclaw-operations` skill, and tests.

Out of scope:

- Child (sub-agent) runs. A child has no person audience. Its parent turn measures silence.
- A limit on tool rounds. The silence budget measures time without output, not work.
- Changes to recurrence, refused repeats, or the no-progress guard.
- A Netclaw status line during a silent turn. The model can ignore an ask, as it ignored a direct question in the live example. Stage 2 covers that case, so stage 1 does not need Netclaw text.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `turn-loop-governance`: Add a requirement for the silence budget, the update ask, and the tool withdrawal. The existing recurrence requirement does not change. The silence budget measures time without output, so it does not conflict with the rule that a useful task does not stop at `MaxToolIterationsPerTurn`.

## Impact

Code: `TurnSilenceClock` (new), `LlmSessionActor`, `SessionTuning`, `SessionConfig`, `TextOutput` and its wire DTO, `HeadlessChannel`, `SessionMemoryObserverActor`, `SessionLogActor`, the embedded `AGENTS.md` rules, and `OpenAiCompatibleChatClient`.

The change adds no actor, persistence event, output type, or package. It adds two public settings, `Session.Tuning.CheckInStatusSeconds` and `Session.Tuning.CheckInWithdrawSeconds`, and the `notice` field on `TextOutput`. The fallback line uses the existing `TextOutput` path, so every channel shows it without a change. The silence clock is actor-local state of the live session owner. A restart starts a new clock.

Security: the ask and the nudge are model-facing text in one request. Netclaw posts no status text, so no tool rationale, argument, or result reaches the thread from Netclaw. Tool withdrawal grants no authority. A call in a withdrawn-tools response never runs, so a provider that ignores `tool_choice` cannot bypass the stage.

Operations: a person gets a model-written update during a long loop, and a loop that stays silent for 20 minutes ends with a report. A useful long task needs one more message from the person to continue. The `netclaw-operations` skill version increases.

Caution: the open change `nudge-repeated-refused-calls` replaces the recurrence requirement of `turn-loop-governance`. This change adds a separate requirement and does not edit that one, so the two changes can archive in either order.

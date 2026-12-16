## 1. Configuration and protocol

- [x] 1.1 Add `CheckInStatusSeconds` (300) and `CheckInWithdrawSeconds` (1200) to `SessionTuning`, bind them, and add startup validation (both positive, withdrawal at least status). Verify with a `SessionConfigDefaultsTests` case and a validation test that rejects bad values before the daemon starts.
- [x] 1.2 Add both properties with defaults to `netclaw-config.v1.schema.json` under `Session.Tuning`. Verify with a `ConfigSchemaDoctorCheckTests` case that passes a config that sets them.
- [x] 1.3 Add `Notice` to `TextOutput` and the optional `notice` field to `SessionOutputDto` and `SessionOutputDtoMapper`. Verify with a round-trip test, and with a test that a missing field reads as false.
- [x] 1.4 Map `ChatToolMode.None` to `"tool_choice": "none"` in `OpenAiCompatibleChatClient`. Verify with a request-body test for `None`, and that other modes write no `tool_choice`.

## 2. Silence clock

- [x] 2.1 Add `TurnSilenceClock` in `Sessions/Handlers/` with `TimeProvider` and the two thresholds. Verify with unit tests on a fake time provider: the ask cadence, a visible-output reset, the approval pause and restart from zero, an ask that does not reset silence, the withdrawal at 20 minutes, the withdrawn call ID, and the 60-second guard for a person-input ask.
- [x] 2.2 Add the model-facing ask and withdrawal nudge, and the fallback line. The first version had a status line with a redacted `_rationale`; live use removed it (see design.md). Verify through the session tests in group 3.

## 3. Session actor

- [x] 3.1 Start the clock at turn start, run a 30-second check-in timer while processing, and stop it when the turn ends. Verify with a session test that sends the tick message on a fake clock: after 5 minutes of tool calls without text, the next request asks for an update, the model text reaches the thread, and Netclaw posts no text.
- [x] 3.2 Feed the clock from `EmitOutput` (model `TextOutput`, `FileOutput`, `ToolInteractionRequest`), and give each check the approval state from `SessionToolWorkflow`. Verify with session tests: model preamble text delays the ask, and a 30-minute approval wait causes no ask and no withdrawal.
- [x] 3.3 Record the tool call count for the check-in log lines. Verify that the turn log lines carry the count.
- [x] 3.4 Ask the model to answer when person input joins a running turn. Use `SessionToolWorkflow.IsAutomation` on the principal of the input, and skip child notices. Verify with a session test for person input, and a test that automation input causes no ask.
- [x] 3.5 Apply the withdrawal in `ApplyPreparedModelRequest`: keep tools, set `ToolMode = None`, add the nudge to the request messages only, and record the call ID. Verify with a scripted-model test that the call after 20 minutes of silence has tool mode none and the nudge, and that the history has no nudge.
- [x] 3.6 Route a tool-call, thinking-only, or empty response for the withdrawn call to the end path of `EndTurnAfterIgnoredEscalation`, and emit the fallback notice when it has no text. Verify with scripted-model tests: text with calls completes with the text and no dispatch; calls without text dispatch nothing, emit the fallback notice, make no other model request, and complete without an error output; an empty reply gets no retry with tools.
- [x] 3.7 Keep `Distinct_tool_rounds_past_the_legacy_limit_then_an_answer_is_not_a_failure` and add a test that 60 rounds with a progress note each 10 minutes keep their tools. Verify that both pass.

## 4. Consumers of the notice flag

- [x] 4.1 `HeadlessChannel`: keep notice text out of the JSON `response`, and write it to stderr in text mode. Verify with a headless test that a turn with a fallback line has only model text in `response`.
- [x] 4.2 `SessionMemoryObserverActor` records `[netclaw]` and `SessionLogActor` records `Netclaw:` for notice text. Verify with observer and log formatter tests.

## 5. Docs, skill, and specs

- [x] 5.1 Update `docs/spec/SPEC-004-cli-contract.md` for notice text in headless output. Verify that the doc names the `notice` field and the `response` rule.
- [x] 5.2 Add a "Long tool loops" note to the `netclaw-operations` skill: what the update ask and the 20-minute stop mean, the settings, and the log markers. Bump `metadata.version`. Verify that the skill frontmatter version increased.
- [x] 5.3 Put the progress-note guidance in the embedded operating rules (`AGENTS.md`, `AGENTS.public.md`), not in an eval case (decision, 15 December 2026: an eval case would measure model compliance, not the runtime rule). Verify with a prompt test that every audience gets the rule.

## 6. Gates

- [x] 6.1 Review the focused mutation scope for the withdrawal stop (no dispatch for a withdrawn call). Add one narrow Stryker target if a deterministic test rejects the unsafe mutant. Verify that the mutation gate passes.
- [x] 6.2 Run `Netclaw.Actors.Tests`, `Netclaw.Configuration.Tests`, `Netclaw.Cli.Tests`, and `Netclaw.Daemon.Tests` (the provider tests are in `Netclaw.Daemon.Tests`), then `dotnet slopwatch analyze` and `./scripts/Add-FileHeaders.ps1 -Verify`. Verify that all pass.
- [x] 6.3 Run `openspec validate tool-loop-check-in --strict`. Verify that it passes.

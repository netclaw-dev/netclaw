## 1. Remove the foreground run

- [x] 1.1 Remove `SpawnAsync`, `SpawnRunAsync`, `EnrichedChildRunResult`, and `requireResultReader` from `SubAgentSpawner`
- [x] 1.2 Remove the activity sink members and the session message that only the foreground run used
- [x] 1.3 Remove `CompletedSubAgentRuns` and `AcceptedSubAgentFindings` from `ToolCallResult` and the session loop that read them
- [x] 1.4 Remove the tests that covered only the removed code; keep the authority assertions of the spawner test

## 2. Proof

- [x] 2.1 Confirm that no production code calls the removed members
- [x] 2.2 Build the solution and run `Netclaw.Actors.Tests`, `Netclaw.Actors.MutationTests`, and `Netclaw.Daemon.Tests`
- [x] 2.3 Confirm that the session still emits the start and completion events for a background run

## 3. Specification

- [x] 3.1 Sync the delta into `openspec/specs/netclaw-subagents/spec.md` and verify that `openspec validate --specs` passes

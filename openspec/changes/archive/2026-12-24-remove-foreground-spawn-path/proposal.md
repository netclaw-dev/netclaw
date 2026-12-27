## Why

`SubAgentSpawner` holds two ways to run a child: a background run (`StartRunAsync`) and a foreground run (`SpawnAsync`).
No production code calls the foreground run. Its adapter, its activity sink, and its result path stay in the session actor and the tool pipeline with no caller.

## What Changes

- Remove `SubAgentSpawner.SpawnAsync` and `SpawnRunAsync`, the `EnrichedChildRunResult` adapter, and the `requireResultReader` parameter, which was always true for the background run.
- Remove the activity sink that only the foreground run used: `SubAgentNotificationInfo`, `ToolExecutionOutputs.ReportSubAgentActivity`, `RunSubAgent.ActivitySink`, and the session message `RoutedSkillSubAgentActivity`.
- Remove `ToolCallResult.CompletedSubAgentRuns` and `AcceptedSubAgentFindings`, which were then always empty, and the loop in the session actor that read them.
- The session still emits `SubAgentOutput` for the start and the completion of each child run. It emits them from the child-run lifecycle that it owns.

In scope: code and tests that only the foreground run reached, and the spec sentence that names its notification member.
Out of scope: the background run, child-run journal events, approval behavior, and stored formats.

This change relates to `PRD-001-netclaw-mvp.md` (sub-agent execution). No PRD requirement changes.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `netclaw-subagents`: the requirement "Subagent observability events" named `ToolExecutionContext.OnSubAgentActivity` as the notification path. That member does not exist. The requirement now states that the session emits the events from the child-run lifecycle.

## Impact

- **Code:** `Netclaw.Actors` (spawner, sub-agent actor, session actor, tool pipeline) and `Netclaw.Tools.Abstractions` (public members removed; the assembly is not published as a package).
- **Security:** no authority rule changes. The child still gets its authority from `StartRunAsync`, and the authority regression test keeps its audience, boundary, storage, and file access assertions.
- **Operations:** no change for an operator. Subscribers get the same `SubAgentOutput` events for background runs.
- **Persistence:** no proto message, manifest string, or journal reader changes.

# Typed Decisions

This document explains how Netclaw models a decision and its result. The rule
is in [`AGENTS.md`](../../AGENTS.md), section "Typed Decision Rule". This
document gives the reasons, the current examples, the recipes, and the known
gaps.

The goal is one sentence: make an illegal state impossible to construct. The
bar is fewer legal states, not fewer lines.

## The shape

An actor or a view model owns state, effects, and order. It does not own the
decision. A pure function owns the decision.

```mermaid
flowchart LR
    M[Message or key] --> A[Actor or view model]
    A -->|state and local facts| D["Pure function<br/>Decide(state, input)"]
    D -->|closed result| A
    A -->|"switch expression,<br/>no discard arm"| E[Persist, reply, send]
```

- The function reads no clock, no file, and no actor field. The caller passes
  each fact in.
- The result is a `closed record` family. Each case holds only the data that
  is valid for it.
- The caller reads the result with a `switch` expression that has no discard
  arm. A new case fails the build in each caller.

## Where the pattern is in the code

| Area | Type or function | File |
| --- | --- | --- |
| Session journal | `SessionEvent`, `ChildRunEvent` | `src/Netclaw.Actors/Sessions/SessionProtocol.cs`, `SessionProtocol.ChildRuns.cs` |
| Restart resume | `RestartResume.Decide`, `RestartResumeOutcome` | `src/Netclaw.Actors/Sessions/RestartResume.cs` |
| Delivery retry | `DecideReady`, `DecideBusy` | `src/Netclaw.Actors/Sessions/Handlers/DeliveryRetryHandler.cs` |
| Authorization | `AuthorizationDecision` | `src/Netclaw.Actors/Authorization/AuthorizationDecision.cs` |
| Reminder replies | `ReminderSavedResponse`, `EnableReminderResponse`, `DisableReminderResponse` | `src/Netclaw.Actors/Reminders/ReminderProtocol.cs` |
| Reminder run end | `ReminderRunOutcome.OfCompletedTurn`, `ReminderRunOutcome` | `src/Netclaw.Actors/Reminders/ReminderRunOutcome.cs` |
| Reminder settlement | `SettlementTarget`, `EnvelopeAction` | `src/Netclaw.Actors/Reminders/ReminderSettlement.cs`, `ReminderManagerActor.cs` |
| Webhook routes | `RouteSaveResponse`, `RouteResponse` | `src/Netclaw.Actors/Webhooks/WebhookRouteProtocol.cs` |
| Skill activation | `SkillActivationDecision` | `src/Netclaw.Actors/Skills/SkillActivationRouter.cs` |
| Channel routing | `ChannelRoutingVerdict`, `SlackRoutingDecision`, `DiscordRoutingDecision`, `MattermostRoutingDecision` | `src/Netclaw.Channels/ChannelConversationActor.cs` and the three routing policy files |
| Daemon commands | `DaemonResult` | `src/Netclaw.Cli/Daemon/DaemonManager.cs` |
| Doctor autofix | `DoctorFileFix`, `ConfigFixStep` | `src/Netclaw.Cli/Doctor/DoctorFixService.cs` |
| Sub-agent run end | `ChildEnd` | `src/Netclaw.Actors/SubAgents/SubAgentActor.cs` |

## Guidelines

Each guideline has one example that follows it and one example that breaks it.

### 1. A result with more than two outcomes, or with data for one outcome, is a closed family

Follows the guideline (`ReminderProtocol.cs`):

```csharp
public closed record DisableReminderResponse(ReminderId Id) : IReminderResponse, INoSerializationVerificationNeeded
{
    public sealed record Disabled(ReminderId Id) : DisableReminderResponse(Id);
    public sealed record NotFound(ReminderId Id, string Reason) : DisableReminderResponse(Id);
}
```

Breaks the guideline:

```csharp
public sealed record CancelReply(
    ReminderId Id, bool Found, EndedInfo? AlreadyEnded = null,
    string? ErrorMessage = null, bool Deleted = false);
```

The second type permits `Found = false` with `Deleted = true`. Each consumer
must check the members in the same order, and nothing proves that it does.

A result with exactly two outcomes and no data can stay a `bool`.

### 2. Read a closed family with a switch expression that has no discard arm

Follows the guideline (`ReminderEndpointRouteBuilderExtensions.cs`):

```csharp
return response switch
{
    DisableReminderResponse.NotFound notFound =>
        TypedResults.NotFound(new ReminderErrorResponse(notFound.Reason)),
    DisableReminderResponse.Disabled =>
        TypedResults.Ok(new ReminderDisableResponse(id, Enabled: false, $"Reminder '{id}' disabled.")),
};
```

Breaks the guideline:

```csharp
return response switch
{
    DisableReminderResponse.Disabled => TypedResults.Ok(...),
    _ => TypedResults.NotFound(...),
};
```

A discard arm gives a new case the behavior of an old case, and the build does
not report it.

The compiler checks only a `switch` expression. A `switch` statement with a
`default` branch gets no completeness check. If a case needs several
statements, move them to a local function and call it from the arm.

### 3. Do not select behavior from display text

Follows the guideline: `ToolResultOutput.FailureCode` says that a call did not
run. The consumer compares the code.

Breaks the guideline:

```csharp
if (result.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
    _notifyFailed = true;
```

A text that a person or a model reads changes for other reasons. A refusal
that did not start with "Error" counted as a sent notification, and a reminder
settled as ok with nothing posted.

The same rule applies to `Description.Contains(...)` and to a search of a
message for a phrase such as "already running".

### 4. The state of a flow in progress is one closed family that names its subject

Follows the guideline (`ReminderSettlement.cs`):

```csharp
internal closed record SettlementTarget
{
    public sealed record Missing : SettlementTarget;
    public sealed record Superseded(ReminderDefinition Definition) : SettlementTarget;
    public sealed record OneShot(ReminderDefinition Definition) : SettlementTarget;
    public sealed record Series(ReminderDefinition Definition) : SettlementTarget;
}
```

Breaks the guideline:

```csharp
public bool IsFixFlow { get; set; }
public string? NewProviderName { get; set; }
// ...
if (IsFixFlow && (NewProviderName is null || OAuth.Result is null))
    WriteFixedCredentials();
else
    WriteProviderConfig();   // writes under NewProviderName
```

The flags describe one operation, but each field can keep a value from an
earlier operation. A leftover name then selects the target of a write.

### 5. Put a decision in a pure static function

Follows the guideline (`RestartResume.cs`):

```csharp
public static RestartResumeDecision Decide(SessionState state, ResumeAfterRestart command)
```

`RestartResumeTests` proves each branch with a table of rows. It starts no
actor system. `ChildNoticeRestartResumeSpecs` keeps the hosted tests that prove
the wiring: the actor calls the function, persists the events, and starts the
turn.

Breaks the guideline: an actor handler that reads five fields, selects one of
six outcomes with nested `if` statements, and persists in the same method.
Each branch then needs a hosted test with a real actor system and a journal.

### 6. A production member that only tests call is dead code

A test must drive the entry point that production uses. A member with only
test callers has two costs. It is code that nobody runs, and its tests prove a
path that does not exist. The channel editor had a save path of about 280
lines with this defect. Its tests said that a failed lookup blocks the save,
and the production path never did that.

### 7. A persisted or wire type keeps its bytes

A journal event, a snapshot, a config file, and a client DTO are extend-only.
A closed family is a change of the C# shape. It is correct only when the old
bytes still load and the manifest strings and field numbers stay the same.
See the serializer tests in `SerializationRoundTripTests`.

### 8. No generic framework, and no merge of security checks

- Each decision function is local to its feature. Netclaw has no generic
  decider type and no dependency on a decider library.
- Two security or policy checks that look the same stay two checks, unless a
  security review approves the merge. Removal of duplication is not a reason.

## Recipes

### Change a flag result into a closed family

1. List each combination of the old members that production code sends.
2. Map each combination to exactly one case. If one does not fit, add a case.
3. Check that the type crosses no serializer, journal, snapshot, or DTO.
4. Change each consumer to a `switch` expression with no discard arm.
5. Keep each model-visible text, each status code, and each log line.

Tests to add or keep: the tests of each consumer. Remove one arm for a moment
and confirm that the build fails with CS8509.

### Move a decision out of an actor

1. Name the facts that the decision reads. Put the actor-local facts in one
   command record, as `ResumeAfterRestart` does.
2. Write the function with the durable state and the command as its inputs.
3. Return the events to persist and the closed outcome. The actor keeps the
   order: persist, then execute.
4. Add a table test with one row for each branch.
5. Keep one or two hosted tests for the wiring, and remove the hosted tests
   that only repeat a branch of the table.

If a mutation gate pins text in the changed file, keep the markers and run the
gate. See [TOOLING.md](../../TOOLING.md#focused-mutation-tests).

## When the pattern does not apply

- A result with two outcomes and no data.
- A type whose factory methods already prevent each bad state, on a security
  path. Leave it as it is.
- A handler with one branch. A function with no decision adds a hop and no
  proof.

## Known gaps

These places do not follow the guidelines today.

| Place | Gap |
| --- | --- |
| `ExecutionOutputAccumulator.TrackNotificationResult` | Finds a failed send by the "Error" prefix. The channel clients return only a string. |
| `ReminderEndpointRouteBuilderExtensions`, `CreateReminder` | Selects the HTTP status from the "Error" prefix of the tool result. |
| `LlmSessionActor` | Lifecycle flags beside a milestone enum, and an inline stop decision. |

## Future scenarios

Planned: a guard test with a baseline, in the style of
`TestKitTeardownGuardTests`. It fails for a new record that has a `Success` or
`Found` flag beside a nullable member, and for a new decision from the start
of a text. Until it exists, a review enforces the rule.

## Testable rules

No OpenSpec capability holds rules for this pattern. The rule in `AGENTS.md`
is the source.

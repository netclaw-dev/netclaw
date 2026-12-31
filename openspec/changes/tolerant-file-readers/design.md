## Context

Netclaw has three behaviors for data that it does not know:

| File | Reader today | Result of one unknown field |
| --- | --- | --- |
| `tool-approvals.json` | `ApprovalEntryValidation.ReadUniqueMembers` with a fixed member list | The whole store is unavailable |
| `netclaw.json` | The daemon binder ignores the key. `ConfigSchemaDoctorCheck` reports an error | `doctor --fix` removes the key |
| Webhook routes, reminders, background jobs, devices, bootstrap state, OAuth tokens | `System.Text.Json` into a typed record | The field loads as nothing, and the next save deletes it |

A test on the current code confirmed the first row. A version 3 file with one extra field in one grant gives
`Unavailable (InvalidData)`. The file did not change on disk.

`secrets.json` and the `netclaw.json` editors already work on JSON nodes, so they keep unknown keys.
`hard-deny-overrides.json` already ignores unknown fields, and Netclaw never writes it. A deny rule that loses an unknown
refinement denies more calls, so it stays safe.

See [the engineering glossary](../../../docs/spec/GLOSSARY.md) for shared terms.

## Goals / Non-Goals

**Goals:**

- A file from a newer release loads in this release and in each later release.
- Unknown data adds no authority and survives a save.
- The operator can see the unknown data, because it can be a typing mistake.

**Non-Goals:**

- A new grant form or a new field.
- A tolerant reader for malformed JSON, or for an invalid value of a known field.
- A generic file layer for all stores.

## Decisions

### D1. Unknown is not malformed

The reader sorts each problem into one of two groups. The owner of the decision is the codec of each file.

| Group | Examples | Result |
| --- | --- | --- |
| Unknown | A member name that this release does not know. A `match` or `shell` string that it does not know. An audience key that it does not know. | Ignore it, keep it, and report it |
| Malformed | Invalid JSON. A duplicate member. A missing required member. A wrong JSON type. An invalid path or digest. | Fail as today |

A newer version number also fails as today. A version change means that an older release must not read the file. An
added field does not need a version change.

Alternative: make each bad entry non-fatal. Rejected. A damaged file would then lose grants with no error, and the rule
"no silent fallbacks" applies.

### D2. A limit needs a new `match` value

An older release ignores an unknown field. If that field limits the grant, the older release reads a broader grant.

Schematic example of the future exact-option grant:

```
unsafe:  match: TokenPrefix   verbTokens: [gh, api]   options: [--jq]
         older release ignores "options" -> the grant covers every "gh api" call

safe:    match: ExactOptions  verbTokens: [gh, api]   options: [--jq]
         older release does not know "ExactOptions" -> it skips the entry, and the call asks
```

The rule applies to each field that makes a grant cover fewer calls. A field that is only information, such as
`createdAt`, does not need a new `match` value.

Alternative: a `critical` list of field names in each entry. Rejected. It adds a second mechanism, and `match` already
exists for this purpose.

### D3. The store keeps the raw data

The codec gives the store the known grants and the unknown data. The unknown data is part of the loaded store data, so
its lifetime is the lifetime of the cached file content. It is durable only in the file.

Schematic read and save. It omits the lock and the file identity checks.

```
read(file):
  root      -> known members + unknown members
  audience  -> known audience, or unknown audience (kept as raw JSON)
  entry     -> known members -> ApprovalEntry + its unknown members
            -> unknown match or shell -> skipped entry (kept as raw JSON)

authorize(candidate): reads ApprovalEntry values only

save(data):
  write known data, then the unknown members, the skipped entries, and the unknown audiences
```

- `ApprovalEntry` carries its unknown members. They do not take part in the match or in
  `ToolApprovalEntryComparer.Equals`.
- The read step merges equal entries today. It does not merge an entry that has unknown members, because the merge would
  delete them.
- The snapshot that authorization reads has no skipped entry. The only consumers of the unknown data are the save step,
  the doctor check, and the CLI.
- A duplicate member name fails, also when the name is unknown.

`System.Text.Json` extension data (`[JsonExtensionData]`) fits the other typed records. The existing store classes keep
their shape.

### D4. A revoke also removes what it names

- `netclaw approvals revoke --tool <tool> --all` removes the skipped entries of that tool and audience too. If it did not, a
  revoked grant would return after an upgrade.
- `netclaw approvals list` prints the number of skipped entries for each audience and tool. The JSON output gets the same
  count.
- A revoke of one pattern matches known grants only.

### D5. The schema stays strict and the doctor result changes

`additionalProperties: false` stays in the schema. It is the detector for a typing mistake, and editors use it. Only the
result changes:

- `ConfigSchemaDoctorCheck` returns a warning when unknown keys are the only problem. It names each key.
- It returns an error when a known key has an invalid value. The message lists the errors first.
- A key that differs from a known key only in letter case is a known key. The check already gives it the spelling of the
  schema.
- A key that the schema rejects but the daemon reads is not unknown. It stays an error, as today. Two forms exist:

  | Form | Example | Why it stays an error |
  | --- | --- | --- |
  | Colon form | `"Slack:Enabled"` | The daemon reads it as `Enabled` in `Slack` |
  | Credential | `BotToken` in `Slack` | The daemon reads it, and a secret belongs in `secrets.json` |
- `SchemaFixResolver` loses the step that removes unknown keys. The two other steps stay. That step already skips the two
  forms above, so `HoldsCredential` stays for the check.

Alternative: remove `additionalProperties: false`. Rejected. The doctor would then not see a typing mistake such as
`Sesion`.

Alternative: a list of retired keys that `--fix` may remove. Not now. A later change can add it when a stale key causes a
real problem.

### D6. Save behavior of the typed stores

`WebhookRouteConfig`, `ReminderDefinition`, `BackgroundJobDefinition`, `PairedDevice`, `BootstrapStateRecord`, and
`McpOAuthTokenSet` get extension data. A copy with `with` keeps it. A code path that builds a new record from an old one
must copy it. `RestartManifest` does not need it, because Netclaw writes it once and reads it once.

The extension data can hold a secret that a newer release wrote. Logs, tool results, and API responses must not include it.

### Actor and persistence boundaries

No actor protocol changes. `ToolApprovalActor` reads the same snapshot type. No journal and no snapshot changes.

## Risks / Trade-offs

- [A limit gets a field but no new `match` value] → A spec rule, a review item in `CLAUDE.md`, and a test with an unknown
  `match` value. Each later grant change must add a test with the previous reader behavior.
- [A typing mistake in `netclaw.json` is now a warning] → The doctor names the key. The daemon already ignored it.
- [A stale key stays forever] → The warning stays until the operator removes the key.
- [An older release keeps entries that it cannot show] → `approvals list` prints the count.
- [Extension data leaks a secret] → Tests check the API and the tool output for each record in D6.
- [Two readers of `devices.json`] → The daemon and the wizard both use the same record, so both keep the fields.

### Failure modes

| Failure | Behavior |
| --- | --- |
| Malformed grants file | Unavailable, as today. The file does not change |
| Newer `version` value | Unavailable, as today. The file does not change |
| Unknown entry in a tool with no other grant | The call asks, or an unattended run denies it |
| The process stops during a save | The atomic replace keeps the old file or the new file |

## Migration Plan

1. Release N ships this change. No file changes on disk at the upgrade.
2. Release N+1 or later can write a new field or a new `match` value.
3. A rollback from N+1 to N keeps every known grant. A grant of a new kind asks again.
4. A rollback to 0.28.5 or older needs the removal of the new data, or a backup. The runbook states this.

## Open Questions

None. The owner approved the plan on 24 December 2026.

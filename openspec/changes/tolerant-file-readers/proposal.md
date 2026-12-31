## Why

One unknown field in one grant makes the whole `tool-approvals.json` file unavailable. Every call that needs a saved
grant is then denied with `approval_store_unavailable`. A reminder cannot recover, because nobody can answer a prompt.
An older daemon after a rollback, or an older CLI beside a newer daemon, meets this case as soon as a new release adds
a field.

The approval hardening plan adds fields to grants. Releases up to 0.28.5 have the strict reader. So the tolerant reader
must ship one release before the first new field.

Source: `docs/prd/PRD-001-netclaw-mvp.md` FR-011 (tool access), `docs/prd/PRD-004-cli-onboarding-and-config.md`
(configuration), and `docs/prd/PRD-008-scheduling-and-periodic-tasks.md` (reminders). Owner decision, 24 December 2026:
a new field gets ignored in every file type.

## What Changes

- The grants reader ignores an unknown field. The other grants stay usable.
- The grants reader skips an entry with an unknown `match` or `shell` value. The entry gives no authority, so the call
  asks. The other grants stay usable.
- A save keeps each unknown field and each skipped entry. An older CLI does not delete the data of a newer daemon.
- A field that limits a grant must come with a new `match` value. An older release then skips the grant. It does not
  read the grant as a broader one.
- `netclaw doctor` reports an unknown key in `netclaw.json` as a warning, not as an error. A key that the daemon reads but
  the schema rejects stays an error: a key in colon form, and a credential.
- **BREAKING**: `netclaw doctor --fix` no longer removes an unknown key from `netclaw.json`. The key stays until the
  operator removes it.
- `netclaw doctor` reports one warning for the unknown data in the grants file.
- The files that Netclaw reads and writes back through a typed record keep their unknown fields: webhook routes,
  reminder definitions, background job definitions, paired devices, bootstrap state, and MCP OAuth tokens.
- The configuration schema rule in `CLAUDE.md` changes to match.

### In scope

- The files above, the grants file, and the doctor check and fix for `netclaw.json`.

### Out of scope

- A new grant field, a new `match` value, script hashes, or host coverage. Later changes add them.
- A version change of any file. The grants file stays at version 3.
- Releases up to 0.28.5. Their reader stays strict.
- The reviewed safe-verb catalog. It is an embedded resource, so its reader and its data always come from one build.
- Tool call arguments. `tool-arg-validation` still rejects an unknown argument.
- Session journals and snapshots. They have their own wire rules.

## Capabilities

### New Capabilities

- `persisted-file-tolerance`: how Netclaw reads, keeps, and reports data that it does not know in the files that it
  owns.

### Modified Capabilities

- `tool-authorization`: TA-13 ignores unknown fields and skips entries of an unknown kind. A malformed file still makes
  the store unavailable.
- `session-config-decomposition`: an unknown `Session` property gives a doctor warning and stays in the file.

## Impact

- `src/Netclaw.Configuration`: `ApprovalEntryValidation`, `ApprovalEntryWireCodec`, `ApprovalStoreCodec`,
  `ToolApprovalStore`, `ApprovalGrantHygiene`, `WebhookRouteStore`, `BootstrapStateStore`.
- `src/Netclaw.Cli`: `ConfigSchemaDoctorCheck`, `SchemaFixResolver`, `DoctorFixService`,
  `ToolApprovalHygieneDoctorCheck`, `ApprovalsCommand`, the exposure step of the wizard.
- `src/Netclaw.Actors`: `ReminderDefinitionStore`, `BackgroundJobDefinitionStore`.
- `src/Netclaw.Daemon`: `DeviceRegistry`, `McpOAuthCredentialStore`.
- Documents: `CLAUDE.md`, `docs/architecture/tool-authorization.md`, `docs/spec/configuration.md`,
  `docs/runbooks/tool-approval-gates.md`, `docs/runbooks/adding-a-channel.md`, and the `netclaw-operations` skill.

### Security impact

- Unknown data never adds authority. An unknown entry covers no call.
- The remaining risk is a limit that an older release ignores. The rule for a new `match` value closes it.
- A malformed file, a duplicate member, and an invalid value of a known field still fail closed.

### Operational impact

- A stale key stays in `netclaw.json` with a doctor warning. Before, `doctor --fix` deleted it.
- A rollback to 0.28.5 or older still needs the removal of the new fields, or a backup of the grants file.

## MODIFIED Requirements

### Requirement: TA-13 The persistent grant store fails closed

Persistent grants SHALL live in `~/.netclaw/config/tool-approvals.json` with
`version` 3 and an `audiences` map keyed by audience, then by tool. Each entry
that this release can use SHALL have one closed form: token-prefix shell,
legacy-exact shell, or non-shell exact. A shell entry MAY carry `repository`, `repositoryWorktree`,
and a `sha256:` `assignmentDigest`. A null `directory` SHALL mean global.

- The first load of a version 2 file SHALL write a byte-identical
  `.v2.bak`, then convert valid shell entries to `LegacyExact` without
  token-prefix authority. A version 1 file SHALL be quarantined and replaced by
  an empty version 3 file. A future version SHALL stay byte-identical.
- A malformed, partial, or future-version file SHALL make the store
  unavailable. A call whose candidate needs a persistent grant SHALL then be
  denied with `approval_store_unavailable`. A chat grant or a one-time consent
  SHALL still cover its candidate.
- The store SHALL reject duplicate members, noncanonical tool keys, and control
  or bidi characters.
- The store SHALL ignore an unknown member of the root or of an entry. An
  unknown member SHALL NOT change what the entry covers, and SHALL NOT take
  part in the comparison of two entries.
- The store SHALL skip an entry whose `match` or `shell` value is an unknown
  string. The store SHALL skip an audience key that it does not know. Skipped
  data SHALL cover no candidate and SHALL NOT make the store unavailable.
- A save SHALL keep each unknown member and all skipped data. The store SHALL
  NOT merge an entry that has unknown members into an equal entry.
- A release that adds a member which makes a grant cover fewer calls SHALL also
  use a new `match` value for that grant. An earlier release then skips the
  grant and does not read a broader one.
- A revoke of all grants of one tool and audience SHALL also remove the skipped
  entries of that tool and audience. `netclaw approvals list` SHALL show the
  number of skipped entries.
- `netclaw doctor` SHALL report unknown members and skipped data as a warning.
  `netclaw doctor --fix` SHALL keep them.
- An equivalent new entry SHALL keep the existing entry and its `createdAt`.
- The daemon SHALL read the file at each check and SHALL NOT restart when it
  changes.

#### Scenario: Version 2 upgrade adds no authority

- **GIVEN** a version 2 store with shell entry `dotnet build`
- **WHEN** the daemon loads the store
- **THEN** it writes `tool-approvals.json.v2.bak`
- **AND** the entry becomes a `LegacyExact` grant that does not cover `dotnet build --no-restore`

#### Scenario: Malformed store denies an uncovered call

- **GIVEN** a malformed `tool-approvals.json`
- **WHEN** the model calls `shell_execute` with a command that no chat grant covers
- **THEN** authorization returns `Denied` with reason `approval_store_unavailable`

#### Scenario: Chat grant still covers with a malformed store

- **GIVEN** a malformed `tool-approvals.json` and a chat grant for `git status`
- **WHEN** the model calls `shell_execute` with `git status` in the same session
- **THEN** the chat grant covers the candidate

#### Scenario: One unknown member does not stop the other grants

- **GIVEN** a version 3 store with a global `git status` grant, and a global `gh api` grant that has the unknown member `note`
- **WHEN** the model calls `shell_execute` with `git status`, and then with `gh api repos/o/r`
- **THEN** each grant covers its candidate

#### Scenario: A grant of an unknown kind is not a broad grant

- **GIVEN** a version 3 store whose only `gh api` entry has the `match` value `FutureKind` and the member `options`
- **WHEN** the model calls `shell_execute` with `gh api repos/o/r` in a chat
- **THEN** authorization asks for consent
- **AND** an unattended run of that call returns `Denied` with reason `approval_required_unattended`

#### Scenario: A new grant keeps the skipped data

- **GIVEN** a version 3 store with an entry of the unknown kind `FutureKind`, an unknown root member, and an unknown audience key
- **WHEN** the user approves another command with "Always anywhere"
- **THEN** the file has the new grant
- **AND** the file still has the unknown entry, the unknown root member, and the unknown audience with equal JSON values

#### Scenario: A malformed entry still fails closed

- **GIVEN** a version 3 store with one valid grant, and one `TokenPrefix` entry with no `verbTokens`
- **WHEN** the model calls `shell_execute` with a command that needs a persistent grant
- **THEN** authorization returns `Denied` with reason `approval_store_unavailable`
- **AND** the file does not change

#### Scenario: A full revoke removes a grant of an unknown kind

- **GIVEN** a personal `shell_execute` list with one known grant and one entry of the unknown kind `FutureKind`
- **WHEN** the operator runs `netclaw approvals revoke --tool shell_execute --all --audience personal`
- **THEN** the file has no personal `shell_execute` entry

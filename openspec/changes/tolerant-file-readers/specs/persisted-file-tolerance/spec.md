## ADDED Requirements

### Requirement: An unknown field does not make a file fail

When Netclaw reads a JSON file that it owns, it SHALL ignore a member that it does not know. The known members SHALL load
as if the unknown member were absent. This rule applies to `netclaw.json`, `tool-approvals.json`, webhook route files,
reminder definitions, background job definitions, `devices.json`, the bootstrap state, and stored MCP OAuth tokens.

Malformed JSON and an invalid value of a known member SHALL still fail as the owner of that file specifies. This
requirement does not apply to tool call arguments, embedded resources, session journals, or session snapshots.

#### Scenario: A reminder from a newer release loads

- **GIVEN** a reminder definition file with valid known fields and the unknown field `futureField`
- **WHEN** the daemon loads the reminder definitions
- **THEN** the reminder is scheduled with its known fields

#### Scenario: A malformed file is not an unknown field

- **GIVEN** a reminder definition file with an unknown field and an invalid `audience` value
- **WHEN** the daemon loads the reminder definitions
- **THEN** the reminder is not scheduled, and the existing load failure is reported

### Requirement: A save keeps unknown fields

When Netclaw changes a file that it owns, it SHALL keep each unknown member of the root and of each entry that the change
does not remove. The value SHALL stay equal as JSON. Whitespace and member order can change.

Netclaw SHALL NOT write an unknown member or its value to a log, a tool result, or an API response. A doctor finding SHALL
name the member and SHALL NOT show its value.

#### Scenario: An older CLI changes a newer file

- **GIVEN** a webhook route file with the unknown field `futureField` that has the value `{"a":1}`
- **WHEN** the operator disables the route with this release
- **THEN** the route is disabled
- **AND** the file still has `futureField` with the value `{"a":1}`

#### Scenario: A device update keeps the unknown field of another device

- **GIVEN** `devices.json` with two devices, and the second device has an unknown field
- **WHEN** the daemon updates the last-used time of the first device
- **THEN** the second device still has its unknown field

#### Scenario: An unknown value stays private

- **GIVEN** a reminder definition with an unknown field whose value is `secret-value`
- **WHEN** a session calls `list_reminders`
- **THEN** the tool result does not contain `secret-value`

### Requirement: Doctor reports unknown configuration keys as a warning

`netclaw doctor` SHALL report an unknown key in `netclaw.json` as a warning and SHALL name the path of the key. When the
file also has an invalid value of a known key, the result SHALL be an error, and the message SHALL list the invalid values
first.

`netclaw doctor --fix` SHALL NOT remove an unknown key from `netclaw.json`.

A key that the daemon reads is not an unknown key. A key that differs from a known key only in letter case is a known key.
A key in colon form, such as `"Slack:Enabled"`, and a key that holds a credential SHALL stay an error when the schema
rejects them.

#### Scenario: An unknown key gives a warning

- **GIVEN** a valid `netclaw.json` with the extra key `Session.FutureOption`
- **WHEN** the operator runs `netclaw doctor`
- **THEN** the Config Schema check returns a warning that names `/Session/FutureOption`

#### Scenario: Fix keeps the unknown key

- **GIVEN** a `netclaw.json` with the extra key `Session.FutureOption`
- **WHEN** the operator runs `netclaw doctor --fix --yes`
- **THEN** the file still has `Session.FutureOption` with the same value

#### Scenario: An invalid known value stays an error

- **GIVEN** a `netclaw.json` with an unknown key and a text value for a numeric `Session` property
- **WHEN** the operator runs `netclaw doctor`
- **THEN** the Config Schema check returns an error
- **AND** the message lists the invalid numeric property before the unknown key

#### Scenario: A misplaced credential stays an error

- **GIVEN** a `netclaw.json` with a plain-text `BotToken` in the `Slack` section
- **WHEN** the operator runs `netclaw doctor`
- **THEN** the Config Schema check returns an error that names the key
- **AND** the result does not show its value

#### Scenario: A key in colon form stays an error

- **GIVEN** a `netclaw.json` with the key `"Slack:Enabled"`
- **WHEN** the operator runs `netclaw doctor`
- **THEN** the Config Schema check returns an error that names the key

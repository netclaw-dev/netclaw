## MODIFIED Requirements

### Requirement: JSON schema validation for Session section

The `netclaw-config.v1.schema.json` Session section SHALL use
`additionalProperties: false` with explicit property definitions. Schema
validation SHALL find an unknown property in the Session section. `netclaw doctor`
SHALL report it as a warning, and the daemon SHALL ignore it.

The Session schema SHALL define `MaxToolIterationsPerTurn` and SHALL NOT define
`MaxToolCallsPerTurn`.

#### Scenario: Valid Session config passes schema validation

- **GIVEN** a `netclaw.json` with `"Session": { "MaxToolIterationsPerTurn": 50 }`
- **WHEN** schema validation runs
- **THEN** validation passes

#### Scenario: Stale tool-call limit property gives a warning

- **GIVEN** a `netclaw.json` with `"Session": { "MaxToolCallsPerTurn": 30 }`
- **WHEN** the operator runs `netclaw doctor`
- **THEN** the Config Schema check returns a warning that identifies the unknown property
- **AND** the property stays in the file

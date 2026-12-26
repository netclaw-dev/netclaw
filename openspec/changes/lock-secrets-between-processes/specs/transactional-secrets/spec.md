## MODIFIED Requirements

### Requirement: Secrets mutation is a serialized transaction

The system SHALL provide a path-scoped transactional update operation for
secrets.json that derives its lock identity from the canonical path — resolving a
symlinked parent directory so two spellings of one file share a lock — then holds
that lock across reading the latest file, decryption of encrypted leaves, JSON
parsing, the caller's mutation, serialization, encryption, and atomic file
replacement with permission hardening. A caller that adopts this transaction SHALL
express its owned field mutations against the latest document read inside it;
acquiring the lock and then writing a whole-file snapshot captured before the lock
SHALL NOT satisfy this requirement. Intentional whole-file replacement MAY retain
the direct write path but SHALL participate in the same path lock. Existing
encryption behavior and file-permission hardening SHALL be preserved.

The lock SHALL serialize writers in one process and writers in different
processes of the same configuration folder. The CLI commands, the configuration
screens, the wizard, and the daemon SHALL change secrets.json through this
transaction only. The operating system SHALL release the lock when a process
stops, so a crash leaves no lock behind.

A read SHALL NOT need the lock, because a write replaces the file atomically. A
read SHALL work in a configuration folder that is read-only.

#### Scenario: Concurrent updates to different sections both survive

- **GIVEN** two writers concurrently update different secret sections of the same secrets file
- **WHEN** both transactions complete
- **THEN** the resulting file contains both updates
- **AND** every unrelated secret section is preserved

#### Scenario: MCP token refresh races an operator secret update

- **GIVEN** an MCP OAuth token refresh persists rotated credentials
- **AND** a config-editor or wizard save concurrently updates another secret section
- **WHEN** both operations complete
- **THEN** neither update is lost
- **AND** the file remains well-formed, encrypted per existing policy, and permission-hardened

#### Scenario: Two spellings of one path share a lock

- **GIVEN** two writers reach the same secrets file through different paths, one via a symlinked config directory
- **WHEN** their transactions overlap
- **THEN** the second transaction observes the first transaction's committed state before applying its mutation

#### Scenario: Long-lived editor replays owned changes against current secrets

- **GIVEN** a config editor loaded secrets before an MCP token refresh committed new credentials
- **WHEN** the editor later saves changes to a different secret section
- **THEN** the editor applies only its owned field changes to the latest locked document
- **AND** the refreshed MCP credentials remain unchanged

#### Scenario: CLI commands in different processes run at the same time

- **GIVEN** several `netclaw secrets set` processes start at the same time, and each one sets a different secret
- **WHEN** all processes complete
- **THEN** the file contains each new secret

#### Scenario: A CLI command runs during a token refresh of the daemon

- **GIVEN** the daemon saves refreshed OAuth tokens
- **WHEN** `netclaw provider add` or `netclaw secrets set` changes another secret in the same moment
- **THEN** the file contains the refreshed tokens and the new secret

#### Scenario: The daemon starts with a read-only configuration folder

- **GIVEN** a configuration folder in which no process can create a file
- **WHEN** the daemon reads its stored MCP tokens and its device token at start
- **THEN** the read succeeds without a lock file

### Requirement: Secrets persistence failure is loud

A failed secrets transaction SHALL propagate an error to the caller. The
system SHALL NOT report success, advance in-memory state, or continue
silently when serialization, encryption, or file replacement fails.

#### Scenario: Disk failure surfaces to the caller

- **GIVEN** the underlying file replacement fails (for example, permissions or a full disk)
- **WHEN** a caller runs a transactional secrets update
- **THEN** the transaction throws or returns a failure to the caller
- **AND** the previous file content remains intact
- **AND** no caller-visible state reports the update as persisted

#### Scenario: The lock is not available

- **GIVEN** a process cannot open or get the lock of secrets.json
- **WHEN** a caller runs a transactional secrets update
- **THEN** the caller gets an error that names the lock
- **AND** the previous file content remains intact

## ADDED Requirements

### Requirement: An unreadable secret does not stop an update

A transactional secrets update SHALL keep the stored text of a secret that it
cannot decrypt, and SHALL apply the change of the caller to the other values. A
caller that reads a secret to use it SHALL get an error for an unreadable secret,
and SHALL NOT get the encrypted text as the value.

#### Scenario: The operator saves a new key after the key files are lost

- **GIVEN** a secrets file with a provider key and a bot token that nobody can decrypt
- **WHEN** the operator runs `netclaw provider add` with a new API key
- **THEN** the file contains the new key, encrypted
- **AND** the stored text of the bot token does not change

#### Scenario: The daemon does not use an unreadable token

- **GIVEN** a stored MCP token that nobody can decrypt
- **WHEN** the daemon loads its MCP tokens
- **THEN** the daemon reports the error
- **AND** the daemon does not send the encrypted text to an MCP server

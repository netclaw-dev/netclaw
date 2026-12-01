# ADR-005: The Daemon Owns Configuration

**Date:** 2026-12-01
**Status:** Proposed
**Context:** Config ownership — `netclaw.json` is a default store, a source of truth, a display surface, and an edit surface at the same time, and each of those uses has caused defects

This record states the goals of the config rework and the purpose of each pull
request in it. A reviewer or an implementation agent reads this record first.
Each PR in the stack names the section of this record that it implements.

## Decision

The daemon becomes the only writer of `netclaw.json`, and the only component
that decides what the effective configuration is.

1. **`netclaw.json` holds operator choices only.** It holds a value that an
   operator set, or a fact that Netclaw cannot infer. The options classes own
   each default. The file holds no default, no derived value, and no runtime
   state.
2. **Each value reports its source.** The source is a code default,
   `netclaw.json`, `secrets.json`, or a `NETCLAW_*` environment variable. The
   daemon computes the source, because its environment differs from the
   environment of the CLI.
3. **An environment variable is read-only.** A write to a key that an
   environment variable owns is refused, and the refusal names the variable.
4. **Clients call the daemon.** The CLI, the TUI, `netclaw init`, and
   `netclaw doctor` use an HTTP API. They do not read or write the config
   files.
5. **The daemon stays up when the config is broken.** A config fault puts the
   daemon in a Setup state that serves only the control plane. An invalid
   `Daemon` section is the exception, because it holds the listen address.
6. **A shape change is a versioned migration.** The daemon makes a backup,
   proves that each access decision stays the same, and writes the file once.

## Context

### Evidence

- A review of 719 issues and 1,773 PRs found 95 config items in nine root-cause
  classes. Two classes disappear when the file holds operator choices only, and
  four more mostly disappear.
- 36 entry points in 24 files under `src/Netclaw.Cli` write `netclaw.json`. Four
  installer writes add to that. Each writer loads the full file, changes it in
  memory, and writes the full file. No writer takes a lock.
- 10 save paths use the key-level pipeline `ConfigEditorSession` and
  `SectionContribution`. 28 writers bypass it.
- 14 of the 25 `netclaw doctor` checks read `netclaw.json` as raw text. They
  give a wrong verdict when a value comes from `secrets.json` or from an
  environment variable. For example, `NETCLAW_Daemon__Host=0.0.0.0` passes the
  exposure check as a loopback bind.
- A missing `Tools` section or `Security` section is a doctor error today. A
  sparse file therefore fails doctor.
- Each applied change restarts the full host. `ConfigWatcherActor` validates
  only Models, Providers, provider plugins, and Notifications. A bad `Tools`,
  `Daemon`, or `Session` value passes the watcher and stops the next host
  generation.
- `Program.cs` sets exit code 1 on a model config fault and on bad JSON. No API
  can then report the fault.

### Why the environment matters

A systemd install gets its variables from `daemon.env`. A container gets them
from the container environment. The CLI gets the variables of the operator's
shell. A reader in the CLI cannot know what the daemon sees.

## Goals

1. Remove the recurrent defect classes with one ownership rule, not with a
   patch for each writer.
2. Make an install scriptable: no person, no terminal, and no wizard.
3. Make `NETCLAW_*` variables a first-class, read-only deployment layer.
4. Keep the security posture and each operator choice the same through each
   migration.

## Non-goals

- Removal of `netclaw.json` or of the init wizard.
- Native AOT for the CLI, and a web UI. Both become simpler after this work,
  and both are outside it.
- A split of the HTTP listener into a control plane and a public ingress.
- A change to the model role design. That change is `configVersion` 3.

## Design rules

### Source report

The daemon walks `IConfigurationRoot.Providers` from last to first. The first
provider that holds a key owns that key. If no provider holds the key, the
value is a code default. A secret reports its source and never its value. The
classifier uses the `SensitiveString` type and the credential name rules, not
the source, because an environment value can also be a secret.

A value that the daemon derives from another key reports that origin. The tool
audience profiles and the shell mode derive from the deployment posture.

### Write rules

1. A key that an environment variable owns is refused with HTTP 409 and the
   variable name.
2. A value equal to the code default removes the key from the file.
3. A write is a set of set and delete operations on keys. The daemon applies
   all of them or none. No write replaces a section.
4. A list comes from one source. A list from two sources is a config fault
   that names both sources.
5. The daemon validates the full result before it writes. An invalid result
   gets HTTP 422 with the findings, and the file does not change.
6. The request carries the hash of the file that the client read. A different
   hash gets HTTP 412.
7. The daemon answers first and then restarts its host in the same process.

### Setup state

A config fault starts the control plane only: health, pairing, the config API,
the doctor API, and the OAuth callbacks. No channel, scheduler, webhook,
session, or model call runs. `/api/health/status` reports the state and the
missing inputs, each with its key, a description, and the variable name.

### Doctor

Doctor becomes a report that the daemon produces from the validation that it
runs at startup. A finding carries a stable id, a severity, the key, the
source, and the fix that is available. The CLI keeps only the checks that must
work when the daemon is unreachable. Doctor does not read `netclaw.json` for a
verdict.

### Version 2 file shape

- **Channels.** The four parallel collections of a platform section become one
  `Channels` dictionary keyed by channel ID and one `DirectMessages` object. An
  array merges across sources by index, so a file list and an environment item
  mix silently. A dictionary layers one channel at a time.
- **Session aliases.** The root-level alias keys move to `Session.Tuning`.
- **`Slack.SocketMode`.** The key leaves the file only when it is `true`.
- **Retired keys.** `OAuthTokenExpiry`, notification webhook URLs, and skill
  feed API keys move to `secrets.json`.

The migration changes shape only. A copied default leaves the file only when
the operator runs `netclaw doctor --fix`.

### Migration guards

1. The runner reads the version from the bytes of `netclaw.json` only.
   `secrets.json` can also hold `configVersion`.
2. Each step is a pure function on the JSON in memory.
3. Before the write, the runner binds the original and the result and compares
   the access decisions. A difference stops the migration.
4. The backup is a byte copy. The write follows a symlink and never replaces
   the link.
5. Only the migration changes `configVersion`.
6. The reload path runs the same steps, because a CLI from an old release can
   write a version 1 shape at any time.
7. A file that the daemon cannot write stays unchanged. The daemon runs on the
   migrated result in memory and reports that at each start.

## Security

The write API must not be weaker than the protection that the file has today.
The agent's file and shell tools cannot write the config directory, and they
cannot read `secrets.json` or the key ring.

In `Local` exposure mode, a loopback request is Operator with no token. A
config write route with the default authorization would let a loopback request
from the agent's shell change the posture. Therefore:

| Daemon state | Exposure mode | Accepted for a write |
| --- | --- | --- |
| Ready | `Local` | A local-control proof for the write operation |
| Ready | Each other mode | The bearer token of the bootstrap device |
| Setup | Each mode | A local-control proof, or the bootstrap device token |

Positive example: `docker exec ... netclaw config set` in a new container
sends a local-control proof, and the daemon in Setup accepts the write.

Negative example: a `curl` from the agent's shell sends a PATCH for
`Security:DeploymentPosture` with a loopback address and no proof. The daemon
answers 401 and writes nothing.

Each change to posture, shell mode, a channel allow-list, an audience, or a
tool profile gets one audit record. `docs/architecture/tool-authorization.md`
changes in the same PR as the write API.

## Pull request sequence

Each PR ships a result that an operator can see.

| PR | Goal | Visible result |
| --- | --- | --- |
| ADR | This record | The goals and the sequence are in the repository |
| 0 | Correct the defects that the audits found in the current write and fix paths | `doctor --fix` keeps a symlinked file and a key in a different letter case |
| 1 | Source report: `GET /api/config`, `netclaw config show`, `netclaw config get` | Each key shows its value and its source |
| 2a | One validation pass that runs each binder and collects each failure | A bad `Tools` or `Session` value no longer passes the file watcher |
| 2b | Setup state in place of exit code 1 | A daemon with a broken model config stays up and names the fault |
| 3a | Write API with `config set`, `config unset`, and `secrets set` | A write to a key that an environment variable owns is refused |
| 3b | The other write commands call the API | No command writes `netclaw.json` directly |
| 4 | The `netclaw config` TUI editors call the API | A field that an environment variable owns is locked |
| 5 | Doctor in the daemon | Doctor gives the same verdict for a file install and an environment install |
| 6a | Version 2 channel shape and the migration library, with upgrade tests | The runtime reads both shapes. A corpus proves that each decision stays the same. |
| 6b | Migration at daemon startup, with a backup | An existing install moves to version 2 with no edit by the operator |
| 7 | Init writes through the API | A guard test fails if code outside the daemon writes `netclaw.json` |

The first stack holds the ADR, PR 1, and PR 6a. PR 1 and PR 6a need no open
decision, and neither changes the behavior of an existing install.

## Compatibility contract

- The CLI and the daemon upgrade together. A new CLI with an old daemon stops
  with an error.
- Downgrade has no support. The operator restores the backup and the old
  binaries.
- `configVersion` goes up only for a real shape change.
- A file with a version above the known version stops the daemon.
- Nothing leaves the file automatically, except through a migration step.

## Open decisions

The maintainer has not decided these items. Each line gives the recommendation
of the design work.

1. Remove the offline CLI writer: yes, if item 2 is also yes.
2. Setup state on a broken config: yes, for each section except `Daemon`.
3. One `configVersion` change or two: two. Version 3 holds the model shape.
4. Session root aliases: drop them. Keep `Session.Tuning` in the schema.
5. A role list from the environment comes from one source: yes.
6. `config show` flags unused model definitions: yes, as information only.
7. Model roles: Main and Compaction are built in. The sub-agent default stays
   Compaction.
8. New channels wait for PRs 1 to 4 for their config surface: yes.
9. A config write in `Local` mode needs the local-control proof: yes.
10. `DefaultChannelId`: remove the key and keep its effect. It admits one
    channel at the Public audience.
11. MCP tool grants stay in the file in version 2: yes. An absent grant list
    permits each tool of the server, and a released daemon ignores
    `configVersion`.
12. A version 1 environment key after the upgrade: the runtime reads both
    shapes, so the key keeps its effect. Remove version 1 input in a named
    later release.
13. A file that the daemon cannot rewrite: run on the migrated result in
    memory, and report that at each start.

## Alternatives considered

**A new resolver type system first.** Two earlier plans started with a source
type system and an equivalence corpus, and then added the API. Both stopped,
because the first PRs showed no result. The provider walk needs about 50 lines
and no new type system.

**Keep the CLI as a second writer when the daemon is down.** Two write paths
drift, and the CLI sees a different environment. The Setup state makes the
case rare, and a hand edit stays as the recovery path.

**Move MCP tool grants to a state store.** An absent grant list means that each
tool passes. A released daemon ignores `configVersion`, so an old daemon on a
migrated file would open each tool to the Team and Public audiences.

**Refuse to start when the file cannot be rewritten.** That turns each fleet
upgrade into an outage, and the next render of a managed file reverts a
rewrite.

**Remove copied defaults in the migration.** A removal changes which value
wins after a later default change. The operator must request it.

## Consequences

- An operator can script an install with environment variables alone.
- A change to a code default reaches each install, because the file no longer
  holds a copy.
- The daemon becomes a required part of each config change. `netclaw init`
  starts the daemon before it writes.
- The write API is a new authority surface. It needs a named authorization
  policy, a new local-control operation, and an audit record.
- The runtime reads two channel shapes for a time. That costs one
  normalization point and its tests.
- The Configuration Schema Sync Rule in `CLAUDE.md` tells a contributor to add
  a schema default so that the fix resolver can insert it. That rule writes a
  default into the file, so it needs new text when PR 3a merges.

## Basis and limits

Four code audits read the `dev` branch at commit `a5933463c` on 2026-12-01.
They built nothing and ran nothing. Three claims need a run before work depends
on them: the deletion of a key in a different letter case by `doctor --fix`,
the replacement of `devices.json` after a parse failure, and the Operator
identity of a loopback request from the agent's shell in `Local` mode.

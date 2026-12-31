# ADR-005: The Daemon Owns Configuration

**Date:** 2026-12-01
**Status:** Accepted
**Context:** Config ownership — `netclaw.json` is a default store, a source of truth, a display surface, and an edit surface at the same time, and each of those uses has caused defects

This record states the goals of the config rework and the purpose of each pull
request in it. A reviewer or an implementation agent reads this record first.
Each PR in the stack names the section of this record that it implements.

The maintainer approved this record on 2026-12-24. The approval does not close an
item in the section "Open decisions". That section lists the choices that are
still open.

## Decision

The daemon becomes the only writer of `netclaw.json`, and the only component
that decides what the effective configuration is.

1. **`netclaw.json` holds operator choices only.** It holds a value that an
   operator set, or a fact that Netclaw cannot infer. The options classes own
   each default. The file holds no default, no derived value, and no runtime
   state.
2. **Each value reports its source.** The daemon computes the source, because
   its environment differs from the environment of the CLI.
3. **An environment variable is read-only.** A write to a key that an
   environment variable owns is refused, and the refusal names the variable.
4. **Clients call the daemon.** The CLI, the TUI, `netclaw init`, and
   `netclaw doctor` use an HTTP API. They do not read or write the config
   files. Open decision 1 asks whether the CLI keeps an offline writer.
5. **The daemon stays up when the config is broken.** A config fault puts the
   daemon in a Setup state that serves only the control plane. An invalid
   `Daemon` section is the exception, because it holds the listen address.
   Open decision 2 covers this rule.
6. **A shape change is a versioned migration that the operator starts.** The
   daemon makes a backup, proves that each access decision stays the same, and
   writes the file once. An upgrade or a daemon start never migrates the file.

## Context

### Evidence

An audit read the `dev` branch at commit `a5933463c` on 2026-12-01.

- A review of 719 issues and 1,773 PRs found 95 config items in nine root-cause
  classes. Two classes disappear when the file holds operator choices only, and
  four more mostly disappear.
- About 36 entry points in about 24 files under `src/Netclaw.Cli` write
  `netclaw.json`. Four installer writes add to that. A second reviewer could not
  reproduce the exact count, because a rollback write can count as its own entry
  point. The count is approximate. The pattern is not: each writer loads the
  full file, changes it in memory, and writes the full file, and no writer takes
  a lock (`ConfigFileHelper.cs:243-263`).
- About 10 save paths use the key-level pipeline `ConfigEditorSession` and
  `SectionContribution`. The other writers bypass it.
- 14 of the 25 `netclaw doctor` checks read `netclaw.json` as raw text. They
  give a wrong verdict when a value comes from `secrets.json` or from an
  environment variable. For example, `NETCLAW_Daemon__Host=0.0.0.0` passes the
  exposure check as a loopback bind (`ExposureModeDoctorCheck.cs:44,50`).
- A missing `Tools` section or `Security` section is a doctor error today. A
  sparse file therefore fails doctor.
- Each applied change restarts the full host. `ConfigWatcherActor` validates
  only the JSON syntax, Models, Providers, provider plugins, and Notifications
  (`ConfigWatcherActor.cs:190-196`). A bad `Tools`, `Daemon`, or `Session`
  value passes the watcher and stops the next host generation.
- `Program.cs` sets exit code 1 on a model config fault, on bad JSON, and on an
  options validation fault. No API can then report the fault.
- In `Local` exposure mode, each loopback request is Operator with no token
  (`LoopbackAuthenticationHandler.cs:48-75`). The CLI sends no token in that
  mode (`DaemonClientFactory.cs:58-59`).

### Why the environment matters

A systemd install gets its variables from `daemon.env`. A container gets them
from the container environment. The CLI gets the variables of the operator's
shell. A reader in the CLI cannot know what the daemon sees.

## Goals

1. Make `netclaw.json` small. It holds overrides, not a copy of each default.
2. Move each existing user to the small file safely. The move is optional.
3. Make the config editable through the HTTP API, so that a management
   interface such as a web UI can use it.
4. Remove the recurrent defect classes with one ownership rule, not with a
   patch for each writer.
5. Make an install scriptable: no person, no terminal, and no wizard.
6. Make `NETCLAW_*` variables a first-class, read-only deployment layer.
7. Keep the security posture and each operator choice the same through each
   migration.

## Non-goals

- Removal of `netclaw.json` or of the init wizard.
- Native AOT for the CLI. It becomes simpler after this work.
- The web UI itself. This work builds the API that the web UI needs.
- A split of the HTTP listener into a control plane and a public ingress.
- A change to the model role design. That change is `configVersion` 3.

## User story

This story is the acceptance test for the full rework. The line counts come from
one real install, and the section "Basis and limits" states how they were
measured. The command output is an example, and the final text can differ.

**The promise: Netclaw never changes the file of an operator without a request,
and it never changes behavior before it shows the change.**

### Before the upgrade

An operator runs Netclaw with a chat channel, several models, and several MCP
servers. `netclaw.json` has 540 lines, and the operator cannot tell which lines
are choices. Tool output stops at 32,000 characters. The file holds an old
default for that limit, and the code default changed to 256,000 in June 2026.

### The upgrade

Nothing in the file changes. The channel, the models, and the MCP servers work
as before. `netclaw doctor` adds one note:

```text
netclaw.json: 143 of 540 lines repeat a default or are empty.
Run `netclaw doctor --fix` to review them.
```

The operator ignores the note for a week, and nothing breaks.

### The cleanup

The operator runs `netclaw doctor --fix`:

```text
Safe to remove (no change in behavior)              143 lines
Old default: MaxOutputChars 32,000 (now 256,000)    use the new one? [y/N]
11 model definitions that no role uses              remove? [y/N]
Rules for 3 MCP servers that are not configured     remove? [y/N]
```

The operator answers yes to all three questions. Netclaw makes a backup, and
then it compares the settings of the old file and the new file. The only
differences are the ones that the operator approved, so Netclaw saves the file.

The file now has about 309 lines. It keeps each choice of the operator:

- the approval rules for the shell and for MCP tools
- the tool lists of the MCP servers
- the chat channel and the allowed user
- the model of each role

If something looks wrong, the operator restores the backup.

### The web UI

The operator later opens a web UI that uses the config API.

- The operator changes the Main model. Netclaw changes that one setting and
  leaves the rest of the file alone.
- Each setting shows its source: an operator choice, a default, or an
  environment variable.
- A field that an environment variable owns is locked, and it names the
  variable.

### The operator who never runs the cleanup

A second operator has a similar file and never runs the cleanup. The file stays
large. Each upgrade still works, and the web UI works for that operator too.

### Acceptance criteria

These criteria restate the story as tests.

1. An upgrade alone does not change a byte of `netclaw.json`.
2. `netclaw doctor` reports a removable value and changes nothing.
3. The cleanup calls a value safe to remove only when it equals the current
   default.
4. For a value that equals an old default, the cleanup shows both values and
   asks. With no answer, the value stays.
5. The cleanup makes a backup before it writes. The backup restores the original
   bytes.
6. The cleanup compares the effective settings of both files through the binder
   that the daemon uses. An unapproved difference stops the write, and the
   message names the key.
7. An edit through the API changes only the keys in the request.
8. An install that never runs the cleanup passes criteria 1, 2, and 7.

Examples:

- **Removed.** A `Team` profile holds `ToolsMode: Allowlist`, which is the
  current default. The operator approves, and the key leaves the file.
- **Kept.** A `Personal` profile holds `McpServersMode: Allowlist`, and the
  default is `All`. The value is an operator choice, so the cleanup never offers
  to remove it.

PR B in the section "Pull request sequence" builds the report and the cleanup.

## Design rules

### Source report

PR 1 builds the first part of this rule.

- The daemon walks `IConfigurationRoot.Providers` from last to first. The first
  provider that holds a key owns that key.
- The sources are `netclaw.json` (`File`), `secrets.json` (`Secrets`), a
  `NETCLAW_*` variable (`Environment`), and any other provider (`Host`), such
  as an unprefixed variable or `appsettings.json`. The report lists only keys
  that a Netclaw layer holds.
- A key that no layer holds is absent from the report, and
  `GET /api/config/entry?key=` answers 404.
- The report shows a value only when the value cannot hold a credential. It
  shows a number, a switch, a time span, and the text settings on one list
  (`ConfigSourceReportBuilder.ShownTextSettings`).
- Each other text value is hidden, and the report still shows its source. A
  text setting that a later release adds stays hidden until someone puts it on
  the list. An endpoint, a URL, and an MCP server argument are not on the list,
  because an operator can put a credential in them.
- The name rules apply before the list. They hide each value that
  `secrets.json` holds, each value under a credential name, and each value
  under `Providers:<name>:VendorOptions`. They apply to each source, because an
  environment value can also be a credential.

A later PR adds two sources: the code default of a key that no layer holds, and
the origin of a derived value. The tool audience profiles and the shell mode
derive from the deployment posture.

### Write rules

1. A key that an environment variable owns is refused with HTTP 409 and the
   variable name.
2. A set keeps the value in the file, also when it equals the code default. Only
   an unset removes the key. So a later default does not replace a value that the
   operator set. A client sends only the keys that the operator changed.
3. A write is a set of set and delete operations on keys. The daemon applies
   all of them or none. No write replaces a section.
4. A list comes from one source. A list from two sources is a config fault
   that names both sources. This rule can stop an install that works today.
   Open decision 16 covers that.
5. The daemon validates the full result before it writes. An invalid result
   gets HTTP 422 with the findings, and the file does not change.
6. The request carries the hash of the file that the client read. A different
   hash gets HTTP 412.
7. The daemon answers first and then restarts its host in the same process.
8. The write never replaces a symlink with a regular file. `ConfigFileHelper`
   does that today when the link target cannot be written
   (`ConfigFileHelper.cs:256-262`). The daemon writer must not.
9. The daemon keeps the previous bytes of the file until the new host is ready.
   When the new host does not start, the daemon restores those bytes, starts
   with them, and reports the fault. An example is a write that passes the
   validation and then fails in a channel at startup.

### Report of access changes

The daemon computes the effective access at each start and at each reload. The
access holds the audience of each configured channel and of direct messages, and
the tools, file roots, shell mode, and MCP grants of each audience. The daemon
owns this record and keeps it on disk. It compares the new access with the
record and reports each difference in the log, in `netclaw status`, and in
`netclaw doctor`. The report does not stop the daemon.

The cause of the change does not matter. The report covers a new default in a
release, a hand edit, a CLI write, and a write from the agent's shell.

- **Reported.** A release changes the default tools of the Team audience. The
  first start after the upgrade names each added tool.
- **Not reported.** The operator changes `Session:TurnLlmTimeoutSeconds`. The
  effective access is the same.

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
- **Both shapes.** The runtime reads both shapes, from each layer, through one
  binder. One platform section cannot mix them, also across layers.
- **Session aliases.** The root-level alias keys move to `Session.Tuning`.
- **`Slack.SocketMode`.** The key leaves the file only when it is `true`.
- **Retired keys.** A later PR moves `OAuthTokenExpiry`, notification webhook
  URLs, and skill feed API keys to `secrets.json`. `doctor --fix` does that
  today.

The migration changes shape only, with one exception. It removes
`Slack.SocketMode: true`. That value is the only one that gives a working Slack
channel, because `false` stops the channel. So a later change of the default
cannot make the removal wrong. Each other copied default leaves the file only
when the operator runs `netclaw doctor --fix`.

### Migration guards

1. The runner reads the version from the bytes of `netclaw.json` only.
   `secrets.json` can also hold `configVersion` (`BootstrapDeviceSeeder.cs:92`).
2. Each step is a pure function on the JSON in memory.
3. Before the write, the runner binds the original and the result through the
   code that the daemon uses, with each layer above the file, and compares the
   access decisions. A difference stops the migration. PR 6a builds the check.
   PR 6b builds the runner that calls it.
4. The backup is a byte copy. The write follows a symlink and never replaces
   the link.
5. Only the migration changes `configVersion`. Today several writers stamp the
   current version on each save: `ConfigEditorSession.Save`,
   `TelemetryAlertingConfigViewModel` (line 409), `DoctorFixService`
   (lines 90-92), and the `ConfigFileHelper` skeleton. PR 6b must change each
   of them before it raises the version constant to 2. Otherwise a save stamps
   version 2 on a version 1 file, and `doctor --fix` then validates that file
   against the version 2 schema.
6. The reload path checks each platform section through the binder.
   `ConfigWatcherActor` rejects a reload that the binder refuses, so a bad hand
   edit cannot stop the next host generation.
7. A version 2 file that holds a version 1 channel key is a config fault. An
   old CLI can write such a key. The daemon reports the key. It does not repair
   the file silently.
8. A file that the daemon cannot write stays unchanged. The migration reports
   the reason, and the daemon keeps the version 1 shape.
9. The migration runs only from `netclaw doctor --fix`, after the operator
   approves it.

### What happens when the migration does not run

The runtime reads both shapes. An operator who never asks for the migration
stays on the version 1 shape, and the install keeps running. A refusal has the
same result, and `netclaw doctor --fix` reports the reason.

The migration refuses a platform section in these cases. The runtime still runs
in each of them:

- **A channel that only `DefaultChannelId` admits, with no explicit audience.**
  `DefaultChannelId` is not a send target. It admits one more channel. In that
  channel a sender in `AllowedUserIds` gets the Team audience, and the policy
  denies other senders. The thread history of other senders gets Public. No
  single audience gives both results. When the file has no `AllowedUserIds`,
  another layer can still set the list, so the migration refuses that case too.
- **A `dm` audience override, and an allow-listed ID with no override of its
  own.** In version 1, a DM conversation in that ID gets the `dm` audience.
  Version 2 gives an allow-listed channel `team`.
- **Slack `DefaultChannelName` is set.** The runtime resolves the name through
  the Slack API, so the migration cannot know the channel ID. A blank name is
  removed, because the runtime ignores it.
- **A mention rule of `true` for a channel that is not admitted.** That rule
  applies to DM threads today, and version 2 has no place for it.
- **A version 1 channel key in a layer above the file.** For example
  `NETCLAW_Slack__AllowedChannelIds__0`. A migrated file with that variable is
  a mixed shape, and the runtime stops on it. The refusal names the variable.

These inputs stop the runtime today, and the migration also refuses them:
invalid JSON, a `configVersion` above the known version, mixed shapes in one
section, an audience string that the runtime rejects, a blank channel ID, the
ID `dm`, two IDs that differ only in letter case, and a channel collection of
the wrong JSON type. Until the Setup state exists (PR 2b), the daemon stops on
them. After PR 2b, it enters Setup with the reason.

## Security

The write API must not be weaker than the protection that the config has today.

### What protects the config today

- The agent's file tools cannot write the config directory, and they cannot
  read `secrets.json` or `.netclaw/keys` (`ToolPathPolicy.cs:31-36`).
- The shell path check is a text check on the command. It blocks a command
  that names those paths. It does not see the files that a program opens.
- **The agent's shell can run the `netclaw` CLI.** The shell runs as the same
  OS user as the daemon. The default shell policy denies only
  `netclaw daemon stop` and `netclaw daemon kill`
  (`ShellCommandPolicy.cs:474-475`). So the agent can run the CLI writers
  today, for example `netclaw mcp` or `netclaw model`, and those writers change
  `netclaw.json`. The shell approval policy is the only control.
- In `Local` exposure mode, a loopback request is Operator with no token.

### The gap that this rework must close

The CLI creates a local-control proof in its own process from the key ring
(`LocalControlPairingProofProtector.cs:34`). In a remote exposure mode, it reads
the device token from `secrets.json` (`DaemonClientFactory.cs:56-61`). So a
local-control proof shows key-ring access. It does not show that an operator
made the request.

A design that requires a proof for a write closes the `curl` path from the
agent's shell. It does not close the path through `netclaw config set`. Open
decision 14 asks how the daemon tells the operator apart from the agent.

### Proposed authorization for a write

| Daemon state | Exposure mode | Accepted for a write |
| --- | --- | --- |
| Ready | `Local` | A local-control proof for the write operation |
| Ready | Each other mode | The bearer token of the bootstrap device |
| Setup | `Local` | A local-control proof |
| Setup | Each other mode | A local-control proof, or the bootstrap device token |

In Setup the daemon knows its exposure mode, because an invalid `Daemon`
section stops the daemon.

Examples under these rules:

- **Accepted.** In a new container, `docker exec ... netclaw config set` sends
  a local-control proof. The daemon in Setup accepts the write.
- **Refused.** The agent's shell sends a PATCH with `curl` for
  `Security:DeploymentPosture`, from a loopback address and with no proof. The
  daemon answers 401 and writes nothing.
- **Not refused yet.** The agent's shell runs
  `netclaw config set Security:DeploymentPosture Personal`. The CLI creates a
  valid proof, and the daemon accepts the write. Only the shell approval
  policy stops it. For this reason the first version refuses this key.

Each write gets one audit record. `docs/architecture/tool-authorization.md`
changes in the same PR as the write API.

### First version of the write API

The first version has a list of the keys that it can write. It refuses each
other key, also a key that a later release adds. A key is on the list only when
it cannot change access. The API shows the refused settings. Examples of refused
settings are:

- the deployment posture and the shell mode
- channel access: the allow-lists, the audiences, and the direct message setting
- the tool profiles and the approval rules
- the MCP servers and the skill feeds
- `Workspaces:Directory`, because each audience can read that folder
- the `Daemon` section and the provider `Endpoint`

The operator changes them in the TUI, with the CLI, or in the file, as today. So
the first version gives the agent's shell no new path to more access. It also
needs no approval prompt.

The CLI and TUI writers of these settings stay until open decision 14 closes. PR
3b and PR 4 move only the settings on the list.

- **Accepted.** The operator sets `Session:TurnLlmTimeoutSeconds` through the API.
- **Refused.** A request sets `Security:DeploymentPosture`, with a valid proof.
  The daemon writes nothing, and the message names the key.
- **Refused.** The agent's shell runs `netclaw config set Workspaces:Directory`
  with a home folder. The key is not on the list, so the daemon writes nothing.

### The read-only source report

The report must show a value only when the daemon knows that the value is safe.
It hides each other value and still names the key and its source. PR 1 does not
obey this rule yet: a provider `Endpoint` can hold a credential in its user part,
its path, or its query, and the report shows it. PR 1 must correct that before
it merges.

In a remote exposure mode, only the bootstrap device can read the report. In
`Local` mode the agent's shell can read it. The agent can read `netclaw.json`
with its file tools today.

## Pull request sequence

Each PR ships a result that an operator can see. The work has three parts, and
each part is useful without the next one.

**Part 1: make the file small.** PRs A, A2, A3, and B go to `dev` and are not
part of the stack. PRs A, A2, and A3 merge before PR 1, because they correct
access defects in the current writers.

| PR | Goal | Visible result |
| --- | --- | --- |
| A ([#2838](https://github.com/netclaw-dev/netclaw/pull/2838)) | Stop saving defaults and unset fields. `doctor` accepts a file with no `Tools` or `Security` section | A new install and a TUI save write fewer lines, with the same effective settings |
| A2 ([#2845](https://github.com/netclaw-dev/netclaw/pull/2845)) | The channel editor writes only what the operator changed | A removed channel stays removed, and a save does not raise an audience |
| A3 ([#2856](https://github.com/netclaw-dev/netclaw/pull/2856)) | Each command and editor reads setting names without letter case | An edit of a file with `mcpServers` changes that section and does not add a second one |
| B | Cleanup on request: `doctor` reports copied defaults, and `doctor --fix` removes them after a preview, a backup, and a comparison | An operator makes an old file small with one command |

**Part 2: read endpoints.** PR 1. **Part 3: write endpoints.** PRs 2a, 3a, 3b,
and 4, in that order.

The other PRs in this table have no date. PR 6a is paused since 2026-12-24.
Nothing writes the version 2 shape yet, and the runtime would have to read two
shapes. Its comparison of access decisions moves to PR A as a test.

| PR | Goal | Visible result |
| --- | --- | --- |
| ADR ([#2821](https://github.com/netclaw-dev/netclaw/pull/2821)) | This record | The goals and the sequence are in the repository |
| 0 | Correct the defects that the audits found in the current write and fix paths | `doctor --fix` keeps a symlinked file and a key in a different letter case |
| 1 ([#2822](https://github.com/netclaw-dev/netclaw/pull/2822)) | Source report: `GET /api/config`, `GET /api/config/entry?key=`, `netclaw config show`, `netclaw config get` | Each key that a layer holds shows its value and its source |
| 1b | Report of access changes | A start after an upgrade or an edit names each access change |
| 2a | One validation pass that runs each binder and collects each failure | A bad `Tools` or `Session` value no longer passes the file watcher |
| 2b | Setup state in place of exit code 1 | A daemon with a broken model config stays up and names the fault |
| 3a | Write API that sets or unsets single keys in one all-or-nothing request, with a validate-only option. Secrets are write-only. | A write to a key that an environment variable owns is refused |
| 3b | The other write commands call the API for each key on the write list | No command writes a listed key to `netclaw.json` directly |
| 4 | The `netclaw config` TUI editors call the API | A field that an environment variable owns is locked |
| 5 | Doctor in the daemon | Doctor gives the same verdict for a file install and an environment install |
| 6a ([#2823](https://github.com/netclaw-dev/netclaw/pull/2823)) | Version 2 channel shape, the migration library, and upgrade tests | The runtime reads both shapes. A corpus proves that each decision stays the same. |
| 6b | Migration on request through `netclaw doctor --fix`, with a backup | An operator moves an install to version 2 with one command and no hand edit |
| 7 | Init writes through the API | A guard test fails if code outside the daemon writes `netclaw.json` |

The Telegram channel ([#1905](https://github.com/netclaw-dev/netclaw/pull/1905))
comes after PR A, and then Microsoft Teams
([#2184](https://github.com/netclaw-dev/netclaw/pull/2184)) comes in smaller PRs.
PR A is first so that a new channel does not copy the habit of saving defaults.
Parts 1 to 3 continue at the same time. The TUI channel editor keeps its current
writer, because the first write API cannot change channel access.

PR 1 needs no open decision. PR 6a builds on the proposals in open decisions 3,
4, 10, 11, and 12, and the maintainer must confirm them before it merges.
Neither PR changes the behavior of an existing install.

## Compatibility contract

- The CLI and the daemon upgrade together. A new CLI with an old daemon stops
  with an error.
- Downgrade has no support. The operator restores the backup and the old
  binaries.
- `configVersion` goes up only for a real shape change.
- A file with a version above the known version is a config fault. Until PR 2b,
  the daemon stops on it. After PR 2b, the daemon enters Setup and names the
  version.
- Nothing leaves the file automatically. A migration step runs only when the
  operator asks for it.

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
8. Closed on 2026-12-24. This item asked whether new channels wait for PRs 1 to
   4. They wait for PR A only.
9. A config write in `Local` mode needs the local-control proof: yes. This
   closes the `curl` path only. See item 14.
10. `DefaultChannelId`: remove the key and keep its effect. The migration needs
    an explicit audience for a channel that only this key admits, and it
    refuses without one.
11. MCP tool grants stay in the file in version 2: yes. An absent grant list
    permits each tool of the server (`ToolAudienceProfiles.cs:36-42`), and a
    released daemon ignores `configVersion`.
12. A version 1 channel key in a layer above the file: the migration refuses
    and names the variable. The operator changes the variable, and then asks for
    the migration again. The runtime keeps reading version 1 input. An end of
    that support needs its own decision, because the migration is optional.
13. Closed on 2026-12-24. This item asked what the daemon does at startup with a
    file that it cannot rewrite. The daemon does not migrate at startup.
14. **How the daemon tells the operator apart from the agent.** The agent's
    shell can run the `netclaw` CLI, which can create a local-control proof.
    Candidates: run the daemon and the agent's shell as different OS users;
    accept writes only on a peer-credential socket and refuse the process tree
    of a session; or require an interactive confirmation for an authority
    change. A deny list of command text alone is not enough. The first write API
    refuses each access setting, so this item does not block PR 3a. It blocks a
    later version that can change them.
15. How an operator revokes the token of the bootstrap device after a theft. One
    part closed on 2026-12-24: in a remote exposure mode, only the bootstrap
    device can read or write the config.
16. Write rule 4 can stop an install that sets one list from two sources
    today. Recommendation: report it as a doctor warning for one release, then
    make it a fault.
17. How the hash check of write rule 6 covers a write to `secrets.json`.
18. Closed on 2026-12-24. The CLI writers and the API writer share one file lock
    until the last CLI writer moves to the API.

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

**Migrate the file at daemon startup.** An operator then moves with no command.
A mistake in the migration would also reach each install at the same time, and
the file would change without a request.

**Refuse to start when the file cannot be rewritten.** That turns each fleet
upgrade into an outage, and the next render of a managed file reverts a
rewrite.

**Remove copied defaults in the migration.** A removal changes which value
wins after a later default change. The operator must request it.
`Slack.SocketMode: true` is the one exception, for the reason in the section
"Version 2 file shape".

**Map a doubtful channel to the most likely audience.** The migration could
give a default-only channel `public`. That is wrong for a listed sender, who
gets Team today. A refusal costs nothing, because the runtime still reads
version 1.

## Consequences

- An operator can script an install with environment variables alone.
- A change to a code default reaches each install, because the file no longer
  holds a copy. This is the one exception to the promise in "User story": the
  change applies at the first start after the upgrade, and the report of access
  changes shows it at that start. The release notes name each changed default.
- The daemon becomes a required part of each config change. `netclaw init`
  starts the daemon before it writes.
- The write API is a new authority surface. It needs a named authorization
  policy, a new local-control operation, and an audit record. A later version
  that changes an access setting also needs an answer to open decision 14.
- The runtime reads two channel shapes for a time. That costs one binder and
  its tests.
- Until PR 4, the TUI channel editor cannot edit a version 2 section. It shows
  that section as read-only.
- The Configuration Schema Sync Rule in `CLAUDE.md` tells a contributor to add
  a schema default so that the fix resolver can insert it. That rule writes a
  default into the file, so it needs new text when PR 3a merges.

## Basis and limits

Four code audits read the `dev` branch at commit `a5933463c` on 2026-12-01.
An adversarial review then checked this record against the code. The audits
and the review built nothing and ran nothing. Two claims need a run before work
depends on them: the deletion of a key in a different letter case by
`doctor --fix`, and the replacement of `devices.json` after a parse failure.

The line counts in the section "User story" come from one real `netclaw.json`,
measured on 2026-12-24. A script compared its values with the code defaults on
`dev` and removed the matches in memory. No one loaded the smaller file through
the daemon binder, so the counts are an estimate.

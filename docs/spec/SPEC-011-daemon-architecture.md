# SPEC-011: Daemon Architecture and Process Model

Source PRDs: `PRD-001`, `PRD-002`, `PRD-004`

## Purpose

Define the daemon + thin client architecture, binary split, SignalR transport,
daemon lifecycle management, command routing, and deployment model for Netclaw.

This spec complements:
- `SPEC-001` (runtime boundaries — logical separation within the daemon)
- `SPEC-004` (CLI contract — command surface)
- `SPEC-006` (gateway exposure — network access controls)
- `SPEC-007` (guided onboarding — init wizard flow)

Architecture follows the pattern established by OpenClaw, IronClaw, and PicoClaw:
a persistent daemon process with thin CLI/TUI clients connecting over a local
transport.

## Two-Binary Architecture

Netclaw ships as two binaries with distinct dependency profiles:

### `Netclaw.Daemon`

Always-on background service. Owns all agent logic, persistence, tool execution,
and channel management.

```
Netclaw.Daemon Process
├── ASP.NET Host (WebApplication)
│   ├── SignalR Hub (/hub/session)     ← primary client API
│   ├── Readiness Probe (/api/health/ready)
│   └── Runtime Status JSON (/api/health/status)
│
├── SessionPipeline (Akka.Streams — typed Input/Output channels)
│
├── Akka Actor System
│   ├── SessionManager → LlmSessionActor (per session)
│   ├── ScheduleManagerActor (scheduled tasks)
│   ├── Persistence (journal + snapshots)
│   └── ToolRegistry + IToolExecutor
│
├── Channel Adapters (in-process)
│   ├── Slack Socket Mode
│   └── Internal Timer
│
├── ConfigWatcherActor + RestartCoordinator (FileSystemWatcher restart coordination)
└── ISystemPromptProvider (layered soul files)
```

SDK: `Microsoft.NET.Sdk.Web`
Key dependencies: Akka.NET, Akka.Persistence, ASP.NET Core (SignalR server),
Netclaw.Actors, Netclaw.Configuration, OllamaSharp / OpenAI client

Binds: address and port from `DaemonConfig` (`Host`, `Port`); defaults to `http://127.0.0.1:5199` (loopback only). `ExposureMode` declares network reachability and tunnel infrastructure, separately from chat audience/profile selection.

At startup, `McpClientManager` starts each enabled server connection concurrently.
It waits for every initial attempt before the daemon listener starts. Each
server uses its own connection gate. The shared registries publish complete
catalogs before the listener accepts a session. A failed server keeps its
error status while other server catalogs remain available.

### `Netclaw.Cli`

The CLI owns one local client actor for daemon sessions.
The daemon retains persistence, model calls, and tool execution.
Offline bootstrap creates no client ActorSystem.
The client creates its ActorSystem lazily on its first daemon command.

```
Netclaw.Cli Process
├── Command Router (args[0] dispatch)
│
├── TUI Commands (Termina)
│   ├── ChatPage → local client actor → SignalR → daemon
│   └── InitWizardPage → local file I/O
│
├── Daemon Management
│   ├── start/stop/status (process control)
│   └── install/uninstall (systemd user service)
│
├── Plain CLI Commands
│   ├── Offline: config, doctor, project, environment, personality
│   └── Daemon-required: session, tools, mcp, schedule, memory, acl, test
│
└── SignalR Client (Microsoft.AspNetCore.SignalR.Client)
    └── Connects to daemon at http://127.0.0.1:5199/hub/session
```

SDK: `Microsoft.NET.Sdk`
Key dependencies: Termina, Microsoft.AspNetCore.SignalR.Client,
Netclaw.Actors (protocol types only), Netclaw.Configuration

### Shared Libraries

Both binaries reference these class libraries:

- **`Netclaw.Actors`** — protocol types (`SessionOutput`, `ChannelInput`,
  `SessionId`), actor interfaces. The CLI only uses the protocol types for
  SignalR serialization. It also hosts the local client control actor.
- **`Netclaw.Configuration`** — `SessionConfig`, `ProviderEntry`,
  `ModelSelection`, `NetclawPaths`. Used by the CLI for config file operations
  and by the daemon for runtime configuration.

### Tool Execution Scope

The daemon admits each tool batch with an immutable run scope containing its
session binding, audience and trust boundary, delivery metadata, project and
working-directory context, model modalities, and output budget. Tool
implementations receive a required invocation view of that scope; there is no
context-free production dispatch path.

Each invocation owns its output collection and the pipeline owns its mutable
approval-attempt state. Parallel calls may share the immutable admitted scope,
but never mutable output or approval state. MCP remains the executable's only
extension boundary and receives the same required invocation context without
changing its request or response schema.

## SignalR Hub Contract

The SignalR hub at `/hub/session` is the primary API between clients and the
daemon. Both the TUI and daemon-required CLI commands use this transport.

### Client → Server (Hub Methods)

```
CreateSession(channelType: string) → sessionId: string
SendMessage(sessionId: string, text: string) → void
CompactSession(sessionId: string) → void
ListSessions() → SessionSummary[]
GetSessionState(sessionId: string) → SessionStateDto
ListTools() → ToolSummary[]
ListSchedules() → ScheduleSummary[]
// Additional methods per CLI command requirements
```

`EnsureSession` returns `SessionEnsureResultDto` with `TextAdmissionVersion = 1`.
The client checks that version before text dispatch and after each reattachment.
A missing field means unsupported version 0. Unknown versions fail explicitly.
The positional DTO constructor and existing hub signatures remain compatible.

`SendMessage` succeeds after the session journal stores the text admission record.
The registry retains the connection, target attachment, identity, and ingress checks.
The canonical pipeline carries `AckTarget` to the session actor.
A queue write alone does not confirm admission.
A journal rejection returns an error with the `Text rejected: ` prefix.
A lost or invalid acknowledgement leaves admission unconfirmed.
Other `CommandAck` paths retain their existing meanings.

### Server → Client (Callbacks)

```
ReceiveOutput(output: SessionOutputDto) → void
```

`SessionOutputDto` is a wire-safe mapping of the `SessionOutput` discriminated
union. The mapper handles union → flat DTO conversion for SignalR serialization.

### Connection Lifecycle

1. Client connects to `http://127.0.0.1:5199/hub/session`
2. A fresh chat calls `EnsureSession` on its first input. A resume chat attaches when its page opens.
3. Client subscribes to output via `ReceiveOutput` callback
4. Client sends messages via `SendMessage(sessionId, text)`
5. Daemon streams `SessionOutput` events back to client
6. Normal quit permits two seconds total for prior admission. It does not wait for a model response.
7. The client prints unresolved delivery status after the terminal UI closes.
8. Client disconnect removes its subscriber. The daemon retains admitted work.

## Command Routing

Commands fall into three categories based on their runtime requirements:

### Daemon Management (no daemon required)

These commands manage the daemon process itself. They work whether or not the
daemon is running.

| Command | Behavior |
|---------|----------|
| `netclaw daemon start` | Start daemon as background process |
| `netclaw daemon stop` | Stop running daemon gracefully |
| `netclaw daemon status` | Report running/stopped, PID, uptime |
| `netclaw daemon install` | Register systemd user service |
| `netclaw daemon uninstall` | Remove service registration |

### Offline Commands (daemon optional)

These commands read/write local files in `~/.netclaw/` and scan the local
system. They do not require the daemon to be running, but some commands may use
daemon state opportunistically when it is available.

| Command | Behavior |
|---------|----------|
| `netclaw init` | TUI onboarding wizard (config file I/O) |
| `netclaw doctor` | Validate config and prefer daemon-backed MCP auth/connectivity status when available |
| `netclaw config show` | Dump merged config to stdout |
| `netclaw config validate` | Check config for errors |
| `netclaw project list\|add\|remove` | Manage project registry (local files) |
| `netclaw environment scan\|show` | Discover local system capabilities |
| `netclaw personality reset` | Reset soul file to default |

### Daemon-Required Commands

These commands connect to the daemon over SignalR. If the daemon isn't running,
the CLI prints an error and exits with code 1:

```
Error: Daemon not running.
Start it with: netclaw daemon start
```

| Command | Behavior |
|---------|----------|
| `netclaw chat` | TUI thin client (streaming SignalR session) |
| `netclaw session list\|inspect\|compact` | Query session state |
| `netclaw tools list\|policy` | Query tool registry |
| `netclaw mcp list\|validate\|test` | Query MCP connections |
| `netclaw schedule list\|show\|pause\|resume\|delete` | Manage scheduled tasks |
| `netclaw memory show` | Query agent memory |
| `netclaw acl validate\|test\|explain` | Test against running policy engine |
| `netclaw test smoke` | End-to-end smoke test |

## Daemon Lifecycle Management

### Process Control

`netclaw daemon start` spawns the daemon as a detached background process.
The daemon writes its PID to `~/.netclaw/netclaw.pid` for lifecycle management.
When an installed Linux systemd user unit serves this home (see Service Registration),
`start` runs `systemctl --user start netclaw.service` instead, and it reports "Daemon already
running" without touching the unit when a detached daemon already holds the home
(the unit's daemon would only loop on the singleton lock).

`netclaw daemon stop` guarantees that, once it succeeds, nothing brings this
home's daemon back. It stops the installed systemd user unit when the unit could
(re)start a daemon for this home (`active`, `activating` including auto-restart,
or `reloading`), then stops any daemon process still alive (a detached copy
beside the unit, for example). A unit that is `inactive`, `failed` or
`deactivating` is left alone: `deactivating` is the unit's own `ExecStop` calling
back in. Otherwise `stop` reads the PID file and sends SIGTERM for graceful
shutdown. The daemon handles SIGTERM by draining active sessions and stopping
the actor system cleanly. Under the container supervisor
(`NETCLAW_CONTAINER_SUPERVISOR`) the stop still happens, exits 0, and prints that
the supervisor will restart the daemon; this is how a containerised daemon is
bounced from the CLI.

The unit serves a home when it has a main process and that process's own
`NETCLAW_HOME` (read from `/proc/<MainPID>/environ`, so it sees `Environment=` and
`EnvironmentFile=` alike; absent means the default home) is that home, links
resolved. If the environment cannot be read, a `MainPID` equal to the home's
daemon PID counts. When the unit has no main process (the crash-loop window), the
unit file decides, as `start` does: the home that the file names is the one it serves.
For a home the unit does not serve,
`start` and `stop` act on that home's own daemon process and never on the unit.

A direct `stop` sends a signal only to a PID that is shown to serve the home of
the command (capability spec `daemon-lifecycle`, change
`bind-daemon-stop-to-home`). `stop` posts the shutdown notice with the PID and
the resolved home path to the local control endpoint of the home. The daemon
answers 200 with its PID and its resolved home, or 409 for another PID or home.
A 200 with the right PID and the right home is the proof. A daemon that does not
answer, or answers 200 with no `home` (an older daemon), is proven on Linux only by
its own environment: `NETCLAW_HOME`, or `<HOME>/.netclaw` with the `HOME` of that
environment. A relative `NETCLAW_HOME`, or one with `~`, `$`, or `%`, gives no proof.
Without proof, `stop` sends no signal, keeps the PID file, prints a two-line
refusal on stderr, and exits with code 1. `start` and `status` use the same
environment rule, or the held lock file where the environment cannot be read,
and report a PID with no proof as "not shown to serve" this home. Runbook:
`docs/runbooks/daemon-upgrade.md`, section "When a command refuses".

An unreadable local config source leaves the local daemon address unknown.
The stop command reports that state and sends no shutdown notice.
It still requires the existing process home proof before it sends a signal.
An absent optional source retains its normal default semantics.

The session journals each accepted input before it acknowledges the source.
The record retains the text, media, source message ID, and original authority.
A completed reply, a started tool batch, or a terminal failure consumes the
input ID. The actor restores unconsumed records from the journal after a cold
start. A retry with the same stable source message ID does not add a second
record. A source without a stable ID cannot use this deduplication rule.

During drain, a session can stop a tool task that waits only for durable
approval prompts. The session waits for the tool task to stop before it
acknowledges drain. Its journal retains the prompts and completed sibling
results. An approval after restart resumes the original turn under its
recorded authority. Active tools, accepted buffered input, and incomplete
results keep the current bounded drain path.

The pipeline reports cancellation through its canceled task state. The daemon
keeps the existing approval prompt. Button and text responses can resume the
recovered turn. A channel UI can temporarily lag the session state after restart.

During any graceful stop, the actor gives an active model call a two-second
completion grace. It then cancels an eligible call and waits for its task.
The actor returns a standard `current_session` reminder for durable pending
input. The reminder expires ten minutes after the interruption. Startup
registers each fresh reminder through the reminder manager. The session
restores the pending input under its recorded authority when the reminder
arrives. A completed turn, partial text, or possible tool effect produces no
restart reminder.

A tool batch consumes the turn input. When the drain stops a turn after its
tool batch, the actor journals one continuation input for that turn before it
acknowledges (#2632). The input has no text and carries the recorded authority
of the turn. The normal pending-input path then builds the reminder and, after
the restart, resumes the turn with the next model call over the stored history.
The reminder text is not an input. The actor keeps the turn only when no text
reached the person, no other input waits, no overflow replay waits, no
background job lives, each tool call has a recorded result, and the turn has a
channel type. Otherwise the person gets the stop notice. A later input that
arrives before the reminder closes the continuation input, and the person gets
the stop notice then. When the journal rejects or fails the continuation write,
the person gets the stop notice and no reminder exists. A tool that still runs
at the coordinator deadline has an unknown effect, so that session does not
acknowledge, gets no reminder and no session notice, and the shutdown alert
names it.

The daemon gives session drain 20 seconds within a 30-second shutdown phase.
The CLI allows 45 seconds before forced termination. The generated systemd
unit allows 60 seconds. A container should set
`terminationGracePeriodSeconds` to at least 60 seconds.

`netclaw daemon status` checks the PID file and verifies the process is alive,
then probes `/api/health/ready` on this home's own daemon endpoint (the `Daemon`
section of `netclaw.json`, not `NETCLAW_DAEMON_ENDPOINT` or a paired remote).
It exits 1 when the process is not running or readiness does not answer, which
the container `HEALTHCHECK` relies on. Reports: running/stopped, PID, uptime.
When a local source cannot be read, status reports an unknown address and exits 1.
It sends no readiness probe in that state.

`netclaw update` preserves the daemon's lifecycle owner, using the same stop and
start path as `netclaw daemon stop` and `start`. If the Linux systemd user unit
is active or enabled (and the home is the default one), update stops and starts
`netclaw.service` via `systemctl --user` instead of spawning a detached daemon.
If no systemd user unit owns the daemon, update uses the direct detached process
lifecycle.

### Crash interception and evidence

The daemon installs process-level exception handlers at startup for:

- `AppDomain.CurrentDomain.UnhandledException`
- `TaskScheduler.UnobservedTaskException`

On either path, Netclaw writes a crash log under `<NETCLAW_HOME>/logs/crash-*.log`;
`NETCLAW_HOME` defaults to `~/.netclaw`
with process diagnostics and the latest known session/turn context. When DI is
available, the daemon also emits an operational alert with type
`daemon.crashing` (category `DaemonCrashed`) so configured webhook targets can
capture crash signals even when the process is unstable.

### Service Registration (Linux)

`netclaw daemon install` creates a systemd user service at
`~/.config/systemd/user/netclaw.service`:

```ini
[Unit]
Description=Netclaw Daemon
After=network.target

[Service]
Type=simple
ExecStart=/path/to/netclawd
ExecStop=/path/to/netclaw daemon stop
Restart=always
RestartSec=5
Environment=DOTNET_ENVIRONMENT=Production
Environment="NETCLAW_HOME=/home/you/.netclaw"
EnvironmentFile=-/home/you/.netclaw/config/daemon.env

[Install]
WantedBy=default.target
```

No sudo required. Uses `systemctl --user enable netclaw` and
`loginctl enable-linger $USER` to survive user logout.

**Custom home.** `install` always writes `NETCLAW_HOME` with the absolute home of the CLI that ran
it, so `NETCLAW_HOME=/srv/netclaw netclaw daemon install` installs a unit that serves `/srv/netclaw`,
and its `daemon.env` lives in that home. The home that a unit file serves is resolved as systemd does:
the last `Environment=` assignment of `NETCLAW_HOME`, overridden by the `NETCLAW_HOME` in the
`EnvironmentFile=` it references (a missing file is fine); absent or blank means the default home. So a
unit from an earlier release that has no `NETCLAW_HOME` but whose `daemon.env` sets one serves that home.
Known limit: drop-ins (`systemctl --user edit`) are not read. The `daemon.env` reader also skips systemd's backslash escapes, continuation lines, and
all but the first `EnvironmentFile=` line. The value is expanded as the daemon expands it (`~`, `$HOME`). A value that is still not an absolute
path, or a unit that cannot be read, makes `start`/`stop`/`update` report that they cannot tell which
home the unit serves, and leave the unit alone, but only when the unit's home decides the answer (the
unit is active or enabled, or has no main process to inspect); an inactive unit never blocks a home. There is one unit per
user. When the installed unit serves another home, `install` and `uninstall` refuse, write nothing, and
name that home: run `daemon uninstall` for it first. A reinstall from the home that the unit serves
refreshes the unit. `install` also refuses, before writing, a home, install directory or
`daemon.env` path that holds whitespace, a quote, a backslash or `%`: the unit holds these paths
unquoted, and systemd would split or rewrite them. `start`, `stop` and `update` use the
unit for the home it serves and the home's own daemon process for every other home.

**Shell-tool PATH.** A systemd `--user` service starts with a sanitized,
non-interactive environment that does not inherit the operator's login-shell
`PATH`, so the agent's shell tool cannot resolve `netclaw`, `dotnet`, or
`~/.local/bin` binaries. Rather than bake a guessed directory list into the unit
(which can never anticipate every environment — see issue #1544), `install`
**captures the operator's real `PATH` from its own process** (the CLI is a child
of the operator's shell, so no shell is spawned and no dotfiles are sourced) and
writes `PATH=<installDir>:<captured>:<system floor>` (de-duplicated, empty elements dropped; the
floor `/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin` keeps the shell functional even if the
captured PATH was empty or partial) to `~/.netclaw/config/daemon.env`. The unit
loads it via `EnvironmentFile=-…` (the `-` makes a missing file degrade tool
resolution rather than block startup). `netclaw doctor --fix` rehydrates the file
from the operator's current `PATH`; `SystemdUnitPathDoctorCheck` validates the
wiring and contents. Producer, rehydrator, and validator share
`DaemonPathEnvironmentFile`. The value is a snapshot as of the last
`install`/`doctor --fix`, so after installing new tools re-run either and then
`systemctl --user restart netclaw`.

**Operator lines.** `daemon.env` is also the place for operator settings, for example
`NETCLAW_HOME=/x/home` or `HTTP_PROXY=...`.

Caution: the file holds plain text. If a line holds a credential, run `chmod 600` on `daemon.env`.
Netclaw never makes the file more open than it was, but it does not make a new file private.

Install and `doctor --fix` replace the first `PATH` line in place, drop a later `PATH` line, and add
`PATH=` at the end when none exists. A line is a `PATH` line when its key, the text before the first
`=`, is `PATH` once trimmed. This matches systemd, so `PATH = /x` and `PATH<TAB>=/x` count.
`export PATH=/x` does not count, because systemd reads it as another key. Both commands keep every
other line verbatim and in order. A line ending of `\r\n` stays. A rerun with the same input leaves
the file byte-identical. A rewrite never opens the file more than it was. Install overwrites the file
in place, which keeps its mode and any symbolic link. `doctor --fix` writes the file atomically and
gives the new file the mode of the file that it replaces. A new file gets the default mode of a new
file.

`netclaw daemon uninstall` stops the service and removes the unit file and the
`daemon.env` file. It removes the operator lines in that file too. To change the unit file and keep
the operator lines, run `netclaw daemon install` again.

The install scripts honor `NETCLAW_HOME` with the `NetclawPaths` rules (`~`, `$HOME`, `${HOME}`,
and `%USERPROFILE%` expand, a blank value is unset, a relative path resolves against the working
directory; `install.ps1` uses the PowerShell location). Both scripts use `<home>/config`. A fresh
`install.sh` also uses `<home>/bin` and `<home>/env`. An upgrade does not move an install. The
order of the rules: `INSTALL_DIR` always wins. Else an install that sits in `<home>/bin` is
upgraded there. Else, if `$HOME/.netclaw/bin` holds `netclaw` or `netclawd`, `install.sh` upgrades
there, keeps the env script at `$HOME/.netclaw/env`, and prints the directory. Else it is a fresh
install under `<home>`. `install.ps1` keeps its own install directory. `CONFIG_DIR` and
`NETCLAW_CONFIG_DIR` no longer have an effect.

### Service Registration (macOS)

`netclaw daemon install` creates a LaunchAgent at
`~/Library/LaunchAgents/com.stannardlabs.netclaw.plist` with `KeepAlive=true`
and `RunAtLoad=true`.

## TUI Chat Client

`netclaw chat` is a pure thin client. It contains no agent logic, tool
execution, or persistence. The architecture:

```
ChatPage (Termina rendering)
    ↕ binds to
ChatViewModel (reactive state)
    ↕ uses
DaemonClient → ChatClientActor
    ↕ owns the transport
SignalR Client Adapter
    ↕ connects to
Daemon SignalR Hub (/hub/session)
```

`ChatViewModel` posts inputs and uses `InvokeAsync` for display changes.
It owns no connection loop, attachment flag, or text queue.
`ChatClientActor` uses behavior switches and `IWithTimers` for elapsed deadlines.
Tests use `TestScheduler`. The injected `TimeProvider` supplies UTC timestamps.
The event pump delivers status and output outside the actor.
A blocked observer cannot stop an actor command.

See [the current chat architecture](../architecture/chat-client.md) and
[the glossary](GLOSSARY.md#text-admission) for the admission boundary.

## Tool Execution Model

Tools execute on the daemon host process. The daemon runs shell commands, file
operations, Docker commands, and MCP tool calls. This is the only model that
works for:

- **Slack channel**: No client process to delegate tool execution to.
- **Scheduled tasks**: Execute autonomously without any connected client.
- **Docker deployment**: Tools need access to the host's Docker socket.

The TUI is a presentation layer — it renders tool call/result output but does
not execute tools.

## Configuration Restart Coordination

### Trigger

`FileSystemWatcher` on `~/.netclaw/config/` monitors for changes to
`netclaw.json`.

### Behavior

1. File change event received
2. 500ms debounce timer started (reset on additional events)
3. After debounce: read and validate new configuration
4. **Valid config**: close daemon-managed ingress, enumerate live session actors,
   ask them to drain, persist a restart manifest, and request coordinated
   daemon restart
5. **After restart**: register fresh restart reminders. The normal reminder
   route activates each target session.
6. **Invalid config**: log warning with validation errors, preserve previous config

The host records a SHA-256 hash of the exact `netclaw.json` bytes that its JSON provider consumes.
`ConfigWatcherActor` starts its native watcher, then compares disk with that loaded hash.
A difference schedules validation after application startup.
An unchanged startup hash needs no additional restart.

Native file callbacks send actor messages.
One keyed 500ms actor timer debounces change, create, and rename-into events.
The actor validates canonical sources, including secrets and environment overlays, before it requests coordinated restart.
An ordinary config event still triggers validation when the raw bytes match.
A secret-only event creates no reload signal.
When `netclaw.json` is a symbolic link, a write to its target gives no event in the config folder.
The actor then repeats the startup hash check every 5 seconds.
A linked file that returns with the loaded bytes after a read error causes no restart.
Invalid candidates retain the current host and report the rejection.

The actor owns its watcher, timer, and one in-flight restart request.
Actor stop disposes the watcher and cancels the coordinator token.
The existing restart coordinator retains ingress, session drain, and durable recovery ownership.
See the [file-event contract](../../openspec/specs/netclaw-config-hot-reload/spec.md).

### What Changes Take Effect After Restart

- Provider credentials and endpoints
- Model selections (main, fallback, compaction)
- Session parameters (compaction threshold, tool iteration limits)
- Tool configuration (shell timeout, output limits)

### What Still Requires Manual Session Resume Or Reconnect

- Live transport connections, SignalR sockets, and Slack delivery handles
- New inbound work that arrives after restart drain begins

### What Does Not Reload (requires restart)

- Akka actor system configuration
- Network binding / exposure mode

### Sources of Config Changes

- `netclaw init` TUI wizard (writes incrementally per section)
- Manual file editing by operator
- Not agent file tools: tool authorization write-denies the config directory
  (see `docs/architecture/tool-authorization.md`)

All changes go to disk first. Watched file events request reload through the coordinator.
No in-memory config mutation path exists.

## Security Context

Every SignalR connection carries a `ChannelSecurityContext` that identifies the
trust level.

| Level | Description | Phase |
|-------|-------------|-------|
| `LocalOperator` | Loopback connection, full trust | Phase 1 (MVP) |
| `Authenticated` | Validated remote sender, ACL-gated | Future |
| `Anonymous` | Default deny | Future |

In Phase 1, all connections are `LocalOperator` and the daemon binds
loopback-only (SEC-005).

## Distribution and Installation

Netclaw ships as a single tarball containing both binaries. The user adds
`netclaw` to their `PATH` — the CLI binary handles everything including
launching the daemon.

### Package Layout

```
netclaw-{version}-{os}-{arch}.tar.gz
├── netclaw          # CLI binary (goes on PATH)
├── netclawd         # Daemon binary (managed by CLI)
└── README.md        # Quick start
```

### Installation

```bash
# Extract and add to PATH
tar xzf netclaw-*.tar.gz -C ~/.local/share/netclaw/
ln -s ~/.local/share/netclaw/netclaw ~/.local/bin/netclaw

# Or system-wide
sudo tar xzf netclaw-*.tar.gz -C /usr/local/lib/netclaw/
sudo ln -s /usr/local/lib/netclaw/netclaw /usr/local/bin/netclaw
```

### Binary Discovery

The CLI locates the daemon binary by checking (in order):
1. Same directory as the CLI binary (`Path.GetDirectoryName(Assembly.Location)`)
2. `NETCLAW_DAEMON_PATH` environment variable (override)

When `netclaw daemon start` is invoked, the CLI spawns `netclawd` from the
discovered path as a detached background process.

### .NET Tool Distribution (future)

For .NET developers, Netclaw can also be distributed as a .NET global tool:
```bash
dotnet tool install --global netclaw
```
This installs both binaries via NuGet package. The `netclaw` tool shim handles
PATH automatically.

## Docker Deployment Model

Recommended production deployment:

```bash
docker run -d \
  -v /var/run/docker.sock:/var/run/docker.sock \
  -v ~/.netclaw:/home/netclaw/.netclaw \
  -p 127.0.0.1:5199:5199 \
  netclaw-daemon
```

- Docker socket mount enables host container management
- Config volume persists across container restarts. The image entrypoint repairs
  writable bind-mount ownership to the dedicated `netclaw` runtime UID before
  starting the daemon.
- Port binding on loopback only (SEC-005 default)
- Container includes Docker CLI, git, and other management tools
- Only the daemon runs in Docker — the CLI runs on the host and connects
  to the daemon's exposed SignalR port

## Cross-References

- Runtime boundaries: SPEC-001
- Session lifecycle: SPEC-002
- Security controls: SPEC-003 (pointer to `docs/architecture/tool-authorization.md`)
- CLI contract: SPEC-004
- Operator UI: SPEC-005
- Gateway exposure: SPEC-006
- Guided onboarding: SPEC-007

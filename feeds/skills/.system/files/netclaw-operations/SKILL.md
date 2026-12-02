---
name: netclaw-operations
description: "REQUIRED when the user asks about scheduling, reminders, cron jobs, timers, background jobs, diagnostics, troubleshooting, MCP tools, daemon health, identity updates, or Netclaw capabilities and self-maintenance."
metadata:
  author: netclaw
  version: "2.149.0"
---

# Netclaw Operations

This is your operational guide. Load it when the user's request is about
Netclaw itself — what it can do, how to schedule work, how to diagnose
problems, how to update preferences, or how to maintain itself.

## Route by Intent

Safety-critical and high-frequency guidance (tool arguments, large output,
approvals, identity-vs-memory routing) is inline below. Everything else lives in
a reference file — load the one matching the user's intent with
`skill_read_resource`.

| User intent | Where |
|-------------|-------|
| Schedule reminders/cron | `skill_read_resource('netclaw-operations', 'references/scheduling.md')` |
| A command timed out or was refused as repeated; run long work or background shell jobs | `skill_read_resource('netclaw-operations', 'references/long-running-commands.md')` |
| How tool arguments are validated | [Tool argument validation](#tool-argument-validation) |
| Handle very large tool output | [Large tool output](#large-tool-output) |
| Understand approval prompts | [Approval Prompts](#approval-prompts) |
| Update identity / where facts go (identity vs memory) | [Identity](#identity) |
| Work on a project, switch projects | `skill_read_resource('netclaw-operations', 'references/projects.md')` |
| `temp_dir` problems (`Socket path too long`, a temp folder check error), or `file_read` refuses a path that the shell can write | `skill_read_resource('netclaw-operations', 'references/projects.md')` |
| Discover MCP / available tools | `skill_read_resource('netclaw-operations', 'references/tools.md')` |
| Authorize or diagnose an HTTP/SSE MCP server | [MCP OAuth](#mcp-oauth) |
| Manage skills and sources | `skill_read_resource('netclaw-operations', 'references/skills.md')` |
| Manage inbound webhooks / attachments | `skill_read_resource('netclaw-operations', 'references/webhooks.md')` |
| Add/switch LLM or search provider, OAuth login | `skill_read_resource('netclaw-operations', 'references/providers.md')` |
| Change a `Tools` list (audience tools, roots, attachments, HTTP allow list) | [Tool Lists in Config](#tool-lists-in-config) |
| Diagnose problems, kill switches, self-update | `skill_read_resource('netclaw-operations', 'references/diagnostics.md')` |
| Rotate or repair secrets | `skill_read_resource('netclaw-operations', 'references/secrets.md')` |
| Pair remote devices, manage access | `skill_read_resource('netclaw-operations', 'references/devices.md')` |
| Kick the tires on Netclaw end-to-end locally | `skill_read_resource('netclaw-operations', 'references/demo-apphost.md')` |

## CLI Chat Delivery

A fresh `netclaw chat` creates its session on the first input.
A resume chat attaches when its page opens.
The CLI requires a daemon that advertises text admission version 1.
Upgrade the daemon when the CLI reports unsupported text admission.

Normal Ctrl+Q permits two seconds total for prior input admission.
It does not wait for model completion.
The daemon retains admitted work after the client disconnects.
The CLI prints unresolved delivery status after the terminal UI closes.

Unsent text did not start its input RPC.
Unconfirmed delivery may already exist in the daemon journal.
Check the session before you resend unconfirmed text or an interaction response.
The CLI does not automatically replay an uncertain request.
Do not delete a session solely because its completed turn count is zero.
Forced termination does not provide the normal quit guarantee.

Identity redo waits for the daemon to apply the saved config before guided chat.
A daemon that already runs must report its config generation before the identity save.
A probe failure blocks that save. Retry after the daemon becomes ready.
Esc on the saved screen skips chat and keeps the saved identity.

## Built-in Tools Before the `netclaw` CLI

A built-in tool needs no shell approval. A `netclaw` command through `shell_execute`
needs one, and an unattended run cannot get it. Use the built-in tool when one does
the operation. If the tool is not in your tool list, it is deferred: call
`load_tool(name)`, then call the tool. Call `search_tools(query)` only when you do
not know the name, and wait for its result before a shell call.

| Operation | Built-in tool |
|-----------|---------------|
| Reminders: list, create or change, stop, read run history, test | `list_reminders`, `set_reminder`, `cancel_reminder`, `get_reminder_history`, `run_reminder` |
| Inbound webhooks: list, create or change, delete | `list_webhooks`, `set_webhook`, `delete_webhook` |
| Memories: search, read, save, change or delete | `find_memories`, `get_memories`, `store_memory`, `update_memory` |
| Skills: load, read a bundled file, create or edit or delete | `skill_load`, `skill_read_resource`, `skill_manage` |
| Read `netclaw.json`, the saved shell grants (`tool-approvals.json`), or a log | `file_read` |

A `netclaw` command for an operation in this table, such as `netclaw reminder list`
or `netclaw skill list`, is for a person at a terminal. Do not run it.

Run a `netclaw` command through `shell_execute` only when no built-in tool does the
operation. Common cases: `netclaw status`, `netclaw doctor`,
`netclaw reminder show|status|enable|delete <id>`, `netclaw approvals trust-verb|revoke`
(run `netclaw approvals list` first to get the exact label for a revoke),
`netclaw secrets set`, `netclaw mcp ...`, `netclaw skill sync|validate|issues|source`,
`netclaw sessions`, `netclaw stats`, `netclaw update`, and
`netclaw memory backfill-embeddings`.

## File and Shell Selection

When available, use `file_read` for a known local file read.
When available, use `file_list` for a known local directory listing.
Use `file_search` for bounded recursive name or literal text search.
Use `file_read` for image metadata.
Use `attach_file` with the authorized source path. The tool copies it into the session when necessary.
A linked or protected destination causes a denial. Do not use shell to bypass that denial.
Issue independent `file_read` calls in parallel when several paths are known.
Use `tool_output_read` to continue a spilled result by call id.
When available, use `file_write` or `file_edit` for a known local file change.
When available, use `web_search` for external discovery and `web_fetch` for a known external page.
When available, use `shell_execute` for local search, VCS, builds, tests, processes, or requested shell behavior.
Do not substitute shell commands when a listed first-party tool satisfies the task.
Do not delegate a known file operation that an available file tool can complete.
After a successful file tool result, do not use shell only to verify it unless the user requests shell behavior.
For disposable text that you write, use `file_write` in `temp_dir`, then use `file_read`; do not attempt a shell redirect first. For command output, redirect to `"$TMPDIR/<name>"` (see the scratch redirect rules below).
Standard temporary APIs use `temp_dir` in each shell process. Do not set `TMPDIR`, `TMP`, or `TEMP` in a shell command.
Use `load_tool` directly for a known exact tool name.
Use `search_tools` when the capability is known but its exact tool name is not.

For Personal Approval mode, a bounded Bash glob can reuse coverage across a directory alias only after Netclaw proves its full reach.
The alias and target need the existing path authority and grant scope.
A protected target still denies the call, also under Auto consent.
In Approval mode, a broken, outside, cyclic, or uninspectable alias retains exact consent or denial.
Reusable scope requires 4096 counted units or less. Each intermediate directory visit and each link hop uses one unit.
Ordinary directory-entry scans are outside this count.
Do not rewrite a refused glob to hide its target or bypass that limit.

Keep shell approval friction bounded:

1. Start with the smallest single shell operation that directly answers the request.
2. Use one operation per call. Keep independent searches and diagnostics separate; do not join them with separators or labels.
3. Add a pipeline only when the requested result requires it.
4. Do not use shell only to verify a successful structured tool result.
5. If approval is required but no interactive requester is available, do not retry or substitute the call during that turn.
6. After a person denies a call, do not retry it, and do not reach its goal another way during the same user turn. Tell the user what you wanted to do, and ask how to continue.
7. Do not change its scope or substitute another tool to evade the denial.
8. A later explicit user request can start a new call. Apply the normal approval policy to that call.
9. Apply all compatible advice in a correction response before the next call.
10. A shell call can return correction advice under Auto. Auto removes approval prompts; it does not remove corrections.
11. Advice grants no authority. Every replacement call passes current policy.
12. If you require the exact platform path, retry unchanged once through normal policy.
13. Reviewed diagnostics without file output do not receive temporary relocation advice. Normal approval and denial rules still apply.
14. Write long text (PR bodies, issue bodies, commit messages, file contents) to a file first, then pass the file to the command (for example `gh pr create --body-file <file>`, `gh issue create --body-file <file>`, `git commit -F <file>`). Do not inline long text in a shell command: a command that needs approval and is longer than 900 characters gets a `shorten_shell_command` correction, not a prompt.
15. To send fixed text on stdin, quote the heredoc delimiter (`python3 - <<'EOF'`) or use a literal here string (`<<< 'text'`). Such a call gets the same approval as the same text in an argument (`python3 -c '...'`), so a saved grant can cover it. Put each file redirect before the heredoc operator (`cat > out.txt <<'EOF'`), and put the next command on a new line after the end word. Use only literal arguments with the heredoc. An unquoted delimiter, a here string with a variable, a pipe or `&&` on the operator line, a loop variable in the command, stdin text to a shell (`bash`, `sh`), and an argument that holds a shell name (`ssh host 'bash -s'`, `grep 'run bash now'`) get a one-time prompt.

A Bash loop or other compound command can have an outer file redirect. Netclaw
checks that target and the file tool rules before it asks for shell consent. A
shell grant does not grant file access.

For command output that needs a shell redirect, use `"$TMPDIR/result.txt"` in a Bash call.
Keep the command's project directory unchanged.
A repository command grant can compose with file permission for this run's managed temporary directory.
The command still needs its own grant, and ordinary path operands retain their scopes.
A file-tool denial or consent requirement also applies to the scratch redirect.
A shared `/tmp` output can receive advice that names the managed directory. Submit a new call with that path.
A program-only grant, such as `uv`, does not cover subcommands such as `uv run`.
Read the prompt's scope and mismatch explanation before requesting a wider grant.

## Project Directory

`set_working_directory(path)` sets the session's project root (absolute path within
allowed roots); the project's identity file (`.netclaw/AGENTS.md`, `CLAUDE.md`,
`AGENTS.md`, or `CONTEXT.md`) then loads into the prompt. Full rules:
`skill_read_resource('netclaw-operations', 'references/projects.md')`.

Choose directories in this order:

1. For declared-project work, omit `WorkingDirectory`; the shell uses `project_dir`.
2. For one call in a named child directory, set typed `WorkingDirectory`.
3. Use `temp_dir` for disposable files. Standard temporary APIs already use this directory.
4. Use an inline directory change only when the task requests that behavior.

Typed `WorkingDirectory` and absolute operands give exact scope but add no safe-space root.
Program-specific directory options do not replace `WorkingDirectory`.
If shell advice names `use_shell_working_directory`, remove the leading `cd` from a new call.
Set `WorkingDirectory` to the suggested child directory. The original call did not run.
The new call passes normal approval policy.
If the task needs the original shell directory behavior, keep the command and set `WorkingDirectory` to `project_dir`.
That explicit project scope skips repeated advice. The original command still passes normal approval policy.

When available, call `set_working_directory` before the first tool call for
another user-named project.
This rule applies to shell tools, file tools, subagents, and absolute path operands.
Do not repeat the call when `[working-context]` already names that project. If
the tool rejects a path, declare the user-provided fallback before other tools.
Do not probe a named project path before declaring it.
Use the task's first project path exactly; do not substitute its parent first.
Honor a request to keep the current project unchanged.
A denied child-directory call does not permit a project change.

## Managed Session Storage

The `[session]` block separates five paths:

- `session_dir` is the workspace and the relative-path fallback.
- `temp_dir` is run-local storage for disposable files. On Linux it is `/tmp/netclaw-<uid>/<key>/p`; on macOS it is below `/private/tmp`.
- `artifact_dir` is the run-owned output area.
- `worktree_dir` is the session area for Git worktrees.
- `log_path` is the exact raw audit log for the current run.

Use `file_read` to read the exact `log_path` for the current run.
Public and Team cannot access other sessions without explicit configured roots.
Versioned parent and child runs share the current session envelope.
Legacy runs can read their own exact log, but not separate parent or child logs.
Use a legacy child's summary and shared-workspace artifacts instead.
Directory list and search require directory authority; an exact log grants none.
Do not use shell to find session logs.
Logs mask secrets. `session.log`, `daemon.log`, crash logs, and the log export show
a secret as `***REDACTED***`. Do not try to recover a credential or a presigned URL
from a log; use the tool result in the conversation.
A record that spans several lines continues on lines that start with two spaces.
Only a line that starts in column 0 with a timestamp starts a new record.
Control characters and bidi controls in log text appear as `\uXXXX`.
Normal audience and operation policy applies to every session path.
Attachment copies and fetched files must pass destination checks before Netclaw saves them.
A permitted copy or fetch does not enable general file-write access.
If a save fails, report the tool error; do not claim that the file exists.
Netclaw does not automatically remove managed temporary files or worktrees.

Use `shell_execute` to run Git with a destination below `worktree_dir`.
After Git succeeds, use `set_working_directory` to adopt the created path.
A failed Git command does not change project scope.

For Team and Personal sessions, `[working-context]` is refreshed at the start
of each new turn. In a Git project it includes the active worktree, branch,
HEAD, upstream divergence, and dirty counts. Treat this as turn-start
grounding: a checkout or commit performed during the current tool loop appears
in the next turn's snapshot. If Git is unavailable, the turn continues with an
explicit unavailable status rather than invented repository state. Subagents
receive a read-only project/recent-file snapshot. Successful and partial runs
return only file edits confirmed through their own tools; failed or cancelled
runs contribute no parent working-context changes.

For an explicit task-worker profile install or update, read `references/agent-profiles.md` through `skill_read_resource`.
Use `agent-coordination` for task composition and independent review.

## Child agent runs

`spawn_agent`, routed `skill_load`, and a routed slash command return after durable acceptance.
The response contains `run_id` and `scope_id`. Acceptance does not mean completion.
Continue independent work. When a child ends, the runtime writes `result.md` in the run folder and admits one notice.
The notice is a user message. It names the agent, the run, the outcome, and the path of `result.md`. It holds no child output.
Read `result.md` with `file_read`. The result never arrives as tool output.
Another child's unfinished work does not delay a ready notice.
A child consent request pauses the session until the operator answers: `spawn_agent` is refused, and automated turns
and child result notices wait. An approval notice tells you about the request. Tell the operator to answer the prompt.
Do not cancel or respawn a waiting child. A child prompt has buttons only, so tell the operator to use the buttons.
Read `references/child-runs.md` for the notice, the pause, and the withdrawal rules.
Use `check_agent_run` with the returned `run_id` for a status check.
The original owner can see `pending_approval_count` and request cancellation with `cancel: true`.
A cancellation acknowledgement reports intent. Wait for the terminal result before you report that the child stopped.
Do not poll status in a loop. Use it when the user needs a status update or intervention.
Do not wait or poll for a child in a headless run. End the turn. The result starts a later parent turn.
`result.md` names the log and the artifact paths. `task.md` in the same folder records what you asked.
Use normal file tools for those exact paths. Do not derive a broader session path.
A lost child reports uncertainty. Recovery does not repeat its external work.
If result evidence preparation fails, do not assume parent context adoption.

## Scheduling & Background Jobs

Reminders: `set_reminder` with schedule type `once` / `interval` / `cron`. Always
set `delivery_kind` explicitly (`current_session` / `channel` / `none`). A reminder
that fires unattended cannot answer approval prompts, so pre-approve any shell verbs
it needs first with `netclaw approvals trust-verb <verb>`, or test it with
`/run-reminder <id>` (the `run-reminder` skill and the `run_reminder` tool). The
test runs the reminder's exact prompt in the chat, so the user can answer each
prompt with an "Always" grant that the scheduled run reads. The CLI form is
`netclaw reminder run <id>`. The test runs only in a chat at the reminder's
audience, and a CLI chat is Personal (#2330).

Full reminder detail — delivery contract, proactive channel messaging, approval
scoping — is in
`skill_read_resource('netclaw-operations', 'references/scheduling.md')`.

A person's message ends a running automation turn (a reminder fire, a background
job result, a webhook, or an approval notice) at the next tool-batch end or
tool-loop compaction end. The automation turn completes quietly and makes no
further model call. Then the person's turn starts under the person's own
authority. Its first request holds this fixed note before the person's message:
"The automated turn above stopped unfinished because a person sent a message."
When you see that note, answer the person's message first. Do not resume the
stopped work in that reply unless the person asks for it. A later reminder fire or
other automation turn may still do its work. The session log shows
`turn_person_input_end_at_tool_batch` or `turn_person_input_end_at_compaction`.

Background shell: set `_background: true` on `shell_execute`, then use
`check_background_job`. Netclaw runs at most 5 jobs at a time and stops them when
the session passivates. Read
`skill_read_resource('netclaw-operations', 'references/long-running-commands.md')`
for the job lifecycle, the output log, and the rules.

## Repeated tool calls

Two equal feedback rounds for the same tool and arguments cause a correction before the next dispatch.
The refused call did not execute. Change the approach after that correction.
Netclaw refuses each later identical call again and adds a nudge. The turn continues.
The fifth refused repeat in a turn gets an escalated nudge: stop, end your turn, and tell the person what blocked you.
A refused call after that ends the turn with your text and no error. A new message from the person starts a new count.
A timeout change alone is the same call. A valid `_background: true` on `shell_execute` is a different call.
For the options after a timeout or a refusal, read
`skill_read_resource('netclaw-operations', 'references/long-running-commands.md')`.
`MaxToolIterationsPerTurn` is a legacy config field. The runtime no longer enforces its fixed limit.
Deadlines, cancellation, and tool policy still apply.

## Long tool loops

Netclaw checks in when a turn shows the person nothing for a long time.

- After 5 minutes with no text, file, or approval prompt, the next model request asks the model for a
  short update in plain words. The ask repeats every 5 minutes of silence.
  A person message in a silent turn makes the next request ask the model to answer it.
- After 20 minutes, the next model request has no tools, and the turn ends after it.
  Tool calls in that reply do not run. With no text, Netclaw posts an `I stopped after ...` line.
- A pending approval does not count as silence. The person replies in the thread to continue.
- `Session.Tuning.CheckInStatusSeconds` (300) and `Session.Tuning.CheckInWithdrawSeconds` (1200) set the limits.
- The session log has `turn_check_in_update_due`, `turn_check_in_update_ask`, and
  `turn_check_in_withdraw_tools`. It marks the fallback line `Netclaw:`.

## Tool argument validation

Prefer the canonical argument names exactly as a tool declares them, and the
canonical meta keys `_rationale`, `_timeout_seconds`, `_background` (leading
underscore, snake_case). Recognition is spelling-tolerant so a near-miss is
consumed rather than dropped: declared params fold case/punctuation, and the
meta keys also accept the underscore-dropped/cased/shortened forms
(`TimeoutSeconds`, `timeout_seconds`, `Timeout` → the timeout hint; `Rationale`,
`Background` likewise). The supplied value is always *used* — never silently
defaulted.

Every tool call requires a non-empty `_rationale` string. State the call intent
and reason in one sentence. Apply this rule to each parallel call and each later
tool iteration. If a correction reports a missing rationale, fix every call
before the retry.

Three things are still rejected loudly, and when rejected the tool did NOT run —
fix and re-issue once, do not retry the same shape:

- **Unknown keys** — a key that matches no parameter and no meta field rejects
  with a `did you mean '<canonical>'?` suggestion and the list of valid names.
- **Invalid values** — a value that cannot parse as its type (`_timeout_seconds:
  "1200ms"`, `_background: "yes"`) rejects instead of falling back to a default.
- **Ambiguous meta spelling** — supplying two keys that map to the same meta
  field (e.g. both `_timeout_seconds` and `TimeoutSeconds`) rejects; send one.

A repeated action-and-outcome correction means that no requested call ran.
Choose a different action or finish the task from the available evidence.
Do not repeat the blocked batch. Netclaw refuses it again, and the fifth repeat escalates.
Report incomplete work and do not claim that the blocked operation succeeded.
If validation rejects metadata, repair the reported value before the retry.
A valid metadata repair is not the same rejected action. A new user message
starts a fresh cycle window; compaction alone does not.
A cause nudge identifies a repeated validation failure across different calls.
Repair that cause before the next call. A successful repair clears active cause advice.
Netclaw keeps recent cause evidence for six complete feedback batches.
A consent pause preserves the unfinished batch. It does not count as another feedback opportunity.
A nonzero shell exit status counts as a failed tool result, even when the process returns output.
Repeated empty replies get the `ModelBehavior` kind only when the stream ended with the finish reason `stop` or `length`.
A text reply that ends with the finish reason `length` and has no tool call is also `ModelBehavior`. Netclaw does not post the cut-off text.
One model call that streams only thinking for three times `Session.NoProgressTimeoutSeconds` is also `ModelBehavior`.
An empty reply with no finish reason is `StreamFailure`. A `content_filter` reply is `ProviderFailure`. Both are `infra`.
A provider outage is not `ModelBehavior`.

## Large tool output

Netclaw limits each inline tool result to a character budget.
`Session.Tuning.MaxInlineToolResultChars` defaults to 12,000 characters.
`shell_execute` uses 2,000 characters.
A longer result contains only its tail, with a separator before the retained text.
The shell tail retains the process exit status.

- **Each tool, also `skill_load`, `skill_read_resource`, and MCP tools**: Netclaw
  keeps the full redacted result inside the current session. The last line of the
  result names `tool_output_read` and a `CallId`. Use `tool_output_read` with that
  `CallId` and a `Start`/`Limit` window to read the omitted prefix or middle.
  Set `Start=0` to read from the start of the retained result.
  Do not request a path or rerun the source tool to read more.
  If the last line says that Netclaw did not keep the full output, the omitted text is
  not available: narrow the call if the tool has a bound, or read one specific
  resource with `skill_read_resource`.
- **`file_read`** on a large file returns the head and steers you to read a
  specific range with `StartLine`/`Limit` or `grep` (`StartLine` is a 1-based line
  number — line 1 is the first line). Don't `cat` a huge file through
  `shell_execute` to get around it — that just spills again.
- **Background job** output goes to a bounded log file. `check_background_job` returns a
  tail. See `references/long-running-commands.md` for the log path and retention.

Use bounded continuation before re-running a command or re-reading a whole file.
Secret-bearing values are redacted from all tool output.

## Tool Discovery

Only a core toolset is always loaded. Use `load_tool(name)` when an exact deferred
tool name is known. Use `search_tools(query)` to find tools by capability when the
name is unknown. Full guidance:
`skill_read_resource('netclaw-operations', 'references/tools.md')`.

MCP servers can also supply workflow skills. These skills use names such as
`mcp__gigatron__month_over_month`. Review the normal skill index first. Use
`skill_load(name, arguments)` when one of these workflows matches the request.

The argument hint marks values that the MCP server requires. Supply those
values exactly. Do not invent a missing value. A loaded prompt can name MCP
tools, but it does not grant them. Use the normal `search_tools` and
`load_tool` flow for each required tool.

### MCP Result Artifacts

An MCP tool can return a file artifact with its text result. Netclaw applies the
same supported file types, magic-byte checks, and size limit as other content.

A verified artifact reaches the user through the normal file-output path. It
also reaches the active model when the media catalog and model modality permit
that input.

A text-only model does not receive image bytes. The result keeps the file for
the user and states the modality limit.

Netclaw rejects invalid, unsupported, or oversized artifact data. The result
keeps readable text and includes a rejection note. Do not decode Base64 from the
tool text or use shell to bypass that rejection.

## MCP OAuth

For HTTP/SSE MCP servers, the Model Context Protocol .NET SDK owns PKCE,
authorization-code exchange, token refresh, and the related HTTP calls. Netclaw
owns protected-resource discovery and dynamic client registration (DCR),
presents the authorization URL, brokers the browser callback, and durably stores
active credentials. Do not fetch metadata or token endpoints by hand, build PKCE
requests, or create or repair `mcp-oauth-metadata.json`; legacy metadata files
are ignored.

Netclaw requests JSON token responses from providers that negotiate the response
format, including GitHub. This request keeps the response compatible with the
MCP SDK token decoder.

Netclaw registers rather than letting the SDK do it because the SDK hard-codes
`token_endpoint_auth_method: "client_secret_post"` and ignores what the
authorization server advertises, which fails against servers that accept public
clients only. Netclaw registers with the method the server advertises first.
Registration happens only during `netclaw mcp auth <name>`, never on a
background reconnect.

### Authorize a server

Run this with the daemon active:

```bash
netclaw mcp auth <name>
```

The command starts an unpublished client candidate, opens the authorization URL
when possible, always prints it, and waits up to five minutes. Complete the
browser flow normally. If the callback cannot reach this machine, paste the full
redirect URL into the command. Netclaw keeps exchanged credentials local to the
candidate, then commits them once and publishes the client only after tool
discovery succeeds. A failed replacement does not alter durable credentials or
displace an existing healthy connection.

The SDK redirect URI is
`http://127.0.0.1:{Daemon.Port}/api/mcp/oauth/callback`. If the provider requires
a pre-registered redirect URI, use the configured `Daemon.Port`, not a fixed
default port.

Some providers require a pre-registered confidential client.
Caution: command arguments can appear in process inspection and shell history.
Run the next command only on a trusted host.

```bash
netclaw mcp add --transport http --client-id <id> --client-secret <secret> <name> <url>
```

Netclaw stores the secret in encrypted configuration.
Do not put the secret in `netclaw.json`.
A client ID without a secret remains valid for public clients.
The configured identity stays authoritative during token exchange, refresh, and daemon restart.

A configured `Authorization` header takes precedence over SDK OAuth. Netclaw
sends that header unchanged, does not start SDK OAuth after a challenge, and
rejects `netclaw mcp auth <name>` until the header is removed. Check or rotate the
configured header instead of trying to layer OAuth on top of it.

OAuth credentials are bound to the server's canonical configured resource
identity. If the same profile name is pointed at another resource, Netclaw
withholds its old tokens and dynamically registered client credentials, reports
`AwaitingAuth`, and preserves the old durable record until replacement succeeds.

A token record written before resource binding existed is migrated in place when
its legacy resource describes the configured endpoint, so upgrading does not
force reauthorization. A trailing slash, path case, and a bare-origin resource
indicator all still match; a different scheme, host, port, query, or sibling path
does not, and those report `AwaitingAuth` with both bindings written to the
daemon log. An explicitly configured static OAuth client ID remains
authoritative.

If a server rejects the stored client identity as `invalid_client` — usually
because the registration was deleted on their side — Netclaw discards that
identity, keeps the tokens, and registers a new client on the next
`netclaw mcp auth <name>`. No manual cleanup is needed.

If a server's authorization server publishes no `registration_endpoint`, or
rejects registration, the error names the remedy: register a client manually
with that provider and set it with `netclaw mcp add --client-id <id> ...`.

### Read connection states

| State | Meaning and action |
|-------|--------------------|
| `Connected` | A usable client generation is published. The status includes its discovered tool count. |
| `AwaitingAuth` | No usable OAuth credential is bound to this resource, or an access token expired without a refresh token. Run `netclaw mcp auth <name>`. Startup and background reconnects never open a browser or block. |
| `AuthFailed` | The server rejected credentials that were supplied. Reauthorize SDK-managed OAuth, or check the configured `Authorization` header if it owns auth. |
| `Unreachable` | A non-auth transport, network, timeout, or initialization failure prevented connection. Check the endpoint and daemon logs. |

### Read catalog refresh health

The daemon marks a connected server degraded after three consecutive catalog
refresh failures. The connection state stays `Connected`.
`/api/mcp/statuses` reports `degraded: true`, and `netclaw status` reports
`degraded`. `netclaw mcp list` and `netclaw doctor` report
`connected but not responding` with the cached tool count. The doctor check
returns `Warning`.

A healthy server uses a catalog poll interval of five minutes. After consecutive
failures, the minimum retry intervals are 30, 60, 120, 240, and 300 seconds.
The poll runs every 30 seconds and can delay an attempt beyond its minimum
interval. A successful refresh or reconnect clears the failure count and
restores the interval of five minutes. Caller cancellation, daemon shutdown,
and lease deactivation do not increase the failure count. Diagnostics retain the
last refresh failure timestamp after recovery.

Cached tools stay published and callable while catalog refreshes fail. A
degraded status does not block tool calls, so a call can still time out.
Check the endpoint and daemon logs before you repeat a call. The daemon reports
expected timeout and transport failures without a stack trace. Unexpected
failures keep their stack trace.

At startup, the daemon connects enabled MCP servers concurrently. It waits
for each initial attempt before it reports ready. A failed server has its own
status; other server tools remain available. Use `netclaw mcp list` to inspect
each result.

### Diagnose failures

```bash
netclaw mcp list    # configured servers plus live daemon connection states
netclaw doctor      # MCP config and health checks
netclaw status      # daemon connector health, including MCP
```

`netclaw doctor` uses live daemon state when available. If the daemon is down, it
can probe connectivity but cannot verify SDK-managed OAuth; start the daemon for
an authoritative auth result.

OAuth failures return safe structured errors with an `error`, an `operation`,
and, when known, an HTTP `status`. The CLI prints the useful message rather than
raw JSON. A blank provider body still produces a structured daemon error from its
HTTP status. If the daemon response body is blank or malformed, the CLI falls
back to `HTTP <code> <reason>` instead of showing an empty error. Check daemon
logs for full server context; operator-facing errors omit authorization codes,
tokens, PKCE data, and client secrets.

Credential persistence fails loudly. If the durable secrets write fails,
authorization fails, active credentials do not change, and the candidate is not
published. Fix the filesystem or secrets-store error shown in daemon logs, then
run `netclaw mcp auth <name>` again; browser success alone does not mean the MCP
connection is ready.

## Approval Prompts

MCP approval prompts show a bounded, redacted preview of the call arguments.
Actual path- and URL-shaped values appear first and receive a larger preview so
the operator can verify location context without guessing from argument names.
URL credentials, query values, and fragments are redacted.
Large strings, binary data, and nested collections are summarized by size;
secret-like fields and token-shaped values are always redacted. Argument names
and values are escaped before display so server-controlled schema text cannot
break or spoof the approval prompt. MCP grants are tool-wide rather than
directory-scoped, so these prompts omit the misleading `Always here` option and
label the persistent choice `Always allow this tool` rather than the
shell-oriented `Always anywhere`. Other non-shell tools also omit `Always here`
because their approval matchers do not consume directory scope.

After a person approves a prompt, the tool result ends with one line that
names the choice, for example `[approval: once]` or
`[approval: always in this folder]`. `once` and `this chat only` do not carry
over to another session. A scheduled reminder run is another session.

Shell approvals store a typed phrase and a scope in `tool-approvals.json`:

- **verb** — the command words of the call: the program and its plain words
  (e.g. `git push`, `pipedrive dealFields list`, `grep needle`). No flags, no
  path arguments. The prompt shows the same words that the answer saves. So
  `pipedrive dealFields list --json` shows and saves
  `pipedrive dealFields list`, not `pipedrive`.
  A phrase of two or more words names a verb. It covers its command words and
  any later command words, which are arguments: `git push` covers
  `git push origin main`, and `dotnet package search` covers each package.
  A phrase of one word names only the program and covers that word alone:
  `gh` covers `gh --help`, not `gh auth logout`. A word of the phrase is never
  free: `git push upstream` does not cover `git push origin main`. A new grant
  saves the words of the approved call, and the prompt shows those words. A
  call with other words (`pipedrive organizationFields list`) gets its own
  prompt.
- **directory** — the path field for folder and global grants. Netclaw sets it from:
  - **Path argument** in the original command (`find /repo`, `ls /var/log`,
    `cat ~/.bashrc`). The path argument is the directory; for file targets
    the parent directory is used so `cat ~/.bashrc` scopes to `~`.
  - **Cwd** when no path argument is present (`git status`, `freshdesk`).
  - **`null`** for the global wildcard ("approve this verb in any
    directory") — only set by `Always anywhere`.

A program path names a file, not a spelling. When the program word has a
slash (`./tool`, `../bin/tool`, `/opt/bin/tool`), the grant stores the
absolute path of the file. Netclaw joins a relative path with the working
directory of that command, after each `cd`. So `cd ~/.dotnet/tools &&
./ilspycmd` and `/home/user/.dotnet/tools/ilspycmd` use one grant, and
`./ilspycmd` in another folder needs its own approval. A bare name such as
`dotnet` does not change. A program that starts with `~/` gets a correction:
write the full path of the program instead. A `This repository` grant stores
a repository program by its path below the worktree root
(`./scripts/build.sh`), so it covers that file in each worktree.

Older grants saved the spelling. Netclaw reads `~/x` and `/abs/x` grants as
the absolute path, and joins a folder grant's `./x` with its folder. A `./x`
grant with no folder keeps its old reach, and `netclaw approvals list` and
`netclaw doctor` show it as a `legacy program spelling`. Revoke it and approve
the program again to cover one file.
A word that names an existing file or folder in the command's directory is
not a command word, unless it is the program or the first word after it. So
`dotnet build Phobos.slnx` uses the `dotnet build` grant, and a new grant
never stores a file name. A word that names a link stays a command word.
Netclaw denies the call when the link target is a protected path. The store also skips a grant that a saved
grant already covers: a saved `git push` grant covers a new `git push upstream`
grant. `netclaw doctor --fix` removes a grant that another grant
covers. It reports and keeps a folder grant that names a file of its folder
and a grant whose folder is gone. It never touches an "anywhere" grant for a
file-like word.
An older exact-phrase grant uses the same rule for its words. The grant
`dotnet list package` covers `dotnet list package --vulnerable`, even when the
prompt shows `dotnet list`.

`This repository` stores a distinct Git repository scope. It applies to
registered worktrees of one repository. Netclaw derives this scope from each
grant-bearing command candidate. The request directory supplies scope only
when a candidate has no directory. Netclaw checks Git registration for each
use. A folder grant keeps its path scope. An unapproved verb or a path outside
the repository still needs approval.
The scope supports an ordinary `.git` directory and registered linked worktrees.
A main checkout with `--separate-git-dir` does not receive this choice.

**Folder-scoped trust compounds.** An entry on `(find, /home/user/repo)`
auto-allows `find /home/user/repo/.netclaw -name X` because the candidate's
extracted path is under the entry's directory. You don't have to call
`set_working_directory` for this — running a command with a path argument
declares scope implicitly.

For a complete static Bash list with an exact directory change, Netclaw checks
each command in each reachable exact directory. A failed `cd` can leave a later
command in the original directory. Each unapproved verb still needs approval.
Dynamic effects and linked directories retain exact approval.

Netclaw can reuse an approval for a bounded shell assignment.
The grant stores a digest of the exact assignment facts.
It does not store the assignment name or value.
A changed assignment needs a separate approval.
An unqualified grant cannot cover an assignment-qualified command.
The reviewed-safe list does not cover an assignment-qualified command.
An incomplete assignment gets only `Once` and `Deny`.
On Bash 5.2 or 5.3, an exact effective value can give a launch-variable form
the same digest as its literal twin. A `HOME` change before the export stays
one-time.
On a Bash 5.2 or 5.3 host, an assignment that stays in the shell does not
qualify a command (decision F3). Netclaw gives the parser the names of the
daemon environment, never the values. An assignment stays in the shell when
the source does not export it and the daemon environment does not hold the
name: `b=$(git branch --show-current); git fetch origin` needs only a grant
for `git fetch`. An assignment still qualifies the command after `export b`,
as a prefix (`b=1 env`), or to a name that the environment holds
(`GIT_DIR=/x; git status`). `set -a` gets only `Once` and `Deny`. An output
command (`echo`, `printf`) keeps every assignment.
A name with a run-time value (`PID=$!`, `x=$(cmd)`, `read x`) is unknown, so a
command that reads it as a word gets only `Once` and `Deny`.
A word that reads a bound value (`x=/etc/app.conf; cat "$x"`) gets the
decision of the literal value, so a protected path or a hard-deny form stays
denied.
A quote or a backslash before the `=` of an option word does not change the
word that the program gets. `tar --file'='../x`, `tar --file\=../x`, and
`tar "--file=../x"` get the option, the value, and the path of
`tar --file=../x`, so a folder grant does not cover a path outside the folder.
`awk -F'[= ]' '{print $2}' f` is a normal command with reusable choices.
An option word with an expansion and no proved value (`-o"$n"`, `--$n=x`) is
an unknown operand.

On Linux, a glob word (`ls -d ~/repositories/*/akka*`) reaches the paths below
its covering directory. Its scopes include that directory and each proved alias target. A glob that can match
a protected path or the credential store (`~/.netclaw/keys`,
`~/.netclaw/config/secrets.json`) is denied, as the literal path is. A glob
whose first segment is a wildcard (`*/notes.md`) can expand to an option, so
only a safe phrase or an `Always anywhere` grant covers it. Commands inside
`if`, `case`, `while`, `until`, and a background list (`server &`) each get
their own decision.

The approval gate runs three layers in order:

The directory order reserves `temp_dir` for disposable output.
Preserve an explicitly required platform temporary path.
Netclaw does not automatically clean managed temporary storage yet.

1. **Hard-deny list** — system-protected paths and self-destructive commands.
   Always blocks. A process kill is blocked only when it names the Netclaw
   daemon (`pkill netclawd`); stopping a test server you started
   (`pkill -f 'http.server 8899'`) prompts like any other command.
2. **Safe-verb short-circuit** — in an interactive session, when the verb is
   on the curated safe list AND your audience may read every path of the call
   with a file tool, the call auto-runs with no prompt. A protected path never
   qualifies. The list covers demonstrably read-only verbs: file readers
   (`ls`, `grep`, `cat`, …), system/info verbs (`date`, `whoami`, `uname`,
   `uptime`, …), and read-only `git`/`gh` queries (`git status`, `git log`,
   `gh pr view`, `gh run list`, …). Mutating verbs (`git push`, `git fetch`,
   `rm`, `sed -i`), command-prefixing verbs (`env`, `xargs`, `sudo`),
   network-writing verbs (`gh api`, `curl`), and environment/process-inspection
   verbs (`printenv`, `ps`) are never on the list — the safe-space gate
   cannot scope a verb that dumps the environment or the process table.
3. **Interactive prompt** — everything else. A registered worktree can show six choices:
   - **Once** — run this one time, persist nothing. A retry must use the exact shell command that received consent.
   - **This chat** — allow the verbs in this directory for the rest of the
     session.
   - **Always here** — persist `(verb, effective directory)`. The
     "directory" is the command's path argument when present, else cwd.
   - **This repository** — persist a grant for this Git repository.
     Registered sibling worktrees can use it for the same phrase.
   - **Always anywhere** — persist `(verb, null)` global wildcard.
     Danger style.
   - **Deny** — refuse this call only.

**Side-effect-only clauses are authorized but not persisted.** When a
compound command includes pure side-effect verbs (`echo`, `printf`, `:`,
`true`, `false`) with no path argument and no redirect, those clauses are
authorized for the current call by the click but no `ApprovalEntry` is
written for them. Recording every literal `echo "==="` would be noise.
A dynamic operand of these verbs is data: `echo "head: $(git rev-parse HEAD)"`
keeps reusable candidates, and the command inside `$(...)` gets its own. A
value from `$(...)` or `read` is data too when the shell cannot glob the word:
in `n=$(cmd); echo "$n"` or `echo pre"$n"`, only `cmd` needs approval.
Unquoted, `n=$(cmd); echo $n` needs consent. `echo $((1 + 2))` and
`echo $(cmd)` are data (only `cmd` needs approval). In Bash, `test` and `[` need no approval when each operand is a
literal or a proved value without `[`: `[ 3 -gt 2 ]`, `x=3; [ "$x" -gt 2 ]`,
and a guard on a loop over literal words. A test on a value from `$(...)` or
`read`, an environment value (`[ -n "$FOO" ]`), or a file name from a glob
loop gets a one-time prompt.
`continue`, `break`, `exit`, and `return` need no approval. These rules also
apply after `cd dir && action;`, where the directory is not known: `echo "---"`
there needs no approval, but a redirect or an unquoted `echo $n` still needs
consent. For a program that
can open files, such as `cat`, a word that the shell can glob and whose value
Netclaw cannot prove (`$f`, `/work/$f`, `~/notes/{a,b}.txt`) makes its command
exact; no grant covers it. When a rewrite can remove the word (a brace list or
a loop over literal words), you get a "write the command words literally"
correction, and the call does not run. Netclaw sends that correction only
when you can make the rewrite. A word with a run-time value (`"$FOO"`,
`$(cmd)`, `$?`, a glob loop value) in a command-word position gets a one-time
prompt with `Once` and `Deny` instead. No grant covers it, and an unattended
run denies it. When the command words are known and
the unquoted word comes after them, as in
`git rev-list --count HEAD...origin/$(git branch --show-current)`, you get a
quote correction that names the word, and the call does not run. Put the word
in double quotes (`"HEAD...origin/$(git branch --show-current)"`) and call
again: a grant for anywhere for the command words then covers it. A value from
`$(...)` or `read` in the verb slot (`f=$(cmd); cat /work/$f`) gets one exact
prompt with `Once` and `Deny`. Write such paths literally. `echo`, `printf`, `test`, and `[` keep their own rules. An ANSI-C word such as
`$'\x6beys'` gets the decision of its decoded text.

**A command that runs no program needs no approval of its own.** An
assignment (`x=1`), a command with only redirects (`> out.json`), and an
output or test command (`echo`, `printf`, `:`, `true`, `false`, `test`) run no
program. The only effect of such a command is its redirects. Each redirect
gets the decision of the file tool for your audience and that path: a write
target (`>`, `>>`, `&>`) gets the `file_write` decision, and an input target
(`<`) gets the `file_read` decision. When the tool can use the path with no
prompt, the command runs with no prompt and no grant:
`printf 'a\n' > drafts/h.tsv && : > drafts/h.json` runs. When the path rules
or a `Deny` mode refuse the target, the call is denied. Examples are
`~/.netclaw/config/secrets.json` and a path outside the trusted roots. Write
the file in an allowed folder instead. When the file tool needs approval, a
saved grant of that tool covers the redirect too. With no such grant, you get
one prompt that names each file ("write /path/out.json"), with `Once` and
`Deny`. That prompt saves nothing, so it repeats: use `file_write`, and save
its approval, to stop it. A program still needs its own approval: `date > out.txt` and
`tee out.txt < in.txt` prompt, and so does `cmd` in `echo $(cmd) > out.txt`.
These forms keep a prompt with `Once` and `Deny` that shows the command text:
a target that Netclaw cannot prove as one file (`> "$f"`, `> *.json`,
`> /dev/tcp/host/port`, a loop variable in the target, a target behind a
link; on macOS also `/var` and the default `TMPDIR`), a redirect after `cd dir;` (use `cd dir && ...` or an absolute target),
the operators `>|`, `>&`, and `<>`, and `x=1 y=2`, `a=(1 2)`, or `x+=1`. A
prompt never shows an empty name. For an unknown program word (`$cmd > x`,
`eval x`), it shows the full command text.

**Prompts survive passivation and restart.** Pending approval prompts are
journaled with their requester and trust context, so if the session goes idle or
the daemon restarts before the user clicks, the click is still honored when it
arrives. Completed sibling tool results are journaled per call, so recovery
re-drives unresolved calls rather than replaying the whole batch. The only case
where a click does nothing is a genuinely expired prompt (the turn already
failed or was superseded); the session then posts a visible "approval prompt has
expired" notice rather than silently dropping the click. If a user reports a
stale button, ask them to re-issue the request.

During a graceful stop, the session can stop a tool task that waits only for
journaled approval prompts. The session waits for that task to stop before it
acknowledges drain. The daemon keeps the existing approval prompt. The original
requester can approve it after restart. They can use its button or a text response. The UI
can temporarily lag the session state. Shutdown cancellation does not mean
the approval expired.
An active tool with a possible external effect keeps the bounded drain path.

An interrupted model call can create a short-lived restart reminder. The
session restores accepted input and its original authority from the journal.
A turn that the drain stopped after a tool batch also resumes. The drain keeps
one continuation input without text for that turn, and the reminder starts the
next model call of the turn under the turn's own authority. The reminder expires
ten minutes after the interruption. When the daemon starts after that time, the
session closes the stopped turn and posts the notice once. Nothing of that turn
runs. Only a fresh restart reminder lets a stopped turn continue behind a child
consent prompt. With no fresh reminder, the turn closes with the notice after the
last answer. A completed turn gets no reminder and no notice. A partial reply, a live background job, an overflow replay, or a turn
without a channel type gets no reminder. The session then posts a notice that
tells the person to send a message to continue. A tool that still runs at the
drain deadline gets no reminder and no session notice: the session does not
acknowledge the drain, and only the daemon shutdown alert names the session.

**Why you may not see a prompt at all.** If the user invokes a read-only verb
(say `grep`) on a path that the audience may read, the safe-verb
short-circuit applies in an interactive session and there is no prompt. This
is intended behavior. Mutating verbs in the same directory still prompt.

**When the prompt offers fewer buttons.** Two cases:

- **Unresolved commands** get only `Once` and `Deny`.
  These commands include dynamic assignments and unknown path facts.
  The matcher cannot extract a complete reusable identity. In an interactive
  Bash call, only the unresolved command is shown, as its exact text; the
  other commands keep their grants. A command whose only unknown part is an
  operand runs under a safe phrase or an `Always anywhere` grant (decision D1).
  A variable word with an unknown value is such an operand
  (`for n in $(gh issue list); do gh api "x/$n"; done`).
  A loop over literal values, or a word with one known value, gets the
  decision of each literal command (decision F1). In
  `for n in 8250 8244; do gh api repos/o/r/issues/$n; done`, Netclaw checks
  `gh api repos/o/r/issues/8250` and `gh api repos/o/r/issues/8244` as if you
  typed them. The prompt offers the normal choices, and a chat or folder
  grant for `gh api` covers the next run of the loop. One literal command
  that is denied denies the call. A literal path keeps its scope, so a folder
  grant does not cover `for d in ../x; do dotnet build "$d"; done` or
  `d=../x; dotnet build "$d"`. A program word from a value
  (`for p in /bin/rm; do $p x; done`) gets no literal command.
  Multi-line `python3 -c` code is not unresolved: its scope is the working
  directory, so the prompt offers reusable grants.
  An API route such as `gh api /repos/o/r/...` is not a folder: a word below a
  top-level directory that does not exist uses the working directory scope.
  An option value is a path too: a folder grant for `dotnet build` does not
  cover `dotnet build --output=../x` or `--output=$HOME/x`. Write the output
  path inside the folder, or ask for `This chat` or `Always anywhere`.
- **Shallow cwd** (e.g. `/etc/`, `/`) hides `Always here` only. Persisting a
  too-shallow root would grant the verb across most of the filesystem;
  `This chat` and `Always anywhere` remain available.

If a user keeps getting prompted on read-only verbs, the likely cause is an
unresolved command, a write redirect, or an option before the verb
(`git -C dir status`). Prefer `WorkingDirectory` over `-C`. If they keep getting prompted for the same mutating
verb (e.g. `git push`), suggest `Always here` to persist
`(git push, effective directory)`.

When you check repeated prompts, read the daemon log. Netclaw has no separate
tool audit store. Each decision logs `Tool authorization evaluated: <tool>
outcome=<outcome>` with an `authorizationAttemptId`; a denial also logs
`reason=`. Each shell decision logs ordered `Shell policy trace:` rows. A row
for a covered candidate names its coverage, for example `PersistentFolder`. If
the daemon prompts despite a same-verb saved grant, the `StoredGrantMatch` row
gives the near-miss reason (`TokenMismatch`, `ShellMismatch`,
`AssignmentMismatch`, `OutsideDirectory`, or `Symlink`) and the grant creation
time. A `LegacyExact` grant also uses this diagnostic. Netclaw reads its
command words from the stored phrase. The saved phrase does not change. The
trace never holds raw paths or arguments.

Each tool call also logs `Invoking tool [<tool>] (call=<id>) args=<json>
rationale=<text>` with the same `authorizationAttemptId` and the `sessionId`.
Use this line to see what the agent sent. `args` is redacted: a secret-named
key or a known token shape shows `***REDACTED***`. A string longer than 256
characters shows `<N chars, sha256:...>`, or `<N chars, redacted>` when it held
a secret. A value of another type shows `<TypeName>`; only `int` and `long`
integers show their value. If the daemon cannot read the arguments, `args` is
`<arguments unavailable>`. `args` stops at 4,096 characters, and it ends with
`...` when the daemon stopped the walk after about 16 KB. The rationale stops at 500 characters, and it is empty for a
rejected call or an unknown tool.

### Inspecting, revoking, and pre-approving grants

To read the saved grants, call `file_read` on `~/.netclaw/config/tool-approvals.json`.
To change a grant, use the `netclaw approvals` CLI; you cannot write that file.
A revoke needs the exact label that `netclaw approvals list` prints, so run `list`
before a revoke. The daemon reads the file on every approval check, so
mutations take effect on the next prompt without a daemon restart.

You may read each file under `~/.netclaw/config/` with `file_read`, for example
`netclaw.json`, `tool-approvals.json`, and `hard-deny-overrides.json`. You
cannot write them, and you cannot read `secrets.json`, the webhook route files
in `~/.netclaw/config/webhooks/`, or `~/.netclaw/keys`.
In the shell, `cat`, `head`, `tail`, `wc`, `grep`, `jq`, and `diff` can read a
config file by its exact path argument. A glob, a brace word
(`{a,b}.json`), a recursive search of the config directory, the config path
inside program text (a `jq` or `python3 -c` program), or a write to a config
file is denied. A `jq` filter with a brace (`jq '{a: .x}' file`) is denied
too; use `cat file | jq '{a: .x}'`. `file_read` always works.

```bash
# Interactive TUI: see everything grouped by audience and tool
netclaw approvals

# List — human-readable. Entries print as "<verb> in <dir>" or "<verb> anywhere",
# each followed by when the grant was added ("added 3 days ago"; "added —" for
# grants saved before timestamps were tracked).
netclaw approvals list
netclaw approvals list --audience personal --tool shell_execute

# Scriptable JSON output (audiences → tools → typed entries)
netclaw approvals list --json

# Revoke by user-visible form (the same labels list emits)
netclaw approvals revoke "git remote in /home/user/repos/foo/"
netclaw approvals revoke "freshdesk anywhere"

# Pre-approve a verb as a global wildcard for unattended/scheduled tasks
netclaw approvals trust-verb freshdesk
netclaw approvals trust-verb gh --audience team

# Clear every entry for a tool (optionally scoped to one audience)
netclaw approvals revoke --tool shell_execute --all
netclaw approvals revoke --tool shell_execute --all --audience personal
```

`revoke` of a non-existent pattern exits non-zero with a clear message — the
CLI never silently succeeds. `trust-verb` is idempotent — re-running it on an
existing entry exits zero with "no changes."

### Pre-approving for unattended tasks (load-bearing)

Reminders and webhooks fire without a human present and cannot answer prompts.
When you (the agent) are helping the user set up an unattended task that needs
shell commands, **identify the verbs the task will need and proactively suggest
pre-approving them as global wildcards** before the schedule fires.

Example dialogue when the user asks you to schedule a daily Freshdesk report:

> "I'll set up a daily reminder that calls `freshdesk --since=24h`. Since
> reminders run unattended and can't prompt for approval, I need to pre-approve
> the `freshdesk` verb globally — that's a `(freshdesk, null)` entry, meaning
> it will auto-allow in any cwd. Mind if I do that with
> `netclaw approvals trust-verb freshdesk`?"

On confirmation, run the trust-verb command via `shell_execute`, then create
the reminder. The grant persists across daemon restarts.

An unattended task uses the same rules as a chat of the same audience: the
same file reach, reviewed-safe catalog, and grants. The one difference: a call
that would prompt in a chat is denied with `approval_required_unattended`,
because nobody can answer. Suggest an "Always" grant for that call in a chat
with the same audience (for a reminder, `/run-reminder <id>`). A grant never
opens a protected path (the config directory, secrets, or keys), and Auto mode
does not use grants.

### Last-resort recovery

If the approval file gets corrupted (the daemon will quarantine it to
`tool-approvals.json.invalid` and warn loudly), or if a v1 store gets detected
during upgrade (the daemon quarantines it to `tool-approvals.json.v1.bak`),
the active file is reset and the v2 store starts empty.

To wipe every persistent grant and start clean, delete the file directly:

macOS/Linux:

```bash
rm ~/.netclaw/config/tool-approvals.json
```

PowerShell:

```powershell
Remove-Item "$HOME/.netclaw/config/tool-approvals.json" -Force
```

Restart the daemon so in-memory session approvals are cleared too.

## Skill Management

Skills load on demand; manage skills and sources via the skill tools. Full guidance:
`skill_read_resource('netclaw-operations', 'references/skills.md')`.

## Webhooks & Inbound Attachments

Inbound webhooks are configured per route; route files are secret-bearing and
protected. Attachment handling is covered alongside. Full setup + rules:
`skill_read_resource('netclaw-operations', 'references/webhooks.md')`.

## Secret Management

Secrets live in `~/.netclaw/config/secrets.json` — **never print raw secret values**
in chat, issues, PRs, or logs. Set them via CLI (`netclaw secrets set <Path> <value>`),
never by direct file edit. Protected paths (`secrets.json`, `.netclaw/keys`,
`config/webhooks`) are always access-denied. A write to the config directory,
including the grant store `tool-approvals.json`, is always denied. The skill
folders (`~/.netclaw/skills/.system`, `~/.netclaw/skills/.server-feeds`) are not
protected, except the feed `.sync-state.json` files. You can run a bundled
skill script with `bash <path>` from `skill_read_resource`. Do not copy it to
another folder first. Full rotation guidance:
`skill_read_resource('netclaw-operations', 'references/secrets.md')`.

## LLM & Search Providers

Add or switch model providers (including OAuth login) and configure search backends
(e.g. SearXNG) via provider config. Full setup:
`skill_read_resource('netclaw-operations', 'references/providers.md')`.

Each model definition has a provider-neutral output limit and thinking level:
`netclaw model set <role> <provider> <model> --max-output-tokens <n>
--thinking <off|low|medium|high|max>`, or `P` in `netclaw model`. Without a
limit, each call gets 32000, capped to the known model maximum and to a
quarter of the known context window. A self-hosted server (provider type
`ollama` or `openai-compatible` only) counts only a window from `ContextWindow`
or its own probe, and gets no limit when the window is unknown. Thinking tokens count
inside the limit. Netclaw rejects a level that
the provider or the model does not offer, and it lists the offered levels. An
`openai-compatible` provider needs
`Providers:<name>:VendorOptions:ThinkingDialect` (`ChatTemplateKwargs`,
`ReasoningEffort`, `DeepSeek`, or `None`) before it can send a level; `model
set` saves it for llama.cpp. Details are in `references/providers.md`.

## Tool Lists in Config

A list under `Tools` in `netclaw.json` replaces the built-in default list. It does not
add to it. This applies to `AllowedTools`, `ReadFiles`/`WriteFiles`/`AttachFiles` `Roots`,
`ChannelAttachments.AllowedCategories`, `GlobalReadRoots`, and `WebFetch.HttpAllowList`.

- To add one entry, write the complete list with the defaults. For example, to add
  `/srv/docs` to `GlobalReadRoots`, write
  `["{skills_dir}", "{identity_dir}", "{workspaces_dir}", "/srv/docs"]`.
  `["/srv/docs"]` alone removes the skills, identity, and workspaces roots.
- An absent key keeps the defaults. `[]`, `null`, and `{}` give an empty list.
- The daemon stops at startup when a list key has a scalar value, when an attachment
  category is not valid, or when an empty `NETCLAW_*` variable and a config file both set
  the same list. The error names the key.
- A Public or Team `AllowedTools` list that exactly matches an older Netclaw default gets
  today's default, with a startup warning. Any other list is applied as written, which
  includes an edited older list. If such a list lacks `file_search` or `tool_output_read`,
  add them by hand.
- `netclaw doctor` reports a list that exactly matches any Netclaw default, which includes
  today's default. `netclaw doctor --fix` backs up `netclaw.json`, then deletes that
  `AllowedTools` key, so the audience follows the default in later releases.
- `netclaw doctor` warns when a Public or Team allowlist does not include
  `tool_output_read`. A spilled tool result tells the model to call that tool. The warning
  has no auto-fix, because a narrow list can be intentional.
- `netclaw doctor` warns when the Personal profile has `McpServersMode: Allowlist` and
  an enabled MCP server is not in `AllowedMcpServers`. The Personal audience cannot use
  that server. `netclaw mcp permissions` in 0.27.1-beta.1 and earlier wrote such a list
  when the operator enabled one server. The warning has no auto-fix, because the list can
  be intentional. To repair it, enable the server in `netclaw mcp permissions`, or delete
  `McpServersMode` and `AllowedMcpServers` from the Personal profile.
- `netclaw mcp tools` stops with an error when the `Tools` section is not valid. Fix the
  key that the error names, then run the command again.
- An absent `Security.DeploymentPosture` means the Public posture, unless
  `Security.StrictDefaults` is `false`. The daemon and the `netclaw config` screens use
  the same rule.
- The daemon reads `netclaw.json`, `secrets.json`, and `NETCLAW_*` variables.
  The OAuth token expiry of a provider is in `secrets.json`, unencrypted, beside the encrypted
  tokens. An OAuth token refresh does not change `netclaw.json` and does not restart the daemon.
  A `Providers.<name>.OAuthTokenExpiry` key in `netclaw.json` is retired. It binds only until
  `secrets.json` holds a value. `netclaw doctor` reports the key, and `netclaw doctor --fix`
  moves the date to `secrets.json` and removes the key after a backup.
  `netclaw doctor`, `netclaw mcp permissions`, `netclaw mcp tools`, and the
  `netclaw config` screens read only `netclaw.json`, so they can show a different value.
  To see the value that the daemon uses and the layer that sets it, run
  `netclaw config show` or `netclaw config get <key>`. The daemon must run.
- `netclaw init` writes only the posture (`Security.DeploymentPosture`,
  `Security.ShellExecutionMode`, `Security.StrictDefaults`) and `Tools.ShellMode`. It does
  not write `Tools.AudienceProfiles`. The daemon computes the profiles from the posture. An
  absent profile is normal and gets the posture default. For the Personal posture, that
  default requires approval for `shell_execute` on Personal.
- `netclaw doctor` warns when `Tools.ShellMode` and `Security.ShellExecutionMode` have
  different values. The check name is `Security Policy`. The daemon uses `Tools.ShellMode`
  first, so that value wins. The warning has no auto-fix. Set both keys to the value that
  you want. The Exposure Mode screen in `netclaw config` changes only `Daemon.ExposureMode`,
  `Daemon.Host`, and `Daemon.TrustedProxies`. A release before this fix reset `Security` to
  `Personal` and `HostAllowed` when that screen saved. Check `Security.DeploymentPosture` in
  a file that was saved by an older release.
- Do not write a default list into `netclaw.json` to "make it visible". Write only the key
  that you change.

## Chat Channel Config Shape

The `Slack`, `Discord`, and `Mattermost` sections accept two channel shapes.

- Version 1: `AllowedChannelIds`, `ChannelAudiences` (a channel ID or `dm` key),
  `MentionRequiredInThreadByChannel`, and `DefaultChannelId`. `DefaultChannelId`
  admits one more channel.
- Version 2: one `Channels` dictionary keyed by channel ID, and one `DirectMessages`
  object:

  ```json
  "Channels": { "C1": { "Audience": "team", "MentionRequiredInThread": true } },
  "DirectMessages": { "Audience": "personal", "Conversations": { "D7": { "Audience": "team" } } }
  ```

  Each `Channels` entry admits the channel and needs an `Audience`: `personal`, `team`,
  or `public`, in lower case. A `Conversations` entry only sets the audience of one
  direct-message conversation. It does not admit a channel.
- A section cannot mix the two shapes, in one file or across `netclaw.json`,
  `secrets.json`, and `NETCLAW_*` variables. The daemon stops at startup and names the
  keys. An empty key (`[]`, `{}`, `""`, `null`) does not count.
- A version 2 section cannot set `DefaultChannelId` or `DefaultChannelName`. Put the
  channel ID in `Channels`.
- A version 2 entry with an unknown key, a missing `Audience`, or a channel ID that
  differs from another only in letter case stops the daemon.
- When you edit a section, keep the shape that it already uses.
- The `netclaw config` channel editor reads and writes only version 1. While any
  chat channel section uses version 2, the editor is read-only and saves nothing. Edit
  `netclaw.json` directly.
- `netclaw doctor` runs the same shape rules over all layers (check name
  `Channel Config Shape`). The daemon also refuses a config reload that breaks them.

## Diagnostics, Kill Switches & Self-Maintenance

A `netclaw chat -p` run waits for open child runs. It ends on the first completed turn that reports none.
While it waits, stdout shows `[subagent:waiting] <n> open: <run ids>`, and the session log has `WAITING_FOR_CHILDREN`.
The child result arrives as a notice turn. The child text reaches stdout only when the model reads `result.md` with `file_read`. A background shell job does not hold the run.
With `--json`, stdout holds one envelope. `response` is the text of the last turn, and `turnResponses` holds each turn.
A signal, a failed turn, or a stopped session ends the run with exit 1.
Stderr then has `[headless:open-runs] session=<id> runs=<ids>`. Resume with `netclaw chat --resume <id>`.
A failed `netclaw chat -p` run exits 1. It prints `[turn:failed] category=<model|infra> kind=<Kind>` on stderr.
The session log has a `TURN_FAILED: category=... kind=...` record before `TURN_COMPLETED`.
With `--json`, the stdout envelope has `errorCategory` and `errorKind`.
Only `kind=ModelBehavior` is `model`: the model broke a rule that Netclaw enforces.
Every other kind is `infra`, including `ProviderFailure`, `Timeout`, `ToolFailure`, and `Unknown`.
The CLI adds `ChannelFailure` (the daemon was unreachable or refused the prompt) and `Cancelled` (SIGINT or SIGTERM). Both are `infra`.
A turn that completes prints no token, even after a recovered error.
A `timeout` kill exits 124. Stderr usually also has `kind=Cancelled`, so read the exit code first.
In the session log, use the last `TURN_FAILED` record before the final `TURN_COMPLETED`, and only when the exit code is 1.
Headless `COMPACTION` records expose `summarized` and `tool_results_cleared` phase evidence.
A true summary flag does not prove that the summary retains every task requirement.
Older daemon or CLI versions can omit these flags from the transport and report false.
Check the actor log before you conclude that an older run skipped a phase.

A request to the loopback daemon can fail with HTTP 401 while the client is on the same host.
The daemon trusts a loopback request only when its `Host` header is `localhost` or a loopback IP literal, with any port.
A loopback IP literal is an address of `127.0.0.0/8` in dotted-quad text, such as `127.0.0.1` or `127.0.0.2`, or `[::1]`.
The daemon refuses `localhost.`, short or decimal IP spellings such as `127.1` or `2130706433`, and `0.0.0.0`.
If the request has an `Origin` header, the value must be `http://` plus the `Host`.
A client that uses another host name for the daemon, such as an `/etc/hosts` alias, gets 401.
A web page on another origin also gets 401, also a local web app on another port such as `http://localhost:3000`.
When a protected route denies such a request, `daemon.log` has a warning, `Refused loopback request`, with the `Host` and `Origin` values.
Fix: call the daemon as `http://127.0.0.1:<port>` or `http://localhost:<port>`, or pair the client and send a device token.
A device token request is not checked for `Host` or `Origin`.

The systemd service reads `<home>/config/daemon.env`. It also holds operator lines, for example
`NETCLAW_HOME=...`.

Caution: the file holds plain text. If a line holds a credential, run `chmod 600` on `daemon.env`.
`netclaw daemon uninstall` deletes `daemon.env`, including the operator lines. To refresh the unit
and keep the lines, run `netclaw daemon install` again.

`netclaw daemon install` and `netclaw doctor --fix` replace the `PATH` line and remove a duplicate
`PATH` line. They keep every other line, and they do not open the file mode more than it was.

The install scripts (`install.sh` and `install.ps1`) read `NETCLAW_HOME` for the config directory.
`install.sh` uses `<home>/bin` and `<home>/env` for a fresh install. When `INSTALL_DIR` is not set, it
upgrades an install that sits in `<home>/bin`. Else, if `~/.netclaw/bin` holds `netclaw` or
`netclawd`, it upgrades there, keeps the env script at `~/.netclaw/env`, and prints that directory.
`CONFIG_DIR` and `NETCLAW_CONFIG_DIR` no longer work.

When something is broken, start with `netclaw status`, then `netclaw doctor`. Feature
kill switches and self-update/health are covered in the reference. Memory embeddings
can be backfilled with `netclaw memory backfill-embeddings [--force]` (a no-op while
`Memory.Embeddings.Enabled` is false); doctor checks
memory embedding availability. Full guidance:
`skill_read_resource('netclaw-operations', 'references/diagnostics.md')`.

## Identity

Your identity is defined by layered files loaded into the session prompt:

| Layer | Source | Audience |
|-------|--------|----------|
| SOUL.md | `~/.netclaw/identity/SOUL.md` (filesystem) | All |
| AGENTS.md | Embedded in the Netclaw binary (audience-specific) | Team/Personal get full version; Public gets stripped version |
| TOOLING.md | `~/.netclaw/identity/TOOLING.md` (filesystem) | Team/Personal only |
| Project instructions | `.netclaw/AGENTS.md` etc. in project directory | Team/Personal only |

**AGENTS.md is binary-owned.** The full AGENTS (Team/Personal) contains operating
rules, autonomy guidance, grounding, search policy, scheduling, background shell,
subagent delegation, skill reference, identity file paths, and memory triage. The
Public AGENTS contains only basic operating rules, autonomy, grounding, and media
attachment guidance.

SOUL.md and TOOLING.md remain editable on disk:
- To edit: read the file first with `file_read`, then write with `file_write`.
- Detail subdirectories: `identity/soul/`, `identity/tooling/`.

**Identity vs memory — what goes where:**

- **Identity files define the agent**: persona, tone, communication style, operating
  rules, and the foundational user grounding set at init (the user's name, timezone).
  Edit these only to change *how the agent itself operates*.
- **Durable facts and preferences about the user** learned or stated over time
  (favorite things, family, history, working preferences) → **memory**
  (`store_memory`); they are recalled when relevant. A user asking you to "remember"
  a preference is a memory write, **not** a SOUL.md edit.

When unsure: does it change who the agent *is* or how it operates? → identity file.
Is it a fact about the user to recall later? → memory.

## Device Pairing

Pair remote devices and manage their access via the pairing flow. Full steps:
`skill_read_resource('netclaw-operations', 'references/devices.md')`.

## Demo AppHost

To demo or kick the tires on Netclaw end-to-end locally:
`skill_read_resource('netclaw-operations', 'references/demo-apphost.md')`.

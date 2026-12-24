# Mattermost Channel Integration

This runbook describes how to configure and operate the Netclaw Mattermost
channel.

## Overview

The Mattermost channel provides Slack/Discord-parity behavior with default-deny
ACL controls, against a self-hosted Mattermost server.

- Session identity: `{channelId}/{rootPostId}`
- Transport: Mattermost WebSocket for events, REST for replies/outbound
- Inbound handling: ACL-gated before session dispatch
- Thread history: root-only bot-message backfill with one-shot hydration
- Approvals: interactive buttons (when a callback URL is configured) with a
  deterministic text-reply fallback for parent prompts. A child (subagent)
  consent prompt has buttons only. Without a callback URL, Mattermost refuses
  every child consent request, and the call does not run.
- Reminder support: `current_session`, and `channel` delivery to both channels
  and direct messages

## Prerequisites

- A self-hosted Mattermost server reachable from the Netclaw daemon
- A Mattermost bot account and access token
- 26-character Mattermost IDs for channels and/or users you plan to allow

## Configuration

Put non-secret behavior in `~/.netclaw/config/netclaw.json`:

```json
{
  "Mattermost": {
    "Enabled": true,
    "ServerUrl": "https://mm.example.com",
    "CallbackUrl": "https://netclaw.example.com/api/mattermost/actions",
    "AllowDirectMessages": false,
    "MentionOnly": true,
    "MentionRequiredInDm": false,
    "AllowedChannelIds": ["abcdefghijklmnopqrstuvwxyz"],
    "AllowedUserIds": ["zyxwvutsrqponmlkjihgfedcba"],
    "ChannelAudiences": {
      "dm": "team",
      "abcdefghijklmnopqrstuvwxyz": "team"
    }
  }
}
```

Put secrets in `~/.netclaw/config/secrets.json`:

```json
{
  "Mattermost": {
    "BotToken": "your-mattermost-bot-token"
  }
}
```

Supported Mattermost settings:

- `Enabled` - toggles Mattermost channel startup
- `ServerUrl` - base URL of the Mattermost server
- `BotToken` - bot access token (secret)
- `CallbackUrl` - URL Mattermost can reach for interactive button callbacks.
  When set, approvals render as interactive buttons; when unset, approvals use
  the text-reply fallback and no inbound HTTP endpoint is exposed.
- `DefaultChannelId` - an extra allowed channel ID, beside `AllowedChannelIds`. You do not need it for a channel that `AllowedChannelIds` lists. The setup wizard and the channel editor do not write it. When the editor saves an enabled channel, it moves an existing value to `AllowedChannelIds`
- `AllowDirectMessages` - defaults to `false` (secure by default)
- `MentionOnly` - when `true` (default), the bot only responds to messages that
  mention it in non-DM channels
- `MentionRequiredInDm` - when `true`, a mention is required even in DMs;
  defaults to `false`
- `MentionRequiredInThreadByChannel` - per-channel map (channel ID → bool); when
  `true` for a channel, thread replies there require a mention even in an active
  session, and a mention re-reads the messages held since the last reply; unset
  channels default to `false` (follow-ups in an active thread are routed without a
  mention)
- `AllowedChannelIds` - allow-list for non-DM channel traffic
- `AllowedUserIds` - optional user allow-list (empty means no user filter)
- `ChannelAudiences` - optional audience override map; keys are channel IDs or
  `dm`, values are `personal`, `team`, or `public`

## ACL policy model

Mattermost ACL evaluation is fail-closed, identical in shape to Slack:

- Missing sender ID is denied.
- DMs are denied unless `AllowDirectMessages = true`.
- Non-DM traffic is denied unless the channel is in `AllowedChannelIds` or
  matches `DefaultChannelId`.
- If `AllowedUserIds` is non-empty, the sender must be listed.
- Audience resolves from `ChannelAudiences[channelId]`, then
  `ChannelAudiences["dm"]`, then the allow-list fallback.

## Interactive approvals

Mattermost delivers interactive button clicks over an inbound HTTP POST, unlike
Slack Socket Mode or the Discord gateway. When `CallbackUrl` is configured the
daemon exposes `/api/mattermost/actions`:

- The user's client sends the click to Mattermost. The Mattermost server sends
  the callback to Netclaw; the client does not need access to `CallbackUrl`.
- Button action IDs contain only ASCII letters and digits. Mattermost 11.7.7
  rejects other characters before it calls Netclaw. Approval option keys stay in the
  token store and do not become action IDs.
- Button callbacks carry opaque one-time action tokens. Tokens are consumed once,
  expire automatically, and buttons minted by a previous daemon process are
  rejected after a restart.
- Every callback is token-validated, ACL-checked, and bound to the original
  Mattermost channel/post before any approval state changes; the endpoint never
  creates a new session.
- When `CallbackUrl` is not configured the endpoint is not registered and
  parent approvals fall back to deterministic A/B/C/D text replies. Child
  (subagent) consent requests need buttons, so Netclaw refuses each of them,
  and the call does not run.

## Reminder targeting

`set_reminder` supports Mattermost in two delivery patterns:

- `delivery_kind = "current_session"` for in-thread replies
- `delivery_kind = "channel"` with `delivery_transport = "mattermost"`

Mattermost reminder target resolution requires an explicit prefix, because
Mattermost user IDs and channel IDs are both 26-character alphanumeric strings
and cannot be told apart:

- `@<userId>` - delivers to that user's direct message
- `channel:<channelId>` - delivers to that channel

A bare ID with no prefix is rejected with a disambiguation error. Direct-message
delivery is supported (it is not on Discord) because a Mattermost DM is an
addressable channel.

Reminder channel delivery maps to the generic `send_channel_message` tool with
`channel_key = "mattermost"` and a resolved destination object.

## Runtime behavior and troubleshooting

- If Mattermost is disabled, the daemon starts normally and Mattermost stays
  inactive.
- A missing/invalid `BotToken` or `ServerUrl`, or any connection failure, is
  contained: the Mattermost channel degrades on its own and the daemon plus all
  other channels keep running. `netclaw status` shows the channel as
  `disconnected` with a reason.
- A fatal failure (bad token, unreachable server) stays offline until the
  configuration is fixed and the daemon is restarted; a transient network
  failure retries automatically on a bounded backoff.
- WebSocket lifecycle is actor-owned. Inbound Mattermost messages are dropped
  while the gateway is not ready, unexpected disconnects mark channel health as
  disconnected, and the channel runs a clean stop/start reconnect cycle before
  accepting ingress again.
- SDK event handlers are subscribed for the lifecycle actor lifetime, not on
  each reconnect attempt, so reconnect cycles do not duplicate message handlers.
- Netclaw sends a native typing pulse to the thread while a session processes
  an accepted message. The pulse repeats every three seconds. It stops when the
  session becomes idle, when the session pipeline resets, or when the thread
  binding stops. One processing phase sends pulses for ten minutes at most, so
  a lost idle signal cannot leave a thread in the typing state. A pulse that fails is logged as a warning and does not affect
  the turn.

Common failure patterns:

- `Mattermost is enabled but Mattermost:ServerUrl is not configured.`
  - Add `Mattermost.ServerUrl` to `netclaw.json`.
- `Mattermost is enabled but no bot token is configured.`
  - Add `Mattermost.BotToken` to `secrets.json`.
- `Mattermost rejected the bot token (HTTP 401).`
  - Re-issue the bot token and update `secrets.json`.

## Integration tests (opt-in)

The `Netclaw.Channels.Mattermost.IntegrationTests` project boots a real
`mattermost/mattermost-preview` container via Testcontainers. By design it is
excluded from the required 3-OS matrix — a developer or the `mattermost_integration` lane opts in with:

```bash
NETCLAW_RUN_MATTERMOST_INTEGRATION_TESTS=1 \
  dotnet test src/Netclaw.Channels.Mattermost.IntegrationTests
```

Without the env var, every test in the collection self-skips. Docker must be
reachable when the env var is set; otherwise the suite still degrades to
skipped rather than failed.

The `mattermost_integration` workflow sets the env var on `ubuntu-latest`. It
runs nightly and on a pull request that changes the Mattermost channel,
`Netclaw.Channels`, reminders, sessions, the session protocol, or a dependency pin
(`Directory.Packages.props`, `global.json`). That job fails if a test is skipped.

## Security notes

- Treat Mattermost bot tokens as secrets. If a token appears in logs, chat,
  shell history, or commits, rotate it immediately and update `secrets.json`.
- `/api/mattermost/actions` is the first channel-owned inbound HTTP endpoint in
  Netclaw. It is only registered when the channel is enabled with a
  `CallbackUrl`, is one-time-token-validated and ACL-checked, fails closed on
  invalid, expired, or replayed tokens, and routes only into existing sessions.
  If you do not need interactive approval buttons, leave `CallbackUrl` unset to
  keep the inbound HTTP surface closed. Without it, Mattermost refuses every
  child consent request.
- **Always populate `AllowedUserIds`** on a production Mattermost configuration.
  An empty allow-list means the daemon accepts inbound events and callback
  clicks from *any* Mattermost user the bot can see — the action-token check
  still rejects forged clicks, but any user who can legitimately click a button
  posted in a shared channel could approve or deny on behalf of others. The
  `netclaw init` wizard prompts for this; manual configurations should set
  it explicitly.
- **Action-token store is in-memory only.** Buttons posted before a Netclaw
  restart will return "no longer valid" when clicked after the daemon comes
  back up — the underlying request stays pending on the session actor, but
  the user has to ask the agent to re-issue the approval prompt. The
  callback endpoint must be reached via TLS terminating at the daemon (or on
  a trusted internal network) — `payload.UserId` is trusted as the
  clicker's identity, so a network attacker between Mattermost and Netclaw
  who can rewrite headers in plaintext could substitute another user's ID.
- The callback store enforces a hard cap of 10,000 outstanding tokens with
  FIFO eviction of the oldest unconsumed entries. This defends against
  memory pressure from minted-but-never-clicked buttons; under normal
  operation the cap is never reached.

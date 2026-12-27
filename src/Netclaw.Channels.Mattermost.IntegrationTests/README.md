# Mattermost local integration tests

The suite starts a fresh Docker server on a random local port.
It seeds test accounts and deletes the container after the tests.
It uses no live Mattermost credentials or server.

Run the suite:

```bash
NETCLAW_RUN_MATTERMOST_INTEGRATION_TESTS=1 dotnet test src/Netclaw.Channels.Mattermost.IntegrationTests/Netclaw.Channels.Mattermost.IntegrationTests.csproj
```

Run only the reminder cases:

```bash
NETCLAW_RUN_MATTERMOST_INTEGRATION_TESTS=1 dotnet test src/Netclaw.Channels.Mattermost.IntegrationTests/Netclaw.Channels.Mattermost.IntegrationTests.csproj --filter FullyQualifiedName~MattermostReminderIntegrationTests
```

The reminder cases cover issue [#1284](https://github.com/netclaw-dev/netclaw/issues/1284):

- `set_reminder` accepts Mattermost `current_session` delivery.
- The persisted definition retains the session ID, channel type, audience, and boundary.
- The execution reaches the real gateway, conversation actor, and session binding.
- A successful post reaches the original channel and thread as the bot account.
- An existing session uses one pipeline instance.
- A cold route creates the pipeline for the original session ID.
- The reminder run ends when the session admits the fire. The history row records admission.
- A rejected HTTP post leaves the admission row as it was, gives no reply, and sends `DeliveryFailed` with `TransportFailure` to the session.
- A Team session cannot save a Personal reminder.

The cases use a deterministic model substitute through `ISessionPipeline`.
They use the real reminder manager, definition store, delivery observer, driver, and Mattermost HTTP API.
They inject a scheduler envelope after creation, so the tests need no wall-clock wait.
The manager removes a successful one-shot reminder and its history through its existing cleanup path.

The typing case covers issue [#2347](https://github.com/netclaw-dev/netclaw/issues/2347):

- A session binding that reports an active session sends native typing pulses.
- A separate user receives the `typing` events on a raw WebSocket.
- Each event has the bot user ID, the channel ID, and the thread root post ID.
- The second event proves the repeat pulse from the binding timer.

Run only the typing case:

```bash
NETCLAW_RUN_MATTERMOST_INTEGRATION_TESTS=1 dotnet test src/Netclaw.Channels.Mattermost.IntegrationTests/Netclaw.Channels.Mattermost.IntegrationTests.csproj --filter FullyQualifiedName~MattermostTypingIntegrationTests
```

The approval click case covers the buttons of a child prompt:

- The server keeps one action for each option, also with the longest call ID.
- The test user clicks through `POST /api/v4/posts/{id}/actions/{actionId}` with a session token.
- The server calls the real callback endpoint of the daemon, which runs in the test process.
- The session side receives the full call ID and the option key.

The container reaches the test process through `host.docker.internal`. A host firewall can block that connection.

The fixture uses `mattermost/mattermost-preview:latest`.
The local proof on 2026-10-05 used Mattermost Server 11.11.1.
Its image digest was `sha256:90319a856c49f0aef1000ab473ad76be3a8a97bef196424764638ee132eb61bc`.

The `mattermost_integration` workflow runs this suite on `ubuntu-latest`. It runs nightly and on a pull request that touches the Mattermost channel, `Netclaw.Channels`, reminders, sessions, the session protocol, `Directory.Packages.props`, or `global.json`. It fails when any test is skipped.

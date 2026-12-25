## 1. Session

- [x] 1.1 Add the stop request, grant, and withdrawal with one shared parent helper. Verify order, sender, and withdrawal with `StoppableChildrenTests`.
- [x] 1.2 Make an idle session ask the session manager before it commits to stop. Verify the message windows and the late join with `SessionStopMessageTests`.

## 2. Channels

- [x] 2.1 Make the bindings, conversation actors, and gateways use the same steps. Verify Slack and Discord with `ChannelStopHandshakeTests`.
- [x] 2.2 Keep a binding for a missing reply, and stop it with the next session. Verify user input, reminder, and approval answer with `ChannelStopHandshakeTests`.
- [x] 2.3 Join the session before an approval answer. Verify the order with `ChannelStopHandshakeTests`.
- [x] 2.4 Answer a held message with the restart notice when the daemon restarts. Verify with `ChannelStopHandshakeTests`.
- [x] 2.5 Report the session that follows as active. Verify with `SessionBindingDeactivationIntegrationTests`.
- [x] 2.6 Verify the full path from gateway to posted reply with `SessionBindingDeactivationIntegrationTests`.
- [x] 2.7 Refuse an approval answer during a restart when no live session waits for it. Verify with `ChannelStopHandshakeTests`.

## 3. Validation

- [x] 3.1 Remove each part of the fix in turn and verify that at least one test fails.
- [x] 3.2 Run the Actors, Daemon, and Mattermost test projects, the related mutation gates, Slopwatch, and the header check.
- [ ] 3.3 Sync the two delta specs to the main specs when the change is archived.

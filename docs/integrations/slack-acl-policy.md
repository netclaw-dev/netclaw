# Slack ACL Policy

Slack ACL policy controls where Netclaw is allowed to engage and who can invoke it.

## Defaults

- Channel conversations require `@mention` to start a thread.
- Once a thread is started, follow-up thread replies are accepted without mention
  (unless `MentionRequiredInThreadByChannel` marks that channel `true`).
- Direct messages are denied by default.
- No channels are allowed by default (`AllowedChannelIds` is empty).

## Policy settings

Configure in `~/.netclaw/config/netclaw.json`:

```json
{
  "Slack": {
    "MentionOnly": true,
    "AllowDirectMessages": false,
    "AllowedChannelIds": ["C0AGM484P0Q"],
    "AllowedUserIds": ["U12345678", "U87654321"]
  }
}
```

- `MentionOnly`: requires mention to start non-DM sessions.
- `MentionRequiredInThreadByChannel`: per-channel map (channel ID → bool) that
  requires a mention for thread replies in that channel even when the thread already
  has an active session. Unset channels default to `false`.
- `AllowDirectMessages`: enables DM conversations without mention.
- `AllowedChannelIds`: required allow-list of channels for non-DM traffic.
- `AllowedUserIds`: optional allow-list of Slack users. It applies to messages and to
  clicks on approval buttons. Netclaw ignores a click from a user who is not in the list.
  An empty list lets any user in a shared channel answer a prompt that automation raised.

If `AllowedChannelIds` is omitted, it defaults to `[]` and channel traffic is denied.

## Actor enforcement model

Slack policy is enforced by Slack channel actors:

- `SlackGatewayActor`: global event ingress and de-duplication
- `SlackConversationActor`: room/DM ACL, mention/thread policy, and the user check for approval clicks
- `SlackThreadBindingActor`: thread-to-session binding (`{channelId}/{threadTs}`)

This keeps Slack-specific policy state inside actor boundaries rather than
in process-local adapter dictionaries.

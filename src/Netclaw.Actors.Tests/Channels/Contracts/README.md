# Channel Contract Tests

This directory contains abstract test base classes that define the behavioral specification for Netclaw channel adapters. Each base class asserts security-critical behavior once; channel implementations prove they satisfy the contracts by providing factory methods.

## Why contracts?

Slack, Discord, and Mattermost share the session lifecycle and admission owner. Their transport operations, ACLs, and route policies retain provider contracts. Common lifecycle facts execute once through the Mattermost fixture. Provider boundary facts still execute for each relevant adapter.

## Test inventory

| Base class | Tests | Requires TestKit | What it covers |
|---|---|---|---|
| `PromptClassificationTests` | 10 | No | `PromptClassifier.ClassifyAsync` (shared code, no abstract base) |
| `AclPolicyContractTests` | 16 | No | ACL allow/deny, audience resolution, principal classification, provenance |
| `GatewayRoutingContractTests` | 3 | Yes | Message routing, duplicate event filtering, ACL enforcement at gateway |
| `RoutingPolicyContractTests` | 11 | No | Inbound routing policy: mention gating, thread continuation/rehydration, DM matrix, empty content |
| `SessionBindingContractTests` | Use test discovery | Yes | Live admission, approvals, cursor recovery, output, and provider boundaries |
| `ChannelHealthContractTests` | 3 | Yes | `IChannel.GetHealthAsync`: healthy when connected+ready, disconnected with a reason, degraded when disabled |
| `SnapshotChannelHealthContractTests` | +2 | Yes | Snapshot transports only (Discord, Mattermost): degraded when connected-but-not-ready, health detail propagated from the transport snapshot. Slack's socket-mode transport is binary and implements only the base health contract |
| `ChannelShutdownContractTests` | 1 | No | `IChannel.StopAsync` must not propagate a failing transport disconnect — shutdown teardown races (dead actor system on SIGTERM) are expected, and a throw becomes a false `daemon-main` crash. Fixtures wire a timing-out fake transport and assert `StopAsync` completes |
| `GatewayLifecycleContractTests` | 9 | Yes | Discord and Mattermost share these tests. They cover ingress admission, reconnect, transport subscriptions, readiness, backoff, explicit disconnect, and timer cancellation. `Akka.TestKit.TestScheduler` drives retry and timeout timers with virtual time. Slack has no lifecycle actor. |

Use test discovery for current case counts. The session suites combine common lifecycle proof with real provider boundary cases.

Run `rg -c '^    \[Fact\]' src/Netclaw.Actors.Tests/Channels/Contracts/GatewayLifecycleContractTests.cs` to count the shared lifecycle cases.

## Adding a new channel

You need four implementation classes, each providing factory methods that map channel-neutral inputs to your channel's types.

### 1. ACL contract: `{Channel}AclContractTests`

Subclass `AclPolicyContractTests`. No TestKit needed — ACL policies are static methods.

```csharp
public sealed class ExampleAclContractTests : AclPolicyContractTests
{
    protected override string ExpectedSourceKind => "example";

    protected override IAclDecision EvaluateDm(string userId, ChannelOptionsBuilder options)
        => EvaluateMessage("dm-channel", userId, isDm: true, options);

    protected override IAclDecision EvaluateChannel(
        string channelId, string userId, ChannelOptionsBuilder options)
        => EvaluateMessage(channelId, userId, isDm: false, options);

    protected override IAclDecision EvaluateMessage(
        string channelId, string userId, bool isDm, ChannelOptionsBuilder options)
    {
        // 1. Map ChannelOptionsBuilder → your channel's options type
        // 2. Construct your channel's inbound message type
        // 3. Call your AclPolicy.EvaluateInbound(message, options, defaultChannelId)
        // 4. Return the IAclDecision
    }
}
```

Your `*AclDecision` type must implement `IAclDecision` (defined in `Netclaw.Channels`).

### 2. Gateway contract: `{Channel}GatewayContractTests`

Subclass `GatewayRoutingContractTests`. Requires Akka.Hosting.TestKit.

```csharp
public sealed class ExampleGatewayContractTests(ITestOutputHelper output)
    : GatewayRoutingContractTests(output)
{
    protected override IActorRef CreateGateway(ChannelOptionsBuilder options)
    {
        // Construct your gateway actor with a ForwardActor as the session sink.
        // Use TestActor as the forward target so the base class can assert on routed messages.
    }

    protected override object CreateAllowedMessage(
        string channelId, string threadId, string userId, string text, string eventId)
    {
        // Construct a message that will pass ACL (channel in allowlist, valid user)
    }

    protected override object CreateDeniedMessage(
        string channelId, string userId, string eventId)
    {
        // Construct a message that will fail ACL (channel not in allowlist)
    }
}
```

### 3. Routing policy contract: `{Channel}RoutingPolicyContractTests`

Subclass `RoutingPolicyContractTests`. No TestKit needed — routing policies are static methods.

```csharp
public sealed class ExampleRoutingPolicyContractTests : RoutingPolicyContractTests
{
    protected override RoutingVerdict Evaluate(
        bool mentionOnly, bool allowDm, bool mentionRequiredInDm,
        bool isDm, bool containsMention, bool threadExists, bool isThreadReply, string text)
    {
        // 1. Construct a plain text-only inbound message for your channel
        //    (no attachments, no platform-specific subtypes), mapping
        //    isThreadReply onto however your platform marks thread replies.
        // 2. Call your ExampleRoutingPolicy.Evaluate(...)
        // 3. Map your decision case/ignore reason onto RoutingVerdict.
        //    Throw on channel-specific ignore reasons — they belong in
        //    standalone tests, not the contract.
    }
}
```

### 4. Session binding contract: `{Channel}SessionBindingContractTests`

Subclass `SessionBindingContractTests` and implement its required factories. The fixture has no capability flags that turn assertions into no-ops.

The production `ChannelSessionBindingActor` owns the common state. The Mattermost fixture executes these shared facts once:

| Shared rule | Retained test methods |
|---|---|
| Initialization and stash | `Init_failure_stops_actor`, `Stashes_messages_during_init` |
| Hydration lifecycle | `Thread_history_fetched_at_most_once_per_actor_lifetime`, `Inbounds_arriving_during_hydration_are_stashed_and_unstash_after`, `Image_in_history_flows_through_at_most_once_across_multiple_inbounds` |
| Turn completion | `Empty_turn_posts_fallback`, `Quiet_end_with_no_text_posts_no_fallback`, `Empty_turn_after_a_quiet_end_still_posts_fallback`, `Delivered_turn_no_fallback` |
| Trusted admission | `Trusted_turn_checks_session_and_ingress_then_preserves_authority_and_ack_target` |

The two synchronous approval reply facts now reside in the Mattermost fixture. Slack and Discord no longer execute empty versions of those facts.
The shared scan theory replaces separate rejection and safe-input cases. It proves rejection, recovery, the accepted queue input, and its reply.
The old file-survival fact observed only an earlier text post. Actual provider upload tests prove file delivery. `TextOutput_posted` retains the earlier text assertion.

Keep provider cursor order, journal replay, principal metadata, prompt identity, file, failure, and activity contracts.
Keep the new mention test that checks history during a turn and after cursor completion.
The fallback and Slack mention tests wait for output or journal barriers. A text post alone does not prove turn completion.

Provider entrypoints own admission order. The common actor owns lifecycle and engine state.
The gate theory proves scan, text approval, and attachment order with positive controls.
The cursor-replay and stale-event tests wait for a later admitted sentinel before they inspect the complete captured sequence.
The initialization test gates pipeline creation. The hydration test requires backfill before live input.
The required Slack history test checks its exact diagnostic and a valid input through the initialized actor.
The injected-clock test advances time only after the detector receives its cancellation token.
Restart tests confirm actor termination through DeathWatch before they create a replacement.
A mailbox reply does not replace the cursor journal acknowledgement.

The output tests first send a current envelope and an identity request through the same probe.
They require the post after the identity reply, before any lifecycle change.
The later assertions still exercise real stream callbacks.
The controlled drain test releases old stream output during the real handle drain.
It drives the existing private lifecycle message through one test helper.
It proves reset, drain, output rejection, and replacement behavior; it does not prove an external queue-failure trigger.
The two identity rows also check failed replacement and an actual actor restart.
They use a current output barrier before they accept negative transport assertions.
The shared Discord reply fake returns synchronized snapshots of actor-written collections.

#### Approval click path

`Each_button_of_a_child_prompt_answers_that_prompt` guards the payload of an approval button. The case does these steps
for each system sender:

1. The real channel posts a child prompt that has the longest call ID and all option keys.
2. The case takes the exact payload of each button from the reply client.
3. The case sends that payload through the real decode code of the channel as a click by a permitted person.
4. The session side must receive the full call ID and the option key of that button.

`OpenApprovalClickPathAsync` is abstract, so a new channel does not compile without a click path.
Return an `ApprovalClickPath` for your channel. Start the real channel, and replace only the connection to the platform.
State the platform limits in `AssertPlatformLimits`.

| Channel | The click enters at | The fake part |
|---|---|---|
| Slack | `SlackApprovalHandler.Handle` | The Socket Mode envelope and its JSON |
| Discord | `IDiscordGatewayTransport.ButtonExecuted` | The socket, the conversion of the SDK object, and the REST call of the defer |
| Mattermost | HTTP POST to `/api/mattermost/actions` | The server. `MattermostApprovalClickIntegrationTests` uses a real server |

`SystemSenders` finds each production constant with the name `SystemSenderId` by reflection.
It lists the other system senders by hand. Add a new sender there when production code writes it as a literal.

```csharp
public sealed class ExampleSessionBindingContractTests(ITestOutputHelper output)
    : SessionBindingContractTests(output)
{
    private RecordingExampleReplyClient _replyClient = new();

    // Required: create the binding actor with test dependencies
    protected override IActorRef CreateBindingActor(
        SessionId sessionId,
        RecordingSessionPipeline pipeline,
        ConfigurablePromptInjectionDetector detector)
    {
        // Reset reply client (preserve ThrowOnPost if set)
        // Construct your channel's dependencies record
        // Return Sys.ActorOf(YourBindingActor.CreateProps(...))
    }

    // Required: construct a channel-specific inbound message
    protected override object CreateInboundMessage(string text, string senderId) { }

    // Required: construct a channel-specific approval response
    protected override object CreateApprovalResponse(
        string callId, string selectedKey, string senderId) { }

    // Required: read posted texts from your recording reply client
    protected override IReadOnlyList<string> GetPostedTexts()
        => _replyClient.Posts.Select(p => p.Text).ToList();

    protected override void ClearPostedTexts() => _replyClient.Clear();

    protected override void SetReplyClientThrows(Exception ex)
        => _replyClient.ThrowOnPost = ex;

    protected override void ClearReplyClientThrows()
        => _replyClient.ThrowOnPost = null;

    protected override ChannelType ExpectedChannelType => ChannelType.Example;

    // Required: start the real channel for the approval click case
    protected override Task<ApprovalClickPath> OpenApprovalClickPathAsync(
        ISessionPipeline pipeline, CancellationToken ct)
        => ExampleApprovalClickPath.OpenAsync(Sys, pipeline, ct);
}
```

### 5. Health contract: `{Channel}ChannelHealthContractTests`

Subclass `ChannelHealthContractTests` (or `SnapshotChannelHealthContractTests` if your transport exposes a connected/ready snapshot with a health detail, like Discord and Mattermost). Requires Akka.Hosting.TestKit.

```csharp
public sealed class ExampleChannelHealthContractTests(ITestOutputHelper output)
    : SnapshotChannelHealthContractTests(output)
{
    protected override IChannel CreateChannel(bool enabled)
    {
        // Construct your channel wired to a controllable fake transport client.
    }

    protected override Task SetTransportStateAsync(bool connected, bool ready, string? healthDetail)
    {
        // Drive the fake transport into the given state. If your transport can
        // only connect through the channel's own connect path (like Slack),
        // run channel.StartAsync here and throw NotSupportedException for
        // states your transport cannot represent.
    }
}
```

If your binding actor uses persistence (like Slack's `ReceivePersistentActor`), override `ConfigureAkka` to add in-memory journal and snapshot store:

```csharp
protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
{
    builder.WithInMemoryJournal().WithInMemorySnapshotStore();
}
```

Use `Interlocked.Increment` for unique actor names when persistence requires unique `PersistenceId` values.

### 6. Gateway lifecycle contract: `{Channel}GatewayLifecycleContractTests`

Only for channels with a gateway lifecycle actor (a WebSocket transport the
channel manages itself — Discord and Mattermost today; Slack's socket-mode
client manages its own connection and is excluded). Subclass
`GatewayLifecycleContractTests`. Requires Akka.Hosting.TestKit.

The base runs on `Akka.TestKit.TestScheduler` (virtual time): retry timers and
ready timeouts never fire on their own — tests drive them with
`AdvanceScheduler(offset)`. Your fixture provides:

- `CreateLifecycleActor()` — wire your lifecycle actor to a fresh fake
  transport and recording event sink, stored on the fixture
- `GetSnapshotAsync` / `ConnectAsync` / `DisconnectAsync` — drive the actor's
  ask protocol and normalize your snapshot type to `LifecycleSnapshotView`
- `RaiseRuntimeDisconnectAsync` — raise a transport drop and drive the actor
  to the clean-reconnect decision (advance virtual time past your ready
  timeout if your channel defers it, like Discord's 30s READY wait)
- `RaiseSpuriousReadySignalAsync` / `RaiseIngressEventAsync` — fire transport
  events outside a clean startup cycle
- Subscriber-count assertions plus `DeferTransportStop`/`ReleaseTransportStop`
  on the fake transport (a deferrable `StopAsync` lets the contract observe
  the not-ready-while-still-connected teardown window)

Lifecycle behaviors unique to your platform stay as extra `[Fact]`s on the
fixture — e.g. Discord's spurious-Connected-while-Ready clean reconnect, and
Mattermost's ingress-forwarded-exactly-once-after-reconnect check.

`IDiscordGatewayTransport` raises plain records (`DiscordReceivedMessage` and
`DiscordButtonClick`). A test creates them with `new`. Do not create a
Discord.Net socket entity by reflection.

## Shared test helpers

All helpers live in `../TestHelpers/`:

| Helper | Purpose |
|---|---|
| `RecordingSessionPipeline` | Captures `SendFeedbackAsync` calls; produces scripted `SessionOutput` from a pre-configured list |
| `ConfigurablePromptInjectionDetector` | Returns a fixed `PromptInjectionResult` or throws a configured exception |
| `FailingSessionPipeline` | Throws on `CreateAsync` to test init failure handling |
| `ForwardActor` | Forwards all messages to a `TestProbe` for assertion |
| `ChannelOptionsBuilder` | Channel-neutral options record that each contract maps to channel-specific options |
| `RecordingDiscordReplyClient` | Records Discord reply posts; supports `ThrowOnPost` for failure simulation |
| `RecordingSlackReplyClient` | Records Slack reply posts; supports `ThrowOnPost` for failure simulation |
| `SystemSenders` | Gives the sender ID of each turn that Netclaw starts itself |

For your new channel, you'll need a `Recording{Channel}ReplyClient` that implements your channel's reply client interface with the same pattern: thread-safe post recording, `ThrowOnPost`, and `Clear()`.

## Channel-specific tests

Contract tests cover shared behavioral requirements. You should still add channel-specific tests in `../` (outside this directory) for behavior unique to your channel:

- Bot message filtering (Discord-specific)
- Interaction component routing (Discord-specific)
- Thread history backfill (Slack-specific)
- file_share subtype / hidden message / BlockAction handling (Slack-specific)
- Attachment processing (Slack-specific)

The rule of thumb: if the behavior exists in your channel but not others, test it separately. If the behavior should be identical across channels, it belongs in a contract.

## Running contract tests

```bash
# All contract tests
dotnet test src/Netclaw.Actors.Tests/ --filter "FullyQualifiedName~Contracts"

# Single channel's contracts
dotnet test src/Netclaw.Actors.Tests/ --filter "FullyQualifiedName~Discord" --filter "FullyQualifiedName~Contracts"

# Full regression suite (includes contracts + channel-specific)
dotnet test
```

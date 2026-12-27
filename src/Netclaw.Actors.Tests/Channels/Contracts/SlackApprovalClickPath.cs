// -----------------------------------------------------------------------
// <copyright file="SlackApprovalClickPath.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Actor;
using Microsoft.Extensions.Logging.Abstractions;
using Netclaw.Actors.Channels;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Tests.Channels.TestHelpers;
using Netclaw.Channels;
using Netclaw.Channels.Slack;
using Netclaw.Configuration;
using Netclaw.Security;
using SlackNet;
using SlackNet.Blocks;
using SlackNet.Interaction;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;
using Button = SlackNet.Blocks.Button;

namespace Netclaw.Actors.Tests.Channels.Contracts;

/// <summary>
/// The click enters at <see cref="SlackApprovalHandler.Handle"/>, the handler that SlackNet calls. The fake part is
/// SlackNet: the Socket Mode envelope and its JSON.
/// </summary>
internal sealed class SlackApprovalClickPath : ApprovalClickPath
{
    private const string ChannelId = "C0123456789";
    private const string ThreadTs = "1700000000.000100";
    // RecordingSlackReplyClient gives this timestamp to each post.
    private const string PromptTs = "fake.ts";

    private readonly RecordingSlackReplyClient _replyClient = new();
    private readonly ActorSystem _system;
    private readonly SlackChannel _channel;
    private readonly SlackApprovalHandler _handler;

    private SlackApprovalClickPath(ActorSystem system, ISessionPipeline pipeline)
    {
        _system = system;
        _channel = new SlackChannel(
            pipeline,
            system,
            new FakeSlackApiClient(auth: new SlackChannelHealthContractTests.StubAuthApi()),
            new SlackChannelHealthContractTests.FakeSlackSocketModeClient(),
            _replyClient,
            TestSlackGatewayDeps.DefaultChannelRegistry,
            new SessionIngressGate(),
            new NullContentScanner(),
            SafePromptInjectionDetector.Instance,
            new FakeHttpClientFactory(),
            NullNotificationSink.Instance,
            TimeProvider.System,
            new SlackChannelOptions
            {
                Enabled = true,
                BotToken = new SensitiveString("xoxb-test"),
                AppToken = new SensitiveString("xapp-test"),
                AllowedChannelIds = [ChannelId],
                AllowedUserIds = [PersonId]
            },
            NullLogger<SlackChannel>.Instance,
            EmptyThreadHistoryFetcher.Instance,
            new ToolConfig { AudienceProfiles = TestSlackGatewayDeps.DefaultAudienceProfiles },
            TestSlackGatewayDeps.DefaultVisionCapableModel,
            TestSessionStorageResolver.Instance);
        _handler = new SlackApprovalHandler(_channel, NullLogger<SlackApprovalHandler>.Instance);
    }

    public static async Task<ApprovalClickPath> OpenAsync(ActorSystem system, ISessionPipeline pipeline, CancellationToken ct)
    {
        var path = new SlackApprovalClickPath(system, pipeline);
        await path._channel.StartAsync(ct);
        await path._channel.Gateway!.Ask<ProactiveThreadAck>(
            new StartProactiveThread(new SlackChannelId(ChannelId), new SlackThreadTs(ThreadTs), path.SessionId), ct);
        return path;
    }

    public override SessionId SessionId { get; } = new($"{ChannelId}/{ThreadTs}");

    public override string PersonId => "U0123456789";

    private IReadOnlyList<Block> PromptBlocks
        => _replyClient.Posts.Select(static post => post.Blocks).FirstOrDefault(static blocks => blocks is { Count: > 0 })?.ToList() ?? [];

    private IReadOnlyList<Button> Buttons
        => [.. PromptBlocks.OfType<ActionsBlock>().SelectMany(static block => block.Elements).Cast<Button>()];

    public override IReadOnlyList<PostedApprovalButton> GetPostedButtons()
        => [.. Buttons.Select(static button => new PostedApprovalButton(button.Value))];

    // The limits are from the Block Kit reference of Slack. SlackNet does not check them. Production code also names
    // the limits of the value (2000) and of the section text (3000).
    public override void AssertPlatformLimits()
    {
        Assert.InRange(PromptBlocks.Count, 1, 50);
        Assert.All(PromptBlocks.OfType<ActionsBlock>(), static block => Assert.InRange(block.Elements.Count, 1, 25));
        Assert.All(PromptBlocks.OfType<SectionBlock>(), static block => Assert.InRange(block.Text.Text.Length, 1, 3000));
        Assert.All(Buttons, static button =>
        {
            Assert.InRange(button.Value.Length, 1, 2000);
            Assert.InRange(button.ActionId.Length, 1, 255);
            Assert.InRange(button.Text.Text.Length, 1, 75);
        });
        Assert.Distinct(Buttons.Select(static button => button.ActionId));
    }

    public override Task ClickAsync(PostedApprovalButton button, CancellationToken ct)
    {
        var posted = Buttons.Single(candidate => candidate.Value == button.Payload);
        return _handler.Handle(
            new BlockActionRequest
            {
                Container = new Container { ChannelId = ChannelId, MessageTs = PromptTs, ThreadTs = ThreadTs },
                User = new User { Id = PersonId },
                Actions = [new ButtonAction { ActionId = posted.ActionId, Value = posted.Value }]
            },
            static () => Task.CompletedTask);
    }

    public override async ValueTask DisposeAsync()
    {
        // The Slack fixture verifies message serialization, and that check refuses the PoisonPill of the channel stop.
        // The channel then waits five seconds for its gateway. Stop the gateway first, so the wait ends at once.
        _system.Stop(_channel.Gateway!);
        await _channel.StopAsync(CancellationToken.None);
    }
}

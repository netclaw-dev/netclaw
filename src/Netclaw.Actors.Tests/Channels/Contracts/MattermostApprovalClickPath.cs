// -----------------------------------------------------------------------
// <copyright file="MattermostApprovalClickPath.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Akka.Actor;
using Akka.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Netclaw.Actors.Channels;
using Netclaw.Actors.Hosting;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Tests.Channels.TestHelpers;
using Netclaw.Channels;
using Netclaw.Channels.Mattermost;
using Netclaw.Configuration;
using Netclaw.Daemon.Configuration;
using Netclaw.Security;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Tests.Channels.Contracts;

/// <summary>
/// The click enters at the real HTTP callback endpoint of the daemon, in an in-process host. The channel and the
/// endpoint share one <see cref="MattermostCallbackActionStore"/>, as in the daemon. The fake part is the Mattermost
/// server. <c>MattermostApprovalClickIntegrationTests</c> covers that part with a real server.
/// </summary>
internal sealed class MattermostApprovalClickPath : ApprovalClickPath
{
    private const string ChannelId = "4xp9fdt77pncbef59f4k1qe83o";
    private const string RootPostId = "8xkfk1ozbjgt3yfnd8ukf3ocwh";

    private readonly RecordingMattermostReplyClient _replyClient = new();
    private readonly MattermostCallbackActionStore _actionStore = new(TimeProvider.System);
    private readonly ActorSystem _system;
    private readonly MattermostChannel _channel;
    private readonly WebApplication _daemon;

    private MattermostApprovalClickPath(ActorSystem system, ISessionPipeline pipeline)
    {
        _system = system;
        var options = new MattermostChannelOptions
        {
            Enabled = true,
            ServerUrl = "https://mattermost.example.com",
            BotToken = new SensitiveString("test-token"),
            CallbackUrl = "https://netclaw.example.com/api/mattermost/actions",
            AllowedChannelIds = [ChannelId],
            AllowedUserIds = [PersonId]
        };
        GatewayClient = new ChannelConnectionSetupIdempotenceTests.RaisableMattermostGatewayClient();
        _channel = new MattermostChannel(
            system,
            pipeline,
            new SessionIngressGate(),
            TestChannelRegistries.MattermostWithProcessingRenderer(_replyClient),
            GatewayClient,
            _replyClient,
            new NullContentScanner(),
            SafePromptInjectionDetector.Instance,
            new FakeHttpClientFactory(),
            null,
            NullNotificationSink.Instance,
            TimeProvider.System,
            options,
            NullLogger<MattermostChannel>.Instance,
            new ToolConfig { AudienceProfiles = TestMattermostGatewayDeps.DefaultAudienceProfiles },
            TestMattermostGatewayDeps.DefaultVisionCapableModel,
            TestSessionStorageResolver.Instance,
            _actionStore);
        _daemon = CreateDaemonHost(options);
    }

    private ChannelConnectionSetupIdempotenceTests.RaisableMattermostGatewayClient GatewayClient { get; }

    private WebApplication CreateDaemonHost(MattermostChannelOptions options)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IRequiredActor<MattermostGatewayActorKey>>(
            new RequiredActor<MattermostGatewayActorKey>(ActorRegistry.For(_system)));
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(_actionStore);
        builder.Services.AddMattermostActionEndpointRateLimiting();
        var app = builder.Build();
        app.UseRateLimiter();
        app.MapMattermostActionEndpoint();
        return app;
    }

    public static async Task<ApprovalClickPath> OpenAsync(ActorSystem system, ISessionPipeline pipeline, CancellationToken ct)
    {
        var path = new MattermostApprovalClickPath(system, pipeline);
        await path._daemon.StartAsync(ct);
        await path.GatewayClient.RaiseConnectionRestoredAsync(await path.GatewayClient.GetSnapshotAsync(ct));
        var gateway = await ActorRegistry.For(system).GetAsync<MattermostGatewayActorKey>(ct);
        await gateway.Ask<MattermostProactiveThreadAck>(
            new StartMattermostProactiveThread(
                new MattermostChannelId(ChannelId), new MattermostRootPostId(RootPostId), path.SessionId),
            ct);
        return path;
    }

    public override SessionId SessionId { get; } = new($"{ChannelId}/{RootPostId}");

    public override string PersonId => "ngu5jzkhk3yppnwi6eezyf6yth";

    // RecordingMattermostReplyClient gives the ID "post-1" to the first post.
    private const string PromptPostId = "post-1";

    private MattermostPostMessage? Prompt => _replyClient.Posts.FirstOrDefault();

    private IReadOnlyList<MattermostAttachmentAction> Actions
        => [.. (Prompt?.Attachments ?? []).SelectMany(static attachment => attachment.Actions ?? [])];

    public override IReadOnlyList<PostedApprovalButton> GetPostedButtons()
        => [.. Actions.Select(static action => new PostedApprovalButton(action.Context["action_token"]))];

    // The limits are from the source of Mattermost Server 11.7.7. The server routes a click with the action ID in the
    // URL, and that route accepts letters and digits only. The server gives no limit for the number of actions or for
    // one context. It limits the JSON of all props of a post. Production code names the text limit.
    public override void AssertPlatformLimits()
    {
        Assert.InRange(Prompt!.Text.Length, 1, MattermostApprovalPromptBuilder.MaxMessageChars);
        Assert.All(Actions, static action => Assert.Matches("^[A-Za-z0-9]+$", action.Id));
        Assert.Distinct(Actions.Select(static action => action.Id));
        Assert.InRange(JsonSerializer.Serialize(Prompt.Attachments).Length, 1, 760_000);
    }

    public override async Task ClickAsync(PostedApprovalButton button, CancellationToken ct)
    {
        var action = Actions.Single(candidate => candidate.Context["action_token"] == button.Payload);
        using var client = _daemon.GetTestClient();
        using var response = await client.PostAsJsonAsync(
            action.IntegrationUrl,
            new { user_id = PersonId, post_id = PromptPostId, channel_id = ChannelId, context = action.Context },
            ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    public override async ValueTask DisposeAsync()
    {
        await _daemon.DisposeAsync();
        await _channel.StopAsync(CancellationToken.None);
    }
}

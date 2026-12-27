// -----------------------------------------------------------------------
// <copyright file="MattermostApprovalClickIntegrationTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.RateLimiting;
using Akka.Actor;
using Akka.Configuration;
using Akka.Hosting;
using Akka.Hosting.TestKit;
using Akka.Persistence.Hosting;
using Mattermost;
using Mattermost.Models.Posts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Netclaw.Actors.Hosting;
using Netclaw.Actors.Jobs;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Tests.Channels.TestHelpers;
using Netclaw.Channels.Mattermost.Transport;
using Netclaw.Configuration;
using Netclaw.Daemon.Configuration;
using Netclaw.Security;
using Netclaw.Tests.Utilities;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Channels.Mattermost.IntegrationTests;

/// <summary>
/// A real Mattermost server keeps the buttons of a child prompt, and an authenticated click makes that server call the
/// real callback endpoint of the daemon. The endpoint runs in this process, on a port that the container can reach.
/// </summary>
[Collection("Mattermost")]
public sealed class MattermostApprovalClickIntegrationTests(
    MattermostFixture fixture, ITestOutputHelper output) : TestKit(output: output)
{
    private readonly MattermostCallbackActionStore _actionStore = new(TimeProvider.System);

    // The same limit as the other cases of this project. A real server answers, not a fake.
    protected override Config? Config => ConfigurationFactory.ParseString("akka.test.single-expect-default = 30s");

    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        => builder.WithInMemoryJournal().WithInMemorySnapshotStore().WithNetclawSerialization();

    // The binding removes the buttons of a prompt after its first answer, and then the server refuses a second click on
    // the same post. So the test posts one prompt for each option.
    [Fact]
    public async Task Each_button_of_a_child_prompt_reaches_the_session_through_the_server()
    {
        fixture.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        await using var daemon = await StartCallbackHostAsync(ct);
        var port = new Uri(daemon.Urls.Single()).Port;
        var options = CreateOptions($"http://{MattermostFixture.HostNameInContainer}:{port}/api/mattermost/actions");
        using var bot = new MattermostClient(fixture.ServerUrl, fixture.BotToken);
        var (person, _) = await fixture.CreateTestUserClientAsync();
        using var personClient = person;
        var rootId = await fixture.PostAsTestUserAsync(fixture.ChannelId, "Start the child task");
        var sessionId = new SessionId($"{fixture.ChannelId}/{rootId}");
        var pipeline = new RecordingSessionPipeline(_ => [CreatePrompt(sessionId, optionIndex: 0)]);
        var gateway = CreateGateway(options, bot, pipeline);
        ActorRegistry.Register<MattermostGatewayActorKey>(gateway);
        await gateway.Ask<MattermostProactiveThreadAck>(
            new StartMattermostProactiveThread(
                new MattermostChannelId(fixture.ChannelId), new MattermostRootPostId(rootId), sessionId),
            ct);

        var clickedPosts = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < ChildPromptExamples.AllOptions.Count; index++)
        {
            var prompt = CreatePrompt(sessionId, index);
            if (index > 0)
                pipeline.EmitOutput(prompt);

            var (postId, actions) = await AwaitPromptPostAsync(personClient, bot, rootId, clickedPosts, ct);
            clickedPosts.Add(postId);
            Assert.Equal(prompt.Options.Select(static option => option.Label), actions.Select(static action => action.Name));
            Assert.All(actions, static action => Assert.Equal(PostActionType.Button, action.Type));

            using var click = await personClient.PostAsJsonAsync(
                $"/api/v4/posts/{postId}/actions/{actions[index].Id}", new { }, ct);
            Assert.True(
                click.StatusCode == HttpStatusCode.OK,
                $"The server answered {click.StatusCode} to the click: {await click.Content.ReadAsStringAsync(ct)}");

            var expectedCount = index + 1;
            await AwaitAssertAsync(
                () => Assert.Equal(expectedCount, pipeline.RecordedFeedback.OfType<ToolInteractionResponse>().Count()),
                cancellationToken: ct);
            Assert.Equal(
                new ToolInteractionResponse
                {
                    SessionId = sessionId,
                    CallId = prompt.CallId,
                    SelectedKey = prompt.Options[index].Key,
                    SenderId = new SenderId(fixture.TestUserId)
                },
                pipeline.RecordedFeedback.OfType<ToolInteractionResponse>().Last());
        }
    }

    // Each prompt has a three-digit number, so each call ID has the longest length.
    private static ToolInteractionRequest CreatePrompt(SessionId sessionId, int optionIndex)
        => ChildPromptExamples.CreateForSystemSender(
            sessionId, BackgroundJobManagerActor.SystemSenderId, promptNumber: 100 + optionIndex);

    private MattermostChannelOptions CreateOptions(string callbackUrl) => new()
    {
        Enabled = true,
        CallbackUrl = callbackUrl,
        AllowedChannelIds = [fixture.ChannelId],
        AllowedUserIds = [fixture.TestUserId]
    };

    private async Task<WebApplication> StartCallbackHostAsync(CancellationToken ct)
    {
        var builder = WebApplication.CreateBuilder();
        // The container reaches the host through a bridge address, so a loopback address is not sufficient.
        builder.WebHost.UseUrls("http://0.0.0.0:0");
        builder.Services.AddSingleton<IRequiredActor<MattermostGatewayActorKey>>(
            new RequiredActor<MattermostGatewayActorKey>(ActorRegistry));
        // The endpoint reads the permitted persons from these options. It needs a callback URL only to know that
        // buttons are on. The port of the real URL is not known before the start.
        builder.Services.AddSingleton(CreateOptions("http://unused.example/api/mattermost/actions"));
        builder.Services.AddSingleton(_actionStore);
        // The daemon keeps its registration of this policy internal. The name must equal the name in the endpoint.
        builder.Services.AddRateLimiter(static limits => limits.AddPolicy(
            "mattermost-action-callback", static _ => RateLimitPartition.GetNoLimiter("test")));
        var app = builder.Build();
        app.UseRateLimiter();
        app.MapMattermostActionEndpoint();
        await app.StartAsync(ct);
        return app;
    }

    private IActorRef CreateGateway(MattermostChannelOptions options, MattermostClient bot, RecordingSessionPipeline pipeline)
    {
        var replyClient = new MattermostNetReplyClient(bot);
        return Sys.ActorOf(MattermostGatewayActor.CreateProps(new MattermostGatewayDependencies(
            Pipeline: pipeline,
            IngressGate: null,
            TimeProvider: TimeProvider.System,
            Options: options,
            DefaultChannelId: null,
            ChannelRegistry: MattermostIntegrationRegistries.WithProcessingRenderer(replyClient),
            ReplyClient: replyClient,
            ContentScanner: new NullContentScanner(),
            AudienceProfiles: ToolAudienceProfileDefaults.CreateProfiles(),
            ModelCapabilities: new ModelCapabilities { ModelId = "test", InputModalities = ModelModality.Text },
            StorageResolver: TestSessionStorageResolver.Instance,
            CallbackUrl: options.CallbackUrl,
            PromptInjectionDetector: new RegexPromptInjectionDetector(NullLogger<RegexPromptInjectionDetector>.Instance),
            CallbackActionStore: _actionStore)), "mattermost");
    }

    // Reads the thread from the server and gives the prompt that has no click yet.
    private async Task<(string PostId, IReadOnlyList<PostPropsAction> Actions)> AwaitPromptPostAsync(
        HttpClient person, MattermostClient bot, string rootId, HashSet<string> clickedPosts, CancellationToken ct)
    {
        string? promptPostId = null;
        await AwaitAssertAsync(
            async () =>
            {
                using var thread = JsonDocument.Parse(await person.GetStringAsync($"/api/v4/posts/{rootId}/thread", ct));
                promptPostId = Assert.Single(
                    thread.RootElement.GetProperty("order").EnumerateArray().Select(static id => id.GetString()!),
                    id => id != rootId && !clickedPosts.Contains(id));
            },
            cancellationToken: ct);
        var post = await bot.GetPostAsync(promptPostId!);
        return (promptPostId!, [.. Assert.Single(post.Props.Attachments).Actions]);
    }
}

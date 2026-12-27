// -----------------------------------------------------------------------
// <copyright file="DaemonClientChildPromptTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Net;
using Akka.Hosting;
using Akka.Persistence.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Netclaw.Actors.Channels;
using Netclaw.Actors.Hosting;
using Netclaw.Actors.Jobs;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Tests.Channels.TestHelpers;
using Netclaw.Configuration;
using Netclaw.Daemon;
using Netclaw.Daemon.Gateway;
using Netclaw.Daemon.Security;
using Netclaw.Tests.Utilities;
using R3;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Cli.Tests.Cli;

/// <summary>
/// The chat client has no button payload. The call ID crosses the hub two times as a separate value: in the prompt and
/// in the answer. The client, the hub, the registry, and the gateway are the real ones. The session side is a recorder.
/// </summary>
public sealed class DaemonClientChildPromptTests
{
    [Fact]
    public async Task Each_answer_to_a_child_prompt_names_that_prompt()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipeline = new RecordingSessionPipeline(
            sessionId => [ChildPromptExamples.CreateForSystemSender(sessionId, BackgroundJobManagerActor.SystemSenderId)]);
        await using var app = await StartHubAsync(pipeline, ct);
        await using var client = InMemorySignalRClientFactory.Create(app);
        var shown = new TaskCompletionSource<ToolInteractionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var outputs = client.SessionOutput.Subscribe(output =>
        {
            if (output is ToolInteractionRequest request)
                shown.TrySetResult(request);
        });

        var sessionId = new SessionId(await client.CreateSessionAsync(ChannelType.Tui, ct));
        var prompt = await shown.Task.WaitAsync(ct);
        foreach (var option in prompt.Options)
            await client.RespondToInteractionAsync(prompt.CallId.Value, option.Key.Value, ct);

        var expected = ChildPromptExamples.CreateForSystemSender(sessionId, BackgroundJobManagerActor.SystemSenderId);
        Assert.Equal(
            expected.Options.Select(option => (sessionId, expected.CallId, option.Key)),
            pipeline.RecordedFeedback.OfType<ToolInteractionResponse>()
                .Select(static answer => (answer.SessionId, answer.CallId, answer.SelectedKey)));
    }

    private static async Task<WebApplication> StartHubAsync(ISessionPipeline pipeline, CancellationToken ct)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSessionHubSignalR();
        builder.Services.AddSingleton(new DaemonConfig());
        builder.Services.AddAuthentication(LoopbackAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, LoopbackAuthenticationHandler>(
                LoopbackAuthenticationHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(pipeline);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ClaimsPrincipalMapper>();
        builder.Services.AddSingleton<SessionIngressGate>();
        builder.Services.AddSingleton<SessionRegistry>();
        builder.Services.AddAkka("chat-client-child-prompt", akka => akka
            .WithInMemoryJournal()
            .WithInMemorySnapshotStore()
            .WithNetclawSerialization()
            .WithSignalRGateway());

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            await next(context);
        });
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapHub<SessionHub>("/hub/session");
        await app.StartAsync(ct);
        return app;
    }
}

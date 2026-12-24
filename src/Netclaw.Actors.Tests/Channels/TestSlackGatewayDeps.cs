// -----------------------------------------------------------------------
// <copyright file="TestSlackGatewayDeps.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Actor;
using Netclaw.Actors.Channels;
using Netclaw.Configuration;
using Netclaw.Actors.Tests.Channels.TestHelpers;
using Netclaw.Channels;
using Netclaw.Channels.Slack;
using Netclaw.Security;
using Netclaw.Tests.Utilities;

namespace Netclaw.Actors.Tests.Channels;

/// <summary>
/// Test defaults for fields on <see cref="Netclaw.Channels.Slack.SlackGatewayDependencies"/>
/// that Slack test fixtures don't typically exercise directly but are now
/// required by the cross-channel attachment ingress pipeline. Each field
/// is a plain default that tests can override if they need specific
/// behavior (e.g. a text-only model for modality-gap tests).
/// </summary>
internal static class TestSlackGatewayDeps
{
    public static ToolAudienceProfiles DefaultAudienceProfiles
        => ToolAudienceProfileDefaults.CreateProfiles();

    public static ModelCapabilities DefaultVisionCapableModel
        => new()
        {
            ModelId = "test-vision-model",
            ContextWindowTokens = 128_000,
            InputModalities = ModelModality.Text | ModelModality.Image,
            OutputModalities = ModelModality.Text
        };

    public static ModelCapabilities DefaultTextOnlyModel
        => new()
        {
            ModelId = "test-text-only-model",
            ContextWindowTokens = 128_000,
            InputModalities = ModelModality.Text,
            OutputModalities = ModelModality.Text
        };

    public static IChannelRegistry DefaultChannelRegistry
        => TestChannelRegistries.SlackWithProcessingRenderer(new NoopReplyClient());

    /// <summary>
    /// Builds the dependencies for a gateway or thread actor whose bot user is <c>UBOT</c> and whose model
    /// accepts images. Each test passes its admission, audience, and content-safety inputs.
    /// </summary>
    public static SlackGatewayDependencies Create(
        ActorSystem actorSystem,
        NetclawPaths paths,
        ISlackReplyClient replyClient,
        ISessionPipeline pipeline,
        SlackChannelOptions options,
        SessionIngressGate? ingressGate,
        SlackChannelId? defaultChannelId,
        ToolAudienceProfiles audienceProfiles,
        IContentScanner contentScanner,
        IPromptInjectionDetector promptInjectionDetector,
        IThreadHistoryFetcher threadHistoryFetcher,
        HttpClient? httpClient)
        => new(
            Pipeline: pipeline,
            IngressGate: ingressGate,
            ActorSystem: actorSystem,
            TimeProvider: TimeProvider.System,
            Options: options,
            BotUserId: new SlackUserId("UBOT"),
            DefaultChannelId: defaultChannelId,
            ChannelRegistry: DefaultChannelRegistry,
            ReplyClient: replyClient,
            ContentScanner: contentScanner,
            ThreadHistoryFetcher: threadHistoryFetcher,
            AudienceProfiles: audienceProfiles,
            ModelCapabilities: DefaultVisionCapableModel,
            StorageResolver: new Netclaw.Actors.Protocol.TestSessionStorageResolver(paths),
            HttpClient: httpClient,
            PromptInjectionDetector: promptInjectionDetector);

    /// <summary>
    /// Creates a unique temp directory (with a full <see cref="NetclawPaths"/>
    /// tree) for a Slack test. The returned value owns the directory and
    /// deletes it on disposal — callers must <c>await using</c> it so the
    /// <c>/tmp/netclaw-slack-test-*</c> tree is not leaked (issue #2266).
    /// </summary>
    public static TestSessionTempDirectory NewTestPaths()
        => TestSessionTempDirectory.Create(
            prefix: "netclaw-slack-test-",
            createDirectoryTree: true);
}

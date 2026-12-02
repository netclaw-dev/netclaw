// -----------------------------------------------------------------------
// <copyright file="DiscordThreadHistoryFetcher.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Globalization;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Netclaw.Actors.Channels;
using Netclaw.Actors.Protocol;
using Netclaw.Channels;
using Netclaw.Configuration;
using Netclaw.Media;
using Netclaw.Security;
using Netclaw.Tools;

namespace Netclaw.Channels.Discord.Transport;

public sealed class DiscordThreadHistoryFetcher : IThreadHistoryFetcher
{
    private const int MaxMessages = 200;
    private static readonly TimeSpan FileDownloadTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ContentScanTimeout = TimeSpan.FromSeconds(5);

    internal sealed record HistoricalMessage(
        string MessageId,
        SenderId SenderId,
        bool IsBot,
        string Text,
        DateTimeOffset Timestamp,
        IReadOnlyList<DiscordFileReference> Attachments);

    internal delegate Task<IReadOnlyList<HistoricalMessage>> MessageFetcher(
        ulong threadChannelId,
        CancellationToken cancellationToken);

    private readonly MessageFetcher _messageFetcher;
    private readonly DiscordChannelOptions _options;
    private readonly HttpClient _httpClient;
    private readonly IContentScanner _contentScanner;
    private readonly ToolAudienceProfiles _audienceProfiles;
    private readonly ModelCapabilities _modelCapabilities;
    private readonly ISessionStorageResolver _storageResolver;
    private readonly ILogger<DiscordThreadHistoryFetcher> _logger;

    public DiscordThreadHistoryFetcher(
        DiscordSocketClient client,
        DiscordChannelOptions options,
        HttpClient httpClient,
        IContentScanner contentScanner,
        ToolAudienceProfiles audienceProfiles,
        ModelCapabilities modelCapabilities,
        ILogger<DiscordThreadHistoryFetcher> logger,
        ISessionStorageResolver storageResolver)
        : this(
            (threadChannelId, cancellationToken) => FetchRawMessagesAsync(client, threadChannelId, cancellationToken, logger),
            options,
            httpClient,
            contentScanner,
            audienceProfiles,
            modelCapabilities,
            logger,
            storageResolver)
    {
    }

    internal DiscordThreadHistoryFetcher(
        MessageFetcher messageFetcher,
        DiscordChannelOptions options,
        HttpClient httpClient,
        IContentScanner contentScanner,
        ToolAudienceProfiles audienceProfiles,
        ModelCapabilities modelCapabilities,
        ILogger<DiscordThreadHistoryFetcher> logger,
        ISessionStorageResolver storageResolver)
    {
        _messageFetcher = messageFetcher;
        _options = options;
        _httpClient = httpClient;
        _contentScanner = contentScanner;
        _audienceProfiles = audienceProfiles;
        _modelCapabilities = modelCapabilities;
        _logger = logger;
        _storageResolver = storageResolver;
    }

    public async Task<IReadOnlyList<ChannelInput>> FetchThreadHistoryAsync(
        SessionId sessionId,
        CancellationToken cancellationToken = default)
    {
        if (!DiscordGatewayActor.TryParseDiscordSessionId(sessionId, out var channelId, out var threadOrMessageId))
        {
            _logger.LogWarning("Cannot extract channel/thread from session ID {SessionId}", sessionId.Value);
            return [];
        }

        if (!ulong.TryParse(threadOrMessageId.Value, out var threadChannelId))
        {
            _logger.LogWarning("Thread portion of session ID is not a valid snowflake: {SessionId}", sessionId.Value);
            return [];
        }

        var inlineImages = _modelCapabilities.InputModalities.HasFlag(ModelModality.Image);
        var storage = _storageResolver.Resolve(sessionId);
        var inboxDir = SessionDirectoryHelper.GetOrCreateInboxDirectory(storage);
        var stagingDir = SessionDirectoryHelper.GetOrCreateAttachmentStagingDirectory(storage);

        try
        {
            var history = await _messageFetcher(threadChannelId, cancellationToken);
            var results = new List<ChannelInput>(history.Count);

            var threadChannelIdString = threadChannelId.ToString(CultureInfo.InvariantCulture);

            foreach (var message in history)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Bot-authored entries are only adopted from server-side
                // history at the thread root. The root is the one position
                // whose content cannot already exist in any session's
                // persisted transcript — by definition no session ran in
                // this thread before the root was posted. Any bot entry
                // below the root was produced by one of our sessions and
                // is already in transcript; re-adopting it from history
                // would surface our own outputs as third-party context
                // (regression observed in issue #955). For Discord, the
                // thread channel id equals the root message id, so the
                // root is identified by `MessageId == threadChannelId`.
                var isThreadRoot = string.Equals(message.MessageId, threadChannelIdString, StringComparison.Ordinal);
                if (message.IsBot && !isThreadRoot)
                    continue;

                var trustResult = ResolveHistoricalTrust(channelId, threadOrMessageId, message.SenderId);
                if (trustResult.Error is { } audienceError)
                {
                    _logger.LogWarning(
                        "Invalid Discord audience configuration while fetching history for {SessionId}: {Error}",
                        sessionId.Value,
                        audienceError);
                    return [];
                }

                var attachmentPolicy = ToolAudienceProfileDefaults
                    .GetResolvedProfile(_audienceProfiles, trustResult.Audience)
                    .ChannelAttachments ?? ChannelAttachmentPolicy.Empty;

                var input = await ConvertMessageAsync(
                    message,
                    channelId,
                    threadChannelId,
                    trustResult.Audience,
                    trustResult.Principal,
                    attachmentPolicy,
                    inlineImages,
                    inboxDir,
                    stagingDir,
                    cancellationToken);
                if (input is not null)
                    results.Add(input);
            }

            _logger.LogInformation("Fetched {Count} thread history messages for thread {ThreadId}", results.Count, threadChannelId);
            return results;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to fetch thread history for {SessionId}", sessionId.Value);
            return [];
        }
    }

    private async Task<ChannelInput?> ConvertMessageAsync(
        HistoricalMessage message,
        DiscordChannelId channelId,
        ulong threadChannelId,
        TrustAudience audience,
        PrincipalClassification principal,
        ChannelAttachmentPolicy attachmentPolicy,
        bool inlineImages,
        string inboxDir,
        string stagingDir,
        CancellationToken cancellationToken)
    {
        var contents = new List<AIContent>();

        if (!string.IsNullOrWhiteSpace(message.Text))
            contents.Add(new TextContent(message.Text));

        if (message.Attachments.Count > 0)
        {
            if (message.Attachments.Count > attachmentPolicy.MaxFilesPerMessage)
            {
                _logger.LogWarning(
                    "Skipping {Count} historical attachments on thread {ThreadId}; limit is {Limit} for audience {Audience}",
                    message.Attachments.Count,
                    threadChannelId,
                    attachmentPolicy.MaxFilesPerMessage,
                    audience);
                contents.Add(BuildHistoricalAttachmentRejected(
                    $"{message.Attachments.Count} historical attachments exceed the {attachmentPolicy.MaxFilesPerMessage} per-message limit"));
            }
            else
            {
                var attachmentTasks = message.Attachments.Select(file => DownloadAndProjectAttachmentAsync(
                    message.MessageId,
                    file,
                    audience,
                    attachmentPolicy,
                    inlineImages,
                    inboxDir,
                    stagingDir,
                    cancellationToken));
                var attachmentResults = await Task.WhenAll(attachmentTasks);

                foreach (var result in attachmentResults)
                    contents.AddRange(result);
            }
        }

        if (contents.Count == 0)
            return null;

        return new ChannelInput
        {
            SenderId = message.SenderId,
            ChannelId = channelId.Value,
            MessageId = message.MessageId,
            Audience = audience,
            Boundary = TrustBoundary.TrustedInstance,
            Principal = principal,
            Provenance = new SourceProvenance(
                TransportAuthenticity.Verified,
                PayloadTaint.Public)
            {
                SourceKind = new SourceKind("discord"),
                SourceScope = new SourceScope(threadChannelId.ToString())
            },
            Contents = contents,
            ReceivedAt = message.Timestamp,
            DefaultDeliveryTarget = new ChannelDeliveryTargetInfo(
                Netclaw.Actors.Channels.ChannelType.Discord.ToWireValue(),
                "destination",
                channelId.Value,
                channelId.Value,
                threadChannelId.ToString(CultureInfo.InvariantCulture))
        };
    }

    private async Task<IReadOnlyList<AIContent>> DownloadAndProjectAttachmentAsync(
        string messageId,
        DiscordFileReference file,
        TrustAudience audience,
        ChannelAttachmentPolicy policy,
        bool inlineImages,
        string inboxDir,
        string stagingDir,
        CancellationToken cancellationToken)
    {
        var declaredMimeType = new DeclaredMimeType(file.MimeType);
        var sourceKey = BuildHistoricalAttachmentSourceKey(messageId, file);

        if (HistoricalAttachmentIngress.CheckPreDownload(file.Name, declaredMimeType, file.Size, audience, policy, _logger) is { } preReject)
            return [preReject];

        if (HistoricalAttachmentInbox.TryGetExistingFile(inboxDir, file.Name, sourceKey, out var existingPath, out var existingSize))
        {
            // Re-scan the cached file so a cache hit goes through the same
            // verified-MIME/verified-category gate as a fresh download — never
            // serve the unverified declared MIME.
            var cached = await HistoricalAttachmentIngress.ScanAndVerifyAsync(
                _contentScanner, existingPath, file.Name, declaredMimeType,
                audience, policy, ContentScanTimeout, _logger, cancellationToken);
            return cached is HistoricalAttachmentIngress.ScanOutcome.Verified cachedOk
                ? await AttachmentIngressFormatting.BuildAcceptedContentsAsync(
                    existingPath, file.Name, cachedOk.MimeType.Value, cachedOk.Category,
                    inlineImages, existingSize, cancellationToken)
                : [((HistoricalAttachmentIngress.ScanOutcome.Rejected)cached).Note];
        }

        if (!DiscordAttachmentUrlTrust.IsAllowedAttachmentDomain(file.Url))
        {
            _logger.LogWarning(
                "Historical attachment {Name} rejected: untrusted domain {Url}",
                file.Name,
                file.Url);
            return [BuildHistoricalAttachmentRejected(
                $"historical attachment \"{AttachmentIngressFormatting.EscapeQuoted(file.Name)}\" has an untrusted download URL")];
        }

        AttachmentDownloadResult downloadResult;
        try
        {
            using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            downloadCts.CancelAfter(FileDownloadTimeout);
            downloadResult = await StreamingAttachmentDownloader.DownloadToFileAsync(
                _httpClient,
                file.Url,
                configureRequest: null,
                stagingDir,
                policy.MaxFileBytes,
                downloadCts.Token,
                (ex, path) => _logger.LogError(ex, "Failed to clean up staged download file {Path}", path));
        }
        catch (AttachmentTooLargeException ex)
        {
            _logger.LogWarning(
                "Historical attachment {Name} rejected during download: {Size} exceeds {Limit}",
                file.Name,
                ex.BytesReceived,
                ex.MaxBytes);
            return [BuildHistoricalAttachmentRejected(
                $"historical attachment \"{AttachmentIngressFormatting.EscapeQuoted(file.Name)}\" exceeded the {AttachmentIngressFormatting.FormatBytes(ex.MaxBytes)} per-file limit during download")];
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Timed out downloading historical attachment {Name}", file.Name);
            return [BuildHistoricalAttachmentRejected(
                $"historical attachment \"{AttachmentIngressFormatting.EscapeQuoted(file.Name)}\" timed out during download")];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed downloading historical attachment {Name}", file.Name);
            return [BuildHistoricalAttachmentRejected(
                $"historical attachment \"{AttachmentIngressFormatting.EscapeQuoted(file.Name)}\" could not be downloaded")];
        }

        if (downloadResult.BytesWritten == 0)
        {
            AttachmentStagingCleanup.TryDelete(downloadResult.FilePath, _logger);
            return [BuildHistoricalAttachmentRejected(
                $"historical attachment \"{AttachmentIngressFormatting.EscapeQuoted(file.Name)}\" downloaded as zero bytes")];
        }

        var scanOutcome = await HistoricalAttachmentIngress.ScanAndVerifyAsync(
            _contentScanner, downloadResult.FilePath, file.Name, declaredMimeType,
            audience, policy, ContentScanTimeout, _logger, cancellationToken);
        if (scanOutcome is HistoricalAttachmentIngress.ScanOutcome.Rejected rejected)
        {
            AttachmentStagingCleanup.TryDelete(downloadResult.FilePath, _logger);
            return [rejected.Note];
        }

        var verified = (HistoricalAttachmentIngress.ScanOutcome.Verified)scanOutcome;
        var verifiedMime = verified.MimeType;
        var verifiedCategory = verified.Category;

        string inboxPath;
        try
        {
            inboxPath = HistoricalAttachmentInbox.PromoteOrReuse(
                inboxDir,
                file.Name,
                sourceKey,
                downloadResult.FilePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to promote historical attachment {Name} into inbox", file.Name);
            AttachmentStagingCleanup.TryDelete(downloadResult.FilePath, _logger);
            return [BuildHistoricalAttachmentRejected(
                $"historical attachment \"{AttachmentIngressFormatting.EscapeQuoted(file.Name)}\" could not be saved to the session inbox")];
        }

        return await AttachmentIngressFormatting.BuildAcceptedContentsAsync(
            inboxPath,
            file.Name,
            verifiedMime.Value,
            verifiedCategory,
            inlineImages,
            downloadResult.BytesWritten,
            cancellationToken);
    }

    private HistoricalTrustResult ResolveHistoricalTrust(
        DiscordChannelId channelId,
        DiscordThreadOrMessageId threadOrMessageId,
        SenderId senderId)
    {
        var isExplicitUser = _options.AllowedUserIds.Contains(senderId.Value, StringComparer.Ordinal);
        var audienceResult = ResolveHistoricalAudience(_options, channelId, threadOrMessageId, senderId.Value);

        return new HistoricalTrustResult(
            audienceResult.Audience,
            isExplicitUser ? PrincipalClassification.TrustedInternal : PrincipalClassification.UntrustedExternal,
            audienceResult.Error);
    }

    /// <summary>
    /// The audience rule for one historical Discord message. History has no
    /// user allow-list gate. A message is a direct message when its channel ID
    /// equals its thread-or-message ID. The config decision equivalence check
    /// calls this same method, so the check cannot drift from the fetcher.
    /// </summary>
    internal static AudienceResult ResolveHistoricalAudience(
        DiscordChannelOptions options,
        DiscordChannelId channelId,
        DiscordThreadOrMessageId threadOrMessageId,
        string senderId)
    {
        var isExplicitChannel = options.AllowedChannelIds.Contains(channelId.Value, StringComparer.Ordinal);
        var isExplicitUser = options.AllowedUserIds.Contains(senderId, StringComparer.Ordinal);
        var isDirectMessage = string.Equals(channelId.Value, threadOrMessageId.Value, StringComparison.Ordinal);

        return AudienceResult.Resolve(
            channelId.Value, isDirectMessage,
            options.ChannelAudiences,
            isExplicitUser: isExplicitUser,
            isExplicitChannel: isExplicitChannel);
    }

    private readonly record struct HistoricalTrustResult(
        TrustAudience Audience,
        PrincipalClassification Principal,
        string? Error);

    private static async Task<IReadOnlyList<HistoricalMessage>> FetchRawMessagesAsync(
        DiscordSocketClient client,
        ulong threadChannelId,
        CancellationToken cancellationToken,
        ILogger logger)
    {
        var channel = client.GetChannel(threadChannelId) as IMessageChannel;
        if (channel is null)
        {
            logger.LogWarning("Channel {ChannelId} not found or is not a message channel", threadChannelId);
            return [];
        }

        var results = new List<HistoricalMessage>();

        if (channel is SocketThreadChannel threadChannel)
        {
            var parentChannel = threadChannel.ParentChannel as IMessageChannel;
            if (parentChannel is not null)
            {
                try
                {
                    var rootMessage = await parentChannel.GetMessageAsync(
                        threadChannelId,
                        options: new RequestOptions { CancelToken = cancellationToken });

                    // Include bot-authored thread roots: a proactively-posted
                    // thread's root IS a bot message, and dropping it here
                    // would defeat the whole point of the history backfill.
                    if (rootMessage is not null && HasUsableContent(rootMessage))
                        results.Add(ToHistoricalMessage(rootMessage));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Failed to fetch root message for thread {ThreadId}", threadChannelId);
                }
            }
        }

        var messages = await channel
            .GetMessagesAsync(MaxMessages, options: new RequestOptions { CancelToken = cancellationToken })
            .FlattenAsync();

        foreach (var message in messages.OrderBy(m => m.Timestamp))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!HasUsableContent(message))
                continue;

            results.Add(ToHistoricalMessage(message));
        }

        return results;
    }

    private static HistoricalMessage ToHistoricalMessage(IMessage message)
        => new(
            MessageId: message.Id.ToString(),
            SenderId: new Netclaw.Actors.Protocol.SenderId(message.Author.Id.ToString()),
            IsBot: message.Author.IsBot,
            Text: message.Content ?? string.Empty,
            Timestamp: message.Timestamp,
            Attachments: message.Attachments
                .Select(a => new DiscordFileReference(
                    a.Filename,
                    a.ContentType ?? "application/octet-stream",
                    a.Size,
                    a.Url))
                .ToArray());

    private static bool HasUsableContent(IMessage message)
        => !string.IsNullOrWhiteSpace(message.Content) || message.Attachments.Count > 0;

    private static TextContent BuildHistoricalAttachmentRejected(string detail)
        => HistoricalAttachmentIngress.BuildRejected(detail);

    private static string BuildHistoricalAttachmentSourceKey(string messageId, DiscordFileReference file)
        => $"discord:{messageId}:{file.Url}";
}

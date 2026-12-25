// -----------------------------------------------------------------------
// <copyright file="SlackConversationActor.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Actor;
using Akka.Event;
using Netclaw.Actors.Channels;
using Netclaw.Actors.Protocol;
using Netclaw.Channels.Telemetry;
using Netclaw.Configuration;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Channels.Slack;

public sealed class SlackConversationActor : ReceiveActor
{
    private readonly SlackChannelId _conversationId;
    private readonly SlackGatewayDependencies _dependencies;
    private readonly ILoggingAdapter _log;

    public SlackConversationActor(SlackChannelId conversationId, SlackGatewayDependencies dependencies)
    {
        _conversationId = conversationId;
        _dependencies = dependencies;
        _log = Context.GetLogger()
            .WithContext("Adapter", "slack")
            .WithContext("SlackChannelId", _conversationId);

        Receive<SlackInboundMessage>(message =>
        {
            if (IsBotMessage(message))
            {
                _log.Info("event_filtered event={0} reason=bot_message", message.EventId);
                ChannelTelemetry.For(ChannelType.Slack).RecordEventFiltered("bot_message");
                return;
            }

            var aclDecision = SlackAclPolicy.EvaluateInbound(
                message,
                _dependencies.Options,
                _dependencies.DefaultChannelId);

            if (!aclDecision.IsAllowed)
            {
                _log.Info("event_dropped event={0} reason={1}", message.EventId, aclDecision.DenyReason ?? "acl_denied");
                ChannelTelemetry.For(ChannelType.Slack).RecordEventDropped(aclDecision.DenyReason ?? "acl_denied");
                return;
            }

            var containsMention = ContainsBotMention(message.Text);
            var threadTs = message.ThreadTs ?? SlackThreadTs.FromEventTs(message.EventTs);
            var threadActorName = Uri.EscapeDataString(threadTs.Value);
            var existingThread = Context.Child(threadActorName);
            var threadExists = !existingThread.IsNobody();

            var decision = SlackRoutingPolicy.Evaluate(
                message,
                _dependencies.Options.MentionOnly,
                _dependencies.Options.AllowDirectMessages,
                _dependencies.Options.MentionRequiredInDm,
                _dependencies.Options.MentionRequiredInThreadFor(message.ChannelId.Value),
                threadExists,
                containsMention);

            if (decision is SlackRoutingDecision.Ignore ignore)
            {
                _log.Info(
                    "event_filtered event={0} reason=routing_policy_ignore ignoreReason={1}",
                    message.EventId,
                    ignore.Reason);
                ChannelTelemetry.For(ChannelType.Slack).RecordEventFiltered(
                    SlackRoutingDecision.TelemetryLabelFor(ignore.Reason));
                return;
            }

            // The switch has an arm for each case and no default arm. A new decision case fails
            // the build here, so it cannot reach a thread binding by default.
            var mayReachBinding = decision switch
            {
                SlackRoutingDecision.Ignore => false,
                SlackRoutingDecision.ContinueOnly => threadExists,
                SlackRoutingDecision.StartOrContinue => true
            };
            if (!mayReachBinding)
            {
                _log.Info("event_dropped event={0} reason=thread_not_initialized", message.EventId);
                ChannelTelemetry.For(ChannelType.Slack).RecordEventDropped("thread_not_initialized");
                return;
            }

            if (_dependencies.IngressGate?.ClosedReason is { } ingressClosedReason)
            {
                var replyThreadTs = message.ThreadTs ?? SlackThreadTs.FromEventTs(message.EventTs);
                _log.Info("event_filtered event={0} reason=restart_drain_active", message.EventId);
                ChannelTelemetry.For(ChannelType.Slack).RecordEventFiltered("restart_drain_active");
                _ = PostIngressClosedReplyAsync(message.ChannelId, replyThreadTs, ingressClosedReason);
                return;
            }

            var thread = existingThread.IsNobody()
                ? Context.ActorOf(CreateThreadProps(message.ChannelId, threadTs), threadActorName)
                : existingThread;
            if (existingThread.IsNobody())
                Context.Watch(thread);

            var normalized = NormalizeInboundText(message.Text);
            if (string.IsNullOrWhiteSpace(normalized) && message.Files is not { Count: > 0 })
            {
                _log.Info("event_filtered event={0} reason=empty_text", message.EventId);
                ChannelTelemetry.For(ChannelType.Slack).RecordEventFiltered("empty_text");
                return;
            }

            var sessionId = SessionIdFormat.Build(_conversationId.Value, threadTs.Value);
            var turnId = string.IsNullOrWhiteSpace(message.EventId.Value)
                ? IdGen.ShortId()
                : message.EventId.Value;
            var log = _log
                .WithContext("SlackThreadTs", threadTs.Value)
                .WithContext(NetclawLogProperties.SessionId, sessionId.Value)
                .WithContext("TurnId", turnId)
                .WithContext("SlackEventId", message.EventId.Value);

            log.Info("turn_routed event={EventId} hasFiles={HasFiles} textChars={TextLength}",
                message.EventId.Value,
                message.Files is { Count: > 0 },
                normalized.Length);

            thread.Forward(new SlackThreadInbound(
                SessionId: sessionId,
                EventId: message.EventId,
                TurnId: new Netclaw.Actors.Protocol.TurnId(turnId),
                SenderId: new Netclaw.Actors.Protocol.SenderId(message.UserId?.Value ?? "slack-user"),
                Audience: aclDecision.Audience,
                Principal: aclDecision.Principal,
                Provenance: aclDecision.Provenance,
                Text: normalized,
                ReceivedAt: _dependencies.TimeProvider.GetUtcNow(),
                Files: message.Files));
        });

        Receive<StartProactiveThread>(message =>
        {
            if (_dependencies.IngressGate?.ClosedReason is { } ingressClosedReason)
            {
                Sender.Tell(new Status.Failure(new InvalidOperationException(ingressClosedReason)));
                return;
            }

            // Defense-in-depth: validate channel ACL even though the tool already checked.
            // DM channels (D-prefixed) skip this — they were validated via user ACL + AllowDirectMessages.
            var isDmChannel = message.ChannelId.Value.StartsWith("D", StringComparison.Ordinal);
            if (isDmChannel && !_dependencies.Options.AllowDirectMessages)
            {
                var reason = "Direct messages are disabled by Slack channel configuration.";
                _log.Warning("Rejected proactive DM thread for channel {0}: {1}", message.ChannelId, reason);
                Sender.Tell(new Status.Failure(new InvalidOperationException(reason)));
                return;
            }

            if (!isDmChannel && !SlackAclPolicy.IsAllowedChannel(
                    message.ChannelId, _dependencies.Options, _dependencies.DefaultChannelId))
            {
                _log.Warning("Rejected proactive thread for disallowed channel {0}", message.ChannelId);
                Sender.Tell(new Status.Failure(new InvalidOperationException(
                    $"Channel {message.ChannelId.Value} is not in the allowed channels list.")));
                return;
            }

            var threadActorName = Uri.EscapeDataString(message.ThreadTs.Value);
            var existingThread = Context.Child(threadActorName);

            var thread = existingThread.IsNobody()
                ? Context.ActorOf(CreateThreadProps(message.ChannelId, message.ThreadTs), threadActorName)
                : existingThread;
            if (existingThread.IsNobody())
                Context.Watch(thread);

            _log.Debug("Routing proactive thread setup to thread actor {0}", message.ThreadTs);
            thread.Forward(message);
        });

        Receive<SlackApprovalResponse>(message =>
        {
            // A click does not pass through the inbound message ACL. The requester check
            // further down lets any sender answer a prompt that automation raised, so
            // this check is the only one that applies AllowedUserIds to a click.
            if (!SlackAclPolicy.IsAllowedUser(new SlackUserId(message.SenderId.Value), _dependencies.Options))
            {
                _log.Info(
                    "interaction_denied sender={0} reason=user_not_allowed",
                    message.SenderId.Value);
                ChannelTelemetry.For(ChannelType.Slack).RecordEventDropped("interaction_user_not_allowed");
                return;
            }

            // Lazy-spawn the thread binding when missing. The button click carries everything
            // needed to address the session deterministically (channel + thread => SessionId),
            // so a passivated/cold child must not silently drop the response — the per-thread
            // binding then forwards to the session actor, which is the authority on pending
            // calls. See issue #979 for the production passivation incident.
            var threadActorName = Uri.EscapeDataString(message.ThreadTs.Value);
            var thread = Context.Child(threadActorName)
                .GetOrElse(() => Context.ActorOf(
                    CreateThreadProps(message.ChannelId, message.ThreadTs),
                    threadActorName));
            Context.Watch(thread);

            thread.Forward(message);
        });

        // No ACL call — audience was validated at reminder mint time.
        Receive<DeliverTrustedSessionTurn>(message =>
        {
            if (!SlackGatewayActor.TryParseSlackSessionId(message.SessionId, out var parsedChannel, out var threadTs)
                || parsedChannel != _conversationId)
            {
                _log.Warning(
                    "Dropping DeliverTrustedSessionTurn for wrong conversation session={Session} expected_channel={Channel}",
                    message.SessionId.Value, _conversationId.Value);
                Sender.Tell(CommandNack.For(message.SessionId, "Conversation mismatch"));
                return;
            }

            var threadActorName = Uri.EscapeDataString(threadTs.Value);
            var existingThread = Context.Child(threadActorName);
            var thread = existingThread.IsNobody()
                ? Context.ActorOf(CreateThreadProps(_conversationId, threadTs), threadActorName)
                : existingThread;
            if (existingThread.IsNobody())
                Context.Watch(thread);

            _log.Debug(
                "Routing DeliverTrustedSessionTurn to thread binding session={Session} thread={Thread}",
                message.SessionId.Value, threadTs.Value);
            thread.Forward(message);
        });

        Receive<Terminated>(msg =>
        {
            _log.Debug("Slack thread binding stopped: {0}", msg.ActorRef.Path.Name);
            if (Context.GetChildren().Any())
                return;

            _log.Info("Last session binding stopped; stopping conversation actor");
            Context.Stop(Self);
        });
    }

    public static Props CreateProps(SlackChannelId conversationId, SlackGatewayDependencies dependencies) =>
        Props.Create(() => new SlackConversationActor(conversationId, dependencies));

    private bool IsBotMessage(SlackInboundMessage message)
    {
        if (message.BotId is not null)
            return true;

        if (_dependencies.BotUserId is not null
            && message.UserId == _dependencies.BotUserId)
            return true;

        return false;
    }

    private bool ContainsBotMention(string text)
    {
        if (_dependencies.BotUserId is not { } botUserId)
            return false;

        return text.Contains($"<@{botUserId.Value}>", StringComparison.Ordinal);
    }

    private string NormalizeInboundText(string text)
    {
        if (_dependencies.BotUserId is not { } botUserId)
            return text.Trim();

        var mention = $"<@{botUserId.Value}>";
        return text.Replace(mention, string.Empty, StringComparison.Ordinal).Trim();
    }

    private Props CreateThreadProps(SlackChannelId channelId, SlackThreadTs threadTs)
    {
        var sessionId = SessionIdFormat.Build(_conversationId.Value, threadTs.Value);

        if (_dependencies.ThreadPropsFactory is not null)
            return _dependencies.ThreadPropsFactory(sessionId, channelId, threadTs, _dependencies);

        return SlackThreadBindingActor.CreateProps(
            sessionId: sessionId,
            channelId: channelId,
            threadTs: threadTs,
            dependencies: _dependencies);
    }

    private async Task PostIngressClosedReplyAsync(SlackChannelId channelId, SlackThreadTs threadTs, string message)
    {
        try
        {
            await _dependencies.ReplyClient.PostThreadReplyAsync(
                new SlackPostMessage(channelId, threadTs, message),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Failed to post restart-drain reply to Slack thread {0}", threadTs.Value);
        }
    }
}

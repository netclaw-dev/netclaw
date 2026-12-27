// -----------------------------------------------------------------------
// <copyright file="DiscordGatewayEvents.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
namespace Netclaw.Channels.Discord.Transport;

/// <summary>
/// The raw facts of the Discord channel that holds a message.
/// <see cref="DiscordNetGatewayLifecycleActor.ResolveChannelContext"/> selects the session address from them.
/// </summary>
/// <param name="ChannelId">The channel that holds the message. For a thread, this is the thread itself.</param>
/// <param name="ThreadParentChannelId">The parent channel of a thread. Null when the channel is not a thread.</param>
/// <param name="IsDirectMessage">Whether the channel is a direct message with one person.</param>
internal sealed record DiscordChannelFacts(
    DiscordReplyChannelId ChannelId,
    DiscordChannelId? ThreadParentChannelId,
    bool IsDirectMessage);

/// <summary>
/// A message as the Discord socket received it. The lifecycle actor adds the bot mention and the receive time, and then
/// publishes a <see cref="DiscordGatewayMessage"/>.
/// </summary>
/// <param name="IsUserMessage">False for a system message, such as a join notice. The actor does not publish it.</param>
internal sealed record DiscordReceivedMessage(
    DiscordMessageId MessageId,
    DiscordChannelFacts Channel,
    DiscordUserId SenderId,
    bool IsUserMessage,
    bool IsBotMessage,
    string Text,
    IReadOnlyList<DiscordFileReference> Attachments);

/// <summary>A button click as the Discord socket received it.</summary>
/// <param name="PromptMessageId">The message that holds the button.</param>
/// <param name="SenderId">The person who clicked. The requester check of an approval uses this ID.</param>
/// <param name="DeferAsync">
/// Acknowledges the click. Discord shows a failure to the person if it gets no acknowledgment in three seconds.
/// </param>
internal sealed record DiscordButtonClick(
    ulong InteractionId,
    string CustomId,
    DiscordUserId SenderId,
    DiscordMessageId PromptMessageId,
    DiscordChannelFacts Channel,
    Func<Task> DeferAsync);

/// <summary>The meaning of a <see cref="DiscordButtonClick"/>.</summary>
internal closed record DiscordButtonDecode
{
    /// <summary>The click answers an approval prompt.</summary>
    public sealed record ApprovalAnswer(DiscordGatewayInteraction Interaction) : DiscordButtonDecode;

    /// <summary>The custom ID does not name a call and an option.</summary>
    public sealed record UnreadableCustomId : DiscordButtonDecode;
}

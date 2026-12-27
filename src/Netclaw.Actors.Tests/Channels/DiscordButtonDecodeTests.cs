// -----------------------------------------------------------------------
// <copyright file="DiscordButtonDecodeTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Channels.Discord;
using Netclaw.Channels.Discord.Transport;
using Xunit;

namespace Netclaw.Actors.Tests.Channels;

public sealed class DiscordButtonDecodeTests
{
    // The channel context selects the session that gets the answer. A wrong thread key opens a cold session that has
    // no prompt, and the click has no effect.
    [Theory]
    [InlineData("333", "444", false, "444", "333")]
    [InlineData("111", null, true, "111", "111")]
    [InlineData("222", null, false, "222", "900")]
    public void A_click_answers_the_session_of_its_channel(
        string channelId, string? threadParentId, bool isDirectMessage, string expectedChannelId, string expectedThreadKey)
    {
        var parentId = threadParentId is null ? (DiscordChannelId?)null : new DiscordChannelId(threadParentId);
        var click = CreateClick(
            "call_abc|deny|",
            new DiscordChannelFacts(new DiscordReplyChannelId(channelId), parentId, isDirectMessage));

        var answer = Assert.IsType<DiscordButtonDecode.ApprovalAnswer>(DiscordNetGatewayLifecycleActor.DecodeButton(click));

        Assert.Equal(
            new DiscordGatewayInteraction(
                new DiscordChannelId(expectedChannelId),
                new DiscordThreadOrMessageId(expectedThreadKey),
                "call_abc",
                "deny",
                new DiscordUserId("700"),
                new DiscordMessageId("900"),
                new DiscordReplyChannelId(channelId)),
            answer.Interaction);
    }

    // An older daemon wrote the requester as the third field. The sender of the answer must stay the person who
    // clicked. If the third field became the sender, each click would pass the requester check.
    [Fact]
    public void The_requester_in_an_old_value_does_not_replace_the_person_who_clicked()
    {
        var click = CreateClick("call_abc|approve_once|123456789012345678", GuildChannel);

        var answer = Assert.IsType<DiscordButtonDecode.ApprovalAnswer>(DiscordNetGatewayLifecycleActor.DecodeButton(click));

        Assert.Equal("call_abc", answer.Interaction.CallId);
        Assert.Equal("approve_once", answer.Interaction.SelectedKey);
        Assert.Equal(new DiscordUserId("700"), answer.Interaction.SenderId);
    }

    [Theory]
    [InlineData("not-an-approval")]
    [InlineData("|deny|")]
    [InlineData("call_abc||")]
    public void A_custom_id_without_a_call_or_an_option_gives_no_answer(string customId)
        => Assert.IsType<DiscordButtonDecode.UnreadableCustomId>(
            DiscordNetGatewayLifecycleActor.DecodeButton(CreateClick(customId, GuildChannel)));

    private static DiscordChannelFacts GuildChannel { get; } =
        new(new DiscordReplyChannelId("222"), ThreadParentChannelId: null, IsDirectMessage: false);

    private static DiscordButtonClick CreateClick(string customId, DiscordChannelFacts channel) => new(
        InteractionId: 1,
        CustomId: customId,
        SenderId: new DiscordUserId("700"),
        PromptMessageId: new DiscordMessageId("900"),
        Channel: channel,
        DeferAsync: static () => Task.CompletedTask);
}

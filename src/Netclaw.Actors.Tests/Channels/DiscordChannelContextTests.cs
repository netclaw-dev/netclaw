// -----------------------------------------------------------------------
// <copyright file="DiscordChannelContextTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Channels.Discord;
using Netclaw.Channels.Discord.Transport;
using static Netclaw.Channels.Discord.Transport.DiscordNetGatewayLifecycleActor;
using Xunit;

namespace Netclaw.Actors.Tests.Channels;

public sealed class DiscordChannelContextTests
{
    [Fact]
    public void DM_messages_with_different_ids_produce_same_session_key()
    {
        var dm = new DiscordChannelFacts(new DiscordReplyChannelId("111"), ThreadParentChannelId: null, IsDirectMessage: true);

        var (_, _, threadOrMsg1) = ResolveChannelContext(dm, new DiscordMessageId("1001"));
        var (_, _, threadOrMsg2) = ResolveChannelContext(dm, new DiscordMessageId("1002"));

        Assert.Equal(threadOrMsg1, threadOrMsg2);
        Assert.Equal("111", threadOrMsg1.Value);
    }

    [Fact]
    public void Channel_messages_with_different_ids_produce_different_session_keys()
    {
        var guildChannel = new DiscordChannelFacts(new DiscordReplyChannelId("222"), ThreadParentChannelId: null, IsDirectMessage: false);

        var (_, _, threadOrMsg1) = ResolveChannelContext(guildChannel, new DiscordMessageId("2001"));
        var (_, _, threadOrMsg2) = ResolveChannelContext(guildChannel, new DiscordMessageId("2002"));

        Assert.NotEqual(threadOrMsg1, threadOrMsg2);
    }

    [Fact]
    public void Thread_messages_use_thread_channel_id_as_session_key()
    {
        var thread = new DiscordChannelFacts(new DiscordReplyChannelId("333"), new DiscordChannelId("444"), IsDirectMessage: false);

        var (channelId, _, threadOrMsg) = ResolveChannelContext(thread, new DiscordMessageId("3001"));

        Assert.Equal("444", channelId.Value);
        Assert.Equal("333", threadOrMsg.Value);
    }
}

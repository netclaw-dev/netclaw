// -----------------------------------------------------------------------
// <copyright file="MattermostReminderTargetResolverTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Actors.Reminders;
using Netclaw.Channels.Mattermost;
using Xunit;

namespace Netclaw.Actors.Tests.Channels;

public sealed class MattermostReminderTargetResolverTests
{
    private readonly MattermostReminderTargetResolver _resolver = new();

    [Fact]
    public async Task Resolves_at_prefixed_user_target_to_canonical_user_id()
    {
        var result = await _resolver.ResolveAsync(
            "@abcdefghijklmnopqrstuvwxyz",
            TestContext.Current.CancellationToken);

        var user = Assert.IsType<ReminderTargetResolution.User>(result);
        // The canonical form preserves the "@" prefix — Mattermost user IDs and
        // channel IDs are indistinguishable bare strings, so downstream consumers
        // (reminder prompt builder, send_channel_message dispatcher) need the
        // prefix to know which dispatch path to take.
        Assert.Equal("@abcdefghijklmnopqrstuvwxyz", user.Id);
    }

    [Fact]
    public async Task Rejects_bare_id_as_ambiguous()
    {
        // A bare 26-char ID could be a user or a channel; the resolver must not
        // guess, because guessing could deliver a reminder to the wrong audience.
        var result = await _resolver.ResolveAsync(
            "abcdefghijklmnopqrstuvwxyz",
            TestContext.Current.CancellationToken);

        var unresolved = Assert.IsType<ReminderTargetResolution.Unresolved>(result);
        Assert.Contains("Ambiguous", unresolved.Reason);
    }

    [Fact]
    public async Task Resolves_channel_prefix_to_channel_target()
    {
        var result = await _resolver.ResolveAsync(
            "channel:abcdefghijklmnopqrstuvwxyz",
            TestContext.Current.CancellationToken);

        var channel = Assert.IsType<ReminderTargetResolution.Channel>(result);
        // Canonical form preserves the "channel:" prefix; see the user-prefix test.
        Assert.Equal("channel:abcdefghijklmnopqrstuvwxyz", channel.Id);
    }

    [Fact]
    public async Task Rejects_short_non_mattermost_ids()
    {
        var result = await _resolver.ResolveAsync("@aaron", TestContext.Current.CancellationToken);

        var unresolved = Assert.IsType<ReminderTargetResolution.Unresolved>(result);
        Assert.Contains("Could not resolve Mattermost target", unresolved.Reason);
    }

    [Fact]
    public async Task Rejects_empty_target()
    {
        var result = await _resolver.ResolveAsync("", TestContext.Current.CancellationToken);

        var unresolved = Assert.IsType<ReminderTargetResolution.Unresolved>(result);
        Assert.Contains("required", unresolved.Reason);
    }

    [Fact]
    public async Task Rejects_invalid_channel_id()
    {
        var result = await _resolver.ResolveAsync("channel:short", TestContext.Current.CancellationToken);

        var unresolved = Assert.IsType<ReminderTargetResolution.Unresolved>(result);
        Assert.Contains("Invalid Mattermost channel ID", unresolved.Reason);
    }

    [Fact]
    public void Transport_is_mattermost()
    {
        Assert.Equal("mattermost", _resolver.Transport);
    }
}

// -----------------------------------------------------------------------
// <copyright file="ChannelAccessWriterMutationTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json.Nodes;
using Netclaw.Actors.Channels;
using Netclaw.Cli.Tests.Tui;
using Netclaw.Cli.Tui.Config;
using Netclaw.Cli.Tui.Wizard.Steps;
using Netclaw.Configuration;
using Xunit;

namespace Netclaw.Cli.MutationTests;

/// <summary>
/// The channel editor writes the keys that the daemon reads for its access decision. A save must keep the
/// access of each channel that the editor lists, and must close the access of a removed channel.
/// </summary>
public sealed class ChannelAccessWriterMutationTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("netclaw-channel-writer-").FullName;

    public void Dispose() => Directory.Delete(_home, recursive: true);

    // C999 has access as the default channel only. In AllowedChannelIds, other people in its thread
    // history get a higher audience.
    [Fact]
    public async Task A_save_keeps_the_default_channel_out_of_the_allow_list()
    {
        var slack = await SaveAsync("C111, C999");

        Assert.Equal(["C111"], slack["AllowedChannelIds"]!.AsArray().Select(static id => id!.GetValue<string>()));
        Assert.Equal("C999", slack["DefaultChannelId"]?.GetValue<string>());
    }

    [Fact]
    public async Task The_removal_of_the_default_channel_closes_its_access()
    {
        var slack = await SaveAsync("C111");

        Assert.Equal(["C111"], slack["AllowedChannelIds"]!.AsArray().Select(static id => id!.GetValue<string>()));
        Assert.Null(slack["DefaultChannelId"]);
    }

    // The daemon ignores this entry today. The editor does not list it, so a save must not delete it.
    // The added channel makes the save write the audiences: a save writes only the fields that changed.
    [Fact]
    public async Task A_save_keeps_an_audience_that_the_editor_does_not_list()
    {
        var slack = await SaveAsync("C111, C999, C333");

        Assert.NotNull(slack["ChannelAudiences"]?["C333"]);
        Assert.Equal("public", slack["ChannelAudiences"]?["C222"]?.GetValue<string>());
    }

    private async Task<JsonNode> SaveAsync(string channels)
    {
        var paths = new NetclawPaths(_home);
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath, """
            { "configVersion": 1, "Slack": { "Enabled": true, "DefaultChannelId": "C999", "AllowedChannelIds": ["C111"], "ChannelAudiences": { "C222": "public" } } }
            """);
        await File.WriteAllTextAsync(paths.SecretsPath, """
            { "configVersion": 1, "Slack": { "BotToken": "xoxb-made-up", "AppToken": "xapp-made-up" } }
            """);

        using var vm = new ChannelsConfigViewModel(paths, new FakeSlackProbe(), new FakeDiscordProbe(), new FakeMattermostProbe());
        vm.Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack).ChannelNamesInput = channels;
        Assert.True(await vm.SaveAsync(), vm.Status.Value.Text);

        return JsonNode.Parse(await File.ReadAllTextAsync(paths.NetclawConfigPath))!["Slack"]!;
    }
}

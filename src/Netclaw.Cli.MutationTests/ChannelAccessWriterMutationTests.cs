// -----------------------------------------------------------------------
// <copyright file="ChannelAccessWriterMutationTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json.Nodes;
using Netclaw.Actors.Channels;
using Netclaw.Cli.Tests.Tui;
using Netclaw.Cli.Tui.Config;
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

    // The name in AllowedChannelIds admits nothing, but a later lookup would change it to the channel ID.
    [Fact]
    public async Task The_removal_of_the_default_channel_also_deletes_its_name_from_the_allow_list()
    {
        var slack = await SaveAsync("C111", """ "DefaultChannelName": "general", "AllowedChannelIds": ["C111", "general"] """);

        Assert.Equal(["C111"], slack["AllowedChannelIds"]!.AsArray().Select(static id => id!.GetValue<string>()));
        Assert.Null(slack["DefaultChannelName"]);
    }

    // The daemon ignores this entry today. The editor does not list it, so a save must not delete it.
    [Fact]
    public async Task An_added_channel_changes_no_other_entry()
    {
        var slack = await SaveAsync("C111, C999, C333");

        Assert.Equal(["C111", "C333"], slack["AllowedChannelIds"]!.AsArray().Select(static id => id!.GetValue<string>()));
        Assert.NotNull(slack["ChannelAudiences"]?["C333"]);
        Assert.Equal("public", slack["ChannelAudiences"]?["C222"]?.GetValue<string>());
    }

    [Fact]
    public async Task The_removal_of_a_channel_deletes_its_entries()
    {
        var slack = await SaveAsync("C999");

        Assert.Null(slack["AllowedChannelIds"]);
        Assert.Null(slack["ChannelAudiences"]?["C111"]);
    }

    // The editor shows "#C333" as C333, and it has no row for "dm".
    [Fact]
    public async Task The_removal_of_a_channel_deletes_each_form_of_its_ID_only()
    {
        var slack = await SaveAsync("C222, C333", """ "AllowedChannelIds": ["C111", "#C111", "C222", "#C333", "dm"] """);

        Assert.Equal(["C222", "#C333", "dm"], slack["AllowedChannelIds"]!.AsArray().Select(static id => id!.GetValue<string>()));
    }

    private const string TwoChannels =
        """ "DefaultChannelId": "C999", "AllowedChannelIds": ["C111"], "ChannelAudiences": { "C111": "team", "C222": "public" } """;

    // Changes the list of the editor to the given channels with the actions of the operator.
    private async Task<JsonNode> SaveAsync(string channels, string stored = TwoChannels)
    {
        var paths = new NetclawPaths(_home);
        paths.EnsureDirectoriesExist();
        await File.WriteAllTextAsync(paths.NetclawConfigPath, $$"""{ "configVersion": 1, "Slack": { "Enabled": true, {{stored}} } }""");
        await File.WriteAllTextAsync(paths.SecretsPath, """
            { "configVersion": 1, "Slack": { "BotToken": "xoxb-made-up", "AppToken": "xapp-made-up" } }
            """);

        using var vm = new ChannelsConfigViewModel(paths, new FakeSlackProbe(), new FakeDiscordProbe(), new FakeMattermostProbe());
        vm.OpenAdapterManagement(ChannelType.Slack);
        var wanted = channels.Split(", ");
        foreach (var removed in Listed(vm).Except(wanted).ToList())
        {
            vm.MoveChannelRow(Listed(vm).IndexOf(removed) - vm.ChannelRowIndex);
            vm.RemoveSelectedChannel();
            AssertSaved(vm);
        }

        foreach (var added in wanted.Except(Listed(vm)).ToList())
        {
            vm.BeginAddChannel();
            vm.AddChannelInput = added;
            await vm.AddChannelFromInputAsync();
            AssertSaved(vm);
        }

        // Without an edit of the list, a confirmation of the direct messages saves the setup as it is.
        if (!vm.IsSaved.Value)
        {
            vm.BeginDirectMessages();
            vm.ApplyDirectMessages();
            AssertSaved(vm);
        }

        Assert.Equal(wanted.Order(), Listed(vm).Order());

        return JsonNode.Parse(await File.ReadAllTextAsync(paths.NetclawConfigPath))!["Slack"]!;
    }

    private static List<string> Listed(ChannelsConfigViewModel vm)
        => [.. vm.GetChannelRows().Where(static row => !row.IsAction && !row.IsDirectMessage).Select(static row => row.Id)];

    private static void AssertSaved(ChannelsConfigViewModel vm)
        => Assert.True(vm.IsSaved.Value && vm.Status.Value.Tone == ConfigStatusTone.Success, vm.Status.Value.Text);
}

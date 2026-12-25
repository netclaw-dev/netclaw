// -----------------------------------------------------------------------
// <copyright file="ChannelsConfigViewModelTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Net;
using System.Text.Json;
using Netclaw.Actors.Channels;
using Netclaw.Channels.Slack;
using Netclaw.Cli.Config;
using Netclaw.Cli.Discord;
using Netclaw.Cli.Mattermost;
using Netclaw.Cli.Tests.Tui;
using Netclaw.Cli.Tui.Config;
using Netclaw.Cli.Tui.Wizard;
using Netclaw.Cli.Tui.Wizard.Steps;
using Netclaw.Configuration;
using Netclaw.Tests.Utilities;
using Xunit;

namespace Netclaw.Cli.Tests.Tui.Config;

public sealed class ChannelsConfigViewModelTests : IDisposable
{
    private readonly DisposableTempDir _dir = new();
    private readonly NetclawPaths _paths;

    public static TheoryData<ChannelType, string, string[]> ResetConnectionCases { get; } = new()
    {
        { ChannelType.Slack, "Slack", ["Slack.BotToken", "Slack.AppToken"] },
        { ChannelType.Discord, "Discord", ["Discord.BotToken"] },
        { ChannelType.Mattermost, "Mattermost", ["Mattermost.BotToken"] }
    };

    public static TheoryData<ChannelType> ChannelTypes { get; } = new()
    {
        ChannelType.Slack,
        ChannelType.Discord,
        ChannelType.Mattermost
    };

    public ChannelsConfigViewModelTests()
    {
        _paths = new NetclawPaths(_dir.Path);
        _paths.EnsureDirectoriesExist();
    }

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Channels_editor_hosts_original_channel_picker_adapters()
    {
        using var vm = CreateViewModel();

        var labels = vm.Step.Adapters.Select(static item => item.DisplayName).ToArray();

        Assert.Equal(["Slack", "Discord", "Mattermost"], labels);
    }

    [Fact]
    public void Constructor_with_unparseable_posture_fails_closed_without_throwing()
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Security": { "DeploymentPosture": "NotARealPosture" } }
            """);

        // Before the fix LoadDeploymentPosture threw InvalidOperationException, making the entire
        // Channels page inaccessible on a value the Security page reads without crashing. It now fails
        // closed to Public via the shared DeploymentPostureReader instead of throwing at construction.
        var exception = Record.Exception(() => CreateViewModel().Dispose());

        Assert.Null(exception);
    }

    [Fact]
    public void Channels_editor_validator_maps_static_errors_to_fields()
    {
        var model = new ChannelsEditorModel
        {
            Slack =
            {
                Enabled = true,
                BotTokenDraft = "not-a-slack-token",
                HasPersistedAppToken = true,
            }
        };
        var validator = new ChannelsEditorValidationAdapter();

        var result = validator.Validate(model);

        var issue = Assert.Single(result.IssuesFor(ChannelsEditorFieldPaths.SlackBotToken));
        Assert.Equal(ChannelsEditorValidationMessages.SlackBotTokenPrefix, issue.Message);
    }

    [Fact]
    public void Existing_config_prefills_picker_and_adapter_drafts()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        using var vm = CreateViewModel();

        var slack = vm.Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack);
        var mattermost = vm.Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost);

        Assert.True(vm.Step.IsAdapterEnabled(ChannelType.Slack));
        Assert.False(vm.Step.IsAdapterEnabled(ChannelType.Discord));
        Assert.True(vm.Step.IsAdapterEnabled(ChannelType.Mattermost));
        Assert.Equal("3 channels, 2 users", vm.Step.GetAdapterSummary(0));
        Assert.Equal("disabled, saved setup", vm.Step.GetAdapterSummary(1));
        Assert.Equal("1 channel (1 without an ID)", vm.Step.GetAdapterSummary(2));
        Assert.True(slack.HasPersistedBotToken);
        Assert.True(slack.HasPersistedAppToken);
        Assert.Equal("C01, C02, C03", slack.ChannelNamesInput);
        Assert.Equal("U01, U02", slack.AllowedUserIdsInput);
        Assert.Equal("https://mattermost.example.com", mattermost.ServerUrl);
        Assert.True(mattermost.HasPersistedBotToken);
    }

    [Fact]
    public async Task Save_preserves_blank_existing_secrets_and_updates_config()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        using var vm = CreateViewModel();
        var slack = vm.Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack);
        slack.ChannelNamesInput = "C09";
        slack.AllowedUserIdsInput = "U09";

        await vm.SaveAsync(TestContext.Current.CancellationToken);

        var config = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.AllowedChannelIds", out var channelsRaw));
        Assert.Equal(["C09"], ToStringArray(channelsRaw));
        Assert.False(ConfigFileHelper.TryGetPathValue(config, "Slack.DefaultChannelId", out _));
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.AllowedUserIds", out var usersRaw));
        Assert.Equal(["U09"], ToStringArray(usersRaw));

        var secrets = ConfigFileHelper.LoadJsonDict(_paths.SecretsPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(secrets, "Slack.BotToken", out var botToken));
        Assert.Equal("xoxb-test", ConfigFileHelper.DecryptIfEncrypted(_paths, botToken?.ToString()));
        Assert.True(ConfigFileHelper.TryGetPathValue(secrets, "Slack.AppToken", out var appToken));
        Assert.Equal("xapp-test", ConfigFileHelper.DecryptIfEncrypted(_paths, appToken?.ToString()));
    }

    // Older versions saved a copy of the first allowed channel as DefaultChannelId, and the runtime
    // admits that channel too. The removal of the channel in the editor must close its access.
    [Theory]
    [MemberData(nameof(ChannelTypes))]
    public async Task Removed_channel_loses_access_when_the_file_has_an_old_DefaultChannelId_copy(ChannelType type)
    {
        var removed = ChannelIdFor(type, "111");
        var kept = ChannelIdFor(type, "222");
        WriteOneChannelConfig(type, allowed: [removed, kept], defaultId: removed);
        WriteAllChannelSecrets();
        Assert.True(DaemonChannelAccess.Load(_paths).Allows(type, removed));
        using var vm = CreateViewModel();
        SetChannels(vm, type, kept);

        Assert.True(await vm.SaveAsync(TestContext.Current.CancellationToken));

        var access = DaemonChannelAccess.Load(_paths);
        Assert.False(access.Allows(type, removed));
        Assert.True(access.Allows(type, kept));
    }

    // An operator can set DefaultChannelId by hand to a channel that AllowedChannelIds does not list.
    [Theory]
    [MemberData(nameof(ChannelTypes))]
    public async Task Hand_set_DefaultChannelId_keeps_its_access_after_a_save(ChannelType type)
    {
        var listed = ChannelIdFor(type, "111");
        var handSet = ChannelIdFor(type, "999");
        WriteOneChannelConfig(type, allowed: [listed], defaultId: handSet);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();

        Assert.True(await vm.SaveAsync(TestContext.Current.CancellationToken));

        var access = DaemonChannelAccess.Load(_paths);
        Assert.True(access.Allows(type, listed));
        Assert.True(access.Allows(type, handSet));
    }

    // The operator can edit the saved setup of a disabled channel. The editor reports a save, so the
    // edit must reach the file. Here the removed channel must stay closed after a later enable.
    [Theory]
    [MemberData(nameof(ChannelTypes))]
    public void Channel_removed_while_the_adapter_is_disabled_stays_removed_after_enable(ChannelType type)
    {
        var removed = ChannelIdFor(type, "111");
        var kept = ChannelIdFor(type, "222");
        WriteOneChannelConfig(type, allowed: [removed, kept], defaultId: removed, enabled: false);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(type);
        Assert.Equal(removed, vm.GetChannelRows()[vm.ChannelRowIndex].Id);

        vm.RemoveSelectedChannel();
        Assert.False(StoredEnabled(type));
        ActivateMenuAction(vm, type, ChannelsManagementAction.ToggleEnabled);

        Assert.True(StoredEnabled(type));
        var access = DaemonChannelAccess.Load(_paths);
        Assert.False(access.Allows(type, removed));
        Assert.True(access.Allows(type, kept));
    }

    // A save of one channel type, or a plain toggle, must not rewrite the saved setup of a disabled type.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Disabled_adapter_without_an_edit_keeps_its_stored_section(bool disableSlackFirst)
    {
        const string storedDiscord = """{"Enabled":false,"AllowedChannelIds":["111"],"DefaultChannelId":"999","AllowDirectMessages":true}""";
        File.WriteAllText(_paths.NetclawConfigPath,
            $$"""
            { "configVersion": 1, "Slack": { "Enabled": true, "AllowedChannelIds": ["C01", "C02"] }, "Discord": {{storedDiscord}} }
            """);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();

        if (disableSlackFirst)
        {
            ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ToggleEnabled);
        }

        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.RemoveSelectedChannel();

        using var config = JsonDocument.Parse(File.ReadAllText(_paths.NetclawConfigPath));
        Assert.Equal(storedDiscord, JsonSerializer.Serialize(config.RootElement.GetProperty("Discord")));
        Assert.Equal("C02", Assert.Single(config.RootElement.GetProperty("Slack").GetProperty("AllowedChannelIds").EnumerateArray()).GetString());
    }

    public static TheoryData<ChannelType, string, string[], string[]> UserListEdits()
    {
        var cases = new TheoryData<ChannelType, string, string[], string[]>();
        foreach (var type in new[] { ChannelType.Slack, ChannelType.Discord, ChannelType.Mattermost })
            foreach (var posture in new[] { "Personal", "Team", "Public" })
                foreach (var (before, after) in new (string[], string[])[] { ([], []), (["U1"], ["U1"]), (["U1"], []), ([], ["U1"]), (["U1"], ["U1", "U2"]) })
                    cases.Add(type, posture, before, after);
        return cases;
    }

    // A hand-written file can lack audiences. The daemon then derives one for each conversation, from the
    // sender and the allow lists. A save must not freeze a derived value: the daemon must give what it
    // gives for the same file with only the user list changed. The screen must show the same value.
    [Theory]
    [MemberData(nameof(UserListEdits))]
    public void Edit_of_the_users_leaves_missing_audiences_to_the_daemon(ChannelType type, string posture, string[] usersBefore, string[] usersAfter)
    {
        var listed = ChannelIdFor(type, "111");
        var defaultOnly = ChannelIdFor(type, "999");
        WriteOneChannelConfig(type, allowed: [listed], defaultId: defaultOnly, posture: posture, users: usersAfter, allowDirectMessages: true);
        var expected = Audiences();
        WriteOneChannelConfig(type, allowed: [listed], defaultId: defaultOnly, posture: posture, users: usersBefore, allowDirectMessages: true);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(type);

        vm.BeginAllowedUsers();
        vm.AllowedUsersInput = string.Join(", ", usersAfter);
        vm.ApplyAllowedUsers();

        Assert.Equal(ConfigStatusTone.Success, vm.Status.Value.Tone);
        Assert.Equal(expected, Audiences());
        var shown = vm.GetChannelRows(includeAddAction: false).ToDictionary(static row => row.Id, static row => row.Audience);
        Assert.Equal((expected.Listed, expected.DefaultOnly, expected.DirectMessage), (shown[listed], shown[defaultOnly], shown["dm"]));

        // The history of a thread can hold messages from people who are not allowed users.
        (TrustAudience Listed, TrustAudience DefaultOnly, TrustAudience DirectMessage, TrustAudience OtherSender) Audiences()
        {
            var access = DaemonChannelAccess.Load(_paths);
            var sender = usersAfter.FirstOrDefault() ?? "U-other";
            return (access.AudienceOf(type, listed, sender, isDirectMessage: false),
                access.AudienceOf(type, defaultOnly, sender, isDirectMessage: false),
                access.AudienceOf(type, "D0123", sender, isDirectMessage: true),
                access.HistoryAudienceOfOtherSender(type, defaultOnly));
        }
    }

    // The init wizard writes "dm": "personal" for one allowed user. A second user must not get it.
    [Theory]
    [InlineData("Team", "", TrustAudience.Team)]
    [InlineData("Team", "U1, U2", TrustAudience.Team)]
    [InlineData("Public", "", TrustAudience.Public)]
    [InlineData("Public", "U1, U2", TrustAudience.Public)]
    [InlineData("Personal", "", TrustAudience.Personal)]
    [InlineData("Team", "U2", TrustAudience.Personal)]
    public void Personal_direct_messages_of_a_single_user_follow_the_user_list(string posture, string users, TrustAudience expected)
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"], posture: posture, users: ["U1"], allowDirectMessages: true, audiences: """{"C111":"team","dm":"personal"}""");
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);

        vm.BeginAllowedUsers();
        vm.AllowedUsersInput = users;
        vm.ApplyAllowedUsers();

        var sender = users.Split(", ")[^1] is { Length: > 0 } last ? last : "U-other";
        Assert.Equal(expected, DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "D0123", sender, isDirectMessage: true));
        Assert.Equal(expected != TrustAudience.Personal, vm.Status.Value.Text.Contains($"Direct messages changed from Personal to {expected}", StringComparison.Ordinal));
    }

    // The operator chose Personal for more than one user. An edit of that list is not a reason to change it.
    [Fact]
    public void Personal_direct_messages_that_the_operator_chose_for_two_users_stay()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"], posture: "Team", users: ["U1", "U2"], allowDirectMessages: true, audiences: """{"dm":"personal"}""");
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);

        vm.BeginAllowedUsers();
        vm.AllowedUsersInput = "U1, U2, U3";
        vm.ApplyAllowedUsers();

        Assert.Equal(TrustAudience.Personal, DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "D0123", "U3", isDirectMessage: true));
    }

    // The runtime matches channel IDs only, so a name must resolve before the editor reports it as added.
    [Theory]
    [MemberData(nameof(ChannelTypes))]
    public async Task Name_added_to_a_disabled_adapter_is_saved_as_its_ID(ChannelType type)
    {
        var stored = ChannelIdFor(type, "11111111111111111");
        var resolved = ChannelIdFor(type, "222");
        WriteOneChannelConfig(type, allowed: [stored], enabled: false);
        WriteAllChannelSecrets();
        using var vm = ViewModelResolving(type, "general", resolved);

        await AddChannel(vm, type, "general");

        Assert.False(StoredEnabled(type));
        Assert.Contains(resolved, PersistedChannels(type));
        Assert.DoesNotContain("general", PersistedChannels(type));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Name_that_does_not_resolve_is_not_added_to_a_disabled_adapter(bool hasCredentials)
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"], enabled: false);
        if (hasCredentials)
            WriteAllChannelSecrets();
        using var vm = ViewModelUnresolved(ChannelType.Slack, "no-such-channel");

        await AddChannel(vm, ChannelType.Slack, "no-such-channel");

        Assert.Equal(["C111"], PersistedChannels(ChannelType.Slack));
        Assert.Equal(ConfigStatusTone.Warning, vm.Status.Value.Tone);
        Assert.Contains("no-such-channel", vm.Status.Value.Text, StringComparison.Ordinal);
    }

    // The daemon uses DefaultChannelName only when there is no DefaultChannelId.
    [Fact]
    public void Removed_default_channel_does_not_open_the_stored_default_name()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"], defaultId: "C999", defaultName: "general");
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);
        Assert.Equal(["C111", "C999"], vm.GetChannelRows(includeAddAction: false).Select(static row => row.Id));

        vm.MoveChannelRow(1);
        vm.RemoveSelectedChannel();

        var slack = DaemonChannelAccess.Load(_paths).Slack;
        Assert.Null(slack.DefaultChannelId);
        Assert.Null(slack.DefaultChannelName);
        Assert.Equal(["C111"], slack.AllowedChannelIds);
    }

    // The ID keeps the role of the name: a default channel gives Team only to an allowed user.
    [Theory]
    [InlineData("[]", null, TrustAudience.Public)]
    [InlineData("[\"C999\"]", null, TrustAudience.Team)]
    [InlineData("[]", """{"C999":"personal"}""", TrustAudience.Personal)]
    public async Task Default_channel_name_becomes_its_ID_with_the_same_access(string allowed, string? audiences, TrustAudience expected)
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: JsonSerializer.Deserialize<string[]>(allowed)!, defaultName: "general", audiences: audiences);
        WriteAllChannelSecrets();
        using var vm = ViewModelResolving(ChannelType.Slack, "general", "C999");

        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);

        var access = DaemonChannelAccess.Load(_paths);
        Assert.Null(access.Slack.DefaultChannelName);
        Assert.True(access.Allows(ChannelType.Slack, "C999"));
        Assert.Equal(expected, access.AudienceOf(ChannelType.Slack, "C999", "U-other", isDirectMessage: false));
    }

    // The daemon looks up DefaultChannelName itself. A failed lookup in the editor does not show that the
    // name is wrong, so the name must stay when the operator adds a different channel.
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Stored_default_channel_name_stays_when_the_lookup_fails(bool enabled, bool hasCredentials)
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"], enabled: enabled, defaultName: "general");
        if (hasCredentials)
            WriteAllChannelSecrets();
        using var vm = CreateViewModel(slackProbe: new FakeSlackProbe
        {
            NextResolutionResult = new SlackChannelResolutionResult(false, "token_revoked", [], [])
        });

        await AddChannel(vm, ChannelType.Slack, "C222, typed-name");

        var slack = DaemonChannelAccess.Load(_paths).Slack;
        Assert.Equal("general", slack.DefaultChannelName);
        Assert.Equal(["C111", "C222"], slack.AllowedChannelIds);
        Assert.Contains("Dropped #typed-name", vm.Status.Value.Text, StringComparison.Ordinal);
    }

    // The editor has no row for one direct message, and it does not show an empty user ID. An edit of
    // another field must not change either: an empty ID in the list denies every sender.
    [Fact]
    public void Edit_keeps_the_stored_values_that_the_editor_does_not_show()
    {
        const string stored = """{"D0123":"public","C111":"team","dm":"personal"}""";
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111", "C222"], users: [""], allowDirectMessages: true, audiences: stored);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);

        vm.RemoveSelectedChannel();

        var slack = DaemonChannelAccess.Load(_paths).Slack;
        Assert.Equal(["C222"], slack.AllowedChannelIds);
        Assert.Equal([""], slack.AllowedUserIds);
        Assert.Equal(["D0123", "dm"], slack.ChannelAudiences.Keys.Order(StringComparer.Ordinal));
    }

    // An explicit false stops the Slack channel, so an edit of Slack repairs it. The edit adds no
    // SocketMode key, and it does not touch an existing true.
    [Theory]
    [InlineData("", false)]
    [InlineData("\"SocketMode\": true,", true)]
    [InlineData("\"SocketMode\": false,", false)]
    [InlineData("\"socketMode\": false,", false)]
    public async Task Slack_edit_gives_socket_mode_without_a_new_key(string storedSocketMode, bool keyRemains)
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            $$"""
            { "configVersion": 1, "Slack": { "Enabled": true, {{storedSocketMode}} "AllowedChannelIds": ["C01"] } }
            """);
        WriteChannelSecrets();
        using var vm = CreateViewModel();
        SetChannels(vm, ChannelType.Slack, "C02");

        Assert.True(await vm.SaveAsync(TestContext.Current.CancellationToken));

        Assert.True(DaemonChannelAccess.Load(_paths).Slack.SocketMode);
        Assert.Equal(keyRemains, File.ReadAllText(_paths.NetclawConfigPath).Contains("socketMode", StringComparison.OrdinalIgnoreCase));
    }

    // The daemon applies the rules of the ID, and the file has one already. An audience on the name row
    // has no effect, so the editor must not report it as saved.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rule_on_an_unresolved_default_name_is_refused(bool enabled)
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: [], enabled: enabled, posture: "Team", defaultName: "general", audiences: """{"C999":"personal"}""");
        WriteAllChannelSecrets();
        var before = File.ReadAllText(_paths.NetclawConfigPath);
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);
        Assert.Equal("general", vm.GetChannelRows()[vm.ChannelRowIndex].Id);

        vm.ChangeSelectedChannelAudience(1);
        Assert.Equal(ConfigStatusTone.Error, vm.Status.Value.Tone);
        vm.ToggleSelectedChannelMentionRequired();

        Assert.Equal(ConfigStatusTone.Error, vm.Status.Value.Tone);
        Assert.Equal(before, File.ReadAllText(_paths.NetclawConfigPath));
    }

    // The file can still have the audience of a channel that the operator removed by hand.
    [Fact]
    public async Task Channel_added_by_name_gets_the_audience_that_the_editor_shows()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"], posture: "Public", audiences: """{"C222":"personal"}""");
        WriteAllChannelSecrets();
        using var vm = ViewModelResolving(ChannelType.Slack, "general", "C222");

        await AddChannel(vm, ChannelType.Slack, "general");

        var shown = vm.GetChannelRows().Single(static row => row.Id == "C222").Audience;
        Assert.Equal(TrustAudience.Public, shown);
        Assert.Equal(shown, DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "C222", "U1", isDirectMessage: false));
    }

    // The lookup of the display names can end after the operator removed a channel.
    [Theory]
    [InlineData("C111", null, null, "C111")]
    [InlineData("C222", "C111", null, "C111")]
    [InlineData("C222", null, "general", "general")]
    public async Task Channel_removed_during_a_lookup_stays_removed(string allowed, string? defaultId, string? defaultName, string removed)
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: [allowed, "typed"], defaultId: defaultId, defaultName: defaultName);
        WriteAllChannelSecrets();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new FakeSlackProbe
        {
            ReleaseResolve = release.Task,
            ResolveByName = new Dictionary<string, string> { ["C111"] = "C111", ["C222"] = "C222", ["general"] = "C111", ["typed"] = "C333" }
        };
        using var vm = CreateViewModel(slackProbe: probe);
        vm.OpenAdapterManagement(ChannelType.Slack);
        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);
        await probe.ResolveEntered;

        var row = vm.GetChannelRows().Select(static row => row.Id).ToList().IndexOf(removed);
        vm.MoveChannelRow(row - vm.ChannelRowIndex);
        vm.RemoveSelectedChannel();
        release.SetResult();
        await SettleBackgroundLabelRefreshAsync(vm);

        var access = DaemonChannelAccess.Load(_paths);
        Assert.False(access.Allows(ChannelType.Slack, "C111"));
        Assert.Null(access.Slack.DefaultChannelName);
        Assert.True(access.Allows(ChannelType.Slack, "C333"));
    }

    // A lookup can take 30 s, and the operator does not wait for it. Each edit in that time must reach the
    // file, for the type that was open.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Edits_during_a_lookup_are_saved_for_the_type_that_is_open(bool reset)
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Slack": { "Enabled": true, "AllowedChannelIds": ["C111"] }, "Discord": { "Enabled": true, "AllowedChannelIds": ["11111111111111111", "22222222222222222"] } }
            """);
        WriteAllChannelSecrets();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new FakeSlackProbe { ReleaseResolve = release.Task, ResolveByName = new Dictionary<string, string>() };
        using var vm = CreateViewModel(slackProbe: probe);
        var firstLookup = AddChannel(vm, ChannelType.Slack, "C222");

        if (reset)
            ConfirmReset(vm, ChannelType.Slack);
        else
            _ = AddChannel(vm, ChannelType.Slack, "C333");
        ActivateMenuAction(vm, ChannelType.Discord, ChannelsManagementAction.ManageChannels);
        vm.RemoveSelectedChannel();
        release.SetResult();
        await firstLookup;
        await vm.PendingLookups;

        Assert.Equal(["22222222222222222"], PersistedChannels(ChannelType.Discord));
        Assert.Equal(reset ? [] : ["C111", "C222", "C333"], PersistedChannels(ChannelType.Slack));
        Assert.Equal("Discord", vm.ActiveAdapterName);
    }

    // The daemon derives the audience of direct messages from the users. A confirmation without a change
    // must not store it: with an empty list everyone can send them.
    [Theory]
    [InlineData(null)]
    [InlineData("""{"dm":"team"}""")]
    public void Direct_messages_open_to_everyone_get_the_default_of_the_posture(string? audiences)
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"], posture: "Public", users: ["U1", "U2"], allowDirectMessages: true, audiences: audiences);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);

        vm.BeginDirectMessages();
        vm.ApplyDirectMessages();
        vm.BeginAllowedUsers();
        vm.AllowedUsersInput = "";
        vm.ApplyAllowedUsers();

        Assert.Equal(TrustAudience.Public, DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "D0123", "U-other", isDirectMessage: true));
    }

    // A listed channel can also be the default channel, in a form that the daemon does not match.
    [Theory]
    [InlineData("#C111", null)]
    [InlineData(null, "C111")]
    public async Task Listed_channel_that_is_also_the_default_stays_editable(string? defaultId, string? defaultName)
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"], posture: "Team", defaultId: defaultId, defaultName: defaultName, audiences: """{"C111":"public"}""");
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();

        await AddChannel(vm, ChannelType.Slack, "C222");

        Assert.Equal(["C111", "C222"], PersistedChannels(ChannelType.Slack));
        vm.MoveChannelRow(-1);
        Assert.Equal(("C111", TrustAudience.Public), (vm.GetChannelRows()[vm.ChannelRowIndex].Id, vm.GetChannelRows()[vm.ChannelRowIndex].Audience));

        vm.ChangeSelectedChannelAudience(-1);

        Assert.Equal(TrustAudience.Team, DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "C111", "U1", isDirectMessage: false));
    }

    // The daemon reads "DM" and "dm" as one key, and it refuses a file that has both.
    [Fact]
    public void Direct_message_audience_replaces_another_letter_case()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"], posture: "Team", users: ["U1", "U2"], allowDirectMessages: true, audiences: """{"DM":"personal"}""");
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);

        vm.BeginDirectMessages();
        vm.ChangeDirectMessageAudience(1);
        vm.ApplyDirectMessages();

        var shown = vm.GetChannelRows().Single(static row => row.IsDirectMessage).Audience;
        Assert.Equal(shown, DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "D0123", "U1", isDirectMessage: true));
        Assert.Equal(["dm"], DaemonChannelAccess.Load(_paths).Slack.ChannelAudiences.Keys.Where(static key => key.Equals("dm", StringComparison.OrdinalIgnoreCase)));
    }

    // The editor shows " U1" as "U1", but the daemon does not match it. A confirmation must store the value that
    // the screen shows. The daemon admits nobody for [""], and the editor shows an empty page for it.
    [Theory]
    [InlineData(" U1", "U1", ConfigStatusTone.Success)]
    [InlineData("", "", ConfigStatusTone.Error)]
    internal void Confirmed_users_without_an_edit(string stored, string expected, ConfigStatusTone tone)
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"], users: [stored]);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);

        vm.BeginAllowedUsers();
        vm.ApplyAllowedUsers();

        Assert.Equal([expected], DaemonChannelAccess.Load(_paths).Slack.AllowedUserIds);
        Assert.Equal(tone, vm.Status.Value.Tone);
    }

    [Fact]
    public void Cleared_user_list_leaves_no_stored_form_of_the_ID()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"], users: ["#U1", "U2 , U3"]);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageUsers);

        vm.AllowedUsersInput = "U3";
        vm.ApplyAllowedUsers();
        Assert.Equal(["U3"], DaemonChannelAccess.Load(_paths).Slack.AllowedUserIds);

        vm.AllowedUsersInput = "";
        vm.ApplyAllowedUsers();
        Assert.Empty(DaemonChannelAccess.Load(_paths).Slack.AllowedUserIds);
    }

    // One stored text can have two channels. The daemon ignores the text, and the editor has a row for each channel.
    [Fact]
    public async Task Edit_of_one_channel_keeps_the_other_channel_of_the_same_text()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111, C222", "general, C444"], audiences: """{ "C222": "public" }""");
        WriteAllChannelSecrets();
        using var vm = ViewModelResolving(ChannelType.Slack, "general", "C333");
        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.Screen.Value = ChannelsConfigScreen.ChannelPermissions;

        vm.RemoveSelectedChannel();
        Assert.Equal(["general, C444", "C222"], PersistedChannels(ChannelType.Slack));
        Assert.Equal(TrustAudience.Public, DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "C222", "U1", isDirectMessage: false));

        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);
        Assert.Equal(["C222", "C333", "C444"], PersistedChannels(ChannelType.Slack).Order());
        Assert.Equal(["C222", "C333", "C444"], vm.GetChannelRows(includeAddAction: false).Select(static row => row.Id).Order());
    }

    // The list shows C111 for each of these texts, and the daemon admits no channel for them.
    [Theory]
    [InlineData("#C111", "C111")]
    [InlineData(" C111", "general")]
    [InlineData("c111", "C111")]
    public async Task Added_channel_replaces_a_stored_text_that_the_daemon_ignores(string stored, string typed)
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: [stored], posture: "Public", audiences: $$"""{ "{{stored.Trim(' ', '#')}}": "public" }""");
        WriteAllChannelSecrets();
        using var vm = ViewModelResolving(ChannelType.Slack, "general", "C111");

        await AddChannel(vm, ChannelType.Slack, typed);

        Assert.Equal(["C111"], PersistedChannels(ChannelType.Slack));
        Assert.Equal(TrustAudience.Public, DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "C111", "U1", isDirectMessage: false));
    }

    // The daemon ignores the letter case of a rule key. A rule for "c111" would replace the one of C111.
    [Theory]
    [InlineData("C111", "c111")]
    [InlineData("C222", "c111")]
    [InlineData("C111", "c111, C222")]
    public async Task ID_in_lower_case_does_not_replace_the_rules_of_the_channel(string allowed, string typed)
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            $$"""
            {
              "configVersion": 1,
              "Slack": {
                "Enabled": true, "AllowedChannelIds": ["{{allowed}}"],
                "ChannelAudiences": { "C111": "public" }, "MentionRequiredInThreadByChannel": { "C111": true }
              }
            }
            """);
        WriteAllChannelSecrets();
        using var vm = ViewModelUnresolved(ChannelType.Slack, "c111");

        await AddChannel(vm, ChannelType.Slack, typed);

        var access = DaemonChannelAccess.Load(_paths);
        Assert.Equal(TrustAudience.Public, access.AudienceOf(ChannelType.Slack, "C111", "U1", isDirectMessage: false));
        Assert.True(access.Slack.MentionRequiredInThreadFor("C111"));
    }

    [Fact]
    public void Misspelled_copy_of_a_listed_ID_has_no_row()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["c111", "C111"], audiences: """{ "C111": "public" }""");
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();

        Assert.Equal(["C111"], RowsOf(vm, ChannelType.Slack));

        vm.Screen.Value = ChannelsConfigScreen.ChannelPermissions;
        vm.RemoveSelectedChannel();
        Assert.Empty(PersistedChannels(ChannelType.Slack));
    }

    // The default channel is Public without an entry in the list. An exact entry would make it Team.
    [Fact]
    public async Task Added_name_of_the_default_channel_keeps_its_audience()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111", "#C999"], defaultId: "C999");
        WriteAllChannelSecrets();
        using var vm = ViewModelResolving(ChannelType.Slack, "general", "C999");

        await AddChannel(vm, ChannelType.Slack, "general");

        Assert.Equal(TrustAudience.Public, DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "C999", "U1", isDirectMessage: false));
    }

    // The editor has no row for C999 before the lookup, so the operator sees only the audience of the name.
    [Fact]
    public async Task Lookup_does_not_give_more_than_the_row_of_the_name_showed()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["general"], posture: "Public", audiences: """{ "general": "public", "C999": "personal" }""");
        WriteAllChannelSecrets();
        using var vm = ViewModelResolving(ChannelType.Slack, "general", "C999");

        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);

        Assert.True(DaemonChannelAccess.Load(_paths).Allows(ChannelType.Slack, "C999"));
        Assert.Equal(TrustAudience.Public, DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "C999", "U1", isDirectMessage: false));
    }

    // An explicit false stops Slack. The lookup runs when the operator only opens the list.
    [Fact]
    public async Task Lookup_does_not_start_a_stopped_Slack()
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Slack": { "Enabled": true, "SocketMode": false, "AllowedChannelIds": ["general"] } }
            """);
        WriteAllChannelSecrets();
        using var vm = ViewModelResolving(ChannelType.Slack, "general", "C111");

        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);

        Assert.Equal(["C111"], PersistedChannels(ChannelType.Slack));
        Assert.False(DaemonChannelAccess.Load(_paths).Slack.SocketMode);
    }

    // The daemon reads null as no value.
    [Fact]
    public void Editor_opens_with_null_values()
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Slack": {
                "Enabled": true, "AllowedChannelIds": ["C111"], "AllowedUserIds": null, "AllowDirectMessages": null, "DefaultChannelId": null
              },
              "Discord": { "Enabled": true, "AllowedChannelIds": null }
            }
            """);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();

        Assert.Equal(["C111"], RowsOf(vm, ChannelType.Slack));
        Assert.Empty(RowsOf(vm, ChannelType.Discord));
    }

    // Another process can turn a type on or off while the editor is open.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Edit_of_one_type_does_not_turn_another_type_on_or_off(bool discordEnabled)
    {
        WriteSlackAndDiscord(!discordEnabled);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        WriteSlackAndDiscord(discordEnabled);

        await AddChannel(vm, ChannelType.Slack, "C222");

        Assert.Equal(discordEnabled, StoredEnabled(ChannelType.Discord));

        void WriteSlackAndDiscord(bool enabled) => File.WriteAllText(_paths.NetclawConfigPath,
            $$"""
            { "configVersion": 1, "Slack": { "Enabled": true, "AllowedChannelIds": ["C111"] }, "Discord": { "Enabled": {{JsonSerializer.Serialize(enabled)}}, "AllowedChannelIds": ["11111111111111111"] } }
            """);
    }

    // The daemon applies the mention rule of the ID to a default channel that the file gives by name.
    [Fact]
    public async Task Add_keeps_the_mention_rule_of_a_default_channel_that_is_stored_by_name()
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Slack": { "Enabled": true, "DefaultChannelName": "general", "AllowedChannelIds": ["C111"], "MentionRequiredInThreadByChannel": { "C999": true } } }
            """);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel(slackProbe: new FakeSlackProbe
        {
            NextResolutionResult = new SlackChannelResolutionResult(false, "token_revoked", [], [])
        });

        await AddChannel(vm, ChannelType.Slack, "C222");

        Assert.True(DaemonChannelAccess.Load(_paths).Slack.MentionRequiredInThreadFor("C999"));
    }

    // The setup saves itself at its end, and the lookup of the typed names has just started.
    [Fact]
    public async Task First_connection_by_channel_name_gets_access()
    {
        WriteFreshConfig();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = CreateViewModel(slackProbe: new FakeSlackProbe
        {
            ReleaseResolve = release.Task,
            ResolveByName = new Dictionary<string, string> { ["general"] = "C111" }
        });
        StartFirstSetup(vm, ChannelType.Slack);
        var slack = vm.Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack);
        slack.BotToken = "xoxb-test";
        slack.AppToken = "xapp-test";
        slack.ChannelNamesInput = "general";

        for (var i = 0; i < 10 && vm.Step.IsInSubFlow; i++)
            vm.GoNext();
        release.SetResult();
        await SettleBackgroundLabelRefreshAsync(vm);

        Assert.Equal(["C111"], PersistedChannels(ChannelType.Slack));
    }

    // The operator can still cancel this setup. The result of the other type waits until then.
    [Fact]
    public async Task Lookup_that_ends_during_a_first_setup_applies_after_the_setup()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["general"]);
        WriteChannelSecrets();
        using var vm = ViewModelResolving(ChannelType.Slack, "general", "C111");
        StartFirstSetup(vm, ChannelType.Discord);
        vm.Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).ChannelIdsInput = "11111111111111111";

        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);
        Assert.Equal(["general"], PersistedChannels(ChannelType.Slack));
        Assert.True(vm.Step.IsInSubFlow);
        vm.GoBack();

        Assert.False(vm.Step.IsInSubFlow);
        Assert.Equal(["C111"], PersistedChannels(ChannelType.Slack));
        using var config = JsonDocument.Parse(File.ReadAllText(_paths.NetclawConfigPath));
        Assert.False(config.RootElement.TryGetProperty("Discord", out _));
    }

    // The daemon keeps the rules of direct messages under "dm".
    [Fact]
    public async Task Channel_named_dm_does_not_change_the_direct_messages()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"], posture: "Team", users: ["U1"], allowDirectMessages: true, audiences: """{"dm":"personal"}""");
        WriteAllChannelSecrets();
        var before = File.ReadAllText(_paths.NetclawConfigPath);
        using var vm = ViewModelResolving(ChannelType.Slack, "dm", "C222");

        await AddChannel(vm, ChannelType.Slack, "#dm");

        Assert.Equal(ConfigStatusTone.Error, vm.Status.Value.Tone);
        Assert.Equal(before, File.ReadAllText(_paths.NetclawConfigPath));
    }

    // The daemon compares the exact text, so these stored values admit no channel. The editor must not
    // open one, or raise its audience, when it finds the ID.
    [Theory]
    [InlineData("#general", null)]
    [InlineData("general", """{"general":"personal"}""")]
    public async Task Default_name_gets_no_access_that_the_daemon_does_not_give(string defaultName, string? audiences)
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"], posture: "Public", defaultName: defaultName, audiences: audiences);
        WriteAllChannelSecrets();
        using var vm = ViewModelResolving(ChannelType.Slack, "general", "C999");

        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);

        var access = DaemonChannelAccess.Load(_paths);
        if (audiences is null)
            Assert.False(access.Allows(ChannelType.Slack, "C999"));
        else
            Assert.Equal(TrustAudience.Public, access.AudienceOf(ChannelType.Slack, "C999", "U-other", isDirectMessage: false));
    }

    // A lookup can throw. The typed name can never match a channel in the daemon.
    [Fact]
    public async Task Name_is_not_added_when_the_lookup_throws()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"]);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel(slackProbe: new FakeSlackProbe { ResolutionException = new InvalidOperationException("boom") });

        await AddChannel(vm, ChannelType.Slack, "general");

        Assert.Equal(["C111"], PersistedChannels(ChannelType.Slack));
        Assert.Equal(ConfigStatusTone.Warning, vm.Status.Value.Tone);
        Assert.Contains("boom", vm.Status.Value.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Name_of_a_listed_channel_keeps_its_rules()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"], posture: "Team", audiences: """{"C111":"public"}""");
        WriteAllChannelSecrets();
        using var vm = ViewModelResolving(ChannelType.Slack, "general", "C111");

        await AddChannel(vm, ChannelType.Slack, "general");

        var slack = DaemonChannelAccess.Load(_paths).Slack;
        Assert.Equal(["C111"], slack.AllowedChannelIds);
        Assert.Equal("public", slack.ChannelAudiences["C111"]);
        Assert.Empty(slack.MentionRequiredInThreadByChannel);
    }

    // The daemon also matches the normalized name of Slack, so the editor must not drop this default channel.
    [Fact]
    public async Task Default_name_that_matches_the_normalized_name_becomes_its_ID()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"], defaultName: "cafe");
        WriteAllChannelSecrets();
        using var http = new HttpClient(new SlackChannelList("""{"ok":true,"channels":[{"id":"C999","name":"café","name_normalized":"cafe"}]}"""));
        using var vm = new ChannelsConfigViewModel(_paths, new SlackProbe(http), new FakeDiscordProbe(), new FakeMattermostProbe());

        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);

        Assert.True(DaemonChannelAccess.Load(_paths).Allows(ChannelType.Slack, "C999"));
    }

    private sealed class SlackChannelList(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
    }

    // The setup of Discord is not complete, so its missing token must not stop the save of Slack.
    [Fact]
    public async Task Removal_during_a_lookup_is_saved_before_the_first_setup_of_another_type()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"]);
        WriteChannelSecrets();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = CreateViewModel(slackProbe: new FakeSlackProbe
        {
            ReleaseResolve = release.Task,
            ResolveByName = new Dictionary<string, string> { ["C111"] = "C111", ["general"] = "C222" }
        });
        var lookup = AddChannel(vm, ChannelType.Slack, "general");

        vm.MoveChannelRow(-1);
        vm.RemoveSelectedChannel();
        vm.GoBack();
        vm.GoBack();
        StartFirstSetup(vm, ChannelType.Discord);
        release.SetResult();
        await lookup;
        vm.GoBack();

        Assert.Equal(["C222"], PersistedChannels(ChannelType.Slack));
        Assert.False(vm.Step.IsAdapterEnabled(ChannelType.Discord));
    }

    [Fact]
    public async Task Lookup_of_one_type_continues_when_the_operator_opens_another_type()
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Slack": { "Enabled": true, "AllowedChannelIds": ["general"] }, "Discord": { "Enabled": true, "AllowedChannelIds": ["11111111111111111"] } }
            """);
        WriteAllChannelSecrets();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = CreateViewModel(slackProbe: new FakeSlackProbe
        {
            ReleaseResolve = release.Task,
            ResolveByName = new Dictionary<string, string> { ["general"] = "C111" }
        });

        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);
        ActivateMenuAction(vm, ChannelType.Discord, ChannelsManagementAction.ManageChannels);
        release.SetResult();
        await vm.PendingLookups;

        Assert.Equal(["C111"], PersistedChannels(ChannelType.Slack));
    }

    // The next key changes the audience of the selected row, so the selection must stay on its channel.
    [Fact]
    public async Task Selection_stays_on_its_channel_when_a_lookup_changes_the_rows()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["ghost", "general", "C222"]);
        WriteAllChannelSecrets();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = CreateViewModel(slackProbe: new FakeSlackProbe
        {
            ReleaseResolve = release.Task,
            ResolveByName = new Dictionary<string, string> { ["general"] = "C111", ["C222"] = "C222" }
        });
        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);
        vm.MoveChannelRow(1);

        release.SetResult();
        await vm.PendingLookups;

        Assert.Equal("C111", vm.GetChannelRows()[vm.ChannelRowIndex].Id);
    }

    // Right or Left on the row that takes the place of a dropped channel would change its audience.
    [Fact]
    public async Task Selection_leaves_the_conversations_when_a_lookup_drops_the_selected_channel()
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Slack": { "Enabled": true, "AllowDirectMessages": true, "AllowedChannelIds": ["C111"], "ChannelAudiences": { "dm": "public" } } }
            """);
        WriteAllChannelSecrets();
        using var vm = ViewModelResolving(ChannelType.Slack, "C111", "C111");

        await AddChannel(vm, ChannelType.Slack, "ghost");
        vm.ChangeSelectedChannelAudience(1);

        Assert.True(vm.GetChannelRows()[vm.ChannelRowIndex].IsAddAction);
        Assert.Equal(
            TrustAudience.Public,
            DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "D0123", "U-any", isDirectMessage: true));
    }

    // Another page can change the file after the operator left, so a late result starts from the file.
    [Fact]
    public async Task Lookup_that_ends_after_the_operator_left_keeps_a_later_change_of_the_file()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111", "general"]);
        WriteAllChannelSecrets();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = CreateViewModel(slackProbe: new FakeSlackProbe
        {
            ReleaseResolve = release.Task,
            ResolveByName = new Dictionary<string, string> { ["C111"] = "C111", ["general"] = "C222" }
        });
        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);

        vm.OnDeactivating();
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["general"]);
        release.SetResult();
        await vm.PendingLookups;

        Assert.Equal(["C222"], PersistedChannels(ChannelType.Slack));
    }

    [Fact]
    public async Task Second_visit_starts_in_the_picker_with_the_posture_of_the_file()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"]);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageUsers);

        vm.OnDeactivating();
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Security": { "DeploymentPosture": "Public" }, "Slack": { "Enabled": true, "AllowedChannelIds": ["C111", "C222"] } }
            """);
        vm.OnActivated();

        Assert.Equal(ChannelsConfigScreen.Picker, vm.Screen.Value);
        Assert.Equal("2 channels", vm.Step.GetAdapterSummary(GetAdapterIndex(vm, ChannelType.Slack)));

        await AddChannel(vm, ChannelType.Slack, "C333");
        Assert.Equal("public", DaemonChannelAccess.Load(_paths).Slack.ChannelAudiences["C333"]);
    }

    // The operator can quit before the lookup ends. The daemon then ignores the channel.
    [Fact]
    public async Task Picker_shows_a_name_that_has_no_ID()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"]);
        WriteAllChannelSecrets();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = CreateViewModel(slackProbe: new FakeSlackProbe
        {
            ReleaseResolve = release.Task,
            ResolveByName = new Dictionary<string, string> { ["C111"] = "C111", ["general"] = "C222" }
        });
        var lookup = AddChannel(vm, ChannelType.Slack, "general");
        Assert.EndsWith("saved. Looking up the channel ID...", vm.Status.Value.Text, StringComparison.Ordinal);
        vm.Dispose();
        release.SetResult();
        await lookup;

        using var reopened = ViewModelResolving(ChannelType.Slack, "general", "C222");
        var slack = GetAdapterIndex(reopened, ChannelType.Slack);
        Assert.Equal("2 channels (1 without an ID)", reopened.Step.GetAdapterSummary(slack));
        ActivateMenuAction(reopened, ChannelType.Slack, ChannelsManagementAction.ManageChannels);
        await reopened.PendingLookups;

        Assert.Equal(["C111", "C222"], PersistedChannels(ChannelType.Slack));
        Assert.Equal("2 channels", reopened.Step.GetAdapterSummary(slack));
    }

    // Mattermost shows the display name, so the operator types that one.
    [Theory]
    [InlineData("town-square")]
    [InlineData("Town Square")]
    public async Task Mattermost_channel_is_added_by_each_of_its_names(string typed)
    {
        const string id = "abcdefghijklmnopqrstuvwxyz";
        WriteOneChannelConfig(ChannelType.Mattermost, allowed: []);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel(mattermostProbe: new FakeMattermostProbe
        {
            NextResolutionResult = new MattermostChannelResolutionResult(
                true, null, [new ResolvedMattermostChannel(id, "town-square", "Town Square")], [])
        });

        await AddChannel(vm, ChannelType.Mattermost, typed);

        Assert.Equal([id], PersistedChannels(ChannelType.Mattermost));
    }

    // Slack has no token here, and the editor needs one to enable it.
    [Fact]
    public async Task Refused_edit_is_neither_shown_as_done_nor_saved_later()
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Slack": { "Enabled": false, "AllowedChannelIds": ["C111"] }, "Discord": { "Enabled": true, "AllowedChannelIds": ["ops"] } }
            """);
        File.WriteAllText(_paths.SecretsPath, """{ "configVersion": 1, "Discord": { "BotToken": "discord-token" } }""");
        using var vm = ViewModelResolving(ChannelType.Discord, "ops", "11111111111111111");

        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ToggleEnabled);
        Assert.Equal(ChannelsEditorValidationMessages.SlackBotTokenRequired, vm.Status.Value.Text);
        Assert.False(vm.Step.IsAdapterEnabled(ChannelType.Slack));
        await vm.StartChannelLookup(ChannelType.Discord, namesMustResolve: true);

        Assert.Equal(["11111111111111111"], PersistedChannels(ChannelType.Discord));
        Assert.False(DaemonChannelAccess.Load(_paths).Slack.Enabled);
    }

    // The daemon can read the token of Discord from the environment. The editor does not see it there.
    [Fact]
    public void Missing_token_of_one_type_does_not_stop_an_edit_of_another_type()
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Slack": { "Enabled": true, "AllowedChannelIds": ["C111", "C222"] }, "Discord": { "Enabled": true, "AllowedChannelIds": ["11111111111111111"] } }
            """);
        File.WriteAllText(_paths.SecretsPath, """{ "configVersion": 1, "Slack": { "BotToken": "xoxb-test", "AppToken": "xapp-test" } }""");
        using var vm = CreateViewModel();

        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);
        vm.RemoveSelectedChannel();

        Assert.Equal(["C222"], PersistedChannels(ChannelType.Slack));
        Assert.True(DaemonChannelAccess.Load(_paths).Discord.Enabled);
    }

    [Fact]
    public async Task Edit_and_lookup_whose_write_failed_are_not_shown_as_done()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111", "general"]);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel(slackProbe: new FakeSlackProbe
        {
            ResolveByName = new Dictionary<string, string> { ["C111"] = "C111", ["general"] = "C222" }
        });
        using (BlockWritesOfTheConfigFile())
        {
            ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);
            await vm.PendingLookups;
            Assert.StartsWith("Channel settings save failed", vm.Status.Value.Text, StringComparison.Ordinal);
            vm.RemoveSelectedChannel();
            Assert.StartsWith("Channel settings save failed", vm.Status.Value.Text, StringComparison.Ordinal);
            Assert.Equal(["C111", "general"], vm.GetChannelRows(includeAddAction: false).Select(static row => row.Id));
        }

        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);
        Assert.Equal(["C111", "C222"], PersistedChannels(ChannelType.Slack));
    }

    // The operator still sees the error and can correct this setup. An edit of another type must not drop it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void First_setup_whose_write_failed_stays_after_an_edit_of_another_type(bool editFailsToo)
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111", "C222"]);
        File.WriteAllText(_paths.SecretsPath, """{ "configVersion": 1, "Slack": { "BotToken": "xoxb-test", "AppToken": "xapp-test" } }""");
        using var vm = CreateViewModel();
        var writes = BlockWritesOfTheConfigFile();
        CompleteDiscordSetup(vm);
        Assert.StartsWith("Channel settings save failed", vm.Status.Value.Text, StringComparison.Ordinal);
        if (!editFailsToo)
            writes.Dispose();

        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);
        vm.RemoveSelectedChannel();
        writes.Dispose();

        Assert.Equal(editFailsToo ? ["C111", "C222"] : ["C222"], PersistedChannels(ChannelType.Slack));
        Assert.True(vm.Step.IsAdapterEnabled(ChannelType.Discord));
        Assert.Equal("discord-token", vm.Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).BotToken);
    }

    [Fact]
    public async Task Waiting_lookup_keeps_the_error_of_a_first_setup_whose_write_failed()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["general"]);
        File.WriteAllText(_paths.SecretsPath, """{ "configVersion": 1, "Slack": { "BotToken": "xoxb-test", "AppToken": "xapp-test" } }""");
        using var vm = ViewModelResolving(ChannelType.Slack, "general", "C111");
        StartFirstSetup(vm, ChannelType.Discord);
        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);

        using (BlockWritesOfTheConfigFile())
            CompleteDiscordSetup(vm);

        Assert.StartsWith("Channel settings save failed", vm.Status.Value.Text, StringComparison.Ordinal);
        Assert.Equal("11111111111111111", vm.GetChannelRows()[0].Id);
    }

    private static void CompleteDiscordSetup(ChannelsConfigViewModel vm)
    {
        if (!vm.Step.IsInSubFlow)
            StartFirstSetup(vm, ChannelType.Discord);
        var discord = vm.Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord);
        discord.BotToken = "discord-token";
        discord.ChannelIdsInput = "11111111111111111";
        for (var i = 0; i < 10 && vm.Step.IsInSubFlow; i++)
            vm.GoNext();
        Assert.False(vm.Step.IsInSubFlow);
    }

    // The save reads the list again, and the default channel then comes after the added one.
    [Theory]
    [InlineData("C222")]
    [InlineData("general")]
    public async Task Selection_stays_on_the_added_channel_beside_a_default_channel(string typed)
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Security": { "DeploymentPosture": "Personal" }, "Slack": { "Enabled": true, "DefaultChannelId": "C999", "AllowedChannelIds": ["C111"], "ChannelAudiences": { "C999": "public" } } }
            """);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel(slackProbe: new FakeSlackProbe
        {
            ResolveByName = new Dictionary<string, string> { ["C111"] = "C111", ["C999"] = "C999", ["C222"] = "C222", ["general"] = "C222" }
        });

        await AddChannel(vm, ChannelType.Slack, typed);

        Assert.Equal("C222", vm.GetChannelRows()[vm.ChannelRowIndex].Id);
        vm.ChangeSelectedChannelAudience(1);
        Assert.Equal(
            TrustAudience.Public,
            DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "C999", "U-any", isDirectMessage: false));
    }

    // The added row, or the dropped one, is not in the list after the editor read the file again.
    [Theory]
    [InlineData("C222")]
    [InlineData("ghost")]
    public async Task Selection_leaves_the_conversations_when_the_write_failed(string typed)
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Slack": { "Enabled": true, "AllowDirectMessages": true, "AllowedChannelIds": ["C111"], "ChannelAudiences": { "dm": "public" } } }
            """);
        WriteAllChannelSecrets();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = CreateViewModel(slackProbe: new FakeSlackProbe
        {
            ReleaseResolve = release.Task,
            ResolveByName = new Dictionary<string, string> { ["C111"] = "C111", ["C222"] = "C222" }
        });
        Task lookup;
        if (typed == "ghost")
        {
            lookup = AddChannel(vm, ChannelType.Slack, typed);
            using (BlockWritesOfTheConfigFile())
            {
                release.SetResult();
                await lookup;
            }
        }
        else
        {
            using (BlockWritesOfTheConfigFile())
                lookup = AddChannel(vm, ChannelType.Slack, typed);
            release.SetResult();
            await lookup;
        }

        vm.ChangeSelectedChannelAudience(1);

        Assert.True(vm.GetChannelRows()[vm.ChannelRowIndex].IsAddAction);
        Assert.Equal(
            TrustAudience.Public,
            DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "D0123", "U-any", isDirectMessage: true));
    }

    // The next key must not act on the row below: here that would be the direct messages, open to everyone.
    [Fact]
    public void Selection_stays_on_a_channel_whose_removal_failed()
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Slack": { "Enabled": true, "AllowDirectMessages": true, "AllowedChannelIds": ["C111"], "ChannelAudiences": { "C111": "team", "dm": "public" } } }
            """);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);
        using (BlockWritesOfTheConfigFile())
            vm.RemoveSelectedChannel();

        Assert.StartsWith("Channel settings save failed", vm.Status.Value.Text, StringComparison.Ordinal);
        Assert.Equal("C111", vm.GetChannelRows()[vm.ChannelRowIndex].Id);
    }

    // The screen is older than the file. An edit of the old state could give back the access that another process
    // removed, or show a removal that did not remove the access. Thus the editor writes nothing.
    [Theory]
    [InlineData("remove a channel")]
    [InlineData("audience")]
    [InlineData("mention rule")]
    [InlineData("add a channel")]
    [InlineData("add a user")]
    [InlineData("users without an edit")]
    [InlineData("direct messages")]
    [InlineData("disable")]
    public async Task Edit_of_an_older_state_writes_nothing_and_shows_the_file(string edit)
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111", "C222"], users: ["U1", "U2"], allowDirectMessages: true, audiences: """{ "C222": "personal", "dm": "public" }""");
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"], defaultId: "C222", users: ["U1"], allowDirectMessages: true, audiences: """{ "dm": "personal" }""");
        var file = File.ReadAllText(_paths.NetclawConfigPath);

        await EditAsync();

        Assert.Equal(file, File.ReadAllText(_paths.NetclawConfigPath));
        Assert.Equal(ConfigStatusTone.Error, vm.Status.Value.Tone);
        Assert.Equal("U1", vm.Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack).AllowedUserIdsInput);
        Assert.Equal(TrustAudience.Personal, vm.GetChannelRows().Single(static row => row.IsDirectMessage).Audience);

        // The screen now has the settings of the file, so the same edit works.
        await EditAsync();
        Assert.Equal(ConfigStatusTone.Success, vm.Status.Value.Tone);
        var slack = DaemonChannelAccess.Load(_paths).Slack;
        Assert.DoesNotContain("U2", slack.AllowedUserIds);
        Assert.Equal(edit != "disable", slack.Enabled);

        async Task EditAsync()
        {
            switch (edit)
            {
                case "remove a channel": vm.RemoveSelectedChannel(); break;
                case "audience": vm.ChangeSelectedChannelAudience(1); break;
                case "mention rule": vm.ToggleSelectedChannelMentionRequired(); break;
                case "add a channel":
                    vm.BeginAddChannel();
                    vm.AddChannelInput = "C333";
                    await vm.AddChannelFromInputAsync();
                    break;
                case "add a user":
                    vm.BeginAllowedUsers();
                    vm.AllowedUsersInput += ", U3";
                    vm.ApplyAllowedUsers();
                    break;
                case "users without an edit":
                    vm.BeginAllowedUsers();
                    vm.ApplyAllowedUsers();
                    break;
                case "direct messages":
                    vm.BeginDirectMessages();
                    vm.ToggleDirectMessages();
                    vm.ApplyDirectMessages();
                    break;
                case "disable":
                    ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ToggleEnabled);
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(edit), edit, null);
            }
        }
    }

    // The save of one type does not read the setup of the others.
    [Fact]
    public async Task Saved_edit_is_not_shown_as_failed_when_another_type_has_a_value_that_the_editor_cannot_read()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"]);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);
        File.WriteAllText(_paths.NetclawConfigPath, File.ReadAllText(_paths.NetclawConfigPath).TrimEnd()[..^1] + """, "Discord": { "Enabled": "true" } }""");

        await AddChannel(vm, ChannelType.Slack, "C222");

        Assert.Equal(["C111", "C222"], PersistedChannels(ChannelType.Slack));
        Assert.Equal(ConfigStatusTone.Success, vm.Status.Value.Tone);
    }

    // AllowedChannelIds also has the name of the default channel. A name that stays there would admit the channel
    // again at the next lookup, and with a higher audience than a default channel has.
    [Theory]
    [InlineData("general", null, "general")]
    [InlineData("#general", null, "general")]
    [InlineData("#C111", "C111", null)]
    public async Task Removed_default_channel_does_not_return_with_the_next_lookup(string listed, string? defaultId, string? defaultName)
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: [listed, "C222"], defaultId: defaultId, defaultName: defaultName, audiences: """{ "general": "personal" }""");
        WriteAllChannelSecrets();
        using var vm = ViewModelResolving(ChannelType.Slack, defaultName ?? "C111", "C111");
        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);
        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);
        vm.MoveChannelRow(vm.GetChannelRows().ToList().FindIndex(static row => row.Id == "C111") - vm.ChannelRowIndex);

        vm.RemoveSelectedChannel();
        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);

        Assert.False(DaemonChannelAccess.Load(_paths).Allows(ChannelType.Slack, "C111"));
        Assert.Equal(["C222"], PersistedChannels(ChannelType.Slack));
    }

    // The operator does nothing here: the lookup itself writes the list.
    [Theory]
    [InlineData("general", null)]
    [InlineData("C222", "general")]
    public async Task Lookup_does_not_admit_a_channel_that_another_process_removed(string allowed, string? defaultName)
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: [allowed], defaultName: defaultName);
        WriteAllChannelSecrets();
        using var vm = ViewModelResolving(ChannelType.Slack, "general", "C111");
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C222"]);
        var file = File.ReadAllText(_paths.NetclawConfigPath);

        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);

        Assert.Equal(file, File.ReadAllText(_paths.NetclawConfigPath));
        Assert.Equal(ConfigStatusTone.Warning, vm.Status.Value.Tone);
    }

    // The edit failed, and the file was not readable at that time. The lookup must not write the edit later.
    [Fact]
    public async Task Lookup_does_not_write_an_edit_that_failed()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C222", "general"], users: ["U1"]);
        WriteAllChannelSecrets();
        var file = File.ReadAllText(_paths.NetclawConfigPath);
        using var vm = ViewModelResolving(ChannelType.Slack, "general", "C111");
        vm.OpenAdapterManagement(ChannelType.Slack);
        File.WriteAllText(_paths.NetclawConfigPath, "{ broken");
        vm.BeginAllowedUsers();
        vm.AllowedUsersInput = string.Empty;
        vm.ApplyAllowedUsers();
        var failure = vm.Status.Value.Text;
        File.WriteAllText(_paths.NetclawConfigPath, file);

        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);

        Assert.Equal(file, File.ReadAllText(_paths.NetclawConfigPath));
        Assert.EndsWith(failure, vm.Status.Value.Text, StringComparison.Ordinal);
        Assert.Equal(ConfigStatusTone.Error, vm.Status.Value.Tone);
    }

    [Fact]
    public async Task Lookup_that_throws_does_not_hide_an_edit_that_failed()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C222", "general"]);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel(slackProbe: new FakeSlackProbe { ResolutionException = new JsonException("bad answer") });
        vm.OpenAdapterManagement(ChannelType.Slack);
        using (BlockWritesOfTheConfigFile())
            vm.ChangeSelectedChannelAudience(1);
        var failure = vm.Status.Value;
        Assert.Equal(ConfigStatusTone.Error, failure.Tone);

        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);

        Assert.EndsWith(failure.Text, vm.Status.Value.Text, StringComparison.Ordinal);
        Assert.Equal(ConfigStatusTone.Error, vm.Status.Value.Tone);
    }

    // The daemon matches the exact text, so "#C111" admits no channel. The editor shows it as C111.
    [Fact]
    public async Task Added_channel_does_not_admit_a_stored_value_that_the_daemon_ignores()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["#C111", "C333"]);
        WriteAllChannelSecrets();
        using var vm = ViewModelResolving(ChannelType.Slack, "C222", "C222");

        await AddChannel(vm, ChannelType.Slack, "C222");
        Assert.Equal(["#C111", "C333", "C222"], PersistedChannels(ChannelType.Slack));

        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);
        vm.RemoveSelectedChannel();
        Assert.Equal(["C333", "C222"], PersistedChannels(ChannelType.Slack));
    }

    [Fact]
    public void Edit_that_failed_with_an_unreadable_file_is_not_in_the_next_save()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111", "C222"]);
        WriteAllChannelSecrets();
        var file = File.ReadAllText(_paths.NetclawConfigPath);
        using var vm = CreateViewModel();
        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);
        File.WriteAllText(_paths.NetclawConfigPath, "{ broken");
        vm.ChangeSelectedChannelAudience(-1);
        File.WriteAllText(_paths.NetclawConfigPath, file);

        vm.ToggleSelectedChannelMentionRequired();

        Assert.EndsWith("Repeat the edit.", vm.Status.Value.Text, StringComparison.Ordinal);
        Assert.Equal(file, File.ReadAllText(_paths.NetclawConfigPath));
        Assert.Equal(["C111", "C222"], vm.GetChannelRows(includeAddAction: false).Select(static row => row.Id));
    }

    [Fact]
    public void User_list_without_an_ID_does_not_admit_everyone()
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Slack": { "Enabled": true, "AllowedChannelIds": ["C111"], "AllowedUserIds": ["U1"] } }
            """);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageUsers);
        vm.AllowedUsersInput = " , ";
        vm.ApplyAllowedUsers();

        Assert.StartsWith("Not saved", vm.Status.Value.Text, StringComparison.Ordinal);
        Assert.Equal(["U1"], DaemonChannelAccess.Load(_paths).Slack.AllowedUserIds);
    }

    // The operator can correct the setup and save it again, so a lookup must not delete it from the screen.
    [Fact]
    public async Task First_setup_whose_write_failed_stays_after_a_lookup()
    {
        WriteFreshConfig();
        File.WriteAllText(_paths.SecretsPath, """{ "configVersion": 1 }""");
        using var vm = ViewModelResolving(ChannelType.Discord, "general", "11111111111111112");
        using (BlockWritesOfTheConfigFile())
        {
            CompleteDiscordSetup(vm);
            Assert.Equal("not saved", vm.Step.GetAdapterSummary(GetAdapterIndex(vm, ChannelType.Discord)));
            vm.Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).ChannelIdsInput = "general";
            await vm.StartChannelLookup(ChannelType.Discord, namesMustResolve: true);
        }

        Assert.StartsWith("Channel settings save failed", vm.Status.Value.Text, StringComparison.Ordinal);
        Assert.Equal("discord-token", vm.Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).BotToken);

        vm.Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).ChannelIdsInput = "general";
        await vm.StartChannelLookup(ChannelType.Discord, namesMustResolve: true);

        Assert.Equal(["11111111111111112"], PersistedChannels(ChannelType.Discord));
        Assert.Equal("1 channel", vm.Step.GetAdapterSummary(GetAdapterIndex(vm, ChannelType.Discord)));
    }

    // Another process can change the settings of another area while the operator types the first setup.
    [Fact]
    public void First_setup_is_saved_after_a_change_of_the_posture()
    {
        WriteFreshConfig();
        File.WriteAllText(_paths.SecretsPath, """{ "configVersion": 1 }""");
        using var vm = CreateViewModel();
        File.WriteAllText(_paths.NetclawConfigPath, """{ "configVersion": 1, "Security": { "DeploymentPosture": "Public" } }""");

        CompleteDiscordSetup(vm);

        Assert.Equal(ConfigStatusTone.Success, vm.Status.Value.Tone);
        var channel = Assert.Single(PersistedChannels(ChannelType.Discord));
        Assert.Equal(TrustAudience.Public, DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Discord, channel, "1", isDirectMessage: false));
        Assert.Equal(TrustAudience.Public, vm.GetChannelRows().First(row => row.Id == channel).Audience);
    }

    [Fact]
    public void Done_after_a_failed_first_setup_does_not_say_saved()
    {
        WriteFreshConfig();
        File.WriteAllText(_paths.SecretsPath, """{ "configVersion": 1 }""");
        using var vm = CreateViewModel();
        using (BlockWritesOfTheConfigFile())
            CompleteDiscordSetup(vm);

        vm.FinishChannelPermissions();

        Assert.Equal(new ConfigStatusMessage("The Discord setup is not saved.", ConfigStatusTone.Error), vm.Status.Value);
    }

    private static IEnumerable<string> RowsOf(ChannelsConfigViewModel vm, ChannelType type)
    {
        vm.OpenAdapterManagement(type);
        return vm.GetChannelRows(includeAddAction: false).Where(static row => !row.IsDirectMessage).Select(static row => row.Id!);
    }

    // The editor can still read the file, as with a full disk or a missing permission.
    private IDisposable BlockWritesOfTheConfigFile()
    {
        if (OperatingSystem.IsWindows())
            return new FileStream(_paths.NetclawConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read);

        var folder = Path.GetDirectoryName(_paths.NetclawConfigPath)!;
        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return R3.Disposable.Create(() =>
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(folder, mode);
        });
    }

    public static TheoryData<string, string, bool, TrustAudience> StoredAccess() => new()
    {
        // "dm" in the channel list has the same key as the rule of the direct messages.
        { """ "AllowedChannelIds": ["C111", "dm"], "AllowDirectMessages": true, "ChannelAudiences": { "dm": "public" } """, "D0123", true, TrustAudience.Public },
        // The name in AllowedChannelIds admits nothing, so C999 has only the access of a default channel.
        { """ "AllowedChannelIds": ["general"], "DefaultChannelName": "general" """, "C999", false, TrustAudience.Public },
        // The name has no rule, so the stored rule of its ID stays.
        { """ "AllowedChannelIds": ["general"], "ChannelAudiences": { "C999": "public" } """, "C999", false, TrustAudience.Public },
        // The name of a channel can look like a channel ID. The daemon finds the name in each letter case.
        { """ "AllowedChannelIds": ["C111"], "DefaultChannelName": "GENERAL" """, "C999", false, TrustAudience.Public },
        // The daemon admits no channel for a name in DefaultChannelId. The row of the name shows Team, as for a listed channel.
        { """ "AllowedChannelIds": ["general"], "DefaultChannelId": "general", "ChannelAudiences": { "C999": "personal" } """, "C999", false, TrustAudience.Team },
        // The daemon ignores "#C999" and "C999, C333", so C999 has only the access of a default channel.
        { """ "AllowedChannelIds": ["C111", "#C999"], "DefaultChannelName": "general" """, "C999", false, TrustAudience.Public },
        { """ "AllowedChannelIds": ["C111", "C999, C333"], "DefaultChannelName": "general" """, "C999", false, TrustAudience.Public }
    };

    // The daemon compares the whole entry, so "C999, C222" admits nothing. A later save must not make C999 effective.
    [Theory]
    [InlineData(""" "AllowedChannelIds": ["C333", "C999", "C999, C222"], "ChannelAudiences": { "C999": "public" } """, "C999")]
    [InlineData(""" "AllowedChannelIds": ["C333", "C999", "C999, C222", "general"] """, "C999")]
    [InlineData(""" "AllowedChannelIds": ["C333", "general", "general, C222"] """, "general")]
    [InlineData(""" "AllowedChannelIds": ["C333", "general, C222"], "DefaultChannelName": "general" """, "general")]
    [InlineData(""" "AllowedChannelIds": ["C333", "C999, C222"], "DefaultChannelId": "C999" """, "C999")]
    [InlineData(""" "AllowedChannelIds": ["C333", "c999"], "DefaultChannelId": "C999" """, "C999")]
    public async Task Removed_channel_does_not_return_from_an_entry_with_two_channels(string slack, string row)
    {
        WriteSlack(slack);
        using var vm = ViewModelResolving(ChannelType.Slack, "general", row == "general" ? "C999" : "C444");
        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.Screen.Value = ChannelsConfigScreen.ChannelPermissions;
        vm.MoveChannelRow(vm.GetChannelRows().ToList().FindIndex(item => item.Id == row));

        vm.RemoveSelectedChannel();
        Assert.DoesNotContain(vm.GetChannelRows(), item => item.Id.Equals(row, StringComparison.OrdinalIgnoreCase));

        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);
        await vm.PendingLookups;
        await AddChannel(vm, ChannelType.Slack, "C555");

        var access = DaemonChannelAccess.Load(_paths);
        Assert.False(access.Allows(ChannelType.Slack, "C999"));
        Assert.True(access.Allows(ChannelType.Slack, "C333"));
        Assert.DoesNotContain("999", string.Join(' ', PersistedChannels(ChannelType.Slack)), StringComparison.Ordinal);
    }

    // The key of the rule is the same for both spellings, so an edit of a row "c111" would change the rule of C111.
    [Fact]
    public void Misspelled_default_channel_has_no_row()
    {
        WriteSlack(""" "AllowedChannelIds": ["c111"], "DefaultChannelId": "C111", "ChannelAudiences": { "C111": "public" } """);
        using var vm = CreateViewModel();

        Assert.Equal(["C111"], RowsOf(vm, ChannelType.Slack));
    }

    // Each name in capitals has the form of an ID. As DefaultChannelId, it would admit no channel.
    [Theory]
    [InlineData("general")]
    [InlineData("gpu4")]
    [InlineData("deploys2026")]
    public async Task Typed_name_in_capitals_keeps_the_default_name(string name)
    {
        WriteSlack($$""" "AllowedChannelIds": ["C111"], "DefaultChannelName": "{{name}}" """);
        using var vm = CreateViewModel();

        await AddChannel(vm, ChannelType.Slack, name.ToUpperInvariant());

        Assert.Equal("Those channels are already configured.", vm.Status.Value.Text);
        Assert.Equal((name, null), (DaemonChannelAccess.Load(_paths).Slack.DefaultChannelName, DaemonChannelAccess.Load(_paths).Slack.DefaultChannelId));
    }

    [Theory]
    [InlineData("c111, C111")]
    [InlineData("C111, c111")]
    public async Task Both_spellings_in_one_add_are_one_channel(string typed)
    {
        WriteSlack(""" "AllowedChannelIds": ["C222"] """, posture: "Public");
        using var vm = CreateViewModel();

        await AddChannel(vm, ChannelType.Slack, typed);

        Assert.Equal(["C222", "C111"], PersistedChannels(ChannelType.Slack));
        Assert.Equal(TrustAudience.Public, DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "C111", "U-other", isDirectMessage: false));
    }

    // Without its own rule, this conversation gets the audience of "dm", which is higher here.
    [Theory]
    [InlineData(""" "AllowedChannelIds": ["C111", "D024BE91L"] """)]
    [InlineData(""" "AllowedChannelIds": ["C111", "#D024BE91L"] """)]
    [InlineData(""" "AllowedChannelIds": ["C111, D024BE91L"] """)]
    [InlineData(""" "AllowedChannelIds": ["C111"], "DefaultChannelId": "D024BE91L" """)]
    public async Task ID_of_a_direct_message_in_the_channel_list_keeps_its_rule(string channels)
    {
        WriteSlack($$""" "AllowDirectMessages": true, "AllowedUserIds": ["U1"], {{channels}}, "ChannelAudiences": { "dm": "personal", "D024BE91L": "public" } """);
        using var vm = CreateViewModel();

        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);
        await vm.PendingLookups;
        await AddChannel(vm, ChannelType.Slack, "C222");

        Assert.Equal(TrustAudience.Public, DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "D024BE91L", "U1", isDirectMessage: true));
        Assert.Equal(TrustAudience.Public, vm.GetChannelRows().Single(static row => row.Id == "D024BE91L").Audience);
    }

    [Theory]
    [InlineData("personal", TrustAudience.Public)]
    [InlineData("public", TrustAudience.Public)]
    public void Removed_row_of_a_direct_message_does_not_raise_its_audience(string all, TrustAudience expected)
    {
        WriteSlack($$""" "AllowDirectMessages": true, "AllowedUserIds": ["U1"], "AllowedChannelIds": ["D024BE91L"], "ChannelAudiences": { "dm": "{{all}}", "D024BE91L": "public" } """);
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.Screen.Value = ChannelsConfigScreen.ChannelPermissions;

        vm.RemoveSelectedChannel();

        Assert.Equal(all == "personal", vm.GetChannelRows().Any(static row => row.Id == "D024BE91L"));
        Assert.Equal(expected, DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "D024BE91L", "U1", isDirectMessage: true));
    }

    // Without its own rule, the daemon uses the one of "dm".
    [Fact]
    public void Row_of_a_direct_message_shows_the_audience_of_the_daemon()
    {
        WriteSlack(""" "AllowDirectMessages": true, "AllowedUserIds": ["U1"], "AllowedChannelIds": ["D024BE91L"], "ChannelAudiences": { "dm": "personal" } """);
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);

        Assert.Equal(
            DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "D024BE91L", "U1", isDirectMessage: true),
            vm.GetChannelRows().Single(static row => row.Id == "D024BE91L").Audience);
    }

    // "DEV2" starts as the ID of a direct message does, but it is the name of a channel.
    [Fact]
    public async Task Typed_name_in_capitals_with_a_digit_gets_its_channel_ID()
    {
        WriteSlack(""" "AllowedChannelIds": ["C111"] """);
        using var vm = ViewModelResolving(ChannelType.Slack, "DEV2", "C999");

        await AddChannel(vm, ChannelType.Slack, "DEV2");

        Assert.Equal(["C111", "C999"], PersistedChannels(ChannelType.Slack));
    }

    // The lookup gives the name its ID first. The other entry must get the ID too, or it keeps the removed channel.
    [Theory]
    [InlineData(""" "AllowedChannelIds": ["C333", "general", "general, C222"] """)]
    [InlineData(""" "AllowedChannelIds": ["C333", "general, C222"], "DefaultChannelName": "general" """)]
    public async Task Channel_that_is_removed_after_its_lookup_does_not_return(string slack)
    {
        WriteSlack(slack);
        using var vm = ViewModelResolving(ChannelType.Slack, "general", "C999");
        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);
        await vm.PendingLookups;
        vm.MoveChannelRow(vm.GetChannelRows().ToList().FindIndex(static row => row.Id == "C999"));

        vm.RemoveSelectedChannel();
        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);
        await vm.PendingLookups;

        Assert.False(DaemonChannelAccess.Load(_paths).Allows(ChannelType.Slack, "C999"));
        Assert.Equal(["C333", "C222"], RowsOf(vm, ChannelType.Slack));
    }

    // An explicit false stops Slack. A confirmation without an edit must not start it.
    [Theory]
    [InlineData("U1", false)]
    [InlineData("U1, U2", true)]
    public void Only_an_edit_of_the_users_removes_the_stop_of_Slack(string users, bool starts)
    {
        WriteSlack(""" "SocketMode": false, "AllowedChannelIds": ["C111"], "AllowedUserIds": ["U1"] """);
        using var vm = CreateViewModel();
        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageUsers);

        vm.AllowedUsersInput = users;
        vm.ApplyAllowedUsers();

        Assert.Equal(starts, DaemonChannelAccess.Load(_paths).Slack.SocketMode);
    }

    // Each list admits one user or nobody, and "dm" has the audience for one user.
    [Theory]
    [InlineData(""" "" """)]
    [InlineData(""" "U1,U2" """)]
    [InlineData(""" "U1", "U1" """)]
    public void Two_users_do_not_get_the_audience_of_one_user(string stored)
    {
        WriteSlack($$""" "AllowDirectMessages": true, "AllowedChannelIds": ["C111"], "AllowedUserIds": [{{stored}}], "ChannelAudiences": { "dm": "personal" } """, posture: "Team");
        using var vm = CreateViewModel();
        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageUsers);

        vm.AllowedUsersInput = "U1, U2";
        vm.ApplyAllowedUsers();

        Assert.Equal(TrustAudience.Team, DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, "D01", "U1", isDirectMessage: true));
    }

    // The check refused the token, so the setup is not in the file. A lookup is no reason to write it. The names stay
    // on the screen for the corrected setup.
    [Theory]
    [InlineData("general")]
    [InlineData("other")]
    public async Task Lookup_does_not_save_a_first_setup_that_the_check_refused(string channel)
    {
        WriteFreshConfig();
        using var vm = ViewModelResolving(ChannelType.Slack, "general", "C999");
        vm.Step.LoadAdapterState(ChannelType.Slack, enabled: true, summary: "configured", adapter =>
        {
            var slack = (SlackStepViewModel)adapter;
            slack.SlackEnabled = true;
            slack.BotToken = "wrong-prefix";
            slack.AppToken = "xapp-test";
            slack.ChannelNamesInput = channel;
        });
        vm.Status.Value = new ConfigStatusMessage("Discord was not saved.", ConfigStatusTone.Error);

        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);

        Assert.Contains("Discord was not saved.", vm.Status.Value.Text, StringComparison.Ordinal);
        Assert.Equal([channel], RowsOf(vm, ChannelType.Slack));
        Assert.DoesNotContain("Slack", File.ReadAllText(_paths.NetclawConfigPath), StringComparison.Ordinal);
        Assert.False(File.Exists(_paths.SecretsPath) && File.ReadAllText(_paths.SecretsPath).Contains("Slack", StringComparison.Ordinal));
    }

    private void WriteSlack(string slack, string posture = "Personal")
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            $$"""
            { "configVersion": 1, "Security": { "DeploymentPosture": "{{posture}}" }, "Slack": { "Enabled": true, {{slack}} } }
            """);
        WriteAllChannelSecrets();
    }

    // The operator only opens the channel list. The lookup must not give more access than the file.
    [Theory]
    [MemberData(nameof(StoredAccess))]
    public async Task Lookup_keeps_the_access_of_the_file(string slack, string channel, bool isDirectMessage, TrustAudience expected)
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            $$"""
            { "configVersion": 1, "Security": { "DeploymentPosture": "Personal" }, "Slack": { "Enabled": true, {{slack}} } }
            """);
        WriteAllChannelSecrets();
        using var vm = ViewModelResolving(ChannelType.Slack, "general", "C999");

        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);
        await vm.PendingLookups;

        Assert.Equal(expected, DaemonChannelAccess.Load(_paths).AudienceOf(ChannelType.Slack, channel, "U-other", isDirectMessage));
        Assert.Equal(expected, vm.GetChannelRows().Single(row => row.Id == (isDirectMessage ? "dm" : channel)).Audience);
    }

    [Fact]
    public async Task Lookup_keeps_the_mention_rule_of_the_ID_of_a_stored_name()
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Slack": { "Enabled": true, "AllowedChannelIds": ["general"], "MentionRequiredInThreadByChannel": { "C999": true } } }
            """);
        WriteAllChannelSecrets();
        using var vm = ViewModelResolving(ChannelType.Slack, "general", "C999");

        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);

        Assert.True(DaemonChannelAccess.Load(_paths).Slack.MentionRequiredInThreadFor("C999"));
    }

    // The daemon compares DefaultChannelId with channel IDs, so a name there admits no channel.
    [Fact]
    public async Task Name_in_DefaultChannelId_opens_no_channel()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C111"], defaultId: "general");
        WriteAllChannelSecrets();
        using var vm = CreateViewModel(slackProbe: new FakeSlackProbe
        {
            ResolveByName = new Dictionary<string, string> { ["C111"] = "C111", ["general"] = "C999" }
        });

        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);

        Assert.False(DaemonChannelAccess.Load(_paths).Allows(ChannelType.Slack, "C999"));
        Assert.Contains("Dropped #general", vm.Status.Value.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void New_credentials_repair_the_socket_mode()
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Slack": { "Enabled": true, "SocketMode": false, "AllowedChannelIds": ["C111"] } }
            """);
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.RotateCredentials);

        vm.BotTokenInput = "xoxb-new";
        vm.ApplyCredentials();

        Assert.True(DaemonChannelAccess.Load(_paths).Slack.SocketMode);
    }

    private static void StartFirstSetup(ChannelsConfigViewModel vm, ChannelType type)
    {
        vm.Step.CursorIndex = GetAdapterIndex(vm, type);
        Assert.True(vm.TryToggleSelectedAdapterFromPicker());
        Assert.True(vm.Step.IsInSubFlow);
    }

    // The editor accepts a Slack ID only with its letter prefix. A Discord ID has digits only.
    private static string ChannelIdFor(ChannelType type, string digits)
        => type == ChannelType.Slack ? $"C{digits}" : digits;

    private bool StoredEnabled(ChannelType type)
    {
        using var config = JsonDocument.Parse(File.ReadAllText(_paths.NetclawConfigPath));
        return config.RootElement.GetProperty(type.ToString()).GetProperty("Enabled").GetBoolean();
    }

    private static void ActivateMenuAction(ChannelsConfigViewModel vm, ChannelType type, ChannelsManagementAction action)
    {
        vm.OpenAdapterManagement(type);
        var index = vm.GetManagementMenuItems().Select(static item => item.Action).ToList().IndexOf(action);
        vm.MoveManagementMenu(index);
        vm.ActivateManagementMenuItem();
    }

    private static async Task AddChannel(ChannelsConfigViewModel vm, ChannelType type, string reference)
    {
        vm.OpenAdapterManagement(type);
        vm.BeginAddChannel();
        vm.AddChannelInput = reference;
        await vm.AddChannelFromInputAsync();
    }

    private void WriteOneChannelConfig(
        ChannelType type,
        string[] allowed,
        string? defaultId = null,
        bool enabled = true,
        string posture = "Personal",
        string[]? users = null,
        bool allowDirectMessages = false,
        string? defaultName = null,
        string? audiences = null)
    {
        var server = type == ChannelType.Mattermost ? "\"ServerUrl\": \"https://mattermost.example.com\"," : "";
        File.WriteAllText(_paths.NetclawConfigPath,
            $$"""
            {
              "configVersion": 1,
              "Security": { "DeploymentPosture": "{{posture}}" },
              "{{type}}": {
                "Enabled": {{JsonSerializer.Serialize(enabled)}}, {{server}}
                "AllowDirectMessages": {{JsonSerializer.Serialize(allowDirectMessages)}},
                "AllowedUserIds": {{JsonSerializer.Serialize(users ?? [])}},
                {{(audiences is null ? "" : $"\"ChannelAudiences\": {audiences},")}}
                {{(defaultId is null ? "" : $"\"DefaultChannelId\": \"{defaultId}\",")}}
                {{(defaultName is null ? "" : $"\"DefaultChannelName\": \"{defaultName}\",")}}
                "AllowedChannelIds": {{JsonSerializer.Serialize(allowed)}}
              }
            }
            """);
    }

    private static void SetChannels(ChannelsConfigViewModel vm, ChannelType type, string channels)
    {
        if (type == ChannelType.Slack)
            vm.Step.GetAdapterViewModel<SlackStepViewModel>(type).ChannelNamesInput = channels;
        else if (type == ChannelType.Discord)
            vm.Step.GetAdapterViewModel<DiscordStepViewModel>(type).ChannelIdsInput = channels;
        else
            vm.Step.GetAdapterViewModel<MattermostStepViewModel>(type).ChannelIdsInput = channels;
    }

    [Fact]
    public async Task Save_sets_new_secret_without_serializing_plaintext()
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            {
              "configVersion": 1
            }
            """);
        using var vm = CreateViewModel();
        vm.Step.LoadAdapterState(ChannelType.Discord, enabled: true, summary: "1 channel", adapter =>
        {
            var discord = (DiscordStepViewModel)adapter;
            discord.DiscordEnabled = true;
            discord.BotToken = "new-discord-token";
            discord.ChannelIdsInput = "123456789";
        });

        await vm.SaveAsync(TestContext.Current.CancellationToken);

        var serializedSecrets = File.ReadAllText(_paths.SecretsPath);
        Assert.DoesNotContain("new-discord-token", serializedSecrets, StringComparison.Ordinal);
        var secrets = ConfigFileHelper.LoadJsonDict(_paths.SecretsPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(secrets, "Discord.BotToken", out var token));
        Assert.Equal("new-discord-token", ConfigFileHelper.DecryptIfEncrypted(_paths, token?.ToString()));
    }

    [Fact]
    public async Task Save_disabled_existing_provider_preserves_dormant_fields_and_secrets()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        using var vm = CreateViewModel();

        vm.Step.ToggleAdapter(0);
        await vm.SaveAsync(TestContext.Current.CancellationToken);

        var config = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.Enabled", out var enabled));
        Assert.False(Assert.IsType<bool>(enabled));
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.AllowedChannelIds", out var channelsRaw));
        Assert.Equal(3, ToStringArray(channelsRaw).Length);

        var secrets = ConfigFileHelper.LoadJsonDict(_paths.SecretsPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(secrets, "Slack.BotToken", out var botToken));
        Assert.Equal("xoxb-test", ConfigFileHelper.DecryptIfEncrypted(_paths, botToken?.ToString()));
    }

    [Fact]
    public async Task Save_blocks_enabled_provider_with_missing_required_secret()
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            {
              "configVersion": 1
            }
            """);
        using var vm = CreateViewModel();
        vm.Step.LoadAdapterState(ChannelType.Slack, enabled: true, summary: "configured", adapter =>
        {
            var slack = (SlackStepViewModel)adapter;
            slack.SlackEnabled = true;
            slack.AppToken = "xapp-test";
        });

        await vm.SaveAsync(TestContext.Current.CancellationToken);

        Assert.False(vm.IsSaved.Value);
        Assert.Equal("Slack bot token is required.", vm.Status.Value.Text);
    }

    public static TheoryData<ChannelType, Action<IWizardStepViewModel>, string> InvalidFieldBeforeProbeCases { get; } = new()
    {
        {
            ChannelType.Slack,
            adapter =>
            {
                var slack = (SlackStepViewModel)adapter;
                slack.SlackEnabled = true;
                slack.BotToken = "not-a-slack-token";
                slack.AppToken = "xapp-test";
                slack.ChannelNamesInput = "netclaw-support";
            },
            "Slack bot token must start with xoxb-."
        },
        {
            ChannelType.Mattermost,
            adapter =>
            {
                var mattermost = (MattermostStepViewModel)adapter;
                mattermost.MattermostEnabled = true;
                mattermost.ServerUrl = "not-a-url";
                mattermost.BotToken = "mattermost-token";
                mattermost.ChannelIdsInput = "town-square";
            },
            "Mattermost server URL must be an absolute http:// or https:// URL."
        }
    };

    [Theory]
    [MemberData(nameof(InvalidFieldBeforeProbeCases))]
    public async Task Save_blocks_invalid_field_before_probe(
        ChannelType type, Action<IWizardStepViewModel> configureAdapter, string expectedStatusText)
    {
        File.WriteAllText(_paths.NetclawConfigPath, "{ \"configVersion\": 1 }");
        var configBefore = File.ReadAllText(_paths.NetclawConfigPath);
        var (vm, resolveCallCount) = CreateProbedViewModel(type);
        using var scopedVm = vm;
        vm.Step.LoadAdapterState(type, enabled: true, summary: "configured", configureAdapter);

        await vm.SaveAsync(TestContext.Current.CancellationToken);

        Assert.False(vm.IsSaved.Value);
        Assert.Equal(expectedStatusText, vm.Status.Value.Text);
        Assert.Equal(0, resolveCallCount());
        Assert.Equal(configBefore, File.ReadAllText(_paths.NetclawConfigPath));
        Assert.False(File.Exists(_paths.SecretsPath));
    }

    [Fact]
    public async Task Back_from_saved_picker_returns_to_dashboard_or_quits()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        using var vm = CreateViewModel();
        await vm.SaveAsync(TestContext.Current.CancellationToken);

        vm.GoBack();

        Assert.True(vm.IsSaved.Value);
        Assert.True(vm.ShutdownRequestedForTest);
    }

    [Fact]
    public void Config_picker_exposes_done_row_without_save_action()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        using var vm = CreateViewModel();

        Assert.True(vm.Step.ShowDonePickerRow);
        Assert.False(vm.Step.ShowDoneAction);
        Assert.Equal("Done adding channels", vm.Step.DonePickerRowLabel);
        Assert.Equal(vm.Step.Adapters.Count + 1, vm.Step.PickerRowCount);
    }

    [Fact]
    public void Channel_permissions_done_row_returns_to_adapter_menu()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.ActivateManagementMenuItem();
        var doneIndex = vm.GetChannelRows()
            .Select((row, index) => (row, index))
            .Single(entry => entry.row.IsDoneAction)
            .index;

        vm.MoveChannelRow(doneIndex);
        vm.ActivateSelectedChannelRow();

        Assert.Equal(ChannelsConfigScreen.AdapterMenu, vm.Screen.Value);
        Assert.Equal("Done adding channels. Completed changes are already saved.", vm.Status.Value.Text);
    }

    [Fact]
    public void Adapter_menu_done_row_returns_to_picker()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);

        // The discoverable "Done" row (last management item) backs out to the adapter picker, like Esc.
        var items = vm.GetManagementMenuItems();
        var doneIndex = items
            .Select((item, index) => (item, index))
            .Single(entry => entry.item.Action == ChannelsManagementAction.Done)
            .index;
        Assert.Equal("Done", items[doneIndex].Label);

        vm.MoveManagementMenu(doneIndex);
        vm.ActivateManagementMenuItem();

        Assert.Equal(ChannelsConfigScreen.Picker, vm.Screen.Value);
    }

    [Fact]
    public void Esc_from_incomplete_add_channel_draft_writes_nothing()
    {
        WriteAllChannelConfig();
        WriteAllChannelSecrets();
        var configBefore = File.ReadAllText(_paths.NetclawConfigPath);
        var secretsBefore = File.ReadAllText(_paths.SecretsPath);
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.BeginAddChannel();
        vm.AddChannelInput = "C99";

        vm.GoBack();

        Assert.Equal(ChannelsConfigScreen.ChannelPermissions, vm.Screen.Value);
        Assert.Equal(configBefore, File.ReadAllText(_paths.NetclawConfigPath));
        Assert.Equal(secretsBefore, File.ReadAllText(_paths.SecretsPath));
    }

    [Fact]
    public async Task Enable_slack_then_discord_with_channels_then_escape_preserves_both_sections()
    {
        // Reproduces the reported data-loss: a fresh config, enable Slack + add a
        // channel through the picker sub-flow, then enable Discord + add a channel,
        // then Escape back to the dashboard. Both provider sections must survive.
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            {
              "configVersion": 1
            }
            """);
        var slackProbe = new FakeSlackProbe
        {
            NextResolutionResult = new SlackChannelResolutionResult(
                true,
                null,
                [new ResolvedSlackChannel("general", "C100")],
                [])
        };
        var discordProbe = new FakeDiscordProbe
        {
            NextResolutionResult = new DiscordChannelResolutionResult(
                true,
                null,
                [new ResolvedDiscordChannel("555000111", "ops", "Guild")],
                [])
        };
        using var vm = CreateViewModel(slackProbe: slackProbe, discordProbe: discordProbe);

        await EnableAdapterFromPickerWithChannel(vm, ChannelType.Slack, botToken: "xoxb-test", appToken: "xapp-test", channelInput: "general");

        // After Slack setup + add channel the config on disk must already carry Slack.
        var afterSlack = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(afterSlack, "Slack.Enabled", out var slackEnabledEarly));
        Assert.True(Assert.IsType<bool>(slackEnabledEarly));
        Assert.True(ConfigFileHelper.TryGetPathValue(afterSlack, "Slack.AllowedChannelIds", out var slackChannelsEarly));
        Assert.Equal(["C100"], ToStringArray(slackChannelsEarly));

        await EnableAdapterFromPickerWithChannel(vm, ChannelType.Discord, botToken: "discord-token", appToken: null, channelInput: "555000111");

        // After Discord setup both sections must be present on disk.
        var afterDiscord = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(afterDiscord, "Slack.Enabled", out var slackEnabledMid));
        Assert.True(Assert.IsType<bool>(slackEnabledMid));
        Assert.True(ConfigFileHelper.TryGetPathValue(afterDiscord, "Slack.AllowedChannelIds", out var slackChannelsMid));
        Assert.Equal(["C100"], ToStringArray(slackChannelsMid));
        Assert.True(ConfigFileHelper.TryGetPathValue(afterDiscord, "Discord.Enabled", out var discordEnabledMid));
        Assert.True(Assert.IsType<bool>(discordEnabledMid));
        Assert.True(ConfigFileHelper.TryGetPathValue(afterDiscord, "Discord.AllowedChannelIds", out var discordChannelsMid));
        Assert.Equal(["555000111"], ToStringArray(discordChannelsMid));

        // Escape from the picker back to the dashboard.
        vm.GoBack();

        var afterEscape = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(afterEscape, "Slack.Enabled", out var slackEnabledFinal));
        Assert.True(Assert.IsType<bool>(slackEnabledFinal));
        Assert.True(ConfigFileHelper.TryGetPathValue(afterEscape, "Slack.AllowedChannelIds", out var slackChannelsFinal));
        Assert.Equal(["C100"], ToStringArray(slackChannelsFinal));
        Assert.True(ConfigFileHelper.TryGetPathValue(afterEscape, "Discord.Enabled", out var discordEnabledFinal));
        Assert.True(Assert.IsType<bool>(discordEnabledFinal));
        Assert.True(ConfigFileHelper.TryGetPathValue(afterEscape, "Discord.AllowedChannelIds", out var discordChannelsFinal));
        Assert.Equal(["555000111"], ToStringArray(discordChannelsFinal));
    }

    [Fact]
    public async Task Enable_slack_then_discord_via_subflow_channel_names_then_escape_preserves_both()
    {
        // Variant that mirrors the realistic wizard path: channel names are entered
        // during the adapter sub-flow (Slack sub-step 3 / Discord channel-IDs sub-step),
        // which get resolved on the completion autosave. Then add a second adapter and
        // escape. Both sections must survive.
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            {
              "configVersion": 1
            }
            """);
        var slackProbe = new FakeSlackProbe
        {
            NextResolutionResult = new SlackChannelResolutionResult(
                true,
                null,
                [new ResolvedSlackChannel("general", "C100")],
                [])
        };
        var discordProbe = new FakeDiscordProbe
        {
            NextResolutionResult = new DiscordChannelResolutionResult(
                true,
                null,
                [new ResolvedDiscordChannel("555000111", "ops", "Guild")],
                [])
        };
        using var vm = CreateViewModel(slackProbe: slackProbe, discordProbe: discordProbe);

        // Slack: toggle from picker, enter token + channel names in the sub-flow.
        vm.Step.CursorIndex = GetAdapterIndex(vm, ChannelType.Slack);
        Assert.True(vm.TryToggleSelectedAdapterFromPicker());
        var slack = vm.Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack);
        slack.BotToken = "xoxb-test";
        slack.AppToken = "xapp-test";
        slack.ChannelNamesInput = "general";
        for (var i = 0; i < 10 && vm.Step.IsInSubFlow; i++)
            vm.GoNext();
        // Sub-flow completion starts a background label refresh that canonicalizes "general" -> "C100".
        // The probe publishes off-loop; drain on the (test = loop) thread, as the page does on render.
        await SettleBackgroundLabelRefreshAsync(vm);
        vm.GoBack(); // ChannelPermissions -> AdapterMenu
        vm.GoBack(); // AdapterMenu -> Picker

        var afterSlack = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(afterSlack, "Slack.AllowedChannelIds", out var slackChannelsEarly));
        Assert.Equal(["C100"], ToStringArray(slackChannelsEarly));

        // Discord: toggle from picker, enter token + channel IDs in the sub-flow.
        vm.Step.CursorIndex = GetAdapterIndex(vm, ChannelType.Discord);
        Assert.True(vm.TryToggleSelectedAdapterFromPicker());
        var discord = vm.Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord);
        discord.BotToken = "discord-token";
        discord.ChannelIdsInput = "555000111";
        for (var i = 0; i < 10 && vm.Step.IsInSubFlow; i++)
            vm.GoNext();
        await SettleBackgroundLabelRefreshAsync(vm); // canonicalize the Discord sub-flow channel on the loop thread
        vm.GoBack(); // ChannelPermissions -> AdapterMenu
        vm.GoBack(); // AdapterMenu -> Picker

        // Escape to dashboard.
        vm.GoBack();

        var afterEscape = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(afterEscape, "Slack.Enabled", out var slackEnabledFinal));
        Assert.True(Assert.IsType<bool>(slackEnabledFinal));
        Assert.True(ConfigFileHelper.TryGetPathValue(afterEscape, "Slack.AllowedChannelIds", out var slackChannelsFinal));
        Assert.Equal(["C100"], ToStringArray(slackChannelsFinal));
        Assert.True(ConfigFileHelper.TryGetPathValue(afterEscape, "Discord.Enabled", out var discordEnabledFinal));
        Assert.True(Assert.IsType<bool>(discordEnabledFinal));
        Assert.True(ConfigFileHelper.TryGetPathValue(afterEscape, "Discord.AllowedChannelIds", out var discordChannelsFinal));
        Assert.Equal(["555000111"], ToStringArray(discordChannelsFinal));
    }

    // ── Definitive behavior: the persisted allow-list key is the platform's IMMUTABLE channel id.
    // The background resolution (the label-refresh, off the loop thread — never blocking) canonicalizes
    // the editor's channel references to ids: a display name that maps to an id is stored as the id; a
    // display name that maps to NOTHING is never persisted; an id is always kept. This holds for all
    // three adapters. The display name itself is resolved dynamically for rendering and never stored. ──

    [Theory]
    [InlineData(ChannelType.Slack)]
    [InlineData(ChannelType.Discord)]
    [InlineData(ChannelType.Mattermost)]
    public async Task Background_resolution_persists_the_resolved_id_not_the_typed_display_name(ChannelType type)
    {
        WriteFreshConfig();
        using var vm = ViewModelResolving(type, "town-hall", id: "CANONICAL00000000000000000");

        await StageAndRefreshAsync(vm, type, channelInput: "town-hall");

        // The typed display name is gone; the immutable id is what reached disk.
        Assert.Equal(["CANONICAL00000000000000000"], PersistedChannels(type));
    }

    [Theory]
    [InlineData(ChannelType.Slack)]
    [InlineData(ChannelType.Discord)]
    [InlineData(ChannelType.Mattermost)]
    public async Task Background_resolution_does_not_persist_a_display_name_with_no_channel_id(ChannelType type)
    {
        WriteFreshConfig();
        using var vm = ViewModelUnresolved(type, "ghost-channel");

        await StageAndRefreshAsync(vm, type, channelInput: "ghost-channel");

        // A display name the bot can't map to a real channel id is inert in the ACL — it is not saved...
        Assert.Empty(PersistedChannels(type));
        // ...and the operator is told, loudly, exactly what was dropped.
        Assert.Equal(ConfigStatusTone.Warning, vm.Status.Value.Tone);
        Assert.Contains("ghost-channel", vm.Status.Value.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ChannelType.Slack)]
    [InlineData(ChannelType.Discord)]
    [InlineData(ChannelType.Mattermost)]
    public async Task Background_resolution_does_not_persist_names_when_the_bot_lacks_read_scope(ChannelType type)
    {
        // The exact missing-channels:read case: the probe errors, so nothing maps. A typed display name
        // must not survive as an inert allow-list entry, and the underlying reason is surfaced.
        WriteFreshConfig();
        using var vm = ViewModelProbeError(type, "netclaw-test", "Bot token lacks channels:read scope.");

        await StageAndRefreshAsync(vm, type, channelInput: "netclaw-test");

        Assert.Empty(PersistedChannels(type));
        Assert.Equal(ConfigStatusTone.Warning, vm.Status.Value.Tone);
        Assert.Contains("channels:read", vm.Status.Value.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Background_resolution_keeps_a_real_id_even_when_the_bot_cannot_enumerate_it()
    {
        // A real channel id is the stable ACL key. If the probe can't currently see it (private channel,
        // bot not yet a member), a transient display-name miss must NOT delete it.
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Slack": { "Enabled": true, "AllowedChannelIds": ["C0B9JCJASP3"] } }
            """);
        var slackProbe = new FakeSlackProbe
        {
            NextResolutionResult = new SlackChannelResolutionResult(false, null, [], ["C0B9JCJASP3"])
        };
        using var vm = CreateViewModel(slackProbe: slackProbe);

        await vm.StartChannelLookup(ChannelType.Slack, namesMustResolve: true);

        Assert.Equal(["C0B9JCJASP3"], PersistedChannels(ChannelType.Slack));
    }

    [Fact]
    public void Mattermost_channel_row_shows_the_resolved_display_name_not_the_opaque_id()
    {
        // #1324: the stored ACL key is the opaque Mattermost channel id; the list view must render the
        // resolved human display name (as Slack/Discord already do), not the id.
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            { "configVersion": 1, "Mattermost": { "Enabled": true, "ServerUrl": "https://mm.example.com", "AllowedChannelIds": ["4xp9p3onpins8"] } }
            """);
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Mattermost);
        vm.Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost).LastChannelResolution =
            new MattermostChannelResolutionResult(
                true, null, [new ResolvedMattermostChannel("4xp9p3onpins8", "town-square", "Town Square")], []);

        var row = Assert.Single(vm.GetChannelRows(includeAddAction: false), r => r.Id == "4xp9p3onpins8");
        Assert.Equal("Town Square", row.DisplayName);
    }

    [Fact]
    public async Task Add_channel_field_accepts_a_comma_separated_list_and_resolves_each()
    {
        // Regression: "openclaw, netclaw-test" used to be treated as ONE bogus channel. The add field
        // now uses the same CSV parser as the first-connect sub-flow and resolves each reference.
        WriteFreshConfig();
        var slackProbe = new FakeSlackProbe
        {
            ResolveByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["openclaw"] = "C01OPEN",
                ["netclaw-test"] = "C02TEST",
            }
        };
        using var vm = CreateViewModel(slackProbe: slackProbe);
        vm.Step.LoadAdapterState(ChannelType.Slack, enabled: true, summary: "configured", adapter =>
        {
            var slack = (SlackStepViewModel)adapter;
            slack.SlackEnabled = true;
            slack.BotToken = "xoxb-test";
            slack.AppToken = "xapp-test";
        });
        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.BeginAddChannel();
        vm.AddChannelInput = "openclaw, netclaw-test";

        await vm.AddChannelFromInputAsync();

        Assert.Equal(["C01OPEN", "C02TEST"], PersistedChannels(ChannelType.Slack));
    }

    [Fact]
    public async Task Add_channel_field_persists_the_resolved_and_reports_the_unresolved()
    {
        WriteFreshConfig();
        var slackProbe = new FakeSlackProbe
        {
            ResolveByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["openclaw"] = "C01OPEN",
                // "ghost" is intentionally absent — it won't resolve.
            }
        };
        using var vm = CreateViewModel(slackProbe: slackProbe);
        vm.Step.LoadAdapterState(ChannelType.Slack, enabled: true, summary: "configured", adapter =>
        {
            var slack = (SlackStepViewModel)adapter;
            slack.SlackEnabled = true;
            slack.BotToken = "xoxb-test";
            slack.AppToken = "xapp-test";
        });
        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.BeginAddChannel();
        vm.AddChannelInput = "openclaw, ghost";

        await vm.AddChannelFromInputAsync();

        // The resolvable channel is saved as its id; the unresolvable one is not persisted but is flagged.
        Assert.Equal(["C01OPEN"], PersistedChannels(ChannelType.Slack));
        Assert.Equal(ConfigStatusTone.Warning, vm.Status.Value.Tone);
        Assert.Contains("ghost", vm.Status.Value.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Discord_add_then_slack_disable_then_escape_preserves_provider_config()
    {
        WriteAllChannelConfig();
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Discord);
        vm.BeginAddChannel();
        vm.AddChannelInput = "987654321";

        await vm.AddChannelFromInputAsync();
        vm.OpenAdapterManagement(ChannelType.Slack);
        MoveToManagementAction(vm, ChannelsManagementAction.ToggleEnabled);
        vm.ActivateManagementMenuItem();
        vm.GoBack();

        var config = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.Enabled", out var slackEnabled));
        Assert.False(Assert.IsType<bool>(slackEnabled));
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.AllowedChannelIds", out var slackChannelsRaw));
        Assert.Equal(["C01"], ToStringArray(slackChannelsRaw));
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.ChannelAudiences", out var slackAudiencesRaw));
        Assert.Equal("team", ToStringDictionary(slackAudiencesRaw)["C01"]);

        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Discord.Enabled", out var discordEnabled));
        Assert.True(Assert.IsType<bool>(discordEnabled));
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Discord.AllowedChannelIds", out var discordChannelsRaw));
        Assert.Equal(["123456789", "987654321"], ToStringArray(discordChannelsRaw));
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Discord.ChannelAudiences", out var discordAudiencesRaw));
        var discordAudiences = ToStringDictionary(discordAudiencesRaw);
        Assert.Equal("team", discordAudiences["123456789"]);
        Assert.Equal("team", discordAudiences["987654321"]);

        var secrets = ConfigFileHelper.LoadJsonDict(_paths.SecretsPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(secrets, "Slack.BotToken", out var slackBotToken));
        Assert.Equal("xoxb-test", ConfigFileHelper.DecryptIfEncrypted(_paths, slackBotToken?.ToString()));
        Assert.True(ConfigFileHelper.TryGetPathValue(secrets, "Discord.BotToken", out var discordBotToken));
        Assert.Equal("discord-token", ConfigFileHelper.DecryptIfEncrypted(_paths, discordBotToken?.ToString()));
    }

    [Fact]
    public void Configured_adapter_opens_management_menu_without_token_subflow()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        using var vm = CreateViewModel();

        Assert.True(vm.TryOpenSelectedAdapterManagement());

        Assert.Equal(ChannelsConfigScreen.AdapterMenu, vm.Screen.Value);
        Assert.False(vm.Step.IsInSubFlow);
        Assert.Equal(ChannelType.Slack, vm.ActiveAdapterType);
    }

    [Fact]
    public void First_time_adapter_setup_opens_channel_permissions_before_save()
    {
        using var vm = CreateViewModel();
        vm.Step.ToggleAdapter(0);
        var slack = vm.Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack);
        slack.BotToken = "xoxb-test";
        slack.AppToken = "xapp-test";
        slack.ChannelNamesInput = "C01";

        for (var i = 0; i < 5; i++)
            vm.GoNext();

        Assert.Equal(ChannelsConfigScreen.ChannelPermissions, vm.Screen.Value);
        Assert.Equal(ChannelType.Slack, vm.ActiveAdapterType);
        Assert.Contains(vm.GetChannelRows(), row => row.Id == "C01" && !row.IsAddAction);
    }

    [Fact]
    public async Task Add_channel_preserves_credentials_and_adds_at_system_default_audience()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.BeginAddChannel();
        // Resolve-before-add adds an entered ID directly at the deployment-posture
        // default audience (no audience picker during add).
        vm.AddChannelInput = "C09";

        await vm.AddChannelFromInputAsync();
        await vm.SaveAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ChannelsConfigScreen.ChannelPermissions, vm.Screen.Value);
        var config = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.AllowedChannelIds", out var channelsRaw));
        Assert.Equal(["C01", "C02", "C03", "C09"], ToStringArray(channelsRaw));
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.ChannelAudiences", out var audiencesRaw));
        var audiences = ToStringDictionary(audiencesRaw);
        // Personal deployment posture -> Team channel default.
        Assert.Equal("team", audiences["C09"]);

        var secrets = ConfigFileHelper.LoadJsonDict(_paths.SecretsPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(secrets, "Slack.BotToken", out var botToken));
        Assert.Equal("xoxb-test", ConfigFileHelper.DecryptIfEncrypted(_paths, botToken?.ToString()));
    }

    [Fact]
    public async Task Add_channel_resolves_name_to_id_before_adding_and_focuses_the_new_row()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        var slackProbe = new FakeSlackProbe
        {
            NextResolutionResult = new SlackChannelResolutionResult(
                true,
                null,
                [new ResolvedSlackChannel("netclaw-support", "C09")],
                [])
        };
        using var vm = CreateViewModel(slackProbe: slackProbe);
        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.BeginAddChannel();
        vm.AddChannelInput = "netclaw-support";

        await vm.AddChannelFromInputAsync();

        // The resolve ran with the bot token, the resolved ID was added, and we
        // advanced to the channel list with the new row focused.
        Assert.Equal(1, slackProbe.ResolveCallCount);
        Assert.Contains("netclaw-support", slackProbe.LastResolvedNames!);
        Assert.Equal(ChannelsConfigScreen.ChannelPermissions, vm.Screen.Value);
        Assert.True(vm.IsSaved.Value);
        var focusedRow = vm.GetChannelRows()[vm.ChannelRowIndex];
        Assert.Equal("C09", focusedRow.Id);
    }

    [Fact]
    public async Task Add_channel_resolving_to_dm_with_dms_enabled_does_not_throw()
    {
        WriteChannelConfig(); // Slack has AllowDirectMessages: true, so a DM row (Id="dm") exists.
        WriteChannelSecrets();
        var slackProbe = new FakeSlackProbe
        {
            NextResolutionResult = new SlackChannelResolutionResult(
                true,
                null,
                [new ResolvedSlackChannel("dm-collision", "dm")],
                [])
        };
        using var vm = CreateViewModel(slackProbe: slackProbe);
        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.BeginAddChannel();
        vm.AddChannelInput = "dm-collision";

        // The resolved id "dm" collides with the DM row's Id; this previously threw from Single().
        await vm.AddChannelFromInputAsync();

        Assert.Equal(ChannelsConfigScreen.ChannelPermissions, vm.Screen.Value);
        // The newly-added channel row (id "dm", NOT the DM row) is focused.
        var focused = vm.GetChannelRows()[vm.ChannelRowIndex];
        Assert.Equal("dm", focused.Id);
        Assert.False(focused.IsDirectMessage);
    }

    [Fact]
    public async Task Add_channel_that_does_not_resolve_is_dropped_with_a_warning()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        var slackProbe = new FakeSlackProbe
        {
            NextResolutionResult = new SlackChannelResolutionResult(false, null, [], ["ghost"])
        };
        using var vm = CreateViewModel(slackProbe: slackProbe);
        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.BeginAddChannel();
        vm.AddChannelInput = "ghost";

        await vm.AddChannelFromInputAsync();

        // Unified with the first-connect front door: the typed reference is canonicalized through the
        // shared reconcile. A display name that maps to no channel id is dropped (never persisted) and
        // flagged on the permissions screen — not left inert in the ACL.
        Assert.Equal(ChannelsConfigScreen.ChannelPermissions, vm.Screen.Value);
        Assert.Equal(ConfigStatusTone.Warning, vm.Status.Value.Tone);
        Assert.Contains("ghost", vm.Status.Value.Text, StringComparison.Ordinal);
        var config = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.AllowedChannelIds", out var channelsRaw));
        Assert.Equal(["C01", "C02", "C03"], ToStringArray(channelsRaw));
    }

    [Fact]
    public void Cycling_channel_audience_autosaves_without_an_explicit_save()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);

        // The ←/→ audience toggle on the focused channel row (C01, Team). It sets a security-relevant
        // ACL trust tier and must autosave like every other ChannelPermissions mutation — previously
        // it only mutated in-memory state and was silently discarded on Esc.
        var focused = vm.GetChannelRows()[vm.ChannelRowIndex];
        Assert.Equal("C01", focused.Id);

        vm.ChangeSelectedChannelAudience(1); // Team -> Public

        // No explicit Save(): the toggle persisted on its own.
        var config = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.ChannelAudiences", out var audiencesRaw));
        Assert.Equal("public", ToStringDictionary(audiencesRaw)["C01"]);
    }

    [Fact]
    public void Require_mention_loads_on_the_row_and_toggles_with_autosave()
    {
        // A per-channel MentionRequiredInThreadByChannel rule for C1 must (1) load and surface on the
        // channel row, and (2) toggle + autosave from the list (Space), with no explicit save.
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Slack": {
                "Enabled": true,
                "SocketMode": true,
                "AllowedChannelIds": ["C1"],
                "ChannelAudiences": { "C1": "team" },
                "MentionRequiredInThreadByChannel": { "C1": true }
              }
            }
            """);
        WriteChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);

        var c1Index = vm.GetChannelRows()
            .Select((row, index) => (row, index))
            .Single(entry => entry.row.Id == "C1")
            .index;
        vm.MoveChannelRow(c1Index);

        // The load surfaced the rule on the channel row.
        Assert.True(vm.GetChannelRows()[c1Index].MentionRequired);

        // Space toggles it off. A false rule is stored as absence of the key (the
        // map holds only true entries), matching the runtime default.
        vm.ToggleSelectedChannelMentionRequired();
        Assert.False(vm.GetChannelRows()[c1Index].MentionRequired);
        var offConfig = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.False(ConfigFileHelper.TryGetPathValue(offConfig, "Slack.MentionRequiredInThreadByChannel.C1", out _));

        // Space again toggles it back on; the rule autosaves as true.
        vm.ToggleSelectedChannelMentionRequired();
        Assert.True(vm.GetChannelRows()[c1Index].MentionRequired);
        var onConfig = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(onConfig, "Slack.MentionRequiredInThreadByChannel.C1", out var mentionRaw));
        Assert.True(Assert.IsType<bool>(mentionRaw));
    }

    [Fact]
    public async Task Direct_message_audience_is_saved_without_touching_channels()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.BeginDirectMessages();
        vm.ChangeDirectMessageAudience(1); // Personal -> Team.

        vm.ApplyDirectMessages();
        await vm.SaveAsync(TestContext.Current.CancellationToken);

        var config = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.AllowDirectMessages", out var allowDm));
        Assert.True(Assert.IsType<bool>(allowDm));
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.ChannelAudiences", out var audiencesRaw));
        Assert.Equal("team", ToStringDictionary(audiencesRaw)["dm"]);
    }

    [Fact]
    public async Task Rotate_credentials_preserves_blank_secret_and_updates_nonblank_secret()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.BeginRotateCredentials();
        vm.BotTokenInput = "xoxb-new";
        vm.AppTokenInput = string.Empty;

        vm.ApplyCredentials();
        await vm.SaveAsync(TestContext.Current.CancellationToken);

        var secrets = ConfigFileHelper.LoadJsonDict(_paths.SecretsPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(secrets, "Slack.BotToken", out var botToken));
        Assert.Equal("xoxb-new", ConfigFileHelper.DecryptIfEncrypted(_paths, botToken?.ToString()));
        Assert.True(ConfigFileHelper.TryGetPathValue(secrets, "Slack.AppToken", out var appToken));
        Assert.Equal("xapp-test", ConfigFileHelper.DecryptIfEncrypted(_paths, appToken?.ToString()));
    }

    [Theory]
    [MemberData(nameof(ResetConnectionCases))]
    public void Reset_connection_deletes_config_section_and_secrets_immediately(
        ChannelType type,
        string configSection,
        string[] secretPaths)
    {
        WriteAllChannelConfig();
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();

        ConfirmReset(vm, type);

        var config = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.False(ConfigFileHelper.TryGetPathValue(config, configSection, out _));
        var secrets = ConfigFileHelper.LoadJsonDict(_paths.SecretsPath);
        foreach (var secretPath in secretPaths)
            Assert.False(ConfigFileHelper.TryGetPathValue(secrets, secretPath, out _));
        Assert.True(vm.IsSaved.Value);
        Assert.Equal($"{type} reset saved.", vm.Status.Value.Text);
    }

    [Theory]
    [MemberData(nameof(ChannelTypes))]
    public void Reset_connection_survives_reopening_channels_editor_without_outer_save(
        ChannelType type)
    {
        WriteAllChannelConfig();
        WriteAllChannelSecrets();
        using (var vm = CreateViewModel())
        {
            ConfirmReset(vm, type);
        }

        using var reopened = CreateViewModel();

        Assert.False(reopened.Step.IsAdapterKnown(type));
        Assert.False(reopened.Step.IsAdapterEnabled(type));
        Assert.Null(reopened.Step.GetAdapterSummary(GetAdapterIndex(reopened, type)));
    }

    [Theory]
    [InlineData(ChannelType.Discord, "Discord.AllowedChannelIds", "Discord.ChannelAudiences", "987654321")]
    [InlineData(ChannelType.Mattermost, "Mattermost.AllowedChannelIds", "Mattermost.ChannelAudiences", "town-square-2")]
    public async Task Add_channel_management_is_generic_for_discord_and_mattermost(
        ChannelType type,
        string channelsPath,
        string audiencesPath,
        string newChannelId)
    {
        WriteAllChannelConfig();
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();
        vm.OpenAdapterManagement(type);
        vm.BeginAddChannel();
        vm.AddChannelInput = newChannelId;

        await vm.AddChannelFromInputAsync();
        await vm.SaveAsync(TestContext.Current.CancellationToken);

        var config = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(config, channelsPath, out var channelsRaw));
        Assert.Contains(newChannelId, ToStringArray(channelsRaw));
        Assert.True(ConfigFileHelper.TryGetPathValue(config, audiencesPath, out var audiencesRaw));
        Assert.Equal("team", ToStringDictionary(audiencesRaw)[newChannelId]);
    }

    [Fact]
    public async Task Save_resolves_slack_channel_names_to_ids_and_remaps_audiences()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        var slackProbe = new FakeSlackProbe
        {
            NextResolutionResult = new SlackChannelResolutionResult(
                true,
                null,
                [new ResolvedSlackChannel("netclaw-support", "C09")],
                [])
        };
        using var vm = CreateViewModel(slackProbe: slackProbe);
        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.BeginAddChannel();
        vm.AddChannelInput = "netclaw-support";

        await vm.AddChannelFromInputAsync();
        await vm.SaveAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, slackProbe.ResolveCallCount);
        Assert.Equal("xoxb-test", slackProbe.LastBotToken);
        Assert.Contains("netclaw-support", slackProbe.LastResolvedNames!);
        var config = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.AllowedChannelIds", out var channelsRaw));
        Assert.Equal(["C01", "C02", "C03", "C09"], ToStringArray(channelsRaw));
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.ChannelAudiences", out var audiencesRaw));
        var audiences = ToStringDictionary(audiencesRaw);
        Assert.Equal("team", audiences["C09"]);
        Assert.DoesNotContain("netclaw-support", audiences.Keys);

        vm.OpenAdapterManagement(ChannelType.Slack);
        var row = Assert.Single(vm.GetChannelRows(includeAddAction: false), row => row.Id == "C09");
        Assert.Equal("#netclaw-support", row.DisplayName);
    }

    [Fact]
    public async Task Save_resolves_discord_channel_name_to_id()
    {
        // The operator entered a display name; the probe resolves it to the channel id, and the id
        // (not the name) is what persists — so the runtime ACL can match it.
        WriteAllChannelConfig();
        WriteAllChannelSecrets();
        var discordProbe = new FakeDiscordProbe
        {
            NextResolutionResult = new DiscordChannelResolutionResult(
                true, null,
                [new ResolvedDiscordChannel("111222333", "ops", "Stannard Labs")],
                [])
        };
        using var vm = CreateViewModel(discordProbe: discordProbe);
        vm.Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).ChannelIdsInput = "ops";

        Assert.True(await vm.SaveAsync(TestContext.Current.CancellationToken));

        var config = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Discord.AllowedChannelIds", out var channelsRaw));
        Assert.Equal(["111222333"], ToStringArray(channelsRaw));
    }

    [Fact]
    public async Task Save_resolves_mattermost_channel_name_to_id()
    {
        WriteAllChannelConfig();
        WriteAllChannelSecrets();
        var mattermostProbe = new FakeMattermostProbe
        {
            NextResolutionResult = new MattermostChannelResolutionResult(
                true, null,
                [new ResolvedMattermostChannel("ttttttttttttttttttttttttab", "town-square", "Town Square")],
                [])
        };
        using var vm = CreateViewModel(mattermostProbe: mattermostProbe);
        vm.Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost).ChannelIdsInput = "town-square";

        Assert.True(await vm.SaveAsync(TestContext.Current.CancellationToken));

        var config = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Mattermost.AllowedChannelIds", out var channelsRaw));
        Assert.Equal(["ttttttttttttttttttttttttab"], ToStringArray(channelsRaw));
    }

    // The probe's API call worked (ErrorMessage null) but one entry did not resolve. Per the
    // fail-loud decision, an unresolvable channel is an inert allow-list entry the runtime ACL
    // can never match, so the save BLOCKS and persists nothing — not even the resolved channel
    // or token — rather than keeping a dead name. The operator must fix or remove it. Holds for
    // all three adapters; only the probe type, channel-field name, and literal tokens differ.
    public static TheoryData<ChannelType, string, object, string> UnresolvedChannelCases { get; } = new()
    {
        {
            ChannelType.Slack,
            "openclaw, fake-channel",
            new SlackChannelResolutionResult(
                false, null, [new ResolvedSlackChannel("openclaw", "C99")], ["fake-channel"]),
            "#fake-channel"
        },
        {
            ChannelType.Discord,
            "123456789, 987654321",
            new DiscordChannelResolutionResult(
                false, null, [new ResolvedDiscordChannel("123456789", "ops", "Stannard Labs")], ["987654321"]),
            "#987654321"
        },
        {
            ChannelType.Mattermost,
            "town-square, bogus",
            new MattermostChannelResolutionResult(
                false, null, [new ResolvedMattermostChannel("town-square", "town-square", "Town Square")], ["bogus"]),
            "#bogus"
        }
    };

    [Theory]
    [MemberData(nameof(UnresolvedChannelCases))]
    public async Task Save_blocks_when_channel_unresolved_and_persists_nothing(
        ChannelType type, string channelInput, object resolutionResult, string expectedUnresolvedTag)
    {
        // Slack's fixture predates the others and uses the partial WriteChannelConfig; Discord and
        // Mattermost use the full fixture. Preserved as-is rather than normalized to keep this an
        // honest consolidation of the original three tests.
        if (type == ChannelType.Slack)
        {
            WriteChannelConfig();
            WriteChannelSecrets();
        }
        else
        {
            WriteAllChannelConfig();
            WriteAllChannelSecrets();
        }
        var configBefore = File.ReadAllText(_paths.NetclawConfigPath);
        var secretsBefore = File.ReadAllText(_paths.SecretsPath);
        var (vm, resolveCallCount) = CreateVmWithChannelInput(type, resolutionResult, channelInput);
        using var scopedVm = vm;

        var saved = await vm.SaveAsync(TestContext.Current.CancellationToken);

        Assert.False(saved);
        Assert.False(vm.IsSaved.Value);
        Assert.Equal(ConfigStatusTone.Error, vm.Status.Value.Tone);
        Assert.Contains(expectedUnresolvedTag, vm.Status.Value.Text);
        Assert.Contains("Could not resolve", vm.Status.Value.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, resolveCallCount());
        Assert.Equal(configBefore, File.ReadAllText(_paths.NetclawConfigPath));
        Assert.Equal(secretsBefore, File.ReadAllText(_paths.SecretsPath));
    }

    // The probe itself failed (ErrorMessage set): we cannot validate, so the save must block and
    // persist nothing — not even the resolved channels or token. Holds for all three adapters.
    public static TheoryData<ChannelType, string, object, string> ProbeFailureCases { get; } = new()
    {
        { ChannelType.Slack, "openclaw", new SlackChannelResolutionResult(false, "invalid_auth", [], []), "invalid_auth" },
        { ChannelType.Discord, "987654321", new DiscordChannelResolutionResult(false, "Unauthorized", [], []), "Unauthorized" },
        { ChannelType.Mattermost, "bogus", new MattermostChannelResolutionResult(false, "connection refused", [], []), "connection refused" }
    };

    [Theory]
    [MemberData(nameof(ProbeFailureCases))]
    public async Task Save_blocks_when_probe_fails_and_persists_nothing(
        ChannelType type, string channelInput, object resolutionResult, string error)
    {
        if (type == ChannelType.Slack)
        {
            WriteChannelConfig();
            WriteChannelSecrets();
        }
        else
        {
            WriteAllChannelConfig();
            WriteAllChannelSecrets();
        }
        var configBefore = File.ReadAllText(_paths.NetclawConfigPath);
        var secretsBefore = File.ReadAllText(_paths.SecretsPath);
        var (vm, resolveCallCount) = CreateVmWithChannelInput(type, resolutionResult, channelInput);
        using var scopedVm = vm;

        var saved = await vm.SaveAsync(TestContext.Current.CancellationToken);

        Assert.False(saved);
        Assert.False(vm.IsSaved.Value);
        Assert.Equal($"{type} channel lookup failed: {error}", vm.Status.Value.Text);
        Assert.Equal(ConfigStatusTone.Error, vm.Status.Value.Tone);
        Assert.Equal(1, resolveCallCount());
        Assert.Equal(configBefore, File.ReadAllText(_paths.NetclawConfigPath));
        Assert.Equal(secretsBefore, File.ReadAllText(_paths.SecretsPath));
    }

    [Fact]
    public async Task SaveAsync_surfaces_dynamic_validation_exception_to_awaited_caller()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        var slackProbe = new FakeSlackProbe
        {
            ResolutionException = new InvalidOperationException("Slack lookup exploded")
        };
        using var vm = CreateViewModel(slackProbe: slackProbe);
        var slack = vm.Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack);
        slack.ChannelNamesInput = "netclaw-support";

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => vm.SaveAsync(TestContext.Current.CancellationToken));

        Assert.Equal("Slack lookup exploded", ex.Message);
        Assert.Equal(1, slackProbe.ResolveCallCount);
    }

    [Fact]
    public async Task Save_from_input_surfaces_dynamic_validation_exception_as_status_without_persistence()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        var configBefore = File.ReadAllText(_paths.NetclawConfigPath);
        var secretsBefore = File.ReadAllText(_paths.SecretsPath);
        var slackProbe = new FakeSlackProbe
        {
            ResolutionException = new InvalidOperationException("Slack lookup exploded")
        };
        using var vm = CreateViewModel(slackProbe: slackProbe);
        var slack = vm.Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack);
        slack.ChannelNamesInput = "netclaw-support";

        await vm.SaveFromInputAsync(TestContext.Current.CancellationToken);

        Assert.Equal("Channel settings save failed: Slack lookup exploded", vm.Status.Value.Text);
        Assert.Equal(ConfigStatusTone.Error, vm.Status.Value.Tone);
        Assert.Equal(configBefore, File.ReadAllText(_paths.NetclawConfigPath));
        Assert.Equal(secretsBefore, File.ReadAllText(_paths.SecretsPath));
    }

    [Fact]
    public async Task Save_uses_resolved_discord_channel_names_in_management_rows()
    {
        WriteAllChannelConfig();
        WriteAllChannelSecrets();
        var discordProbe = new FakeDiscordProbe
        {
            NextResolutionResult = new DiscordChannelResolutionResult(
                true,
                null,
                [new ResolvedDiscordChannel("123456789", "netclaw", "Stannard Labs")],
                [])
        };
        using var vm = CreateViewModel(discordProbe: discordProbe);

        await vm.SaveAsync(TestContext.Current.CancellationToken);
        vm.OpenAdapterManagement(ChannelType.Discord);

        var row = Assert.Single(vm.GetChannelRows(includeAddAction: false), row => row.Id == "123456789");
        Assert.Equal("Stannard Labs / #netclaw", row.DisplayName);
    }

    [Fact]
    public async Task Open_management_resolves_persisted_slack_channel_labels()
    {
        WriteAllChannelConfig();
        WriteAllChannelSecrets();
        var slackProbe = new FakeSlackProbe
        {
            NextResolutionResult = new SlackChannelResolutionResult(
                true,
                null,
                [new ResolvedSlackChannel("general", "C01")],
                [])
        };
        using var vm = CreateViewModel(slackProbe: slackProbe);

        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.ActivateManagementMenuItem(); // starts the background label refresh (probe publishes off-loop)
        await SettleBackgroundLabelRefreshAsync(vm); // loop thread applies the published result

        Assert.Equal(1, slackProbe.ResolveCallCount);
        Assert.Equal(["C01"], slackProbe.LastResolvedNames);
        var row = Assert.Single(vm.GetChannelRows(includeAddAction: false), row => row.Id == "C01");
        Assert.Equal("#general", row.DisplayName);
    }

    // A lookup can take 30 s. A save must not wait for it, and must not stop it: without its result, a
    // name in the list never becomes an ID.
    [Fact]
    public async Task Save_neither_waits_for_a_running_lookup_nor_stops_it()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["C01", "general"], users: []);
        WriteAllChannelSecrets();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slackProbe = new FakeSlackProbe
        {
            ReleaseResolve = release.Task,
            ResolveByName = new Dictionary<string, string> { ["C01"] = "C01", ["general"] = "C02" }
        };
        using var vm = CreateViewModel(slackProbe: slackProbe);
        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);

        vm.BeginAllowedUsers();
        vm.AllowedUsersInput = "U1";
        vm.ApplyAllowedUsers();

        Assert.Equal(["U1"], DaemonChannelAccess.Load(_paths).Slack.AllowedUserIds);
        Assert.False(vm.PendingLookups.IsCompleted);
        release.SetResult();
        await vm.PendingLookups;
        Assert.Equal(1, slackProbe.ResolveCallCount);
        Assert.Equal(["C01", "C02"], PersistedChannels(ChannelType.Slack));
        Assert.Equal(["U1"], DaemonChannelAccess.Load(_paths).Slack.AllowedUserIds);
    }

    // The result of the lookup belongs to the connection that the reset deletes.
    [Fact]
    public async Task Reset_stops_a_running_lookup()
    {
        WriteOneChannelConfig(ChannelType.Slack, allowed: ["general"]);
        WriteAllChannelSecrets();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = CreateViewModel(slackProbe: new FakeSlackProbe
        {
            ReleaseResolve = release.Task,
            ResolveByName = new Dictionary<string, string> { ["general"] = "C01" }
        });
        ActivateMenuAction(vm, ChannelType.Slack, ChannelsManagementAction.ManageChannels);
        var lookup = vm.PendingLookups;

        ConfirmReset(vm, ChannelType.Slack);
        await lookup.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        using var config = JsonDocument.Parse(File.ReadAllText(_paths.NetclawConfigPath));
        Assert.False(config.RootElement.TryGetProperty("Slack", out _));
        Assert.Equal("Slack reset saved.", vm.Status.Value.Text);
    }

    [Fact]
    public async Task Disposing_editor_stops_a_running_lookup()
    {
        WriteChannelConfig();
        WriteChannelSecrets();
        var slackProbe = new FakeSlackProbe { DelayBeforeResult = TimeSpan.FromMinutes(5) };
        var vm = CreateViewModel(slackProbe: slackProbe);
        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.BeginAddChannel();
        vm.AddChannelInput = "c-09";

        var lookup = vm.AddChannelFromInputAsync();
        Assert.False(lookup.IsCompleted);

        vm.Dispose();

        // The lookup must end now, and not after the five minutes, and must not touch the disposed state.
        await lookup.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Background_label_refresh_probes_off_loop_without_mutating_shared_state_until_marshaled_apply()
    {
        // The off-loop label-refresh race (issue #1426): the background refresh used to RECONCILE in its
        // continuation — mutating _channelAudiences / the Step channel ids / IsSaved / Status / disk — on a
        // thread-pool thread, concurrently with the loop thread reading that state for render (GetChannelRows /
        // FormatChannelLabel) and mutating it in the ←/→ audience handler. _channelAudiences is a plain
        // Dictionary and the audience is a security-relevant ACL trust tier, so the concurrent access was a
        // torn read / lost update.
        //
        // After the fix the background path does ONLY the pure probe off-loop and marshals the reconcile back
        // onto the loop via InvokeAsync. This test proves the invariant deterministically (no Thread.Sleep /
        // Task.Delay — a finite probe-entered/release handshake): hold the probe open mid-flight and assert
        // shared view-model state is UNCHANGED while the continuation is parked off-loop. The stored channel is
        // a literal name ("netclaw-test") that resolves to "C99", so a reconcile WOULD be observable — it must
        // not appear until the marshaled apply runs.
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Slack": {
                "Enabled": true,
                "SocketMode": true,
                "AllowedChannelIds": ["C01", "netclaw-test"],
                "AllowedUserIds": ["U01"],
                "AllowDirectMessages": true,
                "ChannelAudiences": { "C01": "team", "netclaw-test": "public", "dm": "personal" }
              }
            }
            """);
        WriteChannelSecrets();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slackProbe = new FakeSlackProbe
        {
            ReleaseResolve = gate.Task, // park the probe in flight until we release it
            NextResolutionResult = new SlackChannelResolutionResult(
                true,
                null,
                [new ResolvedSlackChannel("general", "C01"), new ResolvedSlackChannel("netclaw-test", "C99")],
                [])
        };
        using var vm = CreateViewModel(slackProbe: slackProbe);

        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.ActivateManagementMenuItem();        // starts the fire-and-forget background refresh
        await slackProbe.ResolveEntered;        // the probe is now parked off-loop, continuation suspended

        // While the probe continuation is suspended off-loop, NOTHING shared has moved: render reads succeed and
        // the stored allow-list is still the un-canonicalized name. A regression that reconciled off-loop would
        // already show "C99" here (or tear the Dictionary GetChannelRows enumerates).
        var rowsWhileParked = vm.GetChannelRows(includeAddAction: false)
            .Where(r => !r.IsAction && !r.IsDirectMessage).Select(r => r.Id).ToArray();
        Assert.Equal(["C01", "netclaw-test"], rowsWhileParked);
        Assert.Equal(["C01", "netclaw-test"], PersistedChannels(ChannelType.Slack));
        Assert.False(vm.IsSaved.Value);

        // Release the probe and let the marshaled apply run (InvokeAsync's unbound default applies inline, the
        // post-frame state the loop reaches in production). Only now does the reconcile land.
        gate.SetResult();
        await SettleBackgroundLabelRefreshAsync(vm);

        Assert.Equal(["C01", "C99"], PersistedChannels(ChannelType.Slack));
        Assert.Equal(
            ["C01", "C99"],
            vm.GetChannelRows(includeAddAction: false).Where(r => !r.IsAction && !r.IsDirectMessage).Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task ApplyResetConfirmation_surfaces_save_failure_without_crashing_the_loop()
    {
        WriteAllChannelConfig();
        WriteAllChannelSecrets();
        using var vm = CreateViewModel();

        vm.OpenAdapterManagement(ChannelType.Slack);
        MoveToManagementAction(vm, ChannelsManagementAction.ResetConnection);
        vm.ActivateManagementMenuItem();
        vm.MoveResetConfirmation(1);

        // Force the reset's session.Save() to fail like a disk-full / permission-denied failure:
        // AtomicFile cannot replace a path that is a directory. Cycle-1's race fix added the
        // cancel-and-await guard here but left the write+reload unguarded.
        File.Delete(_paths.NetclawConfigPath);
        Directory.CreateDirectory(_paths.NetclawConfigPath);

        vm.ApplyResetConfirmation(); // must not throw into the Termina event loop

        Assert.Equal(ConfigStatusTone.Error, vm.Status.Value.Tone);
        // Stayed on the confirmation screen instead of advancing as if the reset succeeded.
        Assert.Equal(ChannelsConfigScreen.ResetConfirm, vm.Screen.Value);
    }

    [Fact]
    public void Autosave_of_a_completed_action_does_not_run_the_network_channel_probe()
    {
        WriteAllChannelConfig();
        WriteAllChannelSecrets();
        var slackProbe = new FakeSlackProbe();
        using var vm = CreateViewModel(slackProbe: slackProbe);

        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.ActivateManagementMenuItem(); // enters Manage Channels; the background label refresh probes once
        var probesBeforeAutosave = slackProbe.ResolveCallCount;

        // Removing a channel is a completed action that autosaves. With the fix the autosave
        // persists immediately and does NOT block the loop on a fresh channel-access probe.
        vm.RemoveSelectedChannel();

        Assert.True(vm.IsSaved.Value);
        Assert.Equal(probesBeforeAutosave, slackProbe.ResolveCallCount);
    }

    [Fact]
    public async Task Open_management_normalizes_resolved_slack_channel_name_to_id_and_persists()
    {
        // Bug C: a channel saved as a literal NAME (it did not resolve at first save) stays inert
        // in the runtime ACL, which matches AllowedChannelIds by Slack channel ID. Once the bot can
        // see the channel, re-opening management must rewrite the stored name to its canonical ID
        // and persist so the ACL matches — and the audience must travel with it.
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Slack": {
                "Enabled": true,
                "SocketMode": true,
                "AllowedChannelIds": ["C01", "netclaw-test"],
                "AllowedUserIds": ["U01"],
                "AllowDirectMessages": true,
                "ChannelAudiences": { "C01": "team", "netclaw-test": "public", "dm": "personal" }
              }
            }
            """);
        WriteChannelSecrets();
        var slackProbe = new FakeSlackProbe
        {
            NextResolutionResult = new SlackChannelResolutionResult(
                true,
                null,
                [new ResolvedSlackChannel("general", "C01"), new ResolvedSlackChannel("netclaw-test", "C99")],
                [])
        };
        using var vm = CreateViewModel(slackProbe: slackProbe);

        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.ActivateManagementMenuItem();
        await SettleBackgroundLabelRefreshAsync(vm); // loop thread applies the published resolution

        // The stored name was rewritten to its ID on disk so the runtime ACL can match it.
        var config = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.AllowedChannelIds", out var channelsRaw));
        Assert.Equal(["C01", "C99"], ToStringArray(channelsRaw));
        // The audience moved from the name to the ID; the stale name key is gone.
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.ChannelAudiences", out var audiencesRaw));
        var audiences = ToStringDictionary(audiencesRaw);
        Assert.Equal("public", audiences["C99"]);
        Assert.DoesNotContain("netclaw-test", audiences.Keys);
        // The row now renders the resolved label like any other channel.
        var row = Assert.Single(vm.GetChannelRows(includeAddAction: false), row => row.Id == "C99");
        Assert.Equal("#netclaw-test", row.DisplayName);
    }

    [Fact]
    public async Task Open_management_does_not_rewrite_already_canonical_slack_channels()
    {
        // Guard against spurious writes: opening management when every channel is already stored
        // as its canonical ID must not rewrite the config file at all.
        WriteChannelConfig(); // AllowedChannelIds: ["C01", "C02", "C03"] — all IDs.
        WriteChannelSecrets();
        var configBefore = File.ReadAllText(_paths.NetclawConfigPath);
        var slackProbe = new FakeSlackProbe
        {
            NextResolutionResult = new SlackChannelResolutionResult(
                true,
                null,
                [
                    new ResolvedSlackChannel("general", "C01"),
                    new ResolvedSlackChannel("dev", "C02"),
                    new ResolvedSlackChannel("random", "C03")
                ],
                [])
        };
        using var vm = CreateViewModel(slackProbe: slackProbe);

        vm.OpenAdapterManagement(ChannelType.Slack);
        vm.ActivateManagementMenuItem();
        await SettleBackgroundLabelRefreshAsync(vm); // reconcile runs but every channel is already canonical

        Assert.Equal(configBefore, File.ReadAllText(_paths.NetclawConfigPath));
    }

    [Fact]
    public async Task Open_management_resolves_persisted_discord_channel_labels()
    {
        WriteAllChannelConfig();
        WriteAllChannelSecrets();
        var discordProbe = new FakeDiscordProbe
        {
            NextResolutionResult = new DiscordChannelResolutionResult(
                true,
                null,
                [new ResolvedDiscordChannel("123456789", "ops", "Stannard Labs")],
                [])
        };
        using var vm = CreateViewModel(discordProbe: discordProbe);

        vm.OpenAdapterManagement(ChannelType.Discord);
        vm.ActivateManagementMenuItem();
        await SettleBackgroundLabelRefreshAsync(vm); // loop thread applies the published resolution

        Assert.Equal(1, discordProbe.ResolveCallCount);
        Assert.Equal(["123456789"], discordProbe.LastResolvedIds);
        var row = Assert.Single(vm.GetChannelRows(includeAddAction: false), row => row.Id == "123456789");
        Assert.Equal("Stannard Labs / #ops", row.DisplayName);
    }

    [Fact]
    public async Task Save_true_for_picker_enabled_adapter_persists_section_even_if_child_flag_desyncs()
    {
        // Regression for the confirmed data-loss: validation gates on the picker's
        // Step.IsAdapterEnabled while the contribution used to gate on the sub-VM's
        // SlackEnabled flag. When those two "is-enabled" sources disagree, the save
        // validated + probed Slack as enabled but persisted only Slack.Enabled=false,
        // dropping the live section while Save() still returned true ("saved").
        //
        // The invariant under test: Save() returning true MUST imply the
        // picker-enabled adapter's section (Enabled=true + AllowedChannelIds) is on
        // disk. Force the desync by flipping only the sub-VM flag — the picker keeps
        // these in lockstep today, so this stands in for any future code path that
        // mutates one source without the other.
        WriteChannelConfig();
        WriteChannelSecrets();
        using var vm = CreateViewModel();

        var slack = vm.Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack);
        Assert.True(vm.Step.IsAdapterEnabled(ChannelType.Slack));
        slack.SlackEnabled = false; // Desync: picker still enabled, child flag disabled.
        slack.ChannelNamesInput = "C01, C02, C03";

        var saved = await vm.SaveAsync(TestContext.Current.CancellationToken);

        Assert.True(saved);
        var config = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.Enabled", out var enabled));
        Assert.True(Assert.IsType<bool>(enabled));
        Assert.True(ConfigFileHelper.TryGetPathValue(config, "Slack.AllowedChannelIds", out var channelsRaw));
        Assert.Equal(["C01", "C02", "C03"], ToStringArray(channelsRaw));

        var secrets = ConfigFileHelper.LoadJsonDict(_paths.SecretsPath);
        Assert.True(ConfigFileHelper.TryGetPathValue(secrets, "Slack.BotToken", out var botToken));
        Assert.Equal("xoxb-test", ConfigFileHelper.DecryptIfEncrypted(_paths, botToken?.ToString()));
    }

    [Fact]
    public async Task Save_blocks_when_any_channel_unresolvable_and_persists_nothing()
    {
        // Fail-loud invariant (operator decision): the operator entered three channel NAMES where
        // only one resolves. Rather than persisting the unresolvable names as inert allow-list
        // entries that silently grant nothing (the prior behavior that shipped a dead allow-list and
        // bit a live deployment), the save BLOCKS and persists nothing — not the valid channel, not
        // the bot token — until the bad names are fixed or removed.
        WriteChannelConfig();
        WriteChannelSecrets();
        var configBefore = File.ReadAllText(_paths.NetclawConfigPath);
        var secretsBefore = File.ReadAllText(_paths.SecretsPath);
        var slackProbe = new FakeSlackProbe
        {
            NextResolutionResult = new SlackChannelResolutionResult(
                false,
                null,
                [new ResolvedSlackChannel("openclaw", "C77")],
                ["netclaw-test", "fake-channel"])
        };
        using var vm = CreateViewModel(slackProbe: slackProbe);
        var slack = vm.Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack);
        Assert.True(vm.Step.IsAdapterEnabled(ChannelType.Slack));
        slack.ChannelNamesInput = "netclaw-test, openclaw, fake-channel";

        var saved = await vm.SaveAsync(TestContext.Current.CancellationToken);

        Assert.False(saved);
        Assert.False(vm.IsSaved.Value);
        Assert.Equal(ConfigStatusTone.Error, vm.Status.Value.Tone);
        Assert.Contains("#netclaw-test", vm.Status.Value.Text);
        Assert.Contains("#fake-channel", vm.Status.Value.Text);
        Assert.Equal(configBefore, File.ReadAllText(_paths.NetclawConfigPath));
        Assert.Equal(secretsBefore, File.ReadAllText(_paths.SecretsPath));
    }

    private ChannelsConfigViewModel CreateViewModel(
        FakeSlackProbe? slackProbe = null,
        FakeDiscordProbe? discordProbe = null,
        FakeMattermostProbe? mattermostProbe = null)
        => new(_paths,
            slackProbe ?? new FakeSlackProbe(),
            discordProbe ?? new FakeDiscordProbe(),
            mattermostProbe ?? new FakeMattermostProbe());

    private void WriteFreshConfig()
        => File.WriteAllText(_paths.NetclawConfigPath, """{ "configVersion": 1 }""");

    private string[] PersistedChannels(ChannelType type)
    {
        var config = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        return ConfigFileHelper.TryGetPathValue(config, $"{type}.AllowedChannelIds", out var raw)
            ? ToStringArray(raw)
            : [];
    }

    // A VM whose probe resolves `name` -> `id` for the given adapter.
    private ChannelsConfigViewModel ViewModelResolving(ChannelType type, string name, string id) => type switch
    {
        ChannelType.Slack => CreateViewModel(slackProbe: new FakeSlackProbe
        {
            NextResolutionResult = new SlackChannelResolutionResult(true, null, [new ResolvedSlackChannel(name, id)], [])
        }),
        ChannelType.Discord => CreateViewModel(discordProbe: new FakeDiscordProbe
        {
            NextResolutionResult = new DiscordChannelResolutionResult(true, null, [new ResolvedDiscordChannel(id, name, "Guild")], [])
        }),
        ChannelType.Mattermost => CreateViewModel(mattermostProbe: new FakeMattermostProbe
        {
            NextResolutionResult = new MattermostChannelResolutionResult(true, null, [new ResolvedMattermostChannel(id, name, name)], [])
        }),
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    // A VM whose probe is reachable but reports `name` as not found (no such channel the bot can see).
    private ChannelsConfigViewModel ViewModelUnresolved(ChannelType type, string name) => type switch
    {
        ChannelType.Slack => CreateViewModel(slackProbe: new FakeSlackProbe
        {
            NextResolutionResult = new SlackChannelResolutionResult(false, null, [], [name])
        }),
        ChannelType.Discord => CreateViewModel(discordProbe: new FakeDiscordProbe
        {
            NextResolutionResult = new DiscordChannelResolutionResult(false, null, [], [name])
        }),
        ChannelType.Mattermost => CreateViewModel(mattermostProbe: new FakeMattermostProbe
        {
            NextResolutionResult = new MattermostChannelResolutionResult(false, null, [], [name])
        }),
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    // A VM whose probe fails outright (auth/scope/network) and so maps nothing.
    private ChannelsConfigViewModel ViewModelProbeError(ChannelType type, string name, string error) => type switch
    {
        ChannelType.Slack => CreateViewModel(slackProbe: new FakeSlackProbe
        {
            NextResolutionResult = new SlackChannelResolutionResult(false, error, [], [name])
        }),
        ChannelType.Discord => CreateViewModel(discordProbe: new FakeDiscordProbe
        {
            NextResolutionResult = new DiscordChannelResolutionResult(false, error, [], [name])
        }),
        ChannelType.Mattermost => CreateViewModel(mattermostProbe: new FakeMattermostProbe
        {
            NextResolutionResult = new MattermostChannelResolutionResult(false, error, [], [name])
        }),
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    // Builds a VM wired to a probe that returns `resolutionResult`, with `channelInput` staged on the
    // adapter's channel field (Slack: ChannelNamesInput; Discord/Mattermost: ChannelIdsInput). The returned
    // delegate reads ResolveCallCount off whichever concrete probe was created, since the three fakes share
    // no common probe-call-count interface. Shared by the unresolved-channel and probe-failure theories.
    private (ChannelsConfigViewModel Vm, Func<int> ResolveCallCount) CreateVmWithChannelInput(
        ChannelType type, object resolutionResult, string channelInput)
    {
        switch (type)
        {
            case ChannelType.Slack:
            {
                var probe = new FakeSlackProbe { NextResolutionResult = (SlackChannelResolutionResult)resolutionResult };
                var vm = CreateViewModel(slackProbe: probe);
                vm.Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack).ChannelNamesInput = channelInput;
                return (vm, () => probe.ResolveCallCount);
            }
            case ChannelType.Discord:
            {
                var probe = new FakeDiscordProbe { NextResolutionResult = (DiscordChannelResolutionResult)resolutionResult };
                var vm = CreateViewModel(discordProbe: probe);
                vm.Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).ChannelIdsInput = channelInput;
                return (vm, () => probe.ResolveCallCount);
            }
            case ChannelType.Mattermost:
            {
                var probe = new FakeMattermostProbe { NextResolutionResult = (MattermostChannelResolutionResult)resolutionResult };
                var vm = CreateViewModel(mattermostProbe: probe);
                vm.Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost).ChannelIdsInput = channelInput;
                return (vm, () => probe.ResolveCallCount);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(type));
        }
    }

    // Builds a VM wired to a freshly-created, default-state probe for `type` — no resolution result or
    // channel field is staged, since the caller drives adapter state itself (e.g. via LoadAdapterState).
    // Used by tests that block before the probe is ever reached.
    private (ChannelsConfigViewModel Vm, Func<int> ResolveCallCount) CreateProbedViewModel(ChannelType type)
    {
        switch (type)
        {
            case ChannelType.Slack:
            {
                var probe = new FakeSlackProbe();
                return (CreateViewModel(slackProbe: probe), () => probe.ResolveCallCount);
            }
            case ChannelType.Discord:
            {
                var probe = new FakeDiscordProbe();
                return (CreateViewModel(discordProbe: probe), () => probe.ResolveCallCount);
            }
            case ChannelType.Mattermost:
            {
                var probe = new FakeMattermostProbe();
                return (CreateViewModel(mattermostProbe: probe), () => probe.ResolveCallCount);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(type));
        }
    }

    // Stages an enabled adapter carrying `channelInput` in its channel field, then runs the background
    // resolution that canonicalizes it (the path the sub-flow completion triggers, exercised directly).
    private static async Task StageAndRefreshAsync(ChannelsConfigViewModel vm, ChannelType type, string channelInput)
    {
        vm.Step.LoadAdapterState(type, enabled: true, summary: "configured", adapter =>
        {
            switch (adapter)
            {
                case SlackStepViewModel slack:
                    slack.SlackEnabled = true;
                    slack.BotToken = "xoxb-test";
                    slack.AppToken = "xapp-test";
                    slack.ChannelNamesInput = channelInput;
                    break;
                case DiscordStepViewModel discord:
                    discord.DiscordEnabled = true;
                    discord.BotToken = "discord-token";
                    discord.ChannelIdsInput = channelInput;
                    break;
                case MattermostStepViewModel mattermost:
                    mattermost.MattermostEnabled = true;
                    mattermost.ServerUrl = "https://mm.example.com";
                    mattermost.BotToken = "mm-token";
                    mattermost.ChannelIdsInput = channelInput;
                    break;
            }
        });

        await vm.StartChannelLookup(type, namesMustResolve: true);
    }

    // Awaits the fire-and-forget background label refresh started by OpenAdapterManagement/ManageChannels
    // (StartChannelLabelResolution). The background path probes off-loop, then marshals the reconcile onto the
    // Termina loop via InvokeAsync. Unbound to a host (as here), InvokeAsync's default runs that apply inline,
    // so by the time the tracked task completes the reconcile has run — exactly the post-frame state the loop
    // reaches in production. Awaiting the task is therefore enough to observe the canonicalized result.
    private static async Task SettleBackgroundLabelRefreshAsync(ChannelsConfigViewModel vm)
    {
        await vm.PendingLookups;
    }

    // Drives the real picker-driven entry flow for a brand-new adapter: select its
    // row in the picker, toggle it on (which enters the credential/channel sub-flow),
    // stage credentials + channel input on the step VM, step through the sub-flow to
    // completion (autosaves), then resolve+add one channel in the permissions screen.
    private static async Task EnableAdapterFromPickerWithChannel(
        ChannelsConfigViewModel vm,
        ChannelType type,
        string botToken,
        string? appToken,
        string channelInput)
    {
        var adapterIndex = GetAdapterIndex(vm, type);
        vm.Step.CursorIndex = adapterIndex;
        Assert.True(vm.TryToggleSelectedAdapterFromPicker());
        Assert.True(vm.Step.IsInSubFlow);

        switch (type)
        {
            case ChannelType.Slack:
                var slack = vm.Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack);
                slack.BotToken = botToken;
                slack.AppToken = appToken;
                break;
            case ChannelType.Discord:
                vm.Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).BotToken = botToken;
                break;
        }

        // Walk the sub-flow to completion; GoNext returns to the picker and opens the
        // channel-permissions screen with an autosave once the sub-flow finishes.
        for (var i = 0; i < 10 && vm.Step.IsInSubFlow; i++)
            vm.GoNext();

        Assert.False(vm.Step.IsInSubFlow);
        Assert.Equal(ChannelsConfigScreen.ChannelPermissions, vm.Screen.Value);

        // Sub-flow completion opens the permissions screen and starts a background label refresh for the
        // names entered in the sub-flow. The probe publishes off-loop; drain it on the (test = loop) thread
        // to canonicalize those names to ids before adding the next channel — what the page does on render.
        await SettleBackgroundLabelRefreshAsync(vm);

        vm.BeginAddChannel();
        vm.AddChannelInput = channelInput;
        await vm.AddChannelFromInputAsync();
        Assert.Equal(ChannelsConfigScreen.ChannelPermissions, vm.Screen.Value);

        // Return to the picker, mirroring "Done adding channels" before switching adapters.
        vm.GoBack();
        vm.GoBack();
        Assert.Equal(ChannelsConfigScreen.Picker, vm.Screen.Value);
    }

    private static void ConfirmReset(ChannelsConfigViewModel vm, ChannelType type)
    {
        vm.OpenAdapterManagement(type);
        var resetIndex = vm.GetManagementMenuItems()
            .Select((item, index) => (item, index))
            .Single(entry => entry.item.Action == ChannelsManagementAction.ResetConnection)
            .index;
        vm.MoveManagementMenu(resetIndex);
        vm.ActivateManagementMenuItem();
        vm.MoveResetConfirmation(1);
        vm.ApplyResetConfirmation();
    }

    private static void MoveToManagementAction(ChannelsConfigViewModel vm, ChannelsManagementAction action)
    {
        var index = vm.GetManagementMenuItems()
            .Select((item, itemIndex) => (item, itemIndex))
            .Single(entry => entry.item.Action == action)
            .itemIndex;

        vm.MoveManagementMenu(index);
    }

    private static int GetAdapterIndex(ChannelsConfigViewModel vm, ChannelType type)
        => vm.Step.Adapters
            .Select((adapter, index) => (adapter.Type, index))
            .Single(entry => entry.Type == type)
            .index;

    private static string[] ToStringArray(object? raw)
        => Assert.IsType<object[]>(raw).Select(static value => value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString()!,
            _ => throw new InvalidOperationException("Expected string array value.")
        }).ToArray();

    private static Dictionary<string, string> ToStringDictionary(object? raw)
        => Assert.IsType<Dictionary<string, object>>(raw).ToDictionary(
            static kv => kv.Key,
            static kv => kv.Value switch
            {
                string text => text,
                JsonElement { ValueKind: JsonValueKind.String } element => element.GetString()!,
                _ => throw new InvalidOperationException("Expected string dictionary value.")
            },
            StringComparer.Ordinal);

    private void WriteChannelConfig()
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Security": { "DeploymentPosture": "Personal" },
              "Slack": {
                "Enabled": true,
                "SocketMode": true,
                "AllowedChannelIds": ["C01", "C02", "C03"],
                "AllowedUserIds": ["U01", "U02"],
                "AllowDirectMessages": true,
                "ChannelAudiences": {
                  "C01": "team",
                  "dm": "personal"
                }
              },
              "Discord": {
                "Enabled": false,
                "AllowedChannelIds": ["123"]
              },
              "Mattermost": {
                "Enabled": true,
                "ServerUrl": "https://mattermost.example.com",
                "DefaultChannelId": "town-square"
              }
            }
            """);
    }

    private void WriteChannelSecrets()
    {
        File.WriteAllText(_paths.SecretsPath,
            """
            {
              "configVersion": 1,
              "Slack": {
                "BotToken": "xoxb-test",
                "AppToken": "xapp-test"
              },
              "Mattermost": {
                "BotToken": "mattermost-token"
              }
            }
            """);
    }

    private void WriteAllChannelConfig()
    {
        File.WriteAllText(_paths.NetclawConfigPath,
            """
            {
              "configVersion": 1,
              "Security": { "DeploymentPosture": "Personal" },
              "Slack": {
                "Enabled": true,
                "SocketMode": true,
                "AllowedChannelIds": ["C01"],
                "ChannelAudiences": { "C01": "team" }
              },
              "Discord": {
                "Enabled": true,
                "AllowedChannelIds": ["123456789"],
                "ChannelAudiences": { "123456789": "team" }
              },
              "Mattermost": {
                "Enabled": true,
                "ServerUrl": "https://mattermost.example.com",
                "AllowedChannelIds": ["town-square"],
                "ChannelAudiences": { "town-square": "team" }
              }
            }
            """);
    }

    private void WriteAllChannelSecrets()
    {
        File.WriteAllText(_paths.SecretsPath,
            """
            {
              "configVersion": 1,
              "Slack": {
                "BotToken": "xoxb-test",
                "AppToken": "xapp-test"
              },
              "Discord": {
                "BotToken": "discord-token"
              },
              "Mattermost": {
                "BotToken": "mattermost-token"
              }
            }
            """);
    }
}

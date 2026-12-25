// -----------------------------------------------------------------------
// <copyright file="ChannelsConfigViewModel.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Netclaw.Actors.Channels;
using Netclaw.Channels;
using Netclaw.Channels.Slack;
using Netclaw.Cli.Config;
using Netclaw.Cli.Discord;
using Netclaw.Cli.Mattermost;
using Netclaw.Cli.Tui.Sections;
using Netclaw.Cli.Tui.Wizard;
using Netclaw.Cli.Tui.Wizard.Steps;
using Netclaw.Configuration;
using Netclaw.Providers;
using R3;
using Termina.Reactive;

namespace Netclaw.Cli.Tui.Config;

public sealed class ChannelsConfigViewModel : ReactiveViewModel
{
    private readonly NetclawPaths _paths;
    private readonly ISlackProbe _slackProbe;
    private readonly IDiscordProbe _discordProbe;
    private readonly IMattermostProbe _mattermostProbe;
    private readonly TuiNavigation? _navigation;
    private readonly ChannelsConfigPersistenceMapper _mapper = new();
    private readonly ChannelsEditorValidationAdapter _validator = new();
    private readonly WizardContext _context;
    private readonly HashSet<ChannelType> _knownProviders = [];

    // The text of the file that the screen of each type comes from. A type has none after a read that failed.
    private readonly Dictionary<ChannelType, string> _readTexts = [];
    private readonly Dictionary<ChannelType, ChannelRules> _channelRules = [];
    private readonly Dictionary<ChannelType, Dictionary<string, string>> _savedSetups = [];
    private ChannelType _activeAdapterType = ChannelType.Slack;
    private int _managementMenuIndex;
    private int _channelRowIndex;
    private int _audienceSelectionIndex;
    private int _directMessagesRowIndex;
    private int _resetConfirmIndex;

    // The running lookup of each type. A lookup touches the view-model state on the loop only.
    private readonly Dictionary<ChannelType, (CancellationTokenSource Cancellation, Task Completion)> _lookups = [];

    // The results that came during a first setup.
    private readonly List<Action> _waitingLookups = [];
    private bool _isOpen = true;

    // Stops the lookups when the editor closes, so that none of them changes disposed state.
    private readonly CancellationTokenSource _lifetimeCts = new();

    public ChannelsConfigViewModel(
        NetclawPaths paths,
        ISlackProbe slackProbe,
        IDiscordProbe discordProbe,
        IMattermostProbe mattermostProbe,
        TuiNavigation? navigation = null)
    {
        _paths = paths;
        _slackProbe = slackProbe;
        _discordProbe = discordProbe;
        _mattermostProbe = mattermostProbe;
        _navigation = navigation;
        Status = new ReactiveProperty<ConfigStatusMessage>(new ConfigStatusMessage(string.Empty, ConfigStatusTone.Neutral));
        Step = new ChannelPickerStepViewModel(slackProbe, discordProbe, mattermostProbe)
        {
            DoneActionText = "return to Settings Areas",
            DoneKeyActionLabel = "Done",
            DoneKey = ConsoleKey.D,
            ShowDoneAction = false,
            ShowDonePickerRow = true,
            DonePickerRowLabel = "Done adding channels",
            PreserveDisabledAdapterDrafts = true
        };
        _context = new WizardContext
        {
            Paths = paths,
            Registry = new ProviderDescriptorRegistry([]),
            RequestRedraw = RequestRedraw,
            ExistingConfig = ConfigFileHelper.LoadJsonDictOrNull(paths.NetclawConfigPath)
        };

        LoadSavedSetup(ChannelsConfigPersistenceMapper.ChannelTypes);
    }

    // The route keeps one editor for the session. Another page can change the file between two visits.
    public override void OnDeactivating()
    {
        base.OnDeactivating();
        _isOpen = false;
    }

    public override void OnActivated()
    {
        base.OnActivated();
        if (_isOpen)
            return;

        _isOpen = true;
        Status.Value = new ConfigStatusMessage(string.Empty, ConfigStatusTone.Neutral);
        ReloadSavedSetup(ChannelsConfigPersistenceMapper.ChannelTypes);
        Step.CursorIndex = 0;
        Screen.Value = ChannelsConfigScreen.Picker;
        IsSaved.Value = false;
        NotifyContentChanged();
    }

    public ChannelPickerStepViewModel Step { get; }
    public ChannelPickerStepView StepView { get; } = new();
    public ReactiveProperty<bool> IsSaved { get; } = new(false);
    internal ReactiveProperty<ChannelsConfigScreen> Screen { get; } = new(ChannelsConfigScreen.Picker);
    internal ReactiveProperty<ConfigStatusMessage> Status { get; }
    public Action? OnStepContentChanged { get; set; }

    internal bool ShutdownRequestedForTest { get; private set; }

    internal ChannelType ActiveAdapterType => _activeAdapterType;
    internal string ActiveAdapterName => GetAdapterDisplayName(_activeAdapterType);

    // Matches the first-connect sub-flow's guidance per adapter. Discord/Mattermost display names rarely
    // resolve from a name alone (server+channel ambiguity), so steer the operator to channel IDs there.
    internal string AddChannelPlaceholder => _activeAdapterType switch
    {
        ChannelType.Slack => "channel names or IDs, comma-separated",
        _ => "channel IDs, comma-separated"
    };
    internal int ManagementMenuIndex => _managementMenuIndex;
    internal int ChannelRowIndex => _channelRowIndex;
    internal int AudienceSelectionIndex => _audienceSelectionIndex;
    internal int DirectMessagesRowIndex => _directMessagesRowIndex;
    internal int ResetConfirmIndex => _resetConfirmIndex;
    internal string? AddChannelInput { get; set; }
    internal string? AllowedUsersInput { get; set; }
    internal bool DirectMessagesEnabled { get; set; }
    internal string? BotTokenInput { get; set; }
    internal string? AppTokenInput { get; set; }
    internal string? ServerUrlInput { get; set; }
    internal string? CallbackUrlInput { get; set; }
    internal int CredentialFieldIndex { get; set; }

    internal static IReadOnlyList<TrustAudience> AudienceOptions { get; } =
    [
        TrustAudience.Personal,
        TrustAudience.Team,
        TrustAudience.Public
    ];

    public void GoNext()
    {
        if (Step.IsInSubFlow)
        {
            var activeAdapter = Step.ActiveAdapterType;
            if (activeAdapter is { } setup && GetChannelIds(setup).Any(ChannelRules.IsDirectMessages))
            {
                SetChannelIds(setup, [.. GetChannelIds(setup).Where(static id => !ChannelRules.IsDirectMessages(id))]);
                RefuseChannelNamedDm();
                return;
            }

            if (Step.TryAdvance())
            {
                if (!Step.IsInSubFlow && activeAdapter is { } completedAdapter)
                {
                    OpenChannelPermissionsAfterInitialSetup(completedAdapter);
                    var saved = AutosaveCompletedAction($"{GetAdapterDisplayName(completedAdapter)} channel setup saved.");
                    ApplyWaitingLookups();
                    if (saved)
                        StartChannelLookup(completedAdapter, namesMustResolve: false);
                }

                NotifyContentChanged();
            }

            return;
        }

        ReturnToDashboard();
    }

    public void GoBack()
    {
        if (Screen.Value != ChannelsConfigScreen.Picker)
        {
            GoBackWithinManagement();
            return;
        }

        if (Step.IsInSubFlow && Step.TryGoBack())
        {
            Status.Value = new ConfigStatusMessage(string.Empty, ConfigStatusTone.Neutral);
            ApplyWaitingLookups();
            NotifyContentChanged();
            return;
        }

        ReturnToDashboard();
    }

    public async Task<bool> SaveAsync(CancellationToken ct = default)
    {
        if (!CheckSetup(ChannelsConfigPersistenceMapper.ChannelTypes))
            return false;

        Status.Value = new ConfigStatusMessage("Validating channel access...", ConfigStatusTone.Neutral);
        RequestRedraw();

        var dynamicValidation = await ValidateChannelAccessAsync(ct);
        if (dynamicValidation.Result.HasErrors)
        {
            // Only a genuine probe failure (bad token / unreachable, surfaced as an
            // ErrorMessage) blocks here — we could not validate at all, so persisting
            // nothing is correct. Merely-unresolved channel names are NOT errors: they
            // persist verbatim and are flagged non-blockingly (see ValidateChannelAccessAsync).
            Status.Value = BuildValidationErrorStatus(dynamicValidation.Result, "Fix channel validation errors before saving.");
            RequestRedraw();
            return false;
        }

        var types = ChannelsConfigPersistenceMapper.ChannelTypes
            .Where(type => _knownProviders.Contains(type) || Step.IsAdapterEnabled(type))
            .ToList();
        WriteAndReload(types, "Channels saved.", dynamicValidation.Unresolved);
        return true;
    }

    private ChannelsEditorValidationResult Validate(IEnumerable<ChannelType> types)
    {
        var sections = types.Select(static type => $"{ChannelsConfigPersistenceMapper.SectionOf(type)}.").ToList();
        return new ChannelsEditorValidationResult(
            [.. _validator.Validate(ChannelsEditorModel.FromStep(Step)).Issues.Where(issue =>
                issue.FieldId is null || sections.Exists(section => issue.FieldId.StartsWith(section, StringComparison.Ordinal)))]);
    }

    private bool CheckSetup(IEnumerable<ChannelType> types)
    {
        var validation = Validate(types);
        if (!validation.HasErrors)
            return true;

        Status.Value = BuildValidationErrorStatus(validation, "Fix channel validation errors before saving.");
        RequestRedraw();
        return false;
    }

    private void WriteAndReload(IReadOnlyList<ChannelType> types, string successMessage, IReadOnlyList<string> unresolved)
    {
        WriteChannelConfigToDisk(types);

        LoadSavedSetup(types);
        IsSaved.Value = true;
        Status.Value = BuildSaveStatus(successMessage, unresolved);
        NotifyContentChanged();
    }

    // Writes the current in-memory Step (tokens + channels + audiences) to disk. The reload
    // that SaveAsync performs afterward is deliberately NOT done here so callers that only
    // touch the persisted shape (e.g. label normalization) keep their live resolution state.
    private void WriteChannelConfigToDisk(IReadOnlyList<ChannelType> types, bool isLookup = false)
    {
        var session = new ConfigEditorSession(_paths);
        if (types.Any(type => !IsOnScreen(type, session.Config) && !IsFirstSetup(type, session.Config)))
        {
            // An edit of an older state can give a user or a channel the access back that another process removed.
            LoadSavedSetup(types);
            throw new InvalidOperationException("netclaw.json changed. The screen now shows the file. Repeat the edit.");
        }

        // A first setup has no older state. The posture gives its default audiences, so use the one of now.
        _context.SelectedPosture = ReadDeploymentPosture(session.Config);
        session.Apply(_mapper.BuildContribution(session.Config, Step, types, _channelRules, _savedSetups, SelectedPosture, isLookup));
        session.Save();

        foreach (var type in types)
        {
            RememberSavedSetup(type);
            _readTexts[type] = ChannelsConfigPersistenceMapper.TextOf(type, session.Config);
        }
    }

    private bool IsFirstSetup(ChannelType type, Dictionary<string, object> config)
        => !_knownProviders.Contains(type) && !config.ContainsKey(ChannelsConfigPersistenceMapper.SectionOf(type));

    private bool IsOnScreen(ChannelType type, Dictionary<string, object> config)
        => _readTexts.GetValueOrDefault(type) == ChannelsConfigPersistenceMapper.TextOf(type, config);

    // The probe succeeded but some channel names/ids did not resolve. We saved the
    // whole adapter anyway (token + resolved channels + unresolved names kept as-is)
    // and flag the unresolved entries non-blockingly so the operator can fix or
    // remove them. An unresolved name persisted into AllowedChannelIds is an inert
    // allow-list entry — it matches no real channel ID, so it grants nothing.
    private static ConfigStatusMessage BuildSaveStatus(string successMessage, IReadOnlyList<string> unresolved)
        => unresolved.Count == 0
            ? new ConfigStatusMessage(successMessage, ConfigStatusTone.Success)
            : new ConfigStatusMessage(
                $"Saved. Could not resolve: {string.Join(", ", unresolved.Select(static name => $"#{name}"))} — flagged below; fix or remove them.",
                ConfigStatusTone.Warning);

    internal Task<bool> SaveFromInputAsync(CancellationToken ct = default)
        => ConfigAutosave.RunAsync(SaveAsync, Status, SaveFailed, RequestRedraw, ct);

    private const string SaveFailed = "Channel settings save failed";

    // Saves a completed action before the key handler returns, so two edits cannot overlap. It does not wait
    // for the network: an unresolved name admits nothing, and a lookup resolves it later. It checks and
    // writes only the type of the action, so a problem in the setup of another type does not stop it.
    private bool AutosaveCompletedAction(string successMessage)
    {
        var type = _activeAdapterType;
        var saved = ConfigAutosave.Run(
            () =>
            {
                if (!CheckSetup([type]))
                    return false;

                WriteAndReload([type], successMessage, []);
                return true;
            },
            Status,
            SaveFailed,
            RequestRedraw);

        // The edit is not in the file, so the screen must not show it as done. A first setup stays, because
        // the operator can still correct it.
        if (!saved && _knownProviders.Contains(type))
            ReloadSavedSetup([type]);
        return saved;
    }

    private bool ReloadSavedSetup(IReadOnlyList<ChannelType> types)
    {
        foreach (var type in types)
            _readTexts.Remove(type);
        return ConfigAutosave.Run(
            () =>
            {
                LoadSavedSetup(types);
                return true;
            },
            Status,
            "Could not read the channel settings",
            RequestRedraw);
    }

    internal bool TryOpenSelectedAdapterManagement()
    {
        if (!Step.IsInPickerMode || !Step.IsAdapterRowSelected)
            return false;

        var type = Step.SelectedAdapterType;
        if (!Step.IsAdapterKnown(type))
            return false;

        OpenAdapterManagement(type);
        return true;
    }

    internal bool TryToggleSelectedAdapterFromPicker()
    {
        if (!Step.IsInPickerMode || !Step.IsAdapterRowSelected)
            return false;

        var type = Step.SelectedAdapterType;
        var selectedIndex = GetAdapterIndex(type);
        var wasEnabled = Step.IsAdapterEnabled(type);
        _activeAdapterType = type;

        Step.ToggleAdapter(selectedIndex);
        if (Step.IsInSubFlow)
            return true;

        UpdateAdapterPickerSummary(type);
        AutosaveCompletedAction($"{GetAdapterDisplayName(type)} {(!wasEnabled ? "enabled" : "disabled")} and saved.");
        NotifyContentChanged();
        return true;
    }

    internal void OpenAdapterManagement(ChannelType type)
    {
        _activeAdapterType = type;
        _managementMenuIndex = 0;
        Screen.Value = ChannelsConfigScreen.AdapterMenu;
        Status.Value = new ConfigStatusMessage(string.Empty, ConfigStatusTone.Neutral);
        NotifyContentChanged();
    }

    private void OpenChannelPermissionsAfterInitialSetup(ChannelType type)
    {
        _activeAdapterType = type;
        _channelRowIndex = 0;
        UpdateAdapterPickerSummary(type);
        Screen.Value = ChannelsConfigScreen.ChannelPermissions;
        Status.Value = new ConfigStatusMessage(
            $"Set {GetAdapterDisplayName(type)} channel audiences. Completed actions save automatically.",
            ConfigStatusTone.Neutral);
    }

    // The running lookups, so that a test can wait for them.
    internal Task PendingLookups => Task.WhenAll(_lookups.Values.Select(static lookup => lookup.Completion));

    /// <summary>
    /// Finds the IDs and the display names of the channels of one type. It runs off the loop and can take
    /// 30 s, so a save neither waits for it nor stops it: the loop applies the result to the list of that
    /// time, also when the operator left the page. A new lookup of the same type replaces it.
    /// </summary>
    /// <param name="type">The channel type.</param>
    /// <param name="namesMustResolve">
    /// True after an add: a name that cannot be looked up, because there are no credentials, is dropped.
    /// </param>
    internal Task StartChannelLookup(ChannelType type, bool namesMustResolve)
    {
        StopChannelLookup(type);
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        var completion = LookUpChannelsAsync(type, namesMustResolve, cancellation.Token);
        _lookups[type] = (cancellation, completion);
        return completion;
    }

    private void StopChannelLookup(ChannelType type)
    {
        if (!_lookups.Remove(type, out var lookup))
            return;

        lookup.Cancellation.Cancel();
        lookup.Cancellation.Dispose();
    }

    private async Task LookUpChannelsAsync(ChannelType type, bool namesMustResolve, CancellationToken ct)
    {
        var pending = await ProbeChannelLabelsAsync(type, ct);
        if (ct.IsCancellationRequested || (pending is null && !namesMustResolve))
            return;

        // Termina has no SynchronizationContext, so this continuation is not on the loop, and the result
        // must go there: render and the key handlers use the same state.
        _ = InvokeAsync(() => ApplyLookup(type, pending, ct), ct);
    }

    private void ApplyLookup(ChannelType type, PendingChannelResolution? pending, CancellationToken ct)
    {
        // A reset, a newer lookup, or the end of the editor made this result obsolete.
        if (ct.IsCancellationRequested)
            return;

        // A new status or list draws the setup screen again, and that moves its selection to the first
        // answer. The next Enter would then confirm an answer that the operator did not choose.
        if (Step.IsInSubFlow)
        {
            _waitingLookups.Add(() => ApplyLookup(type, pending, ct));
            return;
        }

        if (!_isOpen && !ReloadSavedSetup([type]))
            return;

        if (pending is not null)
            ApplyChannelResolution(pending);
        else
            ReconcileResolvedChannels(type, GetChannelIds(type), $"{GetAdapterDisplayName(type)} has no saved credentials to look up a channel name", []);
        NotifyContentChanged();
    }

    private void ApplyWaitingLookups()
    {
        if (Step.IsInSubFlow)
            return;

        var waiting = _waitingLookups.ToList();
        _waitingLookups.Clear();
        foreach (var apply in waiting)
            apply();
    }

    // Reads the channel list on the loop BEFORE the await, runs the probe off-loop, and packages the outcome
    // as ONE immutable PendingChannelResolution (or null when the adapter has no channels / lacks
    // credentials). Sets NO shared state.
    private async Task<PendingChannelResolution?> ProbeChannelLabelsAsync(ChannelType type, CancellationToken ct)
    {
        var channelIds = GetChannelIds(type);
        if (channelIds.Count == 0)
            return null;

        try
        {
            var probe = await ResolveChannelReferencesAsync(type, channelIds, ct);
            if (probe is null || ct.IsCancellationRequested)
                return null;

            return new PendingChannelResolution(
                type, channelIds, probe.Value.Result, probe.Value.Error, probe.Value.Resolved.ToArray());
        }
        catch (Exception ex)
        {
            // A stopped lookup is not a failure, so abandon it quietly. Any other failure becomes a
            // warning the loop thread surfaces (Status fan-out invalidates Termina nodes — never set off-loop).
            if (ct.IsCancellationRequested)
                return null;

            return new PendingChannelResolution(
                type, channelIds, null, $"{GetAdapterDisplayName(type)} channel label lookup failed: {ex.Message}", []);
        }
    }

    // Applies one resolution outcome to shared view-model state. MUST run on the loop thread. Sets the
    // adapter's LastChannelResolution snapshot, then reconciles the stored allow-list to canonical ids.
    private void ApplyChannelResolution(PendingChannelResolution pending)
    {
        if (pending.Result is not null)
            SetLastChannelResolution(pending.Type, pending.Result);

        var before = Status.Value;
        ReconcileResolvedChannels(pending.Type, pending.Probed, pending.Error, pending.Resolved);
        if (pending.Result is null && ReferenceEquals(before, Status.Value))
            ReportLookup(pending.Error!, ConfigStatusTone.Warning);
    }

    // Carries one off-loop label-resolution outcome to the loop thread. Immutable: the only fields are the
    // probed type, the references that were probed, the raw resolution result (for LastChannelResolution),
    // and the (error, resolved-pair) reconcile inputs. A null Result means the probe threw.
    private sealed record PendingChannelResolution(
        ChannelType Type,
        IReadOnlyList<string> Probed,
        object? Result,
        string? Error,
        IReadOnlyList<(string Id, string Name)> Resolved);

    // Applies the raw probe result onto the active adapter's LastChannelResolution (loop-thread only).
    // The probe returns the platform-specific result object; route it to the matching adapter VM.
    private void SetLastChannelResolution(ChannelType type, object? result)
    {
        switch (type)
        {
            case ChannelType.Slack when result is SlackChannelResolutionResult slackResult:
                Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack).LastChannelResolution = slackResult;
                break;
            case ChannelType.Discord when result is DiscordChannelResolutionResult discordResult:
                Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).LastChannelResolution = discordResult;
                break;
            case ChannelType.Mattermost when result is MattermostChannelResolutionResult mattermostResult:
                Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost).LastChannelResolution = mattermostResult;
                break;
        }
    }

    internal IReadOnlyList<ChannelsManagementMenuItem> GetManagementMenuItems()
    {
        var enabled = Step.IsAdapterEnabled(_activeAdapterType);
        return
        [
            new ChannelsManagementMenuItem(ChannelsManagementAction.ManageChannels, "Manage channels and permissions", "Edit allowed channels and audience levels."),
            new ChannelsManagementMenuItem(ChannelsManagementAction.AddChannel, $"Add a {ActiveAdapterName} channel", "Add channel ingress without touching credentials."),
            new ChannelsManagementMenuItem(ChannelsManagementAction.ManageUsers, "Manage allowed users", "Restrict messages to specific user IDs."),
            new ChannelsManagementMenuItem(ChannelsManagementAction.DirectMessages, "Direct messages", "Enable or disable DM ingress and audience."),
            new ChannelsManagementMenuItem(ChannelsManagementAction.RotateCredentials, "Rotate credentials", "Replace tokens only when explicitly entered."),
            new ChannelsManagementMenuItem(ChannelsManagementAction.ToggleEnabled, enabled ? $"Disable {ActiveAdapterName}" : $"Enable {ActiveAdapterName}", "Preserve saved setup while changing runtime state."),
            new ChannelsManagementMenuItem(ChannelsManagementAction.ResetConnection, $"Reset {ActiveAdapterName} connection", "Remove saved config and credentials."),
            new ChannelsManagementMenuItem(ChannelsManagementAction.Done, "Done", "Return to Channels.")
        ];
    }

    internal void MoveManagementMenu(int delta)
    {
        _managementMenuIndex = Clamp(_managementMenuIndex + delta, GetManagementMenuItems().Count);
        NotifyContentChanged();
    }

    internal void ActivateManagementMenuItem()
    {
        var item = GetManagementMenuItems()[_managementMenuIndex];
        switch (item.Action)
        {
            case ChannelsManagementAction.ManageChannels:
                _channelRowIndex = 0;
                Screen.Value = ChannelsConfigScreen.ChannelPermissions;
                if (Step.IsAdapterEnabled(_activeAdapterType))
                    StartChannelLookup(_activeAdapterType, namesMustResolve: false);
                break;
            case ChannelsManagementAction.AddChannel:
                BeginAddChannel();
                break;
            case ChannelsManagementAction.ManageUsers:
                BeginAllowedUsers();
                break;
            case ChannelsManagementAction.DirectMessages:
                BeginDirectMessages();
                break;
            case ChannelsManagementAction.RotateCredentials:
                BeginRotateCredentials();
                break;
            case ChannelsManagementAction.ToggleEnabled:
                SetActiveAdapterEnabled(!Step.IsAdapterEnabled(_activeAdapterType));
                Screen.Value = ChannelsConfigScreen.Picker;
                break;
            case ChannelsManagementAction.ResetConnection:
                _resetConfirmIndex = 0;
                Screen.Value = ChannelsConfigScreen.ResetConfirm;
                break;
            case ChannelsManagementAction.Done:
                // Discoverable equivalent of Esc ("[Esc] Channels") — return to the adapter picker.
                Screen.Value = ChannelsConfigScreen.Picker;
                break;
        }

        NotifyContentChanged();
    }

    internal string GetActiveAdapterSummary()
    {
        var channelCount = GetChannelIds(_activeAdapterType).Count;
        var userCount = GetAllowedUserIds(_activeAdapterType).Count;
        var credentials = GetCredentialSummary(_activeAdapterType);
        var dm = GetAllowDirectMessages(_activeAdapterType) ? "enabled" : "disabled";
        var enabled = Step.IsAdapterEnabled(_activeAdapterType) ? "enabled" : "disabled";
        return $"{enabled} · {credentials} · {Pluralize(channelCount, "channel", "channels")} · {Pluralize(userCount, "user", "users")} · DMs {dm}";
    }

    internal IReadOnlyList<ChannelPermissionRow> GetChannelRows(bool includeAddAction = true)
    {
        var rows = new List<ChannelPermissionRow>();
        var unresolved = GetActiveAdapterUnresolved();
        foreach (var channelId in GetChannelIds(_activeAdapterType))
        {
            rows.Add(new ChannelPermissionRow(
                channelId,
                FormatChannelLabel(_activeAdapterType, channelId),
                GetChannelAudience(_activeAdapterType, channelId, DefaultChannelAudience()),
                IsDirectMessage: false,
                IsAddAction: false,
                IsDoneAction: false,
                IsUnresolved: unresolved.Contains(channelId),
                MentionRequired: GetChannelMentionRequired(_activeAdapterType, channelId)));
        }

        if (GetAllowDirectMessages(_activeAdapterType))
        {
            rows.Add(new ChannelPermissionRow(
                "dm",
                "Direct messages",
                GetChannelAudience(_activeAdapterType, "dm", DefaultDirectMessageAudience()),
                IsDirectMessage: true,
                IsAddAction: false,
                IsDoneAction: false));
        }

        if (includeAddAction)
        {
            rows.Add(new ChannelPermissionRow(
                string.Empty,
                "+ Add channel",
                DefaultChannelAudience(),
                IsDirectMessage: false,
                IsAddAction: true,
                IsDoneAction: false));
            rows.Add(new ChannelPermissionRow(
                string.Empty,
                "Done adding channels",
                DefaultChannelAudience(),
                IsDirectMessage: false,
                IsAddAction: false,
                IsDoneAction: true));
        }

        if (_channelRowIndex >= rows.Count)
            _channelRowIndex = Math.Max(rows.Count - 1, 0);

        return rows;
    }

    // The next key acts on the selected row, so the selection stays on its row when the list changes. When
    // the row is gone, it moves to "+ Add channel", where no key changes the access of a conversation.
    private void SelectChannelRow(ChannelPermissionRow selected, string id)
    {
        var rows = GetChannelRows().ToList();
        var index = rows.FindIndex(row =>
            row.Id == id && row.IsAddAction == selected.IsAddAction && row.IsDoneAction == selected.IsDoneAction);
        _channelRowIndex = index >= 0 ? index : rows.FindIndex(static row => row.IsAddAction);
    }

    internal void MoveChannelRow(int delta)
    {
        _channelRowIndex = Clamp(_channelRowIndex + delta, GetChannelRows().Count);
        NotifyContentChanged();
    }

    internal void ActivateSelectedChannelRow()
    {
        var rows = GetChannelRows();
        if (rows.Count == 0)
            return;

        var row = rows[_channelRowIndex];
        if (row.IsAddAction)
            BeginAddChannel();
        else if (row.IsDoneAction)
            FinishChannelPermissions();

        // A channel or DM row has no detail page: audience is set inline with
        // left/right and the thread mention rule with Space.
    }

    internal void ToggleSelectedChannelMentionRequired()
    {
        var rows = GetChannelRows();
        if (rows.Count == 0)
            return;

        var row = rows[_channelRowIndex];
        // The thread mention rule applies only to real channels. A DM is
        // one-to-one, and the add/done rows are actions.
        if (row.IsAction || row.IsDirectMessage)
            return;

        if (RefuseRuleWithoutChannelId(row))
            return;

        var next = !GetChannelMentionRequired(_activeAdapterType, row.Id);
        SetChannelMentionRequired(_activeAdapterType, row.Id, next);
        // Autosave like the audience toggle: without an immediate save an Esc
        // would silently discard it (the next load resets from disk).
        AutosaveCompletedAction($"{row.DisplayName} require @mention {(next ? "on" : "off")} and saved.");
    }

    internal void ChangeSelectedChannelAudience(int delta)
    {
        var rows = GetChannelRows();
        if (rows.Count == 0)
            return;

        var row = rows[_channelRowIndex];
        if (row.IsAction)
            return;

        if (RefuseRuleWithoutChannelId(row))
            return;

        var currentIndex = AudienceIndex(row.Audience);
        var next = AudienceOptions[Wrap(currentIndex + delta, AudienceOptions.Count)];
        SetChannelAudience(_activeAdapterType, row.Id, next);
        // Autosave like every other ChannelPermissions mutation (RemoveSelectedChannel,
        // ApplyAddChannel): this ←/→ toggle sets a security-relevant ACL trust tier, and without an
        // immediate save an Esc would silently discard it (the next load resets from disk).
        AutosaveCompletedAction($"{row.DisplayName} audience set to {next} and saved.");
    }

    // The daemon finds the ID of a stored DefaultChannelName by itself and applies the rules of that ID. A
    // rule on the name has no effect, and the file can already have another one on the ID.
    private bool RefuseRuleWithoutChannelId(ChannelPermissionRow row)
    {
        if (row.IsDirectMessage || row.Id != _channelRules[_activeAdapterType].DefaultChannelName)
            return false;

        Status.Value = new ConfigStatusMessage(
            $"Not saved: the channel ID of {row.DisplayName} is not known yet. Wait for the lookup, or remove this row and add the channel by its ID.",
            ConfigStatusTone.Error);
        NotifyContentChanged();
        return true;
    }

    internal void RemoveSelectedChannel()
    {
        var rows = GetChannelRows();
        if (rows.Count == 0)
            return;

        var row = rows[_channelRowIndex];
        if (row.IsAction || row.IsDirectMessage)
            return;

        // The daemon admits a direct message without the list. Without its own rule, it gets the audience of "dm".
        if (_activeAdapterType == ChannelType.Slack
            && IsSlackDirectMessageId(row.Id)
            && GetAllowDirectMessages(_activeAdapterType)
            && GetChannelAudience(_activeAdapterType, "dm", DefaultDirectMessageAudience()) is var directMessages
            && directMessages > row.Audience)
        {
            Status.Value = new ConfigStatusMessage(
                $"Not removed: without this row, the direct message {row.Id} gets the audience {directMessages} of all direct messages. Lower that one first.",
                ConfigStatusTone.Error);
            NotifyContentChanged();
            return;
        }

        var remaining = GetChannelIds(_activeAdapterType)
            .Where(id => !string.Equals(id, row.Id, StringComparison.Ordinal))
            .ToArray();
        SetChannelIds(_activeAdapterType, remaining);
        _channelRules[_activeAdapterType].Remove(row.Id);

        UpdateAdapterPickerSummary(_activeAdapterType);
        _channelRowIndex = Clamp(_channelRowIndex, GetChannelRows().Count);

        // The next key must act on the row that the operator still sees, not on the one below it.
        if (!AutosaveCompletedAction($"Removed {row.DisplayName} and saved."))
            SelectChannelRow(row, row.Id);
        NotifyContentChanged();
    }

    internal void BeginAddChannel()
    {
        AddChannelInput = null;
        _audienceSelectionIndex = AudienceIndex(DefaultChannelAudience());
        Screen.Value = ChannelsConfigScreen.AddChannel;
        Status.Value = new ConfigStatusMessage(string.Empty, ConfigStatusTone.Neutral);
        NotifyContentChanged();
    }

    /// <summary>
    /// Appends the typed channel reference(s) to the active adapter, then canonicalizes them through the
    /// SAME path the first-connect flow uses (<see cref="ReconcileResolvedChannels"/>): an id-shaped
    /// reference is kept as the stable ACL key (even when the bot can't enumerate it — e.g. a Discord
    /// channel id), a resolvable display name becomes its id, and anything that maps to no channel id is
    /// dropped and flagged. Accepts a comma-separated list via the one shared <c>ChannelCsv</c> parser,
    /// same as onboarding. Audiences are tuned afterward with ←/→ on the channel list.
    /// </summary>
    /// <returns>A task that ends with the lookup of the added channels.</returns>
    internal Task AddChannelFromInputAsync()
        => AddChannels(ChannelCsv.ParseCsv(AddChannelInput, trimHash: true))
            ? StartChannelLookup(_activeAdapterType, namesMustResolve: true)
            : Task.CompletedTask;

    private bool AddChannels(IReadOnlyList<string> references)
    {
        if (references.Count == 0)
        {
            Status.Value = new ConfigStatusMessage("At least one channel is required.", ConfigStatusTone.Error);
            NotifyContentChanged();
            return false;
        }

        if (references.Any(ChannelRules.IsDirectMessages))
        {
            RefuseChannelNamedDm();
            return false;
        }

        // The file cannot have a rule for "c111" and one for "C111". The daemon compares the exact text, so a
        // channel ID replaces its misspelled form, and each other reference gets the spelling that the file has.
        var rules = _channelRules[_activeAdapterType];
        var known = GetChannelIds(_activeAdapterType).Concat(rules.StoredIds).ToList();
        var typedIds = references.Where(IsExactId).ToList();
        references = [.. references
            .Select(reference => typedIds.Find(id => id.Equals(reference, StringComparison.OrdinalIgnoreCase))
                ?? known.Find(id => id == reference)
                ?? known.Find(id => id.Equals(reference, StringComparison.OrdinalIgnoreCase))
                ?? reference)
            .Distinct(StringComparer.Ordinal)];
        var respelled = GetChannelIds(_activeAdapterType)
            .Where(id => !references.Contains(id, StringComparer.Ordinal) && !IsChannelId(_activeAdapterType, id))
            .Select(id => (Old: id, New: references.FirstOrDefault(reference => reference.Equals(id, StringComparison.OrdinalIgnoreCase))))
            .Where(static pair => pair.New is not null)
            .ToDictionary(static pair => pair.Old, static pair => pair.New!, StringComparer.Ordinal);

        var existing = GetChannelIds(_activeAdapterType).Select(id => respelled.GetValueOrDefault(id, id)).Distinct(StringComparer.Ordinal).ToList();
        MoveRulesToIds(_activeAdapterType, respelled);

        // The list can show C1 for a stored "#C1", which the daemon ignores. An add of C1 makes it effective.
        var corrected = references.Where(reference => rules.UseExactEntry(reference) || respelled.ContainsValue(reference)).ToList();
        var fresh = references.Except(existing, StringComparer.Ordinal).ToList();
        if (fresh.Count + corrected.Count == 0)
        {
            Status.Value = new ConfigStatusMessage("Those channels are already configured.", ConfigStatusTone.Neutral);
            NotifyContentChanged();
            return false;
        }

        // Append the typed references with the default audience and move to the permissions list, exactly
        // like completing the first-connect sub-flow. The lookup that follows resolves display names to ids,
        // keeps id-shaped references the bot can't enumerate, and drops the unmappable ones.
        SetChannelIds(_activeAdapterType, [.. existing, .. fresh]);
        foreach (var reference in fresh)
        {
            var defaultAudience = DefaultChannelAudience();
            SetChannelAudience(_activeAdapterType, reference, defaultAudience);
            // Broad audiences (Team/Public) default to requiring an explicit mention in a thread;
            // Personal channels do not. Seeded here so a channel added at a broad tier starts guarded.
            SetChannelMentionRequired(
                _activeAdapterType,
                reference,
                defaultAudience is TrustAudience.Team or TrustAudience.Public);
        }

        Screen.Value = ChannelsConfigScreen.ChannelPermissions;
        var lastRow = GetChannelRows()
            .Select((row, index) => (row, index))
            .LastOrDefault(entry => !entry.row.IsDirectMessage && !entry.row.IsAction);
        if (lastRow.row is not null)
            _channelRowIndex = lastRow.index;

        NotifyContentChanged();
        var added = fresh.Count + corrected.Count > 1
            ? $"Added {Pluralize(fresh.Count + corrected.Count, "channel", "channels")} and saved."
            : fresh.Count == 1 ? $"Added {fresh[0]} at the {DefaultChannelAudience()} default and saved." : $"Added {corrected[0]} and saved.";
        return AutosaveCompletedAction(CountNamesWithoutId(_activeAdapterType) == 0 ? added : $"{added} Looking up the channel ID...");

        // A Slack name in capitals, such as "GENERAL" or "GPU4", has the form of an ID. A text without a digit is an ID
        // only when it is long enough. The stored name of the default channel is never one: as DefaultChannelId, it
        // would admit no channel.
        bool IsExactId(string reference)
            => IsChannelId(_activeAdapterType, reference)
               && !reference.Equals(rules.DefaultChannelName, StringComparison.OrdinalIgnoreCase)
               && (_activeAdapterType != ChannelType.Slack || reference.Any(char.IsAsciiDigit) || reference.Length >= ShortestSlackId);
    }

    // The rules of the direct messages have the key "dm".
    private void RefuseChannelNamedDm()
    {
        Status.Value = new ConfigStatusMessage("Add the channel named 'dm' by its channel ID.", ConfigStatusTone.Error);
        NotifyContentChanged();
    }

    internal void FinishChannelPermissions()
    {
        Screen.Value = ChannelsConfigScreen.AdapterMenu;
        Status.Value = _knownProviders.Contains(_activeAdapterType)
            ? new ConfigStatusMessage("Done adding channels. Completed changes are already saved.", ConfigStatusTone.Neutral)
            : new ConfigStatusMessage($"The {ActiveAdapterName} setup is not saved.", ConfigStatusTone.Error);
        NotifyContentChanged();
    }

    internal void BeginAllowedUsers()
    {
        AllowedUsersInput = ChannelCsv.JoinOrNull(GetAllowedUserIds(_activeAdapterType));
        Screen.Value = ChannelsConfigScreen.AllowedUsers;
        Status.Value = new ConfigStatusMessage(string.Empty, ConfigStatusTone.Neutral);
        NotifyContentChanged();
    }

    internal void ApplyAllowedUsers()
    {
        var userIds = ChannelCsv.ParseCsv(AllowedUsersInput, trimHash: false);
        if (userIds.Count == 0 && !string.IsNullOrWhiteSpace(AllowedUsersInput))
        {
            Status.Value = new ConfigStatusMessage("Not saved: the text has no user ID. Type an ID, or clear the field to admit everyone.", ConfigStatusTone.Error);
            NotifyContentChanged();
            return;
        }

        if (userIds.Count == 0 && _channelRules[_activeAdapterType].AdmitsNoUser)
        {
            Status.Value = new ConfigStatusMessage("Not saved: AllowedUserIds in netclaw.json has a blank entry, so nobody has access. Type an ID, or delete it there.", ConfigStatusTone.Error);
            NotifyContentChanged();
            return;
        }

        var previousCount = GetAllowedUserIds(_activeAdapterType).Count;
        SetAllowedUserIds(_activeAdapterType, userIds);

        // The page shows the whole list, so a confirmation also replaces a stored form that the daemon does not
        // match, such as " U1".
        if (userIds.Count > 0)
            _savedSetups[_activeAdapterType].Remove($"{ChannelsConfigPersistenceMapper.SectionOf(_activeAdapterType)}.AllowedUserIds");

        // The stored audience of direct messages was the choice for the old list. It must not stay above
        // the default of the posture when one user becomes more, or when the empty list admits everyone.
        var message = "Allowed users saved.";
        var directMessageDefault = DefaultDirectMessageAudience();
        var admitsMore = previousCount > 0 && userIds.Count == 0
            || userIds.Count > 1
                && (_channelRules[_activeAdapterType].AdmitsNoUser || (previousCount > 0 && _channelRules[_activeAdapterType].AdmittedUsers <= 1));
        if (admitsMore
            && _channelRules[_activeAdapterType].Audiences.GetValueOrDefault("dm") is { } current
            && current > directMessageDefault)
        {
            SetChannelAudience(_activeAdapterType, "dm", directMessageDefault);
            message += $" Direct messages changed from {current} to {directMessageDefault}, because {(userIds.Count == 0 ? "everyone" : "more than one user")} can now send them.";
        }

        UpdateAdapterPickerSummary(_activeAdapterType);
        Screen.Value = ChannelsConfigScreen.AdapterMenu;
        AutosaveCompletedAction(message);
        NotifyContentChanged();
    }

    internal void BeginDirectMessages()
    {
        DirectMessagesEnabled = GetAllowDirectMessages(_activeAdapterType);
        _directMessagesRowIndex = 0;
        _audienceSelectionIndex = AudienceIndex(GetChannelAudience(_activeAdapterType, "dm", DefaultDirectMessageAudience()));
        Screen.Value = ChannelsConfigScreen.DirectMessages;
        Status.Value = new ConfigStatusMessage(string.Empty, ConfigStatusTone.Neutral);
        NotifyContentChanged();
    }

    internal void MoveDirectMessagesRow(int delta)
    {
        _directMessagesRowIndex = Clamp(_directMessagesRowIndex + delta, 2);
        NotifyContentChanged();
    }

    internal void ToggleDirectMessages()
    {
        DirectMessagesEnabled = !DirectMessagesEnabled;
        NotifyContentChanged();
    }

    internal void ChangeDirectMessageAudience(int delta)
    {
        _audienceSelectionIndex = Wrap(_audienceSelectionIndex + delta, AudienceOptions.Count);
        NotifyContentChanged();
    }

    internal void ApplyDirectMessages()
    {
        // A confirmation without a change does not store the shown audience. The daemon derives it, and it
        // follows a later change of the allowed users.
        var audience = AudienceOptions[_audienceSelectionIndex];
        if (audience != GetChannelAudience(_activeAdapterType, "dm", DefaultDirectMessageAudience()))
            SetChannelAudience(_activeAdapterType, "dm", audience);
        SetAllowDirectMessages(_activeAdapterType, DirectMessagesEnabled);
        UpdateAdapterPickerSummary(_activeAdapterType);
        Screen.Value = ChannelsConfigScreen.AdapterMenu;
        AutosaveCompletedAction("Direct message settings saved.");
        NotifyContentChanged();
    }

    internal void BeginRotateCredentials()
    {
        BotTokenInput = null;
        AppTokenInput = null;
        ServerUrlInput = GetServerUrl(_activeAdapterType);
        CallbackUrlInput = GetCallbackUrl(_activeAdapterType);
        CredentialFieldIndex = 0;
        Screen.Value = ChannelsConfigScreen.RotateCredentials;
        Status.Value = new ConfigStatusMessage(string.Empty, ConfigStatusTone.Neutral);
        NotifyContentChanged();
    }

    internal IReadOnlyList<CredentialFieldSpec> GetCredentialFields()
    {
        return _activeAdapterType switch
        {
            ChannelType.Slack =>
            [
                new CredentialFieldSpec("bot", "Bot token", IsSecret: true, "xoxb-...", GetCredentialPresenceText("bot")),
                new CredentialFieldSpec("app", "App token", IsSecret: true, "xapp-...", GetCredentialPresenceText("app"))
            ],
            ChannelType.Discord =>
            [
                new CredentialFieldSpec("bot", "Bot token", IsSecret: true, "Discord bot token", GetCredentialPresenceText("bot"))
            ],
            ChannelType.Mattermost =>
            [
                new CredentialFieldSpec("server", "Server URL", IsSecret: false, "https://mattermost.example.com", null),
                new CredentialFieldSpec("bot", "Bot token", IsSecret: true, "Mattermost bot token", GetCredentialPresenceText("bot")),
                new CredentialFieldSpec("callback", "Callback URL", IsSecret: false, "https://netclaw.example.com/api/mattermost/actions", "Optional interactive button callback URL.")
            ],
            _ => []
        };
    }

    internal string? GetCredentialDraftValue(string key) => key switch
    {
        "bot" => BotTokenInput,
        "app" => AppTokenInput,
        "server" => ServerUrlInput,
        "callback" => CallbackUrlInput,
        _ => null
    };

    internal void StageCredentialDraftValue(string key, string? value)
    {
        switch (key)
        {
            case "bot":
                BotTokenInput = value;
                break;
            case "app":
                AppTokenInput = value;
                break;
            case "server":
                ServerUrlInput = value;
                break;
            case "callback":
                CallbackUrlInput = value;
                break;
        }
    }

    internal void MoveCredentialField(int delta)
    {
        CredentialFieldIndex = Clamp(CredentialFieldIndex + delta, GetCredentialFields().Count);
        NotifyContentChanged();
    }

    internal void ApplyCredentials()
    {
        var issue = ValidateCredentialDrafts();
        if (issue is not null)
        {
            Status.Value = new ConfigStatusMessage(issue.Message, ConfigStatusTone.Error);
            NotifyContentChanged();
            return;
        }

        switch (_activeAdapterType)
        {
            case ChannelType.Slack:
                var slack = Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack);
                slack.BotToken = Normalize(BotTokenInput);
                slack.AppToken = Normalize(AppTokenInput);
                break;
            case ChannelType.Discord:
                Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).BotToken = Normalize(BotTokenInput);
                break;
            case ChannelType.Mattermost:
                var mattermost = Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost);
                mattermost.ServerUrl = Normalize(ServerUrlInput);
                mattermost.BotToken = Normalize(BotTokenInput);
                mattermost.CallbackUrl = Normalize(CallbackUrlInput);
                break;
        }

        Screen.Value = ChannelsConfigScreen.AdapterMenu;
        if (AutosaveCompletedAction("Credential changes saved."))
            StartChannelLookup(_activeAdapterType, namesMustResolve: false);
        NotifyContentChanged();
    }

    // Carries the genuinely blocking validation issues (probe failure / !Success)
    // separately from the non-blocking unresolved channel names that we persist and
    // flag rather than reject.
    private readonly record struct ChannelAccessValidation(
        ChannelsEditorValidationResult Result,
        IReadOnlyList<string> Unresolved);

    private async Task<ChannelAccessValidation> ValidateChannelAccessAsync(CancellationToken ct)
    {
        var issues = new List<ChannelsEditorValidationIssue>();
        var unresolved = new List<string>();

        var slack = await ValidateSlackChannelsAsync(ct);
        ApplyChannelAccessOutcome(slack, issues, unresolved);

        var discord = await ValidateDiscordChannelsAsync(ct);
        ApplyChannelAccessOutcome(discord, issues, unresolved);

        var mattermost = await ValidateMattermostChannelsAsync(ct);
        ApplyChannelAccessOutcome(mattermost, issues, unresolved);

        var result = issues.Count == 0
            ? ChannelsEditorValidationResult.Empty
            : new ChannelsEditorValidationResult(issues);
        return new ChannelAccessValidation(result, unresolved);
    }

    private static void ApplyChannelAccessOutcome(
        ChannelAccessOutcome outcome,
        List<ChannelsEditorValidationIssue> issues,
        List<string> unresolved)
    {
        if (outcome.BlockingIssue is not null)
            issues.Add(outcome.BlockingIssue);

        unresolved.AddRange(outcome.Unresolved);
    }

    // Result of probing one adapter's channels: a blocking issue only when the probe
    // itself failed, plus the names/ids that the probe could not resolve (non-blocking).
    // The operator chose fail-loud (no inert allow-list entries): a channel that cannot be resolved
    // to an id the runtime ACL will match blocks the save with this message until it is fixed/removed.
    private static string BuildUnresolvedChannelMessage(IReadOnlyList<string> unresolved)
        => $"Could not resolve {string.Join(", ", unresolved.Select(static channel => $"#{channel}"))} to a channel the bot can see — fix or remove before saving (an unmatchable channel grants nothing).";

    private readonly record struct ChannelAccessOutcome(
        ChannelsEditorValidationIssue? BlockingIssue,
        IReadOnlyList<string> Unresolved)
    {
        internal static ChannelAccessOutcome None { get; } = new(null, []);
        internal static ChannelAccessOutcome Blocked(ChannelsEditorValidationIssue issue) => new(issue, []);
    }

    private async Task<ChannelAccessOutcome> ValidateSlackChannelsAsync(CancellationToken ct)
    {
        if (!Step.IsAdapterEnabled(ChannelType.Slack))
            return ChannelAccessOutcome.None;

        var slack = Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack);
        var configuredChannels = ChannelCsv.ParseCsv(slack.ChannelNamesInput, trimHash: true);
        var namesToResolve = configuredChannels
            .Where(static channel => !IsSlackChannelId(channel))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (namesToResolve.Length == 0)
            return ChannelAccessOutcome.None;

        var botToken = GetEffectiveSecret("Slack.BotToken", slack.BotToken, slack.HasPersistedBotToken);
        if (string.IsNullOrWhiteSpace(botToken))
            return ChannelAccessOutcome.Blocked(Error(ChannelsEditorFieldPaths.SlackBotToken, ChannelsEditorValidationMessages.SlackBotTokenRequired));

        var result = await _slackProbe.ResolveChannelNamesAsync(botToken, namesToResolve, ct);
        slack.LastChannelResolution = result;

        // The probe itself failed — we cannot validate at all, so block the save. Only a
        // genuine failure (auth/scope/network/timeout) sets ErrorMessage. NOTE: do NOT also
        // block on !result.Success: the probe sets Success = "did EVERY name resolve?", so it
        // is false whenever any name is merely not found — which must stay non-blocking, or a
        // single unverifiable channel drops the whole adapter (token + valid channels) again.
        if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            return ChannelAccessOutcome.Blocked(Error(ChannelsEditorFieldPaths.SlackAllowedChannelIds, $"Slack channel lookup failed: {result.ErrorMessage}"));

        // Probe reachable. Map resolved names to IDs.
        var resolvedByName = result.Resolved.ToDictionary(
            static channel => channel.Name,
            static channel => channel.Id,
            StringComparer.OrdinalIgnoreCase);
        var remap = new Dictionary<string, string>(StringComparer.Ordinal);
        var resolvedChannels = new List<string>();

        foreach (var channel in configuredChannels)
        {
            if (IsSlackChannelId(channel))
            {
                resolvedChannels.Add(channel);
                continue;
            }

            if (resolvedByName.TryGetValue(channel, out var channelId))
            {
                resolvedChannels.Add(channelId);
                remap[channel] = channelId;
            }

            // Unresolved names are intentionally NOT added — see the fail-loud block below.
        }

        // Fail loud: a name that does not resolve to a real channel id is an inert allow-list entry
        // that the runtime ACL (SlackAclPolicy, ordinal id match) can never match, so it would
        // silently grant nothing. Block the save and make the operator fix or remove it rather than
        // persisting a dead entry. Do not mutate the draft on a blocked save.
        if (result.Unresolved.Count > 0)
            return ChannelAccessOutcome.Blocked(Error(ChannelsEditorFieldPaths.SlackAllowedChannelIds, BuildUnresolvedChannelMessage(result.Unresolved)));

        SetChannelIds(ChannelType.Slack, [.. resolvedChannels.Distinct(StringComparer.Ordinal)]);
        MoveRulesToIds(ChannelType.Slack, remap);
        UpdateAdapterPickerSummary(ChannelType.Slack);
        return ChannelAccessOutcome.None;
    }

    private async Task<ChannelAccessOutcome> ValidateDiscordChannelsAsync(CancellationToken ct)
    {
        if (!Step.IsAdapterEnabled(ChannelType.Discord))
            return ChannelAccessOutcome.None;

        var discord = Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord);
        var channelIds = ChannelCsv.ParseCsv(discord.ChannelIdsInput, trimHash: true);
        if (channelIds.Count == 0)
            return ChannelAccessOutcome.None;

        var botToken = GetEffectiveSecret("Discord.BotToken", discord.BotToken, discord.HasPersistedBotToken);
        if (string.IsNullOrWhiteSpace(botToken))
            return ChannelAccessOutcome.Blocked(Error(ChannelsEditorFieldPaths.DiscordBotToken, ChannelsEditorValidationMessages.DiscordBotTokenRequired));

        var result = await _discordProbe.ResolveChannelIdsAsync(botToken, channelIds, ct);
        discord.LastChannelResolution = result;

        // Only a genuine probe failure (ErrorMessage) blocks. result.Success is false whenever
        // any id is unresolved (Success = "did every id resolve?"), which must stay non-blocking.
        if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            return ChannelAccessOutcome.Blocked(Error(ChannelsEditorFieldPaths.DiscordAllowedChannelIds, $"Discord channel lookup failed: {result.ErrorMessage}"));

        // Fail loud: a reference that does not resolve to a real channel the bot can see is an inert
        // allow-list entry the runtime ACL can never match, so block the save rather than persist a
        // dead entry.
        if (result.Unresolved.Count > 0)
            return ChannelAccessOutcome.Blocked(Error(ChannelsEditorFieldPaths.DiscordAllowedChannelIds, BuildUnresolvedChannelMessage(result.Unresolved)));

        // All references resolved: map any names to their channel ids and persist the ids (the
        // runtime ACL matches ids, not names). Mirrors the Slack validator.
        SetResolvedChannels(ChannelType.Discord, channelIds, result.Resolved.Select(c => (c.ChannelId, c.ChannelName)));
        return ChannelAccessOutcome.None;
    }

    private async Task<ChannelAccessOutcome> ValidateMattermostChannelsAsync(CancellationToken ct)
    {
        if (!Step.IsAdapterEnabled(ChannelType.Mattermost))
            return ChannelAccessOutcome.None;

        var mattermost = Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost);
        var channelIds = ChannelCsv.ParseCsv(mattermost.ChannelIdsInput, trimHash: true);
        if (channelIds.Count == 0)
            return ChannelAccessOutcome.None;

        var serverUrl = Normalize(mattermost.ServerUrl);
        if (string.IsNullOrWhiteSpace(serverUrl))
            return ChannelAccessOutcome.Blocked(Error(ChannelsEditorFieldPaths.MattermostServerUrl, ChannelsEditorValidationMessages.MattermostServerUrlRequired));

        var botToken = GetEffectiveSecret("Mattermost.BotToken", mattermost.BotToken, mattermost.HasPersistedBotToken);
        if (string.IsNullOrWhiteSpace(botToken))
            return ChannelAccessOutcome.Blocked(Error(ChannelsEditorFieldPaths.MattermostBotToken, ChannelsEditorValidationMessages.MattermostBotTokenRequired));

        var result = await _mattermostProbe.ResolveChannelIdsAsync(serverUrl, botToken, channelIds, ct);
        mattermost.LastChannelResolution = result;

        // Only a genuine probe failure (ErrorMessage) blocks. result.Success is false whenever
        // any id is unresolved (Success = "did every id resolve?"), which must stay non-blocking.
        if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            return ChannelAccessOutcome.Blocked(Error(ChannelsEditorFieldPaths.MattermostAllowedChannelIds, $"Mattermost channel lookup failed: {result.ErrorMessage}"));

        // Fail loud: a reference that does not resolve to a real channel the bot can see is an inert
        // allow-list entry the runtime ACL can never match, so block the save rather than persist a
        // dead entry.
        if (result.Unresolved.Count > 0)
            return ChannelAccessOutcome.Blocked(Error(ChannelsEditorFieldPaths.MattermostAllowedChannelIds, BuildUnresolvedChannelMessage(result.Unresolved)));

        // All references resolved: map any names to their channel ids and persist the ids (the
        // runtime ACL matches ids, not names). Mirrors the Slack validator.
        SetResolvedChannels(ChannelType.Mattermost, channelIds, NamesOf(result));
        return ChannelAccessOutcome.None;
    }

    // The probe finds a channel by the name in its URL or by the name that Mattermost shows. The first match
    // wins, so the URL names come first.
    private static IEnumerable<(string Id, string Name)> NamesOf(MattermostChannelResolutionResult result)
        => result.Resolved.Select(static c => (c.ChannelId, c.ChannelName))
            .Concat(result.Resolved.Select(static c => (c.ChannelId, c.DisplayName)));

    // Shared name→id remap for Discord/Mattermost: each configured reference is either already a
    // resolved channel id (kept as-is) or a name that resolves to one (replaced by the id and remapped
    // in ChannelAudiences). Unresolved references are blocked before this runs, so every reference maps.
    private void SetResolvedChannels(
        ChannelType type, IReadOnlyList<string> references, IEnumerable<(string Id, string Name)> resolved)
    {
        var byId = new HashSet<string>(StringComparer.Ordinal);
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, name) in resolved)
        {
            byId.Add(id);
            byName.TryAdd(name, id);
        }

        var remap = new Dictionary<string, string>(StringComparer.Ordinal);
        var resolvedChannels = new List<string>();
        foreach (var reference in references)
        {
            if (byId.Contains(reference))
            {
                resolvedChannels.Add(reference);
            }
            else if (byName.TryGetValue(reference, out var id))
            {
                resolvedChannels.Add(id);
                remap[reference] = id;
            }
        }

        SetChannelIds(type, [.. resolvedChannels.Distinct(StringComparer.Ordinal)]);
        MoveRulesToIds(type, remap);
        UpdateAdapterPickerSummary(type);
    }

    // The single place that knows each transport's probe shape: probe the live adapter for the given
    // references and return the raw result plus (probe-error, resolved id/name pairs) — or null when the
    // adapter's credentials aren't available. Reads the credential snapshot synchronously before the await
    // (loop-thread state), then awaits the probe off-loop. Crucially it does NOT write LastChannelResolution
    // here: it returns the raw Result, and the loop-thread apply sets it (SetLastChannelResolution) — the inline
    // add path inline, the background path via InvokeAsync. Downstream (ReconcileResolvedChannels) is transport-agnostic.
    private async Task<(object Result, string? Error, IEnumerable<(string Id, string Name)> Resolved)?> ResolveChannelReferencesAsync(
        ChannelType type, IReadOnlyList<string> channelIds, CancellationToken ct)
    {
        switch (type)
        {
            case ChannelType.Slack:
            {
                var slack = Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack);
                var botToken = GetEffectiveSecret("Slack.BotToken", slack.BotToken, slack.HasPersistedBotToken);
                if (string.IsNullOrWhiteSpace(botToken))
                    return null;

                var result = await _slackProbe.ResolveChannelNamesAsync(botToken, channelIds, ct);
                return (result, result.ErrorMessage, result.Resolved.Select(static c => (c.Id, c.Name)));
            }

            case ChannelType.Discord:
            {
                var discord = Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord);
                var botToken = GetEffectiveSecret("Discord.BotToken", discord.BotToken, discord.HasPersistedBotToken);
                if (string.IsNullOrWhiteSpace(botToken))
                    return null;

                var result = await _discordProbe.ResolveChannelIdsAsync(botToken, channelIds, ct);
                return (result, result.ErrorMessage, result.Resolved.Select(static c => (c.ChannelId, c.ChannelName)));
            }

            case ChannelType.Mattermost:
            {
                var mattermost = Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost);
                var serverUrl = Normalize(mattermost.ServerUrl);
                var botToken = GetEffectiveSecret("Mattermost.BotToken", mattermost.BotToken, mattermost.HasPersistedBotToken);
                if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(botToken))
                    return null;

                var result = await _mattermostProbe.ResolveChannelIdsAsync(serverUrl, botToken, channelIds, ct);
                return (result, result.ErrorMessage, NamesOf(result));
            }

            default:
                return null;
        }
    }

    // Canonicalize the persisted allow-list against a completed channel resolution. The stored ACL key
    // is the platform's IMMUTABLE channel id (what the runtime matches); a human display name is mutable
    // and resolved dynamically for rendering only — it is NEVER the stored key. So, per reference:
    //   - already a channel id  -> keep it (it IS the stable key; never dropped, even when the bot can't
    //     currently fetch its display label — a transient display miss must not delete a real ACL entry)
    //   - a display name that maps to an id -> store the id (and remap its audience key)
    //   - a display name with NO id mapping -> drop it: we do not persist a display name we can't map to
    //     a real channel id (it would be an inert allow-list entry that silently grants nothing). Fail loud.
    // A probe failure (auth/scope/network) produces no id mapping for the typed display names, so by the
    // same rule they are not persisted — only id-shaped references and a stored DefaultChannelName survive
    // it — and the underlying reason is surfaced. This mutates shared view-model/status state and persists, so it MUST run on the loop
    // thread (the inline add path awaits it; the background path marshals it there via InvokeAsync).
    // See .claude/skills/termina-tui-patterns.md ("Marshal the apply onto the loop") for why off-loop is unsafe.
    private void ReconcileResolvedChannels(
        ChannelType type,
        IReadOnlyList<string> probed,
        string? errorMessage,
        IEnumerable<(string Id, string Name)> resolved)
    {
        var byId = new HashSet<string>(StringComparer.Ordinal);
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, name) in resolved)
        {
            byId.Add(id);
            byName.TryAdd(name, id);
        }

        // The operator can remove or add a channel during the lookup, so the result applies to the list of now.
        var current = GetChannelIds(type);
        var rules = _channelRules[type];
        var remap = new Dictionary<string, string>(StringComparer.Ordinal);
        var canonical = new List<string>(current.Count);
        var dropped = new List<string>();
        foreach (var reference in current)
        {
            if (!probed.Contains(reference, StringComparer.Ordinal))
                canonical.Add(reference);                 // added after the lookup started — its own lookup follows
            else if (byId.Contains(reference))
                canonical.Add(reference);                 // probe confirmed it as a channel id — keep
            else if (byName.TryGetValue(reference, out var id) && !rules.IsNameStoredAsDefaultId(reference))
            {
                canonical.Add(id);                        // display name → its channel id
                remap[reference] = id;
            }
            else if (IsChannelId(type, reference))
                canonical.Add(reference);                 // id-shaped but the bot can't enumerate it now —
                                                          // keep: a real id is the stable key, never dropped
            else if (errorMessage is not null && reference == rules.DefaultChannelName)
                canonical.Add(reference);                 // the lookup failed, and the daemon does its own
                                                          // lookup of this stored name — keep its access
            else
                dropped.Add(reference);                   // a display name with no id mapping — fail loud
        }

        canonical = [.. canonical.Distinct(StringComparer.Ordinal)];
        var changed = !current.SequenceEqual(canonical, StringComparer.Ordinal);
        if (changed && !ConfigAutosave.Run(
                () => IsOnScreen(type, ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath)), Status, "Could not read the channel settings", RequestRedraw))
        {
            // The names are the ones of an older state. A page with input can be open, so the screen stays as it is.
            ReportLookup("Channel names not resolved: netclaw.json changed.", ConfigStatusTone.Warning);
            return;
        }

        // The check refused this first setup before, so a save now would write a wrong token. The names stay on the
        // screen, and the save of the corrected setup starts a new lookup.
        if (changed && !_knownProviders.Contains(type) && Validate([type]).HasErrors)
        {
            ReportLookup($"Channel names not resolved: the {GetAdapterDisplayName(type)} setup is not saved.", ConfigStatusTone.Warning);
            return;
        }

        if (changed)
        {
            var selected = type == _activeAdapterType ? GetChannelRows()[_channelRowIndex] : null;
            SetChannelIds(type, canonical);
            MoveRulesToIds(type, remap);
            foreach (var name in dropped)
                rules.Forget(name);
            if (selected is not null)
                SelectChannelRow(selected, remap.GetValueOrDefault(selected.Id, selected.Id));
            UpdateAdapterPickerSummary(type);

            var saved = ConfigAutosave.Run(
                () =>
                {
                    WriteChannelConfigToDisk([type], isLookup: true);
                    if (!_knownProviders.Contains(type))
                        LoadSavedSetup([type]);
                    return true;
                },
                Status,
                SaveFailed,
                RequestRedraw);
            if (!saved)
            {
                // A first setup stays, as after a failed save of the operator.
                if (_knownProviders.Contains(type))
                    ReloadSavedSetup([type]);
                return;
            }

            IsSaved.Value = true;
        }

        // Fail loud only when something is actually lost. A drop is the meaningful failure: name the
        // dropped channels and the reason — the probe error if there was one, else the usual checklist.
        // A probe error that dropped NOTHING (every reference is an id-shaped key the bot just couldn't
        // enrich with a display label) is benign: leave the prior status (e.g. the add's "Added …")
        // intact rather than masking a successful add with a lookup failure.
        if (dropped.Count > 0)
        {
            var reason = string.IsNullOrWhiteSpace(errorMessage)
                ? "check the name, that the bot is invited, and that it has channel-read scope"
                : errorMessage;
            var names = $"Dropped {string.Join(", ", dropped.Select(static c => $"#{c}"))}";
            ReportLookup($"{names} — {reason}", ConfigStatusTone.Warning, $"{names}.");
        }
        else if (changed)
        {
            ReportLookup($"Resolved {GetAdapterDisplayName(type)} channels to canonical IDs and saved.", ConfigStatusTone.Neutral);
        }
    }

    // A lookup can end at any time. Its message must not hide a problem that the operator did not read yet. The
    // status bar has one row, so the short form of the new message comes first and the earlier one follows.
    private void ReportLookup(string text, ConfigStatusTone tone, string? shortText = null)
    {
        var current = Status.Value;
        Status.Value = current.Tone is ConfigStatusTone.Error or ConfigStatusTone.Warning
            ? new ConfigStatusMessage($"{shortText ?? text} {current.Text}", current.Tone)
            : new ConfigStatusMessage(text, tone);
    }

    // Whether a typed reference is already the platform's canonical channel id (the stable ACL key) as
    // opposed to a human display name that must be resolved to one. Mirrors each platform's id format:
    // Slack C…/G…; Discord numeric snowflake; Mattermost 26-char base-32.
    internal static bool IsChannelId(ChannelType type, string reference) => type switch
    {
        ChannelType.Slack => IsSlackChannelId(reference),
        ChannelType.Discord => IsDiscordChannelId(reference),
        ChannelType.Mattermost => IsMattermostChannelId(reference),
        _ => false
    };

    private static bool IsDiscordChannelId(string value)
        => value.Length is >= 17 and <= 20 && value.All(char.IsAsciiDigit);

    private static bool IsMattermostChannelId(string value)
        => value.Length == 26 && value.All(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c));

    private static ChannelsEditorValidationIssue Error(string fieldId, string message)
        => new(fieldId, message, ConfigValidationSeverity.Error);

    private string? GetEffectiveSecret(string path, string? draftValue, bool hasPersistedSecret)
    {
        var normalized = Normalize(draftValue);
        if (!string.IsNullOrWhiteSpace(normalized))
            return normalized;

        if (!hasPersistedSecret)
            return null;

        return Normalize(ConfigFileHelper.ReadDecryptedSecret(_paths, path));
    }

    private ChannelsEditorValidationIssue? ValidateCredentialDrafts()
    {
        var candidate = ChannelsEditorModel.FromStep(Step);
        ApplyCredentialDrafts(candidate);
        var validation = _validator.Validate(candidate);
        var activeFieldPaths = GetCredentialFieldPaths(_activeAdapterType);
        return validation.Issues.FirstOrDefault(issue => issue.FieldId is null || activeFieldPaths.Contains(issue.FieldId));
    }

    private void ApplyCredentialDrafts(ChannelsEditorModel model)
    {
        switch (_activeAdapterType)
        {
            case ChannelType.Slack:
                model.Slack.Enabled = true;
                model.Slack.BotTokenDraft = Normalize(BotTokenInput);
                model.Slack.AppTokenDraft = Normalize(AppTokenInput);
                break;
            case ChannelType.Discord:
                model.Discord.Enabled = true;
                model.Discord.BotTokenDraft = Normalize(BotTokenInput);
                break;
            case ChannelType.Mattermost:
                model.Mattermost.Enabled = true;
                model.Mattermost.ServerUrl = Normalize(ServerUrlInput);
                model.Mattermost.BotTokenDraft = Normalize(BotTokenInput);
                model.Mattermost.CallbackUrl = Normalize(CallbackUrlInput);
                break;
        }
    }

    private static IReadOnlySet<string> GetCredentialFieldPaths(ChannelType type)
        => type switch
        {
            ChannelType.Slack => new HashSet<string>(StringComparer.Ordinal)
            {
                ChannelsEditorFieldPaths.SlackBotToken,
                ChannelsEditorFieldPaths.SlackAppToken,
            },
            ChannelType.Discord => new HashSet<string>(StringComparer.Ordinal)
            {
                ChannelsEditorFieldPaths.DiscordBotToken,
            },
            ChannelType.Mattermost => new HashSet<string>(StringComparer.Ordinal)
            {
                ChannelsEditorFieldPaths.MattermostServerUrl,
                ChannelsEditorFieldPaths.MattermostBotToken,
                ChannelsEditorFieldPaths.MattermostCallbackUrl,
            },
            _ => new HashSet<string>(StringComparer.Ordinal),
        };

    private static ConfigStatusMessage BuildValidationErrorStatus(
        ChannelsEditorValidationResult validation,
        string fallbackMessage)
    {
        var issue = validation.Issues.FirstOrDefault();
        return issue is null
            ? new ConfigStatusMessage(fallbackMessage, ConfigStatusTone.Error)
            : new ConfigStatusMessage(issue.Message, ConfigStatusTone.Error);
    }

    internal void MoveResetConfirmation(int delta)
    {
        _resetConfirmIndex = Clamp(_resetConfirmIndex + delta, 2);
        NotifyContentChanged();
    }

    internal void ApplyResetConfirmation()
    {
        if (_resetConfirmIndex == 0)
        {
            Screen.Value = ChannelsConfigScreen.AdapterMenu;
            NotifyContentChanged();
            return;
        }

        // The result of a running lookup belongs to the connection that this reset deletes.
        var resetType = _activeAdapterType;
        var resetName = ActiveAdapterName;
        StopChannelLookup(resetType);
        try
        {
            var session = new ConfigEditorSession(_paths);
            session.Apply(_mapper.BuildResetContribution(resetType));
            session.Save();

            LoadSavedSetup([resetType]);
            _activeAdapterType = resetType;
            Screen.Value = ChannelsConfigScreen.Picker;
            Status.Value = new ConfigStatusMessage($"{resetName} reset saved.", ConfigStatusTone.Success);
            IsSaved.Value = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A disk-full / permission-denied write, or a malformed existing netclaw.json (the reload
            // deserializes it), must surface to the operator — not escape into the Termina event loop.
            // Stay on the confirmation screen so the reset can be retried.
            Status.Value = new ConfigStatusMessage($"Could not save reset: {ex.Message}", ConfigStatusTone.Error);
        }
        catch (Exception ex)
        {
            // Fail LOUD on any other error (e.g. a type-malformed but JSON-valid config surfacing as
            // InvalidOperationException from the reload's deserialization), and stay on the confirmation
            // screen for retry.
            Status.Value = new ConfigStatusMessage($"Could not reset {resetName}: {ex.Message}", ConfigStatusTone.Error);
        }

        NotifyContentChanged();
    }

    public void RequestQuit()
    {
        ShutdownRequestedForTest = true;
        Shutdown();
    }

    public override void Dispose()
    {
        // A lookup that ends after this point sees the cancelled token and does not touch the disposed state.
        _lifetimeCts.Cancel();
        foreach (var type in _lookups.Keys.ToList())
            StopChannelLookup(type);
        _lifetimeCts.Dispose();
        IsSaved.Dispose();
        Screen.Dispose();
        Status.Dispose();
        Step.Dispose();
        _context.Dispose();
        base.Dispose();
    }

    private void GoBackWithinManagement()
    {
        Screen.Value = Screen.Value switch
        {
            ChannelsConfigScreen.AdapterMenu => ChannelsConfigScreen.Picker,
            ChannelsConfigScreen.ChannelPermissions => ChannelsConfigScreen.AdapterMenu,
            ChannelsConfigScreen.AddChannel => ChannelsConfigScreen.ChannelPermissions,
            ChannelsConfigScreen.AllowedUsers => ChannelsConfigScreen.AdapterMenu,
            ChannelsConfigScreen.DirectMessages => ChannelsConfigScreen.AdapterMenu,
            ChannelsConfigScreen.RotateCredentials => ChannelsConfigScreen.AdapterMenu,
            ChannelsConfigScreen.ResetConfirm => ChannelsConfigScreen.AdapterMenu,
            _ => ChannelsConfigScreen.Picker
        };

        Status.Value = new ConfigStatusMessage(string.Empty, ConfigStatusTone.Neutral);
        NotifyContentChanged();
    }

    private void SetActiveAdapterEnabled(bool enabled)
    {
        var selectedIndex = GetAdapterIndex(_activeAdapterType);

        if (Step.IsAdapterEnabled(_activeAdapterType) != enabled)
            Step.ToggleAdapter(selectedIndex);

        UpdateAdapterPickerSummary(_activeAdapterType);

        AutosaveCompletedAction($"{ActiveAdapterName} {(enabled ? "enabled" : "disabled")} and saved.");
    }

    private int GetAdapterIndex(ChannelType type)
        => Step.Adapters
            .Select((entry, index) => (entry.Type, index))
            .Single(entry => entry.Type == type)
            .index;

    private void UpdateAdapterPickerSummary(ChannelType type)
    {
        if (!_knownProviders.Contains(type))
        {
            Step.SetAdapterSummary(type, "not saved");
            return;
        }

        if (!Step.IsAdapterEnabled(type))
        {
            Step.SetAdapterSummary(type, "disabled, saved setup");
            return;
        }

        var channelCount = GetChannelIds(type).Count;
        var userCount = GetAllowedUserIds(type).Count;
        var namesWithoutId = CountNamesWithoutId(type);
        var parts = new List<string>
        {
            channelCount > 0
                ? Pluralize(channelCount, "channel", "channels") + (namesWithoutId > 0 ? $" ({namesWithoutId} without an ID)" : string.Empty)
                : GetAllowDirectMessages(type) ? "DMs only" : "no channels"
        };

        if (userCount > 0)
            parts.Add(Pluralize(userCount, "user", "users"));

        Step.SetAdapterSummary(type, string.Join(", ", parts));
    }

    // The daemon admits IDs only. It finds the ID of DefaultChannelName by itself.
    private int CountNamesWithoutId(ChannelType type)
        => GetChannelIds(type).Count(reference => !IsChannelId(type, reference) && reference != _channelRules[type].DefaultChannelName);

    // Reads only the given types again. Another type can have a first setup that the operator still corrects.
    private void LoadSavedSetup(IReadOnlyList<ChannelType> types)
    {
        var config = ConfigFileHelper.LoadJsonDict(_paths.NetclawConfigPath);
        var drafts = _mapper.Load(_paths, config, types);
        var selected = _channelRules.ContainsKey(_activeAdapterType) ? GetChannelRows()[_channelRowIndex] : null;
        _context.SelectedPosture = ReadDeploymentPosture(config);
        // "Back" keeps the cursor. A second key in the picker must act on the same type as the first one.
        Step.OnEnter(_context, NavigationDirection.Back);
        _mapper.ApplyToStep(Step, drafts);

        foreach (var type in types)
        {
            var provider = drafts[type];
            _channelRules[type] = provider.Rules;
            _readTexts[type] = ChannelsConfigPersistenceMapper.TextOf(type, config);
            RememberSavedSetup(type);
            if (provider.IsKnown)
            {
                _knownProviders.Add(type);
                UpdateAdapterPickerSummary(type);
            }
            else
            {
                _knownProviders.Remove(type);
            }
        }

        // The list can have another order after the read.
        if (selected is not null)
            SelectChannelRow(selected, selected.Id);
    }

    // A later save writes only the fields that differ from this state.
    private void RememberSavedSetup(ChannelType type)
        => _savedSetups[type] = _mapper.DescribeSetup(type, Step, _channelRules[type], SelectedPosture);

    private DeploymentPosture SelectedPosture => _context.SelectedPosture ?? DeploymentPosture.Personal;

    // The audience that applies now. The daemon derives it when the file has none for the conversation.
    private TrustAudience GetChannelAudience(ChannelType type, string channelId, TrustAudience defaultAudience)
    {
        var rules = _channelRules[type];
        if (!rules.Audiences.TryGetValue(channelId, out var audience))
            return defaultAudience;

        if (type == ChannelType.Slack && IsSlackDirectMessageId(channelId))
            audience ??= rules.Audiences.GetValueOrDefault("dm");

        var isDirectMessage = channelId == "dm";
        return audience ?? AudienceResult.Resolve(
            channelId,
            isDirectMessage,
            new Dictionary<string, string>(),
            isExplicitUser: GetAllowedUserIds(type).Count > 0,
            isExplicitChannel: !isDirectMessage && !rules.IsDefaultOnly(channelId)).Audience;
    }

    private void SetChannelAudience(ChannelType type, string channelId, TrustAudience audience)
        => _channelRules[type].Audiences[channelId] = audience;

    private void MoveRulesToIds(ChannelType type, IReadOnlyDictionary<string, string> idsByName)
        => _channelRules[type].Rename(idsByName, name => GetChannelAudience(type, name, DefaultChannelAudience()));

    private bool GetChannelMentionRequired(ChannelType type, string channelId)
        => _channelRules[type].MentionRequired.GetValueOrDefault(channelId);

    private void SetChannelMentionRequired(ChannelType type, string channelId, bool value)
        => _channelRules[type].MentionRequired[channelId] = value;

    private TrustAudience DefaultChannelAudience()
        => ChannelAudienceDefaults.ForChannel(SelectedPosture);

    private TrustAudience DefaultDirectMessageAudience()
        => ChannelAudienceDefaults.ForDirectMessage(
            SelectedPosture,
            GetAllowedUserIds(_activeAdapterType).Count);

    private IReadOnlyList<string> GetChannelIds(ChannelType type) => type switch
    {
        ChannelType.Slack => ChannelCsv.ParseCsv(Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack).ChannelNamesInput, trimHash: true),
        ChannelType.Discord => ChannelCsv.ParseCsv(Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).ChannelIdsInput, trimHash: true),
        ChannelType.Mattermost => ChannelCsv.ParseCsv(Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost).ChannelIdsInput, trimHash: true),
        _ => []
    };

    private void SetChannelIds(ChannelType type, IReadOnlyList<string> channelIds)
    {
        var value = ChannelCsv.JoinOrNull(channelIds);
        switch (type)
        {
            case ChannelType.Slack:
                Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack).ChannelNamesInput = value;
                break;
            case ChannelType.Discord:
                Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).ChannelIdsInput = value;
                break;
            case ChannelType.Mattermost:
                Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost).ChannelIdsInput = value;
                break;
        }
    }

    private IReadOnlyList<string> GetAllowedUserIds(ChannelType type) => type switch
    {
        ChannelType.Slack => ChannelCsv.ParseCsv(Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack).AllowedUserIdsInput, trimHash: false),
        ChannelType.Discord => ChannelCsv.ParseCsv(Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).AllowedUserIdsInput, trimHash: false),
        ChannelType.Mattermost => ChannelCsv.ParseCsv(Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost).AllowedUserIdsInput, trimHash: false),
        _ => []
    };

    private void SetAllowedUserIds(ChannelType type, IReadOnlyList<string> userIds)
    {
        var value = ChannelCsv.JoinOrNull(userIds);
        switch (type)
        {
            case ChannelType.Slack:
                var slack = Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack);
                slack.RestrictToSpecificUsers = userIds.Count > 0;
                slack.AllowedUserIdsInput = value;
                break;
            case ChannelType.Discord:
                var discord = Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord);
                discord.RestrictToSpecificUsers = userIds.Count > 0;
                discord.AllowedUserIdsInput = value;
                break;
            case ChannelType.Mattermost:
                var mattermost = Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost);
                mattermost.RestrictToSpecificUsers = userIds.Count > 0;
                mattermost.AllowedUserIdsInput = value;
                break;
        }
    }

    private bool GetAllowDirectMessages(ChannelType type) => type switch
    {
        ChannelType.Slack => Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack).AllowDirectMessages,
        ChannelType.Discord => Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).AllowDirectMessages,
        ChannelType.Mattermost => Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost).AllowDirectMessages,
        _ => false
    };

    private void SetAllowDirectMessages(ChannelType type, bool enabled)
    {
        switch (type)
        {
            case ChannelType.Slack:
                Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack).AllowDirectMessages = enabled;
                break;
            case ChannelType.Discord:
                Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).AllowDirectMessages = enabled;
                break;
            case ChannelType.Mattermost:
                Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost).AllowDirectMessages = enabled;
                break;
        }
    }

    private string? GetServerUrl(ChannelType type)
        => type == ChannelType.Mattermost
            ? Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost).ServerUrl
            : null;

    private string? GetCallbackUrl(ChannelType type)
        => type == ChannelType.Mattermost
            ? Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost).CallbackUrl
            : null;

    private string? GetCredentialPresenceText(string key)
    {
        return _activeAdapterType switch
        {
            ChannelType.Slack when key == "bot" && Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack).HasPersistedBotToken =>
                "configured - leave blank to keep",
            ChannelType.Slack when key == "app" && Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack).HasPersistedAppToken =>
                "configured - leave blank to keep",
            ChannelType.Discord when key == "bot" && Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).HasPersistedBotToken =>
                "configured - leave blank to keep",
            ChannelType.Mattermost when key == "bot" && Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost).HasPersistedBotToken =>
                "configured - leave blank to keep",
            _ => null
        };
    }

    private string GetCredentialSummary(ChannelType type)
    {
        return type switch
        {
            ChannelType.Slack =>
                (Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack).HasPersistedBotToken ? "bot token configured" : "bot token missing")
                + " · "
                + (Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack).HasPersistedAppToken ? "app token configured" : "app token missing"),
            ChannelType.Discord => Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).HasPersistedBotToken
                ? "bot token configured"
                : "bot token missing",
            ChannelType.Mattermost => Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost).HasPersistedBotToken
                ? "bot token configured"
                : "bot token missing",
            _ => "credentials unknown"
        };
    }

    private static string GetAdapterDisplayName(ChannelType type) => type switch
    {
        ChannelType.Slack => "Slack",
        ChannelType.Discord => "Discord",
        ChannelType.Mattermost => "Mattermost",
        _ => type.ToString()
    };

    // Channel names/ids the active adapter's most recent probe could not resolve.
    // Used to flag the matching channel rows; comparison is case-insensitive because
    // resolution is name-based for Slack and the operator's casing may not match.
    private IReadOnlySet<string> GetActiveAdapterUnresolved()
    {
        var unresolved = _activeAdapterType switch
        {
            ChannelType.Slack => Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack).LastChannelResolution?.Unresolved,
            ChannelType.Discord => Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord).LastChannelResolution?.Unresolved,
            ChannelType.Mattermost => Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost).LastChannelResolution?.Unresolved,
            _ => null
        };

        return unresolved is null or { Count: 0 }
            ? EmptyUnresolved
            : new HashSet<string>(unresolved, StringComparer.OrdinalIgnoreCase);
    }

    private static readonly IReadOnlySet<string> EmptyUnresolved =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private string FormatChannelLabel(ChannelType type, string channelId)
        => type switch
        {
            ChannelType.Slack => FormatSlackChannelLabel(channelId),
            ChannelType.Discord => FormatDiscordChannelLabel(channelId),
            ChannelType.Mattermost => FormatMattermostChannelLabel(channelId),
            _ => channelId
        };

    private string FormatSlackChannelLabel(string channelId)
    {
        var slack = Step.GetAdapterViewModel<SlackStepViewModel>(ChannelType.Slack);
        var resolved = slack.LastChannelResolution?.Resolved.FirstOrDefault(channel =>
            string.Equals(channel.Id, channelId, StringComparison.Ordinal));
        return resolved is null ? channelId : $"#{resolved.Name}";
    }

    private string FormatDiscordChannelLabel(string channelId)
    {
        var discord = Step.GetAdapterViewModel<DiscordStepViewModel>(ChannelType.Discord);
        var resolved = discord.LastChannelResolution?.Resolved.FirstOrDefault(channel =>
            string.Equals(channel.ChannelId, channelId, StringComparison.Ordinal));
        return resolved?.ToDisplayName() ?? channelId;
    }

    private string FormatMattermostChannelLabel(string channelId)
    {
        var mattermost = Step.GetAdapterViewModel<MattermostStepViewModel>(ChannelType.Mattermost);
        var resolved = mattermost.LastChannelResolution?.Resolved.FirstOrDefault(channel =>
            string.Equals(channel.ChannelId, channelId, StringComparison.Ordinal));
        if (resolved is null)
            return channelId;

        // Mattermost exposes a human display name and a url slug; prefer the display name, fall back to
        // the #slug, and only show the opaque id when neither resolved.
        return !string.IsNullOrWhiteSpace(resolved.DisplayName)
            ? resolved.DisplayName
            : $"#{resolved.ChannelName}";
    }

    private static int AudienceIndex(TrustAudience audience)
    {
        for (var i = 0; i < AudienceOptions.Count; i++)
        {
            if (AudienceOptions[i] == audience)
                return i;
        }

        return 0;
    }

    // The ID of one direct message, such as "D024BE91L". A channel name in capitals, such as "DEV2", is shorter.
    private static bool IsSlackDirectMessageId(string value)
        => value.Length >= ShortestSlackId
           && value[0] is 'D'
           && value.Any(char.IsAsciiDigit)
           && value.All(static ch => char.IsAsciiLetterUpper(ch) || char.IsAsciiDigit(ch));

    private const int ShortestSlackId = 9;

    // A direct message in the list has its own rule. A lookup does not find it, and must not delete the rule: the
    // conversation would get the audience of "dm", which can be higher.
    internal static bool IsSlackChannelId(string value)
        => IsSlackDirectMessageId(value)
           || (value.Length > 1
               && value[0] is 'C' or 'G'
               && value.Skip(1).All(static ch => char.IsUpper(ch) || char.IsDigit(ch)));

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static int Clamp(int index, int count)
        => count == 0 ? 0 : Math.Clamp(index, 0, count - 1);

    private static int Wrap(int index, int count)
        => count == 0 ? 0 : (index % count + count) % count;

    private static string Pluralize(int count, string singular, string plural)
        => count == 1 ? $"1 {singular}" : $"{count} {plural}";

    private void ReturnToDashboard()
    {
        if (TryGoBack())
            return;

        RequestQuit();
    }

    private bool TryGoBack()
    {
        if (_navigation is null)
            return false;

        try
        {
            return _navigation.TryGoBack();
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void NotifyContentChanged()
    {
        OnStepContentChanged?.Invoke();
        RequestRedraw();
    }

    // Fail CLOSED to Public on a corrupt posture via the shared reader rather than throwing into this
    // view-model's constructor. The Security editor (the posture's owner) surfaces the corruption;
    // Channels only consumes posture for channel/DM audience ACL defaults, where Public is the safe
    // restrictive default. Throwing here previously made the entire Channels page inaccessible on a
    // value the Security page reads without crashing.
    private static DeploymentPosture ReadDeploymentPosture(Dictionary<string, object> config)
    {
        DeploymentPostureReader.TryRead(config, out var posture, out _);
        return posture;
    }
}

internal enum ChannelsConfigScreen
{
    Picker,
    AdapterMenu,
    ChannelPermissions,
    AddChannel,
    AllowedUsers,
    DirectMessages,
    RotateCredentials,
    ResetConfirm
}

internal enum ChannelsManagementAction
{
    ManageChannels,
    AddChannel,
    ManageUsers,
    DirectMessages,
    RotateCredentials,
    ToggleEnabled,
    ResetConnection,
    Done
}

internal sealed record ChannelsManagementMenuItem(
    ChannelsManagementAction Action,
    string Label,
    string Description);

internal sealed record ChannelPermissionRow(
    string Id,
    string DisplayName,
    TrustAudience Audience,
    bool IsDirectMessage,
    bool IsAddAction,
    bool IsDoneAction,
    bool IsUnresolved = false,
    bool MentionRequired = false)
{
    internal bool IsAction => IsAddAction || IsDoneAction;
}

internal sealed record CredentialFieldSpec(
    string Key,
    string Label,
    bool IsSecret,
    string Placeholder,
    string? Hint);

internal sealed record ChannelPersistenceSpec(
    string ConfigSection,
    IReadOnlyList<string> SecretPaths);

internal sealed class ChannelsConfigPersistenceMapper
{
    private static readonly IReadOnlyDictionary<ChannelType, ChannelPersistenceSpec> ChannelSpecs =
        new Dictionary<ChannelType, ChannelPersistenceSpec>
        {
            [ChannelType.Slack] = new ChannelPersistenceSpec("Slack", ["Slack.BotToken", "Slack.AppToken"]),
            [ChannelType.Discord] = new ChannelPersistenceSpec("Discord", ["Discord.BotToken"]),
            [ChannelType.Mattermost] = new ChannelPersistenceSpec("Mattermost", ["Mattermost.BotToken"])
        };

    internal static IReadOnlyList<ChannelType> ChannelTypes { get; } = [.. ChannelSpecs.Keys];

    internal static string SectionOf(ChannelType type) => ChannelSpecs[type].ConfigSection;

    /// <summary>
    /// The part of the file that the screen of <paramref name="type"/> comes from. The posture gives the
    /// default audiences.
    /// </summary>
    internal static string TextOf(ChannelType type, Dictionary<string, object> config)
        => JsonSerializer.Serialize(new[] { config.GetValueOrDefault(SectionOf(type)), config.GetValueOrDefault("Security") });

    // Another type can have a value that the editor cannot read. That is no reason to stop an edit of this one.
    internal IReadOnlyDictionary<ChannelType, ChannelProviderDraft> Load(NetclawPaths paths, Dictionary<string, object> config, IReadOnlyList<ChannelType> types)
    {
        var secrets = ConfigFileHelper.LoadJsonDict(paths.SecretsPath);
        return types.ToDictionary(static type => type, ChannelProviderDraft (type) => type switch
        {
            ChannelType.Slack => LoadSlack(paths, config, secrets),
            ChannelType.Discord => LoadDiscord(paths, config, secrets),
            ChannelType.Mattermost => LoadMattermost(paths, config, secrets),
            _ => throw new ArgumentOutOfRangeException(nameof(types), type, "The channel editor does not support this type.")
        });
    }

    internal void ApplyToStep(ChannelPickerStepViewModel step, IReadOnlyDictionary<ChannelType, ChannelProviderDraft> drafts)
    {
        foreach (var (type, provider) in drafts)
        {
            step.LoadAdapterState(type, provider.Enabled, summary: null, vm => Apply(vm, provider), provider.IsKnown);
        }
    }

    private static void Apply(IWizardStepViewModel vm, ChannelProviderDraft draft)
    {
        switch (vm, draft)
        {
            case (SlackStepViewModel slack, SlackChannelDraft slackDraft):
                ApplySlack(slack, slackDraft);
                break;
            case (DiscordStepViewModel discord, DiscordChannelDraft discordDraft):
                ApplyDiscord(discord, discordDraft);
                break;
            case (MattermostStepViewModel mattermost, MattermostChannelDraft mattermostDraft):
                ApplyMattermost(mattermost, mattermostDraft);
                break;
            default:
                throw new InvalidOperationException($"No channel setup screen accepts {draft.GetType().Name}.");
        }
    }

    internal SectionContribution BuildContribution(
        Dictionary<string, object> config,
        ChannelPickerStepViewModel step,
        IReadOnlyList<ChannelType> types,
        IReadOnlyDictionary<ChannelType, ChannelRules> rules,
        IReadOnlyDictionary<ChannelType, Dictionary<string, string>> savedSetups,
        DeploymentPosture posture,
        bool isLookup)
    {
        var fields = new List<SectionFieldAction>();
        var secrets = new List<SectionSecretAction>();
        foreach (var type in types)
        {
            var changed = new List<SectionFieldAction>();
            foreach (var field in BuildSetup(type, step, rules[type], posture))
            {
                var saved = savedSetups[type].GetValueOrDefault(field.Path);
                if (saved is null && !IsInFile(field, config))
                    changed.Add(field);
                else if (saved is not null && saved != Describe(field))
                    changed.Add(ApplyEditToFile(field, saved, config));
            }

            var typeSecrets = new List<SectionSecretAction>();
            AddSecrets(typeSecrets, type, step);
            secrets.AddRange(typeSecrets);

            // Socket Mode is the default and the only transport. An explicit false stops the channel, so
            // an edit of an enabled Slack setup removes it. An existing true stays as it is. A lookup is not an
            // edit: it runs when the operator only opens the list.
            if (type == ChannelType.Slack
                && !isLookup
                && (changed.Count > 0 || typeSecrets.Exists(static secret => secret.Action == SectionSecretActionKind.Set))
                && step.IsAdapterEnabled(type)
                && ConfigFileHelper.TryGetPathValue(config, ConfigFileHelper.ResolveExistingKeyPath(config, "Slack.SocketMode"), out var socketMode)
                && socketMode is not true)
            {
                changed.Add(new SectionFieldAction("Slack.SocketMode", SectionFieldActionKind.Delete));
            }

            fields.AddRange(changed);
        }

        return new SectionContribution(fields, secrets);
    }

    private static void AddSecrets(List<SectionSecretAction> secrets, ChannelType type, ChannelPickerStepViewModel step)
    {
        switch (type)
        {
            case ChannelType.Slack:
                var slack = step.GetAdapterViewModel<SlackStepViewModel>(type);
                AddSecretPreserveOrSet(secrets, "Slack.BotToken", slack.BotToken, slack.HasPersistedBotToken);
                AddSecretPreserveOrSet(secrets, "Slack.AppToken", slack.AppToken, slack.HasPersistedAppToken);
                break;
            case ChannelType.Discord:
                var discord = step.GetAdapterViewModel<DiscordStepViewModel>(type);
                AddSecretPreserveOrSet(secrets, "Discord.BotToken", discord.BotToken, discord.HasPersistedBotToken);
                break;
            case ChannelType.Mattermost:
                var mattermost = step.GetAdapterViewModel<MattermostStepViewModel>(type);
                AddSecretPreserveOrSet(secrets, "Mattermost.BotToken", mattermost.BotToken, mattermost.HasPersistedBotToken);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(type), type, "The channel editor has no secrets for this type.");
        }
    }

    /// <summary>
    /// The setup fields of one channel type in their current state, by config path. A save writes only the
    /// fields that differ from the state it last read or wrote, so it does not touch what the operator did
    /// not edit.
    /// </summary>
    internal Dictionary<string, string> DescribeSetup(ChannelType type, ChannelPickerStepViewModel step, ChannelRules rules, DeploymentPosture posture)
        => BuildSetup(type, step, rules, posture).ToDictionary(static field => field.Path, Describe, StringComparer.Ordinal);

    private static string Describe(SectionFieldAction field) => JsonSerializer.Serialize(field);

    private static bool IsInFile(SectionFieldAction field, Dictionary<string, object> config)
        => ConfigFileHelper.TryGetPathValue(config, field.Path, out var value)
            ? field.Action == SectionFieldActionKind.Set && JsonSerializer.Serialize(value) == JsonSerializer.Serialize(field.Value)
            : field.Action == SectionFieldActionKind.Delete;

    // The file can have an entry that the screen shows in another form, such as "#C1", or that it does not show,
    // such as the audience of one direct message. A write of the shown entries would change the access of
    // those. Thus a save changes only the entries that the operator changed.
    private static SectionFieldAction ApplyEditToFile(SectionFieldAction edited, string saved, Dictionary<string, object> config)
    {
        var name = edited.Path[(edited.Path.IndexOf('.', StringComparison.Ordinal) + 1)..];
        var isList = name is "AllowedChannelIds" or "AllowedUserIds";
        if (!isList && name is not ("ChannelAudiences" or "MentionRequiredInThreadByChannel"))
            return edited;

        var before = Entries(JsonNode.Parse(saved)![nameof(SectionFieldAction.Value)]);
        var after = Entries(JsonSerializer.SerializeToNode(edited.Value));
        if (isList)
        {
            // The removal of C1 removes each entry with C1, also "#C1", "c1", and "C1, C2". For the last one the
            // edit has C2 as a new entry.
            var trimHash = name == "AllowedChannelIds";
            var removed = Ids(before.Keys).Except(Ids(after.Keys), StringComparer.Ordinal).ToList();
            var stored = GetStringArray(config, edited.Path)
                .Where(entry => after.ContainsKey(entry)
                    || (!before.ContainsKey(entry) && !Ids([entry]).Intersect(removed, StringComparer.OrdinalIgnoreCase).Any()))
                .ToList();
            string[] values = [.. stored, .. after.Keys.Where(entry => !before.ContainsKey(entry) && !stored.Contains(entry, StringComparer.Ordinal))];
            return values.Length > 0
                ? new SectionFieldAction(edited.Path, SectionFieldActionKind.Set, values)
                : new SectionFieldAction(edited.Path, SectionFieldActionKind.Delete);

            IEnumerable<string> Ids(IEnumerable<string> entries) => entries.SelectMany(entry => ChannelCsv.ParseCsv(entry, trimHash));
        }

        var map = ConfigFileHelper.TryGetPathValue(config, edited.Path, out var value) && value is Dictionary<string, object> current
            ? new Dictionary<string, object>(current, StringComparer.Ordinal)
            : [];
        foreach (var key in before.Keys.Union(after.Keys, StringComparer.Ordinal))
        {
            // The daemon refuses a file with two spellings of one key, so both calls replace each spelling.
            if (!after.TryGetValue(key, out var entry))
                ApprovalOverrideKeys.Remove(map, key);
            else if (entry != before.GetValueOrDefault(key))
                ApprovalOverrideKeys.Set(map, key, JsonSerializer.Deserialize<JsonElement>(entry));
        }

        return map.Count > 0
            ? new SectionFieldAction(edited.Path, SectionFieldActionKind.Set, map)
            : new SectionFieldAction(edited.Path, SectionFieldActionKind.Delete);

        static Dictionary<string, string> Entries(JsonNode? node) => node switch
        {
            JsonArray list => list.ToDictionary(static item => item!.GetValue<string>(), static _ => string.Empty, StringComparer.Ordinal),
            JsonObject pairs => pairs.ToDictionary(static pair => pair.Key, static pair => pair.Value!.ToJsonString(), StringComparer.Ordinal),
            _ => new Dictionary<string, string>(StringComparer.Ordinal)
        };
    }

    private static List<SectionFieldAction> BuildSetup(ChannelType type, ChannelPickerStepViewModel step, ChannelRules rules, DeploymentPosture posture)
    {
        // The picker (Step.IsAdapterEnabled) is the single source of truth for "is this adapter enabled?" —
        // the same source dynamic validation uses. The sub-VM's own *Enabled flag is a parallel copy.
        var fields = new List<SectionFieldAction>
        {
            new($"{SectionOf(type)}.Enabled", SectionFieldActionKind.Set, step.IsAdapterEnabled(type))
        };
        switch (type)
        {
            case ChannelType.Slack:
                var slack = step.GetAdapterViewModel<SlackStepViewModel>(type);
                AddConversations(slack.ChannelNamesInput, slack.RestrictToSpecificUsers, slack.AllowedUserIdsInput, slack.AllowDirectMessages);
                break;
            case ChannelType.Discord:
                var discord = step.GetAdapterViewModel<DiscordStepViewModel>(type);
                AddConversations(discord.ChannelIdsInput, discord.RestrictToSpecificUsers, discord.AllowedUserIdsInput, discord.AllowDirectMessages);
                break;
            case ChannelType.Mattermost:
                var mattermost = step.GetAdapterViewModel<MattermostStepViewModel>(type);
                SetStringOrDelete(fields, "Mattermost.ServerUrl", Normalize(mattermost.ServerUrl));
                SetStringOrDelete(fields, "Mattermost.CallbackUrl", Normalize(mattermost.CallbackUrl));
                AddConversations(mattermost.ChannelIdsInput, mattermost.RestrictToSpecificUsers, mattermost.AllowedUserIdsInput, mattermost.AllowDirectMessages);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(type), type, "The channel editor has no setup for this type.");
        }

        return fields;

        void AddConversations(string? channelsInput, bool restrictToUsers, string? usersInput, bool allowDirectMessages)
        {
            var section = SectionOf(type);
            var channelIds = ChannelCsv.ParseCsv(channelsInput, trimHash: true);
            var userIds = restrictToUsers ? ChannelCsv.ParseCsv(usersInput, trimHash: false) : [];

            fields.Add(new SectionFieldAction($"{section}.AllowDirectMessages", SectionFieldActionKind.Set, allowDirectMessages));
            SetArrayOrDelete(fields, $"{section}.AllowedChannelIds", [.. channelIds.Where(rules.IsInAllowedList).Select(rules.StoredEntry).Distinct(StringComparer.Ordinal)]);
            AddDefaultChannel(fields, section, channelIds, rules);
            SetArrayOrDelete(fields, $"{section}.AllowedUserIds", userIds);
            SetDictionaryOrDelete(fields, $"{section}.ChannelAudiences", BuildAudienceMap(channelIds, userIds, allowDirectMessages, rules, posture));
            SetBoolDictionaryOrDelete(fields, $"{section}.MentionRequiredInThreadByChannel", BuildMentionRequiredMap(rules));
        }
    }

    // The daemon admits the default channel beside AllowedChannelIds. The key stays while the editor lists
    // the channel: a move to AllowedChannelIds raises the audience of a sender that is not an allowed user.
    // The removal of the channel deletes both keys, because the daemon uses the name when there is no ID.
    private static void AddDefaultChannel(List<SectionFieldAction> fields, string section, IReadOnlyList<string> channelIds, ChannelRules rules)
    {
        if (rules.DefaultChannel is null || !channelIds.Contains(rules.DefaultChannel, StringComparer.Ordinal))
        {
            fields.Add(new SectionFieldAction($"{section}.DefaultChannelId", SectionFieldActionKind.Delete));
            fields.Add(new SectionFieldAction($"{section}.DefaultChannelName", SectionFieldActionKind.Delete));
        }
        else if (rules.DefaultChannel == rules.DefaultChannelName)
        {
            fields.Add(new SectionFieldAction($"{section}.DefaultChannelName", SectionFieldActionKind.Set, rules.DefaultChannelName));
        }
        else
        {
            fields.Add(new SectionFieldAction($"{section}.DefaultChannelId", SectionFieldActionKind.Set, rules.DefaultChannel));
            if (rules.DefaultChannelName is not null)
                fields.Add(new SectionFieldAction($"{section}.DefaultChannelName", SectionFieldActionKind.Delete));
        }
    }

    internal SectionContribution BuildResetContribution(ChannelType type)
    {
        var fields = new List<SectionFieldAction>();
        var secrets = new List<SectionSecretAction>();
        AddResetActions(fields, secrets, type);

        return new SectionContribution(fields, secrets);
    }

    private static SlackChannelDraft LoadSlack(
        NetclawPaths paths,
        Dictionary<string, object> config,
        Dictionary<string, object> secrets)
    {
        var hasBotToken = HasSecret(paths, secrets, "Slack.BotToken");
        var hasAppToken = HasSecret(paths, secrets, "Slack.AppToken");
        var sectionPresent = SectionPresent(config, "Slack");
        var allowDirectMessages = GetBool(config, "Slack.AllowDirectMessages", defaultValue: false);
        var (channels, rules) = ReadConversations(config, ChannelType.Slack, allowDirectMessages);
        return new SlackChannelDraft
        {
            IsKnown = sectionPresent || hasBotToken || hasAppToken,
            Enabled = sectionPresent && GetBool(config, "Slack.Enabled", defaultValue: false),
            HasPersistedBotToken = hasBotToken,
            HasPersistedAppToken = hasAppToken,
            ChannelIds = channels,
            AllowDirectMessages = allowDirectMessages,
            AllowedUserIds = GetStringArray(config, "Slack.AllowedUserIds"),
            Rules = rules
        };
    }

    private static DiscordChannelDraft LoadDiscord(
        NetclawPaths paths,
        Dictionary<string, object> config,
        Dictionary<string, object> secrets)
    {
        var hasBotToken = HasSecret(paths, secrets, "Discord.BotToken");
        var sectionPresent = SectionPresent(config, "Discord");
        var allowDirectMessages = GetBool(config, "Discord.AllowDirectMessages", defaultValue: false);
        var (channels, rules) = ReadConversations(config, ChannelType.Discord, allowDirectMessages);
        return new DiscordChannelDraft
        {
            IsKnown = sectionPresent || hasBotToken,
            Enabled = sectionPresent && GetBool(config, "Discord.Enabled", defaultValue: false),
            HasPersistedBotToken = hasBotToken,
            ChannelIds = channels,
            AllowDirectMessages = allowDirectMessages,
            AllowedUserIds = GetStringArray(config, "Discord.AllowedUserIds"),
            Rules = rules
        };
    }

    private static MattermostChannelDraft LoadMattermost(
        NetclawPaths paths,
        Dictionary<string, object> config,
        Dictionary<string, object> secrets)
    {
        var hasBotToken = HasSecret(paths, secrets, "Mattermost.BotToken");
        var sectionPresent = SectionPresent(config, "Mattermost");
        var allowDirectMessages = GetBool(config, "Mattermost.AllowDirectMessages", defaultValue: false);
        var (channels, rules) = ReadConversations(config, ChannelType.Mattermost, allowDirectMessages);
        return new MattermostChannelDraft
        {
            IsKnown = sectionPresent || hasBotToken,
            Enabled = sectionPresent && GetBool(config, "Mattermost.Enabled", defaultValue: false),
            HasPersistedBotToken = hasBotToken,
            ServerUrl = GetString(config, "Mattermost.ServerUrl"),
            CallbackUrl = GetString(config, "Mattermost.CallbackUrl"),
            ChannelIds = channels,
            AllowDirectMessages = allowDirectMessages,
            AllowedUserIds = GetStringArray(config, "Mattermost.AllowedUserIds"),
            Rules = rules
        };
    }

    private static void ApplySlack(SlackStepViewModel vm, SlackChannelDraft draft)
    {
        vm.SlackEnabled = draft.Enabled;
        vm.BotToken = null;
        vm.AppToken = null;
        // The setup screen fills its fields from these. Old text would become a part of the next token.
        vm.BotTokenDraft = null;
        vm.AppTokenDraft = null;
        vm.HasPersistedBotToken = draft.HasPersistedBotToken;
        vm.HasPersistedAppToken = draft.HasPersistedAppToken;
        vm.ChannelNamesInput = ChannelCsv.JoinOrNull(draft.ChannelIds);
        vm.AllowDirectMessages = draft.AllowDirectMessages;
        vm.RestrictToSpecificUsers = draft.AllowedUserIds.Count > 0;
        vm.AllowedUserIdsInput = ChannelCsv.JoinOrNull(draft.AllowedUserIds);
    }

    private static void ApplyDiscord(DiscordStepViewModel vm, DiscordChannelDraft draft)
    {
        vm.DiscordEnabled = draft.Enabled;
        vm.BotToken = null;
        vm.BotTokenDraft = null;
        vm.HasPersistedBotToken = draft.HasPersistedBotToken;
        vm.ChannelIdsInput = ChannelCsv.JoinOrNull(draft.ChannelIds);
        vm.AllowDirectMessages = draft.AllowDirectMessages;
        vm.RestrictToSpecificUsers = draft.AllowedUserIds.Count > 0;
        vm.AllowedUserIdsInput = ChannelCsv.JoinOrNull(draft.AllowedUserIds);
    }

    private static void ApplyMattermost(MattermostStepViewModel vm, MattermostChannelDraft draft)
    {
        vm.MattermostEnabled = draft.Enabled;
        vm.ServerUrl = draft.ServerUrl;
        vm.BotToken = null;
        vm.ServerUrlDraft = null;
        vm.BotTokenDraft = null;
        vm.CallbackUrlDraft = null;
        vm.HasPersistedBotToken = draft.HasPersistedBotToken;
        vm.ChannelIdsInput = ChannelCsv.JoinOrNull(draft.ChannelIds);
        vm.AllowDirectMessages = draft.AllowDirectMessages;
        vm.RestrictToSpecificUsers = draft.AllowedUserIds.Count > 0;
        vm.AllowedUserIdsInput = ChannelCsv.JoinOrNull(draft.AllowedUserIds);
        vm.CallbackUrl = draft.CallbackUrl;
    }

    private static void AddSecretPreserveOrSet(
        List<SectionSecretAction> secrets,
        string path,
        string? draftValue,
        bool hasPersistedSecret)
    {
        var normalized = Normalize(draftValue);
        if (!string.IsNullOrWhiteSpace(normalized))
            secrets.Add(new SectionSecretAction(path, SectionSecretActionKind.Set, new SensitiveString(normalized)));
        else if (hasPersistedSecret)
            secrets.Add(new SectionSecretAction(path, SectionSecretActionKind.Preserve));
    }

    private static void AddResetActions(
        List<SectionFieldAction> fields,
        List<SectionSecretAction> secrets,
        ChannelType type)
    {
        if (!ChannelSpecs.TryGetValue(type, out var spec))
            return;

        fields.Add(new SectionFieldAction(spec.ConfigSection, SectionFieldActionKind.Delete));
        foreach (var secretPath in spec.SecretPaths)
            secrets.Add(new SectionSecretAction(secretPath, SectionSecretActionKind.Delete));
    }

    private static void SetArrayOrDelete(List<SectionFieldAction> fields, string path, IReadOnlyList<string> values)
    {
        fields.Add(values.Count > 0
            ? new SectionFieldAction(path, SectionFieldActionKind.Set, values.ToArray())
            : new SectionFieldAction(path, SectionFieldActionKind.Delete));
    }

    private static void SetDictionaryOrDelete(List<SectionFieldAction> fields, string path, IReadOnlyDictionary<string, string> values)
    {
        fields.Add(values.Count > 0
            ? new SectionFieldAction(path, SectionFieldActionKind.Set, new Dictionary<string, string>(values, StringComparer.Ordinal))
            : new SectionFieldAction(path, SectionFieldActionKind.Delete));
    }

    private static void SetBoolDictionaryOrDelete(List<SectionFieldAction> fields, string path, IReadOnlyDictionary<string, bool> values)
    {
        fields.Add(values.Count > 0
            ? new SectionFieldAction(path, SectionFieldActionKind.Set, new Dictionary<string, bool>(values, StringComparer.Ordinal))
            : new SectionFieldAction(path, SectionFieldActionKind.Delete));
    }

    private static void SetStringOrDelete(List<SectionFieldAction> fields, string path, string? value)
    {
        var normalized = Normalize(value);
        fields.Add(!string.IsNullOrWhiteSpace(normalized)
            ? new SectionFieldAction(path, SectionFieldActionKind.Set, normalized)
            : new SectionFieldAction(path, SectionFieldActionKind.Delete));
    }

    private static bool SectionPresent(Dictionary<string, object> config, string sectionName)
    {
        if (!ConfigFileHelper.TryGetPathValue(config, sectionName, out var value) || value is null)
            return false;

        if (value is Dictionary<string, object>)
            return true;

        throw new InvalidOperationException($"Configuration section '{sectionName}' must be an object.");
    }

    private static Dictionary<string, string> BuildAudienceMap(
        IReadOnlyList<string> channelIds,
        IReadOnlyList<string> userIds,
        bool allowDirectMessages,
        ChannelRules rules,
        DeploymentPosture posture)
    {
        // A stored "DM" has no effect in the daemon, and the file cannot have it beside "dm".
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var channelId in channelIds)
            Add(channelId, rules.Audiences.GetValueOrDefault(channelId, ChannelAudienceDefaults.ForChannel(posture)));

        Add("dm", rules.Audiences.GetValueOrDefault(
            "dm",
            allowDirectMessages ? ChannelAudienceDefaults.ForDirectMessage(posture, userIds.Count) : null));

        return map;

        void Add(string conversationId, TrustAudience? audience)
        {
            if (audience is { } value)
                map.TryAdd(conversationId, value.ToWireValue());
        }
    }

    // Persist only the channels whose mention rule is true — false is the runtime default, so
    // an absent key means "no mention required". The removal of a channel removes its rule. A stored rule
    // without a row stays: it can be the one of a default channel whose ID is not known yet.
    private static Dictionary<string, bool> BuildMentionRequiredMap(ChannelRules rules)
        => rules.MentionRequired
            .Where(static rule => rule.Value)
            .ToDictionary(StringComparer.Ordinal);

    private static bool GetBool(Dictionary<string, object> config, string path, bool defaultValue)
    {
        if (!ConfigFileHelper.TryGetPathValue(config, path, out var value) || value is null)
            return defaultValue;

        return value is bool boolValue
            ? boolValue
            : throw new InvalidOperationException($"Configuration value '{path}' must be a boolean.");
    }

    private static string? GetString(Dictionary<string, object> config, string path)
    {
        if (!ConfigFileHelper.TryGetPathValue(config, path, out var value) || value is null)
            return null;

        return value is string stringValue
            ? stringValue
            : throw new InvalidOperationException($"Configuration value '{path}' must be a string.");
    }

    // The daemon admits AllowedChannelIds and one default channel. For Slack that is DefaultChannelId, or
    // the channel that DefaultChannelName names when there is no ID.
    private static (IReadOnlyList<string> Channels, ChannelRules Rules) ReadConversations(
        Dictionary<string, object> config,
        ChannelType type,
        bool allowDirectMessages)
    {
        var sectionName = SectionOf(type);

        // The rules of the direct messages have the key "dm", and no channel has this ID.
        var allowed = GetStringArray(config, $"{sectionName}.AllowedChannelIds").Where(static id => !ChannelRules.IsDirectMessages(id)).ToList();
        var defaultId = GetString(config, $"{sectionName}.DefaultChannelId");
        var defaultName = string.IsNullOrWhiteSpace(defaultId) && sectionName == "Slack" ? GetString(config, "Slack.DefaultChannelName") : null;

        // The daemon compares the exact text, so a value such as "#general" admits no channel. It looks for
        // DefaultChannelName in the channel names only, so the ID of a listed channel admits nothing more.
        var defaultChannel = string.IsNullOrWhiteSpace(defaultId) ? defaultName : defaultId;
        if (!ChannelCsv.ParseCsv(defaultChannel, trimHash: true).SequenceEqual([defaultChannel], StringComparer.Ordinal)
            || (defaultName is not null && ChannelsConfigViewModel.IsSlackChannelId(defaultName) && allowed.Contains(defaultName, StringComparer.Ordinal)))
        {
            defaultChannel = defaultName = null;
        }

        // The daemon ignores the letter case of a rule key, so "c111" and "C111" have one rule. Only the exact ID
        // admits a channel. A row for the other spelling would change the rule of that channel.
        var defaultIsId = defaultName is null && defaultChannel is not null && ChannelsConfigViewModel.IsChannelId(type, defaultChannel);
        var listed = ChannelCsv.ParseCsv(string.Join(',', allowed), trimHash: true);
        var channels = ChannelCsv.ParseCsv(string.Join(',', [.. allowed, defaultChannel]), trimHash: true);
        channels.RemoveAll(id => id != defaultChannel && (IsMisspelled(id, defaultIsId ? defaultChannel : null)
            || allowed.Exists(other => other != defaultChannel && ChannelsConfigViewModel.IsChannelId(type, other) && IsMisspelled(id, other))));
        var stored = GetChannelAudiences(config, $"{sectionName}.ChannelAudiences");
        var userEntries = GetStringArray(config, $"{sectionName}.AllowedUserIds");
        var rules = new ChannelRules
        {
            DefaultChannel = defaultChannel,
            DefaultChannelName = defaultName,
            ListedDefaultChannel = listed.Exists(id => id == defaultChannel || (defaultIsId && IsMisspelled(id, defaultChannel))) ? defaultChannel : null,
            DefaultChannelIsExtra = defaultName is not null || !allowed.Contains(defaultChannel, StringComparer.Ordinal),
            MentionRequired = GetChannelMentionRequired(config, $"{sectionName}.MentionRequiredInThreadByChannel"),
            AdmittedUsers = userEntries.Distinct(StringComparer.Ordinal).Count(static entry => ChannelCsv.ParseCsv(entry, trimHash: false).SequenceEqual([entry], StringComparer.Ordinal)),
            AdmitsNoUser = userEntries.Count == 0
                && ConfigFileHelper.TryGetPathValue(config, $"{sectionName}.AllowedUserIds", out var users) && users is object[] { Length: > 0 }
        };

        foreach (var entry in allowed)
        {
            foreach (var id in ChannelCsv.ParseCsv(entry, trimHash: true).Where(id => !allowed.Contains(id, StringComparer.Ordinal) && !rules.IsDefaultOnly(id)))
                rules.OtherEntries.TryAdd(id, entry);
        }

        foreach (var conversationId in allowDirectMessages ? [.. channels, "dm"] : channels)
            rules.Audiences[conversationId] = null;

        foreach (var (conversationId, audience) in stored)
        {
            // The daemon has no rule by name, so one for the default name is not in effect.
            if (conversationId == "dm" || (conversationId != defaultName && channels.Contains(conversationId, StringComparer.Ordinal)))
                rules.Audiences[conversationId] = audience;
            else
                rules.UnlistedAudiences[conversationId] = audience;
        }

        return (channels, rules);

        static bool IsMisspelled(string id, string? channelId) => id != channelId && id.Equals(channelId, StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> GetStringArray(Dictionary<string, object> config, string path)
    {
        if (!ConfigFileHelper.TryGetPathValue(config, path, out var value) || value is null)
            return [];

        if (value is object[] objectValues)
        {
            return [.. objectValues
                .Select(static item => item switch
                {
                    string stringValue => stringValue,
                    JsonElement { ValueKind: JsonValueKind.String } element => element.GetString()!,
                    _ => throw new InvalidOperationException("Channel list values must be strings.")
                })
                .Where(static item => !string.IsNullOrWhiteSpace(item))];
        }

        if (value is string[] stringValues)
            return [.. stringValues.Where(static item => !string.IsNullOrWhiteSpace(item))];

        throw new InvalidOperationException($"Configuration value '{path}' must be an array of strings.");
    }

    private static Dictionary<string, TrustAudience> GetChannelAudiences(Dictionary<string, object> config, string path)
    {
        if (!ConfigFileHelper.TryGetPathValue(config, path, out var value) || value is null)
            return [];

        if (value is not Dictionary<string, object> values)
            throw new InvalidOperationException($"Configuration value '{path}' must be an object.");

        var audiences = new Dictionary<string, TrustAudience>(StringComparer.Ordinal);
        foreach (var (channelId, rawAudience) in values)
        {
            var wire = rawAudience switch
            {
                string text => text,
                JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
                _ => throw new InvalidOperationException($"Channel audience '{path}.{channelId}' must be a string.")
            };

            if (!SecurityPolicyDefaults.TryParseAudience(wire, out var audience))
                throw new InvalidOperationException($"Channel audience '{path}.{channelId}' is not valid: {wire}.");

            audiences[channelId] = audience;
        }

        return audiences;
    }

    private static Dictionary<string, bool> GetChannelMentionRequired(Dictionary<string, object> config, string path)
    {
        if (!ConfigFileHelper.TryGetPathValue(config, path, out var value) || value is null)
            return [];

        if (value is not Dictionary<string, object> values)
            throw new InvalidOperationException($"Configuration value '{path}' must be an object.");

        var mentionRequired = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (channelId, rawRequired) in values)
        {
            mentionRequired[channelId] = rawRequired switch
            {
                bool required => required,
                JsonElement { ValueKind: JsonValueKind.True } => true,
                JsonElement { ValueKind: JsonValueKind.False } => false,
                _ => throw new InvalidOperationException($"Channel mention rule '{path}.{channelId}' must be a boolean.")
            };
        }

        return mentionRequired;
    }

    private static bool HasSecret(NetclawPaths paths, Dictionary<string, object> secrets, string path)
    {
        if (!ConfigFileHelper.TryGetPathValue(secrets, path, out var value))
            return false;

        return !string.IsNullOrWhiteSpace(ConfigFileHelper.DecryptIfEncrypted(paths, value?.ToString()));
    }

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Pluralize(int count, string singular, string plural)
        => count == 1 ? $"1 {singular}" : $"{count} {plural}";
}

internal abstract class ChannelProviderDraft
{
    public bool IsKnown { get; init; }
    public bool Enabled { get; init; }
    public IReadOnlyList<string> ChannelIds { get; init; } = [];
    public bool AllowDirectMessages { get; init; }
    public IReadOnlyList<string> AllowedUserIds { get; init; } = [];
    public ChannelRules Rules { get; init; } = new();
}

/// <summary>The access rules that the editor holds for the conversations of one channel type.</summary>
internal sealed class ChannelRules
{
    /// <summary>
    /// A null audience means that the file has none, so the daemon derives it from the allow lists. A save
    /// keeps it that way: a written copy does not follow a later change of the allowed users. A channel
    /// that is not in this map is new, and gets the default of the posture.
    /// </summary>
    public Dictionary<string, TrustAudience?> Audiences { get; } = new(StringComparer.Ordinal);

    /// <summary>Stored audiences that the editor has no row for, such as one for a single direct message.</summary>
    public Dictionary<string, TrustAudience> UnlistedAudiences { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, bool> MentionRequired { get; init; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The entry of <c>AllowedChannelIds</c> for each channel that the list has only in another form, such as
    /// "#C1" or "C1, C2". The daemon ignores such an entry. The default channel has access without the list, and
    /// an exact entry would raise its audience, so it is not in this map.
    /// </summary>
    public Dictionary<string, string> OtherEntries { get; } = new(StringComparer.Ordinal);

    public string StoredEntry(string channelId) => OtherEntries.GetValueOrDefault(channelId, channelId);

    /// <summary>True when the user list has only blank entries. The daemon then admits nobody.</summary>
    public bool AdmitsNoUser { get; init; }

    /// <summary>The number of users that the daemon admits by the stored list. It ignores an entry such as "U1,U2".</summary>
    public int AdmittedUsers { get; init; }

    /// <summary>Each channel ID that has a stored rule.</summary>
    public IEnumerable<string> StoredIds => UnlistedAudiences.Keys.Concat(MentionRequired.Keys);

    /// <summary>
    /// The next save writes the exact ID in place of the entry in another form. The entry can have more
    /// channels, and each of them then gets its own entry. False when the channel has no such entry.
    /// </summary>
    public bool UseExactEntry(string channelId)
    {
        if (!OtherEntries.TryGetValue(channelId, out var entry))
            return false;

        foreach (var id in OtherEntries.Where(pair => pair.Value == entry).Select(static pair => pair.Key).ToList())
            OtherEntries.Remove(id);
        return true;
    }

    /// <summary>The channel that <c>DefaultChannelId</c> or <c>DefaultChannelName</c> admits.</summary>
    public string? DefaultChannel { get; set; }

    /// <summary>The stored <c>DefaultChannelName</c>, when the daemon uses it.</summary>
    public string? DefaultChannelName { get; init; }

    /// <summary>
    /// False when <c>AllowedChannelIds</c> also has the ID of the default channel. A name in that list admits
    /// nothing.
    /// </summary>
    public bool DefaultChannelIsExtra { get; init; }

    /// <summary>
    /// The default channel, when <c>AllowedChannelIds</c> has it too, as a name, as "#C1", or as "c1". The daemon ignores
    /// such an entry, but a later lookup would change the name to the ID. Thus the entry leaves the list together
    /// with the default channel.
    /// </summary>
    public string? ListedDefaultChannel { get; init; }

    public bool IsInAllowedList(string channelId) => !IsDefaultOnly(channelId) || channelId == ListedDefaultChannel;

    public bool IsDefaultOnly(string channelId) => DefaultChannelIsExtra && channelId == DefaultChannel;

    /// <summary>
    /// True when <c>DefaultChannelId</c> has a channel name. The daemon admits no channel for it, so the
    /// editor must not replace it with the ID.
    /// </summary>
    public bool IsNameStoredAsDefaultId(string name) => DefaultChannelName is null && IsDefaultOnly(name);

    /// <summary>True for the key that has the rules of the direct messages.</summary>
    public static bool IsDirectMessages(string key) => key.Equals("dm", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Forgets the rules of a channel that the operator removed. An entry such as "C1, C2" would keep C1 in the file,
    /// also when C1 has an entry of its own, so the other channels get their own entries.
    /// </summary>
    public void Remove(string channelId)
    {
        foreach (var id in OtherEntries.Where(pair => ChannelCsv.ParseCsv(pair.Value, trimHash: true).Contains(channelId, StringComparer.OrdinalIgnoreCase))
                     .Select(static pair => pair.Key).ToList())
        {
            OtherEntries.Remove(id);
        }

        Forget(channelId);
    }

    /// <summary>Forgets the rules of one text of the list. An entry that also has other channels stays as it is.</summary>
    public void Forget(string channelId)
    {
        if (IsDirectMessages(channelId))
            return;

        Audiences.Remove(channelId);
        MentionRequired.Remove(channelId);
        UseExactEntry(channelId);
    }

    /// <summary>
    /// Moves the rules of each channel name to the channel ID that it resolved to. The file must have them
    /// on the ID. A channel that the list already has keeps its own rules. A stored rule of the ID, for which the
    /// editor has no row, must not give more than the row of the name showed.
    /// </summary>
    public void Rename(IReadOnlyDictionary<string, string> idsByName, Func<string, TrustAudience> shownAudience)
    {
        foreach (var (name, id) in idsByName)
        {
            var shown = shownAudience(name);
            var isListed = Audiences.ContainsKey(id);
            var isKnown = Audiences.TryGetValue(name, out var audience);
            var hasMentionRule = MentionRequired.TryGetValue(name, out var mentionRequired);
            Forget(name);

            // An entry such as "general, C2" gets the ID too. The removal of the channel C1 then also finds this entry.
            foreach (var (other, entry) in OtherEntries.ToList())
            {
                var texts = ChannelCsv.ParseCsv(entry, trimHash: true);
                if (texts.Contains(name, StringComparer.Ordinal))
                    OtherEntries[other] = string.Join(", ", texts.Select(text => text == name ? id : text));
            }

            // The daemon ignores an entry such as "#C1". C1 has access as the default channel, with its own rules, and
            // an exact entry would raise its audience.
            var isDefault = name == DefaultChannel;
            if (isDefault && OtherEntries.Remove(id))
            {
                DefaultChannel = id;
                continue;
            }

            // AllowedChannelIds already has a listed ID, so the default channel admits nothing more.
            if (isDefault)
                DefaultChannel = isListed ? null : id;
            if (isListed)
            {
                UseExactEntry(id);
                continue;
            }

            // The daemon already applies the stored rules of the ID to its default channel, and it has no
            // rule by name. For another channel, the rules that the editor showed for the name win.
            var stored = UnlistedAudiences.Remove(id, out var storedAudience) ? storedAudience : (TrustAudience?)null;
            if (isDefault && DefaultChannelIsExtra)
            {
                Audiences[id] = stored;
                continue;
            }

            if (isKnown || stored is not null)
                Audiences[id] = audience ?? (stored > shown ? shown : stored);
            if (hasMentionRule)
                MentionRequired[id] = mentionRequired;
        }
    }
}

internal sealed class SlackChannelDraft : ChannelProviderDraft
{
    public bool HasPersistedBotToken { get; init; }
    public bool HasPersistedAppToken { get; init; }
}

internal sealed class DiscordChannelDraft : ChannelProviderDraft
{
    public bool HasPersistedBotToken { get; init; }
}

internal sealed class MattermostChannelDraft : ChannelProviderDraft
{
    public string? ServerUrl { get; init; }
    public bool HasPersistedBotToken { get; init; }
    public string? CallbackUrl { get; init; }
}

/// <summary>
/// Shared parsing for the comma-separated channel/user lists in the Channels editor. One copy
/// feeds the display/read path and one feeds the persistence-mapper write path — keeping them
/// here guarantees a channel list is canonicalized identically in both directions.
/// </summary>
internal static class ChannelCsv
{
    internal static List<string> ParseCsv(string? input, bool trimHash)
    {
        if (string.IsNullOrWhiteSpace(input))
            return [];

        return [.. input.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => trimHash ? value.Trim().TrimStart('#') : value.Trim())
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)];
    }

    internal static string? JoinOrNull(IReadOnlyList<string> values)
        => values.Count == 0 ? null : string.Join(", ", values);
}

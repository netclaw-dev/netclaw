// -----------------------------------------------------------------------
// <copyright file="ModelManagerViewModel.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using System.Diagnostics;
using Netclaw.Cli.Config;
using Netclaw.Configuration;
using Netclaw.Providers;
using R3;
using Termina.Input;
using Termina.Reactive;

namespace Netclaw.Cli.Tui;

/// <summary>
/// States for the model manager TUI.
/// </summary>
public enum ModelManagerState
{
    RoleOverview,
    SelectProvider,
    DiscoverModels,
    ConfirmAssignment,
    Loading,
    Properties
}

/// <summary>
/// The properties panel of one model definition: the output limit and the thinking level. The
/// offered levels come from the provider dialect and the probed model capability.
/// </summary>
/// <param name="DialectProblem">Why no level can be set, or null when the dialect resolves.</param>
/// <param name="ProbeNote">Why the capability is unknown, or null when the probe listed the model.</param>
public sealed record ModelPropertiesState(
    string Role,
    string DefinitionName,
    ModelReference Model,
    IReadOnlyList<string> AlsoUsedBy,
    ProviderEntry Entry,
    IProviderDescriptor Descriptor,
    OfferedThinkingLevels Offered,
    ThinkingSupport Capability,
    int? ModelMaxOutputTokens,
    string? DialectProblem,
    string? ProbeNote);

/// <summary>
/// Reactive ViewModel for the <c>netclaw model</c> interactive TUI.
/// Manages viewing model role assignments, discovering models, and assigning them.
/// </summary>
public sealed class ModelManagerViewModel : ReactiveViewModel
{
    private const int MaxDisplayedModels = 30;

    private readonly NetclawPaths _paths;
    private readonly IProviderProbe _probe;
    private readonly ProviderDescriptorRegistry? _registry;
    private CancellationTokenSource? _probeCts;
    private CancellationTokenSource? _propertiesCts;

    internal Action<string>? RouteRequested { get; set; }

    /// <summary>
    /// True when this manager is hosted inside <c>netclaw config</c> (reached from the dashboard).
    /// Set by the embedded host registration; left false for the standalone <c>netclaw model</c>
    /// host. Controls whether backing out past the root navigates to the dashboard or exits the app.
    /// </summary>
    internal bool IsEmbeddedInConfig { get; set; }

    public ReactiveProperty<ModelManagerState> CurrentState { get; } = new(ModelManagerState.Loading);
    public ReactiveProperty<string> StatusMessage { get; } = new("");
    public ReactiveProperty<bool> IsProbing { get; } = new(false);
    public ReactiveProperty<ProviderProbeResult?> ProbeResult { get; } = new(null);
    public ReactiveProperty<int> ProbeElapsedSeconds { get; } = new(0);

    /// <summary>
    /// Version counter for state changes that require DynamicLayoutNode invalidation.
    /// </summary>
    internal ReactiveProperty<int> StateVersion { get; } = new(0);

    // ── Loaded state ──
    public ModelSelection? Models { get; private set; }
    public List<(string Name, string DisplayName, ProviderEntry Entry)> Providers { get; } = [];

    // ── Assignment flow ──
    public string? SelectedRole { get; set; }
    public string? SelectedProvider { get; set; }
    public string? SelectedModelId { get; set; }
    public List<DiscoveredModel> DiscoveredModels { get; } = [];
    public bool ManualModelEntry { get; set; }

    /// <summary>
    /// Completes when the provider probe finishes. Used for testing.
    /// </summary>
    internal Task? ProbeCompletion { get; private set; }

    // ── Properties panel ──
    /// <summary>The loaded panel, or null while its probe runs.</summary>
    public ModelPropertiesState? Properties { get; private set; }

    public ModelManagerViewModel(NetclawPaths paths, IProviderProbe probe,
        ProviderDescriptorRegistry? registry = null, EmbeddedConfigHostMarker? embeddedHost = null)
    {
        _paths = paths;
        _probe = probe;
        _registry = registry;
        IsEmbeddedInConfig = embeddedHost is not null;
    }

    public override void OnActivated()
    {
        base.OnActivated();
        Refresh();
        CurrentState.Value = ModelManagerState.RoleOverview;
        NotifyStateChanged();

        Input.OfType<IInputEvent, KeyPressed>()
            .Subscribe(HandleGlobalKey)
            .DisposeWith(Subscriptions);
    }

    public void Refresh()
    {
        if (!Model.ModelCommand.TryLoadModelSelection(_paths, out var models, out _))
        {
            Models = null;
            StatusMessage.Value = Model.ModelCommand.InvalidConfigurationMessage;
        }
        else
        {
            Models = models;
        }
        Providers.Clear();
        var loaded = Provider.ProviderCommand.LoadProviders(_paths);
        foreach (var (name, entry) in loaded.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            var displayName = _registry is not null && _registry.TryGet(entry.Type, out var descriptor)
                ? descriptor.DisplayName
                : entry.Type;
            Providers.Add((name, displayName, entry));
        }
    }

    /// <summary>
    /// Start assigning a model to the given role.
    /// </summary>
    public void StartAssignment(string role)
    {
        SelectedRole = role;
        SelectedProvider = null;
        SelectedModelId = null;
        ManualModelEntry = false;
        DiscoveredModels.Clear();

        if (Providers.Count == 0)
        {
            StatusMessage.Value = "No providers configured. Run `netclaw provider add` first.";
            RequestRedraw();
            return;
        }

        if (Providers.Count == 1)
        {
            // Auto-select the only provider
            SelectProvider(Providers[0].Name);
            return;
        }

        CurrentState.Value = ModelManagerState.SelectProvider;
        NotifyStateChanged();
    }

    /// <summary>
    /// Select a provider and start model discovery.
    /// </summary>
    public void SelectProvider(string providerName)
    {
        SelectedProvider = providerName;
        CurrentState.Value = ModelManagerState.DiscoverModels;
        StartProbe();
    }

    /// <summary>
    /// Select a discovered model and move to confirmation.
    /// </summary>
    public void SelectModel(string modelId)
    {
        SelectedModelId = modelId;
        CurrentState.Value = ModelManagerState.ConfirmAssignment;
        NotifyStateChanged();
    }

    /// <summary>
    /// Write the model assignment to config.
    /// </summary>
    public void ConfirmAssignment()
    {
        if (SelectedRole is null || SelectedProvider is null || SelectedModelId is null)
            return;

        var roleKey = SelectedRole switch
        {
            "Main" => "Main",
            "Fallback" => "Fallback",
            "Compaction" => "Compaction",
            _ => SelectedRole
        };

        var discoveredModel = ManualModelEntry
            ? null
            : DiscoveredModels.FirstOrDefault(model =>
                string.Equals(model.ModelId.Value, SelectedModelId, StringComparison.OrdinalIgnoreCase));
        var provenance = discoveredModel is null
            ? ModelDiscoverySource.Manual
            : string.IsNullOrWhiteSpace(ProbeResult.Value?.ErrorMessage)
                ? ModelDiscoverySource.Live
                : ModelDiscoverySource.Defaults;

        var (config, _) = ConfigFileHelper.LoadConfigFiles(_paths);
        var modelsSection = ConfigFileHelper.GetOrCreateSection(config, "Models");

        // The picker has no inputs for capability overrides.
        // It preserves existing overrides and leaves new definitions empty (#1756).
        try
        {
            ModelEntryWriter.WriteRole(
                modelsSection,
                roleKey,
                SelectedProvider,
                SelectedModelId,
                provenance,
                ValueOverride<int>.Unset,
                ValueOverride<ModelModality>.Unset,
                ValueOverride<ModelModality>.Unset);
            ConfigFileHelper.WriteConfigFile(_paths.NetclawConfigPath, config);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            // Uncaught, it ends the screen without the reason. ClearRole has the same guard.
            StatusMessage.Value = $"Cannot set {SelectedRole}: {ex.Message}";
            RequestRedraw();
            return;
        }

        Refresh();
        StatusMessage.Value = $"Set {SelectedRole} to {SelectedProvider}/{SelectedModelId}. {ConfigFileHelper.DaemonAppliesChange}";
        ClearAssignmentState();
        CurrentState.Value = ModelManagerState.RoleOverview;
        NotifyStateChanged();
    }

    /// <summary>
    /// Clear an optional role (Fallback or Compaction).
    /// </summary>
    public void ClearRole(string role)
    {
        if (role is "Main")
        {
            StatusMessage.Value = "Cannot clear the main model role.";
            RequestRedraw();
            return;
        }

        var roleKey = role switch
        {
            "Fallback" => "Fallback",
            "Compaction" => "Compaction",
            _ => role
        };

        var (config, _) = ConfigFileHelper.LoadConfigFiles(_paths);
        var modelsSection = ConfigFileHelper.GetSectionOrNull(config, "Models");

        bool removed;
        try
        {
            removed = modelsSection is not null && ModelEntryWriter.ClearRole(modelsSection, roleKey);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // A mixed or legacy Models shape throws here. Uncaught, it kills the render loop
            // and the user sees the TUI die instead of the reason. Same guard `netclaw model
            // clear` applies.
            StatusMessage.Value = $"Cannot clear {role}: {ex.Message}";
            RequestRedraw();
            return;
        }

        if (removed)
        {
            try
            {
                ConfigFileHelper.WriteConfigFile(_paths.NetclawConfigPath, config);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Nothing was saved, so the role stays set on disk. Report it as a save
                // failure, not a malformed-config failure: the in-memory mutation is
                // discarded when the next load re-reads the file. Same filter the config
                // editor view models use for saves.
                StatusMessage.Value = $"Could not save config: {ex.Message}";
                RequestRedraw();
                return;
            }

            Refresh();
            StatusMessage.Value = $"Cleared {role} role. {ConfigFileHelper.DaemonAppliesChange}";
            NotifyStateChanged();
            return;
        }

        // Say so. A silent return looks exactly like a dead keybinding.
        StatusMessage.Value = modelsSection is null
            ? $"No models are configured, so {role} is not set."
            : $"{role} role is not set.";
        RequestRedraw();
    }

    /// <summary>
    /// Opens the properties panel of the definition that <paramref name="role"/> selects. The panel
    /// probes the provider first, because the offered levels depend on the model capability.
    /// </summary>
    public void OpenProperties(string role)
    {
        var model = role switch
        {
            "Main" => Models?.Main,
            "Fallback" => Models?.Fallback,
            "Compaction" => Models?.Compaction,
            _ => null,
        };
        var roleDefinitions = ReadRoleDefinitions();
        if (model is null || !roleDefinitions.TryGetValue(role, out var definitionName))
        {
            StatusMessage.Value = model is null
                ? $"{role} role is not set."
                : "Model properties need named model definitions. Run `netclaw doctor --fix` to migrate the Models section.";
            RequestRedraw();
            return;
        }

        var provider = Providers.FirstOrDefault(p => string.Equals(p.Name, model.Provider, StringComparison.OrdinalIgnoreCase));
        if (provider.Entry is null || _registry is null || !_registry.TryGet(provider.Entry.Type, out var descriptor))
        {
            StatusMessage.Value = $"Provider '{model.Provider}' of the {role} role is not configured or has an unknown type.";
            RequestRedraw();
            return;
        }

        var alsoUsedBy = roleDefinitions
            .Where(pair => pair.Key != role && string.Equals(pair.Value, definitionName, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Key)
            .ToList();

        CancelProperties();
        Properties = null;
        StatusMessage.Value = "";
        CurrentState.Value = ModelManagerState.Properties;
        NotifyStateChanged();
        _propertiesCts = new CancellationTokenSource();
        _ = LoadPropertiesAsync(
            role, definitionName, model, alsoUsedBy, provider.Name, provider.Entry, descriptor, _propertiesCts.Token);
    }

    private async Task LoadPropertiesAsync(
        string role,
        string definitionName,
        ModelReference model,
        IReadOnlyList<string> alsoUsedBy,
        string providerName,
        ProviderEntry entry,
        IProviderDescriptor descriptor,
        CancellationToken ct)
    {
        ProviderProbeResult result;
        try
        {
            result = await _probe.ProbeAsync(entry, ct).WaitAsync(ProbeTimeouts.InteractiveWallClock, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is TimeoutException or HttpRequestException or InvalidOperationException)
        {
            result = new ProviderProbeResult(false, ex.Message, []);
        }

        var discovered = result.Success
            ? result.Models.FirstOrDefault(m => string.Equals(m.ModelId.Value, model.ModelId, StringComparison.OrdinalIgnoreCase))
            : null;
        var probeNote = discovered is not null
            ? null
            : result.Success
                ? $"Provider '{providerName}' did not list '{model.ModelId}'; the thinking capability is unknown."
                : $"The probe of '{providerName}' failed ({result.ErrorMessage}); the thinking capability is unknown.";
        var capability = discovered?.Thinking ?? ThinkingSupport.Unknown;

        string? dialectProblem = null;
        var dialect = ThinkingDialect.Unresolved;
        try
        {
            dialect = descriptor.ResolveThinkingDialect(entry);
        }
        catch (InvalidOperationException ex)
        {
            dialectProblem = $"Providers:{providerName}:{ex.Message}";
        }

        if (dialectProblem is null && dialect == ThinkingDialect.Unresolved)
        {
            dialectProblem = $"No thinking dialect is set. Set Providers:{providerName}:VendorOptions:{ThinkingDialectMap.VendorOptionKey} "
                             + $"to {ThinkingDialectMap.ConfigurableDialectList}. Only the output limit is editable.";
        }

        Properties = new ModelPropertiesState(
            role, definitionName, model, alsoUsedBy, entry, descriptor,
            ThinkingDialectMap.OfferedLevels(dialect, capability), capability, discovered?.MaxOutputTokens,
            dialectProblem, probeNote);
        NotifyStateChanged();
    }

    /// <summary>
    /// Validates and saves the panel. <paramref name="limitText"/> blank means the default limit.
    /// <paramref name="level"/> null leaves the level unchanged; <c>"default"</c> removes it.
    /// </summary>
    public void SaveProperties(string limitText, string? level)
    {
        if (Properties is not { } panel)
            return;

        ValueOverride<int> limit;
        if (string.IsNullOrWhiteSpace(limitText))
            limit = ValueOverride<int>.Clear;
        else if (int.TryParse(limitText.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            limit = ValueOverride<int>.Set(parsed);
        else
        {
            NotSaved("Max output tokens must be a positive integer, or blank for the default.");
            return;
        }

        var thinking = ValueOverride<ThinkingLevel>.Unset;
        if (level == ModelPropertiesLevels.Default)
            thinking = ValueOverride<ThinkingLevel>.Clear;
        else if (level is not null)
        {
            var value = Enum.Parse<ThinkingLevel>(level, ignoreCase: true);
            if (panel.Offered.Unavailable.TryGetValue(value, out var reason))
            {
                NotSaved(reason);
                return;
            }

            thinking = ValueOverride<ThinkingLevel>.Set(value);
        }

        var (config, _) = ConfigFileHelper.LoadConfigFiles(_paths);
        var modelsSection = ConfigFileHelper.GetOrCreateSection(config, "Models");
        try
        {
            ModelEntryWriter.WriteSettings(modelsSection, panel.DefinitionName, limit, thinking);
            var keyPath = $"Models:Definitions:{panel.DefinitionName}";
            var written = ModelEntryWriter.ReadDefinition(modelsSection, panel.DefinitionName);
            // The probed capability applies only to the field that the operator changed.
            var error = ModelSettingsValidator.Check(keyPath, panel.Model.Provider, panel.Entry, panel.Descriptor, written)
                ?? (written.MaxOutputTokens != panel.Model.MaxOutputTokens
                    ? ModelSettingsValidator.CheckModelMax(keyPath, written, panel.ModelMaxOutputTokens)
                    : null)
                ?? (written.Thinking != panel.Model.Thinking
                    ? ModelSettingsValidator.CheckOfferedLevel(panel.Model.Provider, panel.Entry, panel.Descriptor, written, panel.Capability)
                    : null);
            if (error is not null)
            {
                NotSaved(error);
                return;
            }

            ConfigFileHelper.WriteConfigFile(_paths.NetclawConfigPath, config);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            NotSaved(ex.Message);
            return;
        }

        Refresh();
        Properties = null;
        StatusMessage.Value = $"Saved model properties of {panel.DefinitionName}. {ConfigFileHelper.DaemonAppliesChange}";
        CurrentState.Value = ModelManagerState.RoleOverview;
        NotifyStateChanged();
    }

    private void NotSaved(string reason)
    {
        StatusMessage.Value = $"Not saved: {reason}";
        RequestRedraw();
    }

    private Dictionary<string, string> ReadRoleDefinitions()
    {
        var (config, _) = ConfigFileHelper.LoadConfigFiles(_paths);
        var roles = ConfigFileHelper.GetSectionOrNull(config, "Models") is { } models
            ? ConfigFileHelper.GetSectionOrNull(models, "Roles")
            : null;
        return roles is null
            ? []
            : roles
                .Where(pair => pair.Value is string or JsonElement { ValueKind: JsonValueKind.String })
                .ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value is JsonElement element ? element.GetString()! : (string)pair.Value,
                    StringComparer.OrdinalIgnoreCase);
    }

    private void CancelProperties()
    {
        if (_propertiesCts is null)
            return;
        _propertiesCts.Cancel();
        _propertiesCts.Dispose();
        _propertiesCts = null;
    }

    /// <summary>
    /// Start model discovery for a specific provider without assigning.
    /// </summary>
    public void StartDiscovery(string providerName)
    {
        SelectedProvider = providerName;
        SelectedRole = null;
        CurrentState.Value = ModelManagerState.DiscoverModels;
        StartProbe();
    }

    public void GoBack()
    {
        switch (CurrentState.Value)
        {
            case ModelManagerState.SelectProvider:
            case ModelManagerState.ConfirmAssignment:
                ClearAssignmentState();
                CurrentState.Value = ModelManagerState.RoleOverview;
                NotifyStateChanged();
                break;
            case ModelManagerState.Properties:
                CancelProperties();
                Properties = null;
                CurrentState.Value = ModelManagerState.RoleOverview;
                NotifyStateChanged();
                break;
            case ModelManagerState.DiscoverModels:
                CancelProbe();
                if (Providers.Count > 1 && SelectedRole is not null)
                {
                    CurrentState.Value = ModelManagerState.SelectProvider;
                    NotifyStateChanged();
                }
                else
                {
                    ClearAssignmentState();
                    CurrentState.Value = ModelManagerState.RoleOverview;
                    NotifyStateChanged();
            }
                break;
            default:
                if (IsEmbeddedInConfig)
                {
                    // Embedded in `netclaw config`: return to the dashboard. We must NOT Shutdown
                    // here — Shutdown cancels the run loop's token before the queued navigation is
                    // processed, dropping the nav and quitting the entire config app.
                    RouteRequested?.Invoke("/config");
                    Navigate?.Invoke("/config");
                }
                // Standalone `netclaw model`: backing out past the root is a no-op.
                // Escape is a cancel key, not a quit key; Ctrl+Q quits.

                break;
        }
    }

    public void RequestQuit()
    {
        Shutdown();
    }

    // ── Probe ──

    internal void StartProbe()
    {
        CancelProbe();
        ManualModelEntry = false;
        SelectedModelId = null;
        IsProbing.Value = true;
        ProbeResult.Value = null;
        ProbeElapsedSeconds.Value = 0;
        DiscoveredModels.Clear();
        NotifyStateChanged();
        ProbeCompletion = ProbeProviderAsync();
    }

    internal void CancelProbe()
    {
        if (_probeCts is not null)
        {
            _probeCts.Cancel();
            _probeCts.Dispose();
            _probeCts = null;
        }
    }

    internal async Task ProbeProviderAsync()
    {
        var providerName = SelectedProvider;
        if (providerName is null)
            return;

        var provider = Providers.FirstOrDefault(p =>
            string.Equals(p.Name, providerName, StringComparison.OrdinalIgnoreCase));
        if (provider.Entry is null)
            return;

        _probeCts = new CancellationTokenSource();
        var ct = _probeCts.Token;
        var providerType = provider.Entry.Type;
        var probeId = IdGen.ShortId();
        var stopwatch = Stopwatch.StartNew();
        Exception? probeException = null;

        ProbeDiagnosticsLog.Write(
            _paths,
            "model-manager",
            providerType,
            provider.Entry.Endpoint,
            probeId,
            "start");

        _ = RunProbeTimerAsync(ct);

        var result = new ProviderProbeResult(false, "Validation failed before probe completed.", []);
        try
        {
            // Whole-probe wall-clock (covers pre-request work like OAuth token exchange);
            // ProbeTimeouts.InteractiveWallClock stays above the descriptor's per-request
            // deadline so it never truncates a legitimately slow self-hosted probe (#1292).
            result = await _probe.ProbeAsync(provider.Entry, ct)
                .WaitAsync(ProbeTimeouts.InteractiveWallClock, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result = new ProviderProbeResult(false, "Validation cancelled.", []);
        }
        catch (TimeoutException)
        {
            result = new ProviderProbeResult(false,
                $"Validation timed out after {(int)ProbeTimeouts.InteractiveWallClock.TotalSeconds} seconds. Check network connectivity and try again.", []);
        }
        catch (Exception ex)
        {
            probeException = ex;
            result = new ProviderProbeResult(false, $"Validation failed: {ex.Message}", []);
        }
        finally
        {
            CancelProbe();

            ProbeDiagnosticsLog.Write(
                _paths,
                "model-manager",
                providerType,
                provider.Entry.Endpoint,
                probeId,
                result.Success ? "success" : "failure",
                result.ErrorMessage,
                stopwatch.Elapsed,
                probeException);
        }

        if (result.Success)
            DiscoveredModels.AddRange(result.Models.Take(MaxDisplayedModels));

        IsProbing.Value = false;
        ProbeResult.Value = result;
        NotifyStateChanged();
    }

    private async Task RunProbeTimerAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(1000, ct); }
            catch (OperationCanceledException) { return; }

            ProbeElapsedSeconds.Value++;
            RequestRedraw();
        }
    }

    // ── Helpers ──

    private void ClearAssignmentState()
    {
        CancelProbe();
        SelectedRole = null;
        SelectedProvider = null;
        SelectedModelId = null;
        ManualModelEntry = false;
        DiscoveredModels.Clear();
        ProbeResult.Value = null;
        ProbeElapsedSeconds.Value = 0;
    }

    private void NotifyStateChanged()
    {
        StateVersion.Value++;
        RequestRedraw();
    }

    private void HandleGlobalKey(KeyPressed key)
    {
        if (key.KeyInfo.Key == ConsoleKey.Q &&
            key.KeyInfo.Modifiers.HasFlag(ConsoleModifiers.Control))
        {
            Shutdown();
        }
    }

    public override void Dispose()
    {
        CancelProbe();
        CancelProperties();
        CurrentState.Dispose();
        StatusMessage.Dispose();
        IsProbing.Dispose();
        ProbeResult.Dispose();
        ProbeElapsedSeconds.Dispose();
        StateVersion.Dispose();
        base.Dispose();
    }
}

/// <summary>The rows of the level picker of the properties panel.</summary>
public static class ModelPropertiesLevels
{
    public const string Default = "default";

    public static IReadOnlyList<string> Rows { get; } =
        [Default, .. Enum.GetValues<ThinkingLevel>().Select(ThinkingDialectMap.Format)];
}

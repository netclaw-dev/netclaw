// -----------------------------------------------------------------------
// <copyright file="ModelEntryWriter.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using Netclaw.Cli.Json;
using Netclaw.Configuration;

namespace Netclaw.Cli.Config;

/// <summary>
/// The single place a model role assignment is assembled for persistence to the
/// "Models" section of netclaw.json. The CLI (<c>netclaw model set</c>), the init
/// wizard, and the TUI model manager all route through here so their on-disk shape
/// cannot drift apart — each used to hand-roll its own dictionary, which is how the
/// same modality bug landed in three places (#1290).
/// </summary>
internal static class ModelEntryWriter
{
    private static readonly string[] LegacyRoles = ["Main", "Fallback", "Compaction"];

    private static readonly string[] LegacyEnvironmentPrefixes =
    [
        "NETCLAW_Models__Main__",
        "NETCLAW_Models__Fallback__",
        "NETCLAW_Models__Compaction__",
    ];

    internal static string? FindLegacyEnvironmentOverride()
        => Environment.GetEnvironmentVariables().Keys
            .OfType<string>()
            .FirstOrDefault(key => LegacyEnvironmentPrefixes.Any(prefix =>
                key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));

    internal static bool IsLegacy(Dictionary<string, object> modelsSection)
        => !modelsSection.ContainsKey("Definitions")
           && !modelsSection.ContainsKey("Roles")
           && LegacyRoles.Any(modelsSection.ContainsKey);

    internal static bool MigrateLegacy(Dictionary<string, object> modelsSection)
    {
        if (!IsLegacy(modelsSection))
            return false;

        ThrowIfLegacyEnvironmentOverride();
        EnsureNamedShape(modelsSection);
        return true;
    }

    internal static void ThrowIfLegacyEnvironmentOverride()
    {
        var legacyEnvironmentOverride = FindLegacyEnvironmentOverride();
        if (legacyEnvironmentOverride is null)
            return;

        throw new ModelConfigurationException(
            $"Cannot migrate Models while legacy environment override '{legacyEnvironmentOverride}' is set. " +
            "Move model overrides to NETCLAW_Models__Definitions__<name>__* and " +
            "NETCLAW_Models__Roles__* first.");
    }

    internal static bool ClearRole(Dictionary<string, object> modelsSection, string roleKey)
    {
        var (_, roles) = EnsureNamedShape(modelsSection);
        return roles.Remove(roleKey);
    }

    /// <summary>
    /// Write a role's model entry into <paramref name="modelsSection"/> without data loss.
    /// <c>ContextWindow</c> and the modalities are operator-owned overrides.
    /// Provider discovery must not create or change these overrides.
    /// An explicit
    /// <see cref="ValueOverride{T}.Set"/> replaces it and <see cref="ValueOverride{T}.Clear"/>
    /// removes it. Runtime capability detection resolves an absent override.
    /// A model switch does not copy overrides from the old model.
    /// </summary>
    /// <param name="contextWindow">
    /// Operator intent for the context window (set / clear / unset). <c>--context-window</c> sets
    /// it (wins over everything), <c>--clear-context-window</c> removes the clamp so detection
    /// resolves it, and the picker — which has no such input — passes <see cref="ValueOverride{T}.Unset"/>.
    /// </param>
    /// <param name="inputModalities">Operator intent for input modalities (set / clear / unset).</param>
    /// <param name="outputModalities">Operator intent for output modalities (set / clear / unset).</param>
    /// <returns>The name of the definition that the role selects.</returns>
    internal static string WriteRole(
        Dictionary<string, object> modelsSection,
        string roleKey,
        string provider,
        string? modelId,
        ModelDiscoverySource? provenance,
        ValueOverride<int> contextWindow,
        ValueOverride<ModelModality> inputModalities,
        ValueOverride<ModelModality> outputModalities)
    {
        var (definitions, roles) = EnsureNamedShape(modelsSection, roleKey);
        // Two definitions can name one model with other settings (sonnet-low, sonnet-high). A re-set of
        // the model that the role already uses keeps the role's own definition.
        var definitionName = CurrentDefinition(definitions, roles, roleKey, provider, modelId)
                             ?? FindDefinition(definitions, provider, modelId)
                             ?? CreateDefinitionName(definitions, provider, modelId);
        var existing = ReadSameModelEntry(definitions, definitionName, provider, modelId);

        // Provenance records how the model ID was resolved, not how the entry was last edited. A
        // same-model re-set that did not itself freshly resolve the ID — no probe (the caller
        // passes Manual) or a probe that failed (Defaults) — must not downgrade a previously
        // discovered origin. Only a fresh successful discovery (Live) re-stamps it (#1610).
        if (existing?.Provenance is { } priorProvenance && provenance != ModelDiscoverySource.Live)
            provenance = priorProvenance;

        // Explicit operator input wins. Otherwise, the existing operator override remains.
        // A new definition stays empty so runtime detection owns dynamic capabilities (#1756).
        var resolvedWindow = contextWindow.Supplied ? contextWindow.Value : existing?.ContextWindow;
        var resolvedInput = inputModalities.Supplied ? inputModalities.Value : existing?.InputModalities;
        var resolvedOutput = outputModalities.Supplied ? outputModalities.Value : existing?.OutputModalities;

        // The output limit and the thinking level stay with the same model; WriteSettings changes them.
        definitions[definitionName] = WithSettings(
            BuildModelEntry(provider, modelId, provenance, resolvedWindow, resolvedInput, resolvedOutput),
            existing?.MaxOutputTokens,
            existing?.Thinking);
        roles[roleKey] = definitionName;
        return definitionName;
    }

    /// <summary>
    /// Sets or clears the output limit and the thinking level of one definition, and keeps its other
    /// keys. <see cref="ValueOverride{T}.Unset"/> keeps the stored value. The caller validates the
    /// result before it writes the file.
    /// </summary>
    internal static void WriteSettings(
        Dictionary<string, object> modelsSection,
        string definitionName,
        ValueOverride<int> maxOutputTokens,
        ValueOverride<ThinkingLevel> thinking)
    {
        var definitions = GetDictionary(modelsSection, "Definitions");
        var entry = ToDictionary(definitions[definitionName]);
        if (maxOutputTokens.Supplied)
            SetOrRemove(entry, nameof(ModelReference.MaxOutputTokens), maxOutputTokens.Value);
        if (thinking.Supplied)
            SetOrRemove(entry, nameof(ModelReference.Thinking), thinking.Value?.ToString());
        definitions[definitionName] = entry;
    }

    /// <summary>The definition as the runtime binds it.</summary>
    internal static ModelReference ReadDefinition(Dictionary<string, object> modelsSection, string definitionName)
        => ConfigFileHelper.DeserializeSection<ModelReference>(GetDictionary(modelsSection, "Definitions")[definitionName])
           ?? throw new ModelConfigurationException($"Models:Definitions:{definitionName} could not be read.");

    private static Dictionary<string, object> WithSettings(
        Dictionary<string, object> entry, int? maxOutputTokens, ThinkingLevel? thinking)
    {
        if (maxOutputTokens is { } limit)
            entry[nameof(ModelReference.MaxOutputTokens)] = limit;
        if (thinking is { } level)
            entry[nameof(ModelReference.Thinking)] = level.ToString();
        return entry;
    }

    private static Dictionary<string, object> ToDictionary(object raw)
        => raw switch
        {
            Dictionary<string, object> dictionary => dictionary,
            JsonElement { ValueKind: JsonValueKind.Object } element =>
                ConfigFileHelper.ParseObject(element.GetRawText()),
            _ => throw new ModelConfigurationException("A model definition must be an object."),
        };

    private static void SetOrRemove(Dictionary<string, object> entry, string key, object? value)
    {
        // Keys bind case-insensitively, so remove every spelling before the canonical one is written.
        foreach (var existingKey in entry.Keys.Where(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)).ToList())
            entry.Remove(existingKey);
        if (value is not null)
            entry[key] = value;
    }

    private static (Dictionary<string, object> Definitions, Dictionary<string, object> Roles)
        EnsureNamedShape(Dictionary<string, object> modelsSection, string? overwrittenRole = null)
    {
        var hasNamed = modelsSection.ContainsKey("Definitions") || modelsSection.ContainsKey("Roles");
        var hasLegacy = LegacyRoles.Any(modelsSection.ContainsKey);

        if (hasNamed && hasLegacy)
            throw new ModelConfigurationException("Models configuration mixes legacy roles with Definitions/Roles.");

        if (hasNamed)
        {
            if (!modelsSection.ContainsKey("Definitions") || !modelsSection.ContainsKey("Roles"))
                throw new ModelConfigurationException("Named Models configuration requires Definitions and Roles.");

            return (GetDictionary(modelsSection, "Definitions"), GetDictionary(modelsSection, "Roles"));
        }

        var definitions = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var roles = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        foreach (var role in LegacyRoles)
        {
            if (!modelsSection.TryGetValue(role, out var raw) || raw is null)
                continue;

            if (!RawContainsProperty(raw, nameof(ModelReference.Provider))
                || !RawContainsProperty(raw, nameof(ModelReference.ModelId)))
            {
                if (string.Equals(role, overwrittenRole, StringComparison.OrdinalIgnoreCase))
                    continue;
                throw new ModelConfigurationException(
                    $"Models:{role} must explicitly declare Provider and ModelId before migration.");
            }

            ModelReference model;
            try
            {
                model = ConfigFileHelper.DeserializeSection<ModelReference>(raw)
                        ?? throw new ModelConfigurationException($"Models:{role} could not be parsed.");
            }
            catch (JsonException)
            {
                model = ReadLegacyIdentity(raw)
                        ?? throw new ModelConfigurationException($"Models:{role} could not be repaired.");
            }
            var existingName = FindDefinition(definitions, model.Provider, model.ModelId);
            if (existingName is not null)
            {
                var existing = ConfigFileHelper.DeserializeSection<ModelReference>(definitions[existingName])!;
                if (!Equivalent(existing, model))
                {
                    throw new ModelConfigurationException(
                        $"Legacy model roles conflict for {model.Provider}/{model.ModelId}; " +
                        $"align their metadata before migration.");
                }

                roles[role] = existingName;
                continue;
            }

            var name = CreateDefinitionName(definitions, model.Provider, model.ModelId);
            definitions[name] = WithSettings(
                BuildModelEntry(
                    model.Provider, model.ModelId, model.Provenance, model.ContextWindow,
                    model.InputModalities, model.OutputModalities),
                model.MaxOutputTokens,
                model.Thinking);
            roles[role] = name;
        }

        modelsSection.Clear();
        modelsSection["Definitions"] = definitions;
        modelsSection["Roles"] = roles;
        return (definitions, roles);
    }

    private static ModelReference? ReadLegacyIdentity(object raw)
    {
        var json = raw is JsonElement element
            ? element.GetRawText()
            : JsonSerializer.Serialize(raw, JsonDefaults.ConfigFile);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !TryGetString(root, nameof(ModelReference.Provider), out var provider)
            || !TryGetString(root, nameof(ModelReference.ModelId), out var modelId))
            return null;

        var model = new ModelReference { Provider = provider, ModelId = modelId };
        if (TryGetInt32(root, nameof(ModelReference.ContextWindow), out var contextWindow))
            model.ContextWindow = contextWindow;
        return model;
    }

    private static Dictionary<string, object> GetDictionary(Dictionary<string, object> parent, string key)
    {
        var raw = parent[key];
        if (raw is Dictionary<string, object> dictionary)
            return dictionary;
        if (raw is JsonElement { ValueKind: JsonValueKind.Object } element)
        {
            dictionary = ConfigFileHelper.ParseObject(element.GetRawText());
            parent[key] = dictionary;
            return dictionary;
        }

        throw new ModelConfigurationException($"Models:{key} must be an object.");
    }

    private static string? CurrentDefinition(
        Dictionary<string, object> definitions, Dictionary<string, object> roles, string roleKey, string provider, string? modelId)
    {
        var name = RoleDefinitionName(roles, roleKey);
        return name is not null && definitions.ContainsKey(name) && ReadSameModelEntry(definitions, name, provider, modelId) is not null
            ? name
            : null;
    }

    /// <summary>The roles other than <paramref name="roleKey"/> that select <paramref name="definitionName"/>.</summary>
    internal static IReadOnlyList<string> OtherRolesOf(
        Dictionary<string, object> modelsSection, string roleKey, string definitionName)
    {
        var roles = GetDictionary(modelsSection, "Roles");
        return roles.Keys
            .Where(role => !string.Equals(role, roleKey, StringComparison.OrdinalIgnoreCase)
                           && string.Equals(RoleDefinitionName(roles, role), definitionName, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static string? RoleDefinitionName(Dictionary<string, object> roles, string roleKey)
        => roles.TryGetValue(roleKey, out var raw)
            ? raw switch
            {
                string text => text,
                JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
                _ => null,
            }
            : null;

    private static string? FindDefinition(
        Dictionary<string, object> definitions, string provider, string? modelId)
    {
        foreach (var (name, raw) in definitions)
        {
            ModelReference? model;
            try
            {
                model = ConfigFileHelper.DeserializeSection<ModelReference>(raw);
            }
            catch (JsonException)
            {
                model = ReadLegacyIdentity(raw);
            }

            if (model is not null
                && string.Equals(model.Provider, provider, StringComparison.OrdinalIgnoreCase)
                && string.Equals(model.ModelId, modelId, StringComparison.OrdinalIgnoreCase))
                return name;
        }

        return null;
    }

    private static string CreateDefinitionName(
        Dictionary<string, object> definitions, string provider, string? modelId)
    {
        var raw = $"{provider}-{modelId}";
        var stem = string.Join('-', raw.ToLowerInvariant()
            .Split(['/', ':', '.', '_', ' '], StringSplitOptions.RemoveEmptyEntries))
            .Trim('-');
        if (string.IsNullOrWhiteSpace(stem))
            stem = "model";

        var candidate = stem;
        for (var suffix = 2; definitions.ContainsKey(candidate); suffix++)
            candidate = $"{stem}-{suffix}";
        return candidate;
    }

    private static bool Equivalent(ModelReference left, ModelReference right)
        => string.Equals(left.Provider, right.Provider, StringComparison.OrdinalIgnoreCase)
           && string.Equals(left.ModelId, right.ModelId, StringComparison.OrdinalIgnoreCase)
           && left.ContextWindow == right.ContextWindow
           && left.Provenance == right.Provenance
           && left.InputModalities == right.InputModalities
           && left.OutputModalities == right.OutputModalities
           && left.MaxOutputTokens == right.MaxOutputTokens
           && left.Thinking == right.Thinking;

    /// <summary>
    /// The role's current entry, but only when it already references the same
    /// <c>(provider, modelId)</c>; null when the role is unset or points at a different
    /// model (whose attributes must not carry over to the newly-set one).
    /// </summary>
    private static ModelReference? ReadSameModelEntry(
        Dictionary<string, object> modelsSection, string roleKey, string provider, string? modelId)
    {
        if (!modelsSection.TryGetValue(roleKey, out var raw) || raw is null)
            return null;

        // ModelReference defaults Provider/ModelId to the stock local-ollama model, so an
        // entry that OMITS either key deserializes to that default and would false-match a
        // re-set of the stock model — carrying stray attributes onto a model the entry never
        // actually named. Only treat the entry as the same model when it explicitly declares
        // both keys (#1610).
        if (!RawContainsProperty(raw, nameof(ModelReference.Provider))
            || !RawContainsProperty(raw, nameof(ModelReference.ModelId)))
            return null;

        // A legacy or hand-corrupted entry (e.g. an unrecognized modality enum string, or a
        // shape that predates a schema change) must not abort `model set`: we are about to
        // overwrite this role anyway, and before the non-destructive rewrite existed the
        // command simply clobbered it.
        ModelReference? existing;
        try
        {
            existing = ConfigFileHelper.DeserializeSection<ModelReference>(raw);
        }
        catch (JsonException)
        {
            // Strict deserialization failed — in practice a stale/unknown modality or provenance
            // enum string, which JsonStringEnumConverter rejects by throwing. Discarding the whole
            // entry here would silently clobber a still-valid operator-owned ContextWindow (#1610),
            // so recover the throw-proof fields and drop only the unparseable overrides.
            return ReadResilient(raw, provider, modelId);
        }

        if (existing is null)
            return null;

        return string.Equals(existing.Provider, provider, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.ModelId, modelId, StringComparison.OrdinalIgnoreCase)
            ? existing
            : null;
    }

    /// <summary>
    /// Recovers the preservation-worthy fields from an entry that failed strict deserialization.
    /// Provider, ModelId and ContextWindow are plain strings/int that never throw, so they are read
    /// directly; the modality/provenance overrides — the fields that failed to parse — are dropped
    /// (left null) because a value we could not read must not be preserved. Returns null when the
    /// recovered entry names a different model (its attributes must not carry over) or is not a
    /// JSON object.
    /// </summary>
    private static ModelReference? ReadResilient(object raw, string provider, string? modelId)
    {
        var json = raw is JsonElement element
            ? element.GetRawText()
            : JsonSerializer.Serialize(raw, JsonDefaults.ConfigFile);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        // Confirm the poisoned entry still names the model being set before preserving anything.
        if (!TryGetString(root, nameof(ModelReference.Provider), out var storedProvider)
            || !TryGetString(root, nameof(ModelReference.ModelId), out var storedModelId)
            || !string.Equals(storedProvider, provider, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(storedModelId, modelId, StringComparison.OrdinalIgnoreCase))
            return null;

        var recovered = new ModelReference { Provider = storedProvider, ModelId = storedModelId };
        if (TryGetInt32(root, nameof(ModelReference.ContextWindow), out var window))
            recovered.ContextWindow = window;
        if (TryGetInt32(root, nameof(ModelReference.MaxOutputTokens), out var limit))
            recovered.MaxOutputTokens = limit;

        return recovered;
    }

    private static bool TryGetString(JsonElement root, string name, out string value)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
            {
                value = property.Value.GetString()!;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private static bool TryGetInt32(JsonElement root, string name, out int value)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                continue;

            // Web-default reads coerce numeric strings, so accept both a JSON number and a
            // stringified integer to match what the strict path would have parsed.
            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out value))
                return true;
            if (property.Value.ValueKind == JsonValueKind.String
                && int.TryParse(property.Value.GetString(), out value))
                return true;
        }

        value = 0;
        return false;
    }

    /// <summary>
    /// Whether the raw config value explicitly declares <paramref name="propertyName"/>. The
    /// value is either a <see cref="JsonElement"/> (loaded from disk) or an in-memory
    /// dictionary (rewritten this run) — the two shapes <see cref="ConfigFileHelper.DeserializeSection{T}"/>
    /// accepts. The match is case-insensitive to mirror the case-insensitive deserialization.
    /// </summary>
    private static bool RawContainsProperty(object raw, string propertyName)
    {
        switch (raw)
        {
            case JsonElement { ValueKind: JsonValueKind.Object } element:
                foreach (var property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                return false;
            case IDictionary<string, object> dict:
                foreach (var key in dict.Keys)
                {
                    if (string.Equals(key, propertyName, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                return false;
            default:
                return false;
        }
    }

    /// <summary>
    /// Builds a model definition from operator overrides or legacy persisted values.
    /// Null capability values stay absent so runtime detection can resolve them.
    /// </summary>
    internal static Dictionary<string, object> BuildModelEntry(
        string provider,
        string? modelId,
        ModelDiscoverySource? provenance,
        int? contextWindow,
        ModelModality? inputModalities,
        ModelModality? outputModalities)
    {
        var entry = new Dictionary<string, object> { ["Provider"] = provider };

        if (!string.IsNullOrWhiteSpace(modelId))
            entry["ModelId"] = modelId;

        if (provenance is { } prov)
            entry["Provenance"] = prov.ToString();

        if (contextWindow is { } window)
            entry["ContextWindow"] = window;

        if (inputModalities is { } input)
            entry["InputModalities"] = input.ToString();

        if (outputModalities is { } output)
            entry["OutputModalities"] = output.ToString();

        return entry;
    }
}

/// <summary>
/// An operator's intent for an overridable, operator-owned model attribute on <c>model set</c> —
/// a modality set (<see cref="ModelModality"/>) or the context window (<see cref="int"/>). A plain
/// <c>T?</c> cannot express it, because two of the three states both resolve to null yet behave
/// oppositely: "not supplied" must preserve any existing override, while "clear" must win over it.
/// The tri-state is: <see cref="Unset"/> (leave the stored value unchanged),
/// <see cref="Set"/> (replace with an explicit value), and <see cref="Clear"/> (remove the override
/// so runtime detection resolves it).
/// </summary>
internal readonly record struct ValueOverride<T>(bool Supplied, T? Value)
    where T : struct
{
    /// <summary>Operator said nothing. Preserve the stored value.</summary>
    internal static ValueOverride<T> Unset => default;

    /// <summary>Operator asked to remove the override so runtime capability detection resolves it.</summary>
    internal static ValueOverride<T> Clear => new(true, null);

    /// <summary>Operator supplied an explicit value that replaces whatever is stored.</summary>
    internal static ValueOverride<T> Set(T value) => new(true, value);
}

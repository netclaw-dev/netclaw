// -----------------------------------------------------------------------
// <copyright file="ProviderConfigurationLoader.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace Netclaw.Configuration;

/// <summary>
/// Loads provider entries from configuration while preserving provider-owned
/// vendor options as an opaque JSON bag.
/// </summary>
public static class ProviderConfigurationLoader
{
    public static Dictionary<string, ProviderEntry> Load(IConfigurationSection section) => Load(section.GetChildren());

    /// <summary>Loads the given provider entries. The key of each one is the provider name.</summary>
    public static Dictionary<string, ProviderEntry> Load(IEnumerable<IConfigurationSection> entries)
    {
        var providers = new Dictionary<string, ProviderEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var providerSection in entries)
            providers[providerSection.Key] = LoadEntry(providerSection);

        return providers;
    }

    private static ProviderEntry LoadEntry(IConfigurationSection providerSection)
    {
        try
        {
            // The error of the binder shows the value, and that can be a credential in the wrong field.
            var expiry = providerSection.GetSection(nameof(ProviderEntry.OAuthTokenExpiry));
            OAuthTokenExpiryStorage.Parse(expiry.Value, expiry.Path);

            // Typed binding invokes SensitiveStringTypeConverter on ApiKey / OAuth tokens,
            // which decrypts ENC: ciphertext from secrets.json. VendorOptions is excluded
            // from binding via its internal setter (see ProviderEntry) and populated here.
            var entry = providerSection.Get<ProviderEntry>() ?? new ProviderEntry();
            var authSection = providerSection.GetSection(nameof(ProviderEntry.AuthMethod));
            ApplyLegacyAuthentication(entry, authSection.Exists());
            entry.VendorOptions = BindVendorOptions(providerSection.GetSection(nameof(ProviderEntry.VendorOptions)));
            return entry;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or InvalidDataException)
        {
            // Names the provider: the binder and the VendorOptions check do not always do.
            throw new ModelConfigurationException($"Providers:{providerSection.Key} is invalid: {ex.Message}");
        }
    }

    /// <summary>
    /// Maps the old OpenAI-compatible key-presence contract to an explicit authentication method.
    /// </summary>
    public static void ApplyLegacyAuthentication(ProviderEntry entry, bool authMethodConfigured)
    {
        if (!authMethodConfigured
            && string.Equals(entry.Type, "openai-compatible", StringComparison.OrdinalIgnoreCase)
            && !entry.ApiKey.IsNullOrEmpty())
        {
            entry.AuthMethod = AuthMethod.ApiKey;
        }
    }

    private static JsonObject? BindVendorOptions(IConfigurationSection section)
    {
        if (!section.Exists())
            return null;

        return BuildNode(section) as JsonObject
            ?? throw new InvalidOperationException("Providers:<name>:VendorOptions must be an object.");
    }

    private static JsonNode? BuildNode(IConfigurationSection section)
    {
        var children = section.GetChildren().ToList();
        if (children.Count == 0)
            return CreateScalarNode(section.Value);

        if (children.All(static child => int.TryParse(child.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
        {
            var array = new JsonArray();
            foreach (var child in children.OrderBy(static child => int.Parse(child.Key, CultureInfo.InvariantCulture)))
                array.Add(BuildNode(child));
            return array;
        }

        var obj = new JsonObject();
        foreach (var child in children)
            obj[child.Key] = BuildNode(child);

        return obj;
    }

    private static JsonNode? CreateScalarNode(string? value)
    {
        if (value is null)
            return null;

        if (bool.TryParse(value, out var boolValue))
            return JsonValue.Create(boolValue);

        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longValue))
            return JsonValue.Create(longValue);

        if (decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var decimalValue))
            return JsonValue.Create(decimalValue);

        return JsonValue.Create(value);
    }
}

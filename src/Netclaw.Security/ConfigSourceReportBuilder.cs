// -----------------------------------------------------------------------
// <copyright file="ConfigSourceReportBuilder.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Collections;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Netclaw.Configuration;

namespace Netclaw.Security;

/// <summary>
/// Builds the <see cref="ConfigSourceReport"/> from a live configuration. The report names the
/// layer that supplies each key that a Netclaw layer holds. It never carries a secret value.
/// </summary>
/// <remarks>
/// Schematic flow for one key:
/// <code>
/// for provider in root.Providers, last to first:
///     if provider.TryGet(key): owner = provider; break
/// shadowed = each lower provider that also holds key (layer only, never a value)
/// value    = IsSecret(key, value, layers) ? null : value
/// </code>
/// The report lists only keys that netclaw.json, secrets.json, or a <c>NETCLAW_</c> variable
/// holds. A key that only a host provider holds (appsettings, unprefixed variables) is not in
/// the report. When a host provider wins a Netclaw key, the source is
/// <see cref="ConfigValueSource.Host"/>.
/// </remarks>
public static class ConfigSourceReportBuilder
{
    // DeviceToken is CLI pairing state, and configVersion is file format metadata. Neither is
    // daemon configuration.
    private static readonly HashSet<string> ExcludedRoots =
        new(["DeviceToken", "configVersion"], StringComparer.OrdinalIgnoreCase);

    // The names of SensitiveString properties in the configuration types. A name such as "Url"
    // (a webhook URL) or "OAuthAccountId" does not match the credential name rules, but the type
    // says that the value is secret. A key that has one of these names as a segment is secret.
    // This can redact an unrelated key with the same name; that is the safe direction.
    private static readonly HashSet<string> SensitivePropertyNames = FindSensitivePropertyNames();

    public static ConfigSourceReport.Response Build(IConfigurationRoot root, NetclawConfigurationLayers layers)
    {
        var providers = root.Providers.ToArray();
        var environment = Environment.GetEnvironmentVariables();

        // Letter case does not make two keys different: TryGet ignores case.
        var keys = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers)
        {
            var layer = layers.Classify(provider);
            if (layer is ConfigValueSource.Host)
                continue;

            foreach (var key in LeafKeys(provider, parentPath: null))
            {
                // The NETCLAW_ prefix also loads control variables such as NETCLAW_HOME.
                if (layer is ConfigValueSource.Environment && !NetclawEnvironmentVariables.IsConfigKey(key))
                    continue;

                if (!ExcludedRoots.Contains(FirstSegment(key)))
                    keys.Add(key);
            }
        }

        var entries = new List<ConfigSourceReport.Entry>(keys.Count);
        foreach (var key in keys)
        {
            if (BuildEntry(key, providers, layers, environment) is { } entry)
                entries.Add(entry);
        }

        return new ConfigSourceReport.Response { Entries = entries };
    }

    private static ConfigSourceReport.Entry? BuildEntry(
        string key, IConfigurationProvider[] providers, NetclawConfigurationLayers layers, IDictionary environment)
    {
        var owner = -1;
        string? value = null;
        for (var i = providers.Length - 1; i >= 0; i--)
        {
            if (providers[i].TryGet(key, out value))
            {
                owner = i;
                break;
            }
        }

        if (owner < 0)
            return null;

        var source = layers.Classify(providers[owner]);
        var shadowed = new List<ConfigValueSource>();
        for (var i = owner - 1; i >= 0; i--)
        {
            if (providers[i].TryGet(key, out _) && layers.Classify(providers[i]) is var layer && !shadowed.Contains(layer))
                shadowed.Add(layer);
        }

        var spelled = Spell(providers[owner], key);
        var isSecret = source is ConfigValueSource.Secrets
            || shadowed.Contains(ConfigValueSource.Secrets)
            || IsSecret(spelled, value);

        return new ConfigSourceReport.Entry
        {
            Key = spelled,
            Value = isSecret ? null : value,
            Source = source,
            EnvironmentVariable = source is ConfigValueSource.Environment
                ? NetclawEnvironmentVariables.VariableNameFor(spelled, environment)
                : null,
            IsSecret = isSecret,
            IsReadOnly = source is ConfigValueSource.Environment,
            ShadowedSources = shadowed,
        };
    }

    /// <summary>
    /// True when the key name or the value marks a credential. The check looks at every named
    /// segment, so a value below a secret section is secret too. When in doubt, it redacts.
    /// </summary>
    internal static bool IsSecret(string key, string? value)
    {
        var segments = key.Split(':');
        var lastName = key;
        foreach (var segment in segments)
        {
            if (IsIndex(segment))
                continue;

            // The type marks the value as secret, whatever the value looks like.
            if (SensitivePropertyNames.Contains(segment))
                return true;

            // A name such as "MaxOutputTokens" has a credential word in it, but its value is a
            // count. A short integer or a switch is not a credential, so the report shows it.
            if (ConfigCredentialRules.IsCredentialName(segment) && !IsCountOrSwitch(value))
                return true;

            lastName = segment;
        }

        return ConfigCredentialRules.IsCredentialUrl(lastName, value)
               || (!string.IsNullOrEmpty(value) && SecretOutputRedactor.ContainsSecretLikeContent(value));
    }

    private static IEnumerable<string> LeafKeys(IConfigurationProvider provider, string? parentPath)
    {
        // GetChildKeys returns one entry per descendant, so the same name repeats.
        var children = provider.GetChildKeys([], parentPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var child in children)
        {
            var path = parentPath is null ? child : ConfigurationPath.Combine(parentPath, child);
            if (provider.TryGet(path, out _))
                yield return path;

            foreach (var descendant in LeafKeys(provider, path))
                yield return descendant;
        }
    }

    // The spelling of the key in the provider that holds it. Each provider ignores case.
    private static string Spell(IConfigurationProvider provider, string key)
    {
        string? path = null;
        foreach (var segment in key.Split(':'))
        {
            var spelled = provider.GetChildKeys([], path)
                .FirstOrDefault(child => string.Equals(child, segment, StringComparison.OrdinalIgnoreCase))
                ?? segment;
            path = path is null ? spelled : ConfigurationPath.Combine(path, spelled);
        }

        return path ?? key;
    }

    private static string FirstSegment(string key)
    {
        var separator = key.IndexOf(':', StringComparison.Ordinal);
        return separator < 0 ? key : key[..separator];
    }

    // At most nine digits: a longer run of digits can be an account id or a numeric key.
    private static bool IsCountOrSwitch(string? value)
        => value is not null
           && (bool.TryParse(value, out _)
               || (value.Length <= 9 && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _)));

    private static bool IsIndex(string segment)
        => int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private static HashSet<string> FindSensitivePropertyNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in typeof(SensitiveString).Assembly.GetTypes())
        {
            foreach (var property in type.GetProperties())
            {
                if (HoldsSensitiveString(property.PropertyType))
                    names.Add(property.Name);
            }
        }

        return names;
    }

    // A SensitiveString, or a collection of them such as Dictionary<string, SensitiveString>.
    private static bool HoldsSensitiveString(Type type)
        => (Nullable.GetUnderlyingType(type) ?? type) == typeof(SensitiveString)
           || (type.IsGenericType && type.GetGenericArguments().Any(HoldsSensitiveString))
           || (type.IsArray && HoldsSensitiveString(type.GetElementType()!));
}

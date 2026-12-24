// -----------------------------------------------------------------------
// <copyright file="ConfigSourceReportBuilder.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Collections;
using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Netclaw.Configuration;

namespace Netclaw.Security;

/// <summary>
/// Builds the <see cref="ConfigSourceReport"/> from a live configuration. The report names the
/// layer that supplies each key that a Netclaw layer holds. It shows a value only when the value
/// cannot hold a credential: a number, a switch, a time span, or a text setting on
/// <see cref="ShownTextSettings"/>.
/// </summary>
/// <remarks>
/// Schematic flow for one key:
/// <code>
/// for provider in root.Providers, last to first:
///     if provider.TryGet(key): owner = provider; break
/// shadowed = each lower provider that also holds key (layer only, never a value)
/// value    = IsHidden(key, value, layers) ? null : value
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

    // The names of SensitiveString properties in the Netclaw assemblies. A name such as "Url"
    // (a webhook URL) or "OAuthAccountId" does not match the credential name rules, but the type
    // says that the value is secret. A key that has one of these names as a segment is secret.
    // This can redact an unrelated key with the same name; that is the safe direction.
    // The scan runs again when the process loads more assemblies, because a channel assembly
    // (Slack, Discord, Mattermost) can load after the first report.
    private static volatile SensitiveNameScan? _sensitiveNames;

    // An MCP server command line can carry a credential as an argument
    // (["--api-key", "<key>"]). No name rule can see it, so every value is secret.
    private static readonly HashSet<string> McpCommandLineNames =
        new(["Command", "Arguments"], StringComparer.OrdinalIgnoreCase);

    private const string TokenCountWord = "Tokens";

    // The text settings that the report shows. A '*' is one segment: a name or a list index. A text
    // setting that is not here stays hidden, also when a later release adds it, because a user can
    // put a credential in free text (an endpoint, a URL, a command line). Before you add a setting,
    // make sure that a credential has no use there.
    internal static readonly IReadOnlyList<string> ShownTextSettings =
    [
        "Daemon:ExposureMode", "Daemon:Host", "Daemon:UpdateChannel",
        "Slack:AllowedChannelIds:*", "Slack:AllowedUserIds:*", "Slack:ChannelAudiences:*", "Slack:DefaultChannelId", "Slack:DefaultChannelName",
        "Discord:AllowedChannelIds:*", "Discord:AllowedUserIds:*", "Discord:ChannelAudiences:*", "Discord:DefaultChannelId",
        "Mattermost:AllowedChannelIds:*", "Mattermost:AllowedUserIds:*", "Mattermost:ChannelAudiences:*", "Mattermost:DefaultChannelId",
        "Logging:LogLevel:*",
        "McpServers:*:Transport", "McpServers:*:GrantCategory",
        "Memory:Embeddings:ModelId",
        "Models:Roles:*",
        "Models:*:Provider", "Models:*:ModelId", "Models:*:InputModalities", "Models:*:OutputModalities", "Models:*:Provenance", "Models:*:Thinking",
        "Models:Definitions:*:Provider", "Models:Definitions:*:ModelId", "Models:Definitions:*:InputModalities", "Models:Definitions:*:OutputModalities",
        "Models:Definitions:*:Provenance", "Models:Definitions:*:Thinking",
        "Notifications:Webhooks:*:Format", "Notifications:Webhooks:*:Name",
        "Providers:*:Type", "Providers:*:AuthMethod",
        "Search:Backend",
        "Security:DeploymentPosture", "Security:ShellExecutionMode",
        "SkillFeeds:Feeds:*:Name",
        "Tools:ShellMode",
        "Tools:AudienceProfiles:GlobalReadRoots:*",
        "Tools:AudienceProfiles:*:ToolsMode", "Tools:AudienceProfiles:*:AllowedTools:*",
        "Tools:AudienceProfiles:*:McpServersMode", "Tools:AudienceProfiles:*:AllowedMcpServers:*", "Tools:AudienceProfiles:*:McpServerToolGrants:*:*",
        "Tools:AudienceProfiles:*:ReadFiles:Mode", "Tools:AudienceProfiles:*:ReadFiles:Roots:*",
        "Tools:AudienceProfiles:*:WriteFiles:Mode", "Tools:AudienceProfiles:*:WriteFiles:Roots:*",
        "Tools:AudienceProfiles:*:AttachFiles:Mode", "Tools:AudienceProfiles:*:AttachFiles:Roots:*",
        "Tools:AudienceProfiles:*:ApprovalPolicy:DefaultMode", "Tools:AudienceProfiles:*:ApprovalPolicy:ToolOverrides:*",
        "Tools:AudienceProfiles:*:ApprovalPolicy:McpServerDefaults:*",
        "Tools:AudienceProfiles:*:ChannelAttachments:AllowedCategories:*",
        "Workspaces:Directory",
    ];

    private static readonly string[][] ShownTextPatterns = [.. ShownTextSettings.Select(static setting => setting.Split(':'))];

    // A longer run of digits can be an account id or a numeric key.
    private const int LongestShownNumber = 12;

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
        var isHidden = source is ConfigValueSource.Secrets
            || shadowed.Contains(ConfigValueSource.Secrets)
            || IsHidden(spelled, value);

        return new ConfigSourceReport.Entry
        {
            Key = spelled,
            Value = isHidden ? null : value,
            Source = source,
            EnvironmentVariable = source is ConfigValueSource.Environment
                ? NetclawEnvironmentVariables.VariableNameFor(spelled, value, environment)
                : null,
            IsHidden = isHidden,
            IsReadOnly = source is ConfigValueSource.Environment,
            ShadowedSources = shadowed,
        };
    }

    /// <summary>
    /// True when the report must not show the value. The key name or the value marks a credential,
    /// or the value is free text and the setting is not on <see cref="ShownTextSettings"/>. The
    /// check looks at every named segment, so a value below a secret section is hidden too.
    /// </summary>
    internal static bool IsHidden(string key, string? value)
    {
        var segments = key.Split(':');
        if (IsMcpCommandLine(segments) || IsProviderVendorOption(segments))
            return true;

        var lastNamed = -1;
        for (var i = 0; i < segments.Length; i++)
        {
            if (!IsIndex(segments[i]))
                lastNamed = i;
        }

        var lastName = key;
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (IsIndex(segment))
                continue;

            // The type marks the value as secret, whatever the value looks like.
            if (IsSensitivePropertyName(segment))
                return true;

            // "MaxOutputTokens" has a credential word in it, but its value is a count. Only the
            // last segment of the key can have this shape, and only a short integer is shown.
            if (ConfigCredentialRules.IsCredentialName(segment)
                && !(i == segments.Length - 1 && i == lastNamed && IsTokenCountName(segment) && IsShortCount(value)))
                return true;

            lastName = segment;
        }

        // A name such as "SubscriptionKey" or "AccessKey" holds a key. The credential name rules
        // do not match it, and a hex key does not look like a secret to the value scan.
        if (lastName.EndsWith("Key", StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.IsNullOrEmpty(value))
            return false;

        if (ConfigCredentialRules.IsCredentialUrl(lastName, value) || SecretOutputRedactor.ContainsSecretLikeContent(value))
            return true;

        // The rules above know the names and the shapes of credentials. Free text can hold one that
        // no rule knows, such as "https://host/v1/<key>" in an endpoint.
        return !IsNumberSwitchOrTimeSpan(value) && !ShownTextPatterns.Any(pattern => Matches(pattern, segments));
    }

    private static bool IsNumberSwitchOrTimeSpan(string value)
        => bool.TryParse(value, out _)
           || (value.Length <= LongestShownNumber
               && (decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _)
                   || TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out _)));

    private static bool Matches(string[] pattern, string[] segments)
        => pattern.Length == segments.Length
           && pattern.Zip(segments).All(static pair => pair.First == "*" || string.Equals(pair.First, pair.Second, StringComparison.OrdinalIgnoreCase));

    /// <summary>True when a SensitiveString property in a loaded Netclaw assembly has this name.</summary>
    internal static bool IsSensitivePropertyName(string name)
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        var scan = _sensitiveNames;
        if (scan is null || scan.AssemblyCount != assemblies.Length)
        {
            scan = new SensitiveNameScan(assemblies.Length, FindSensitivePropertyNames(assemblies));
            _sensitiveNames = scan;
        }

        return scan.Names.Contains(name);
    }

    // Providers:<name>:VendorOptions accepts any property, so a vendor credential can have any
    // name. Each value below it is secret.
    private static bool IsProviderVendorOption(string[] segments)
        => segments.Length >= 4
           && string.Equals(segments[0], "Providers", StringComparison.OrdinalIgnoreCase)
           && string.Equals(segments[2], "VendorOptions", StringComparison.OrdinalIgnoreCase);

    // McpServers:<name>:Command and McpServers:<name>:Arguments:<i>.
    private static bool IsMcpCommandLine(string[] segments)
        => segments.Length >= 3
           && string.Equals(segments[0], "McpServers", StringComparison.OrdinalIgnoreCase)
           && McpCommandLineNames.Contains(segments[2]);

    // A count of model tokens: the name ends in the plural word "Tokens" after a counter word,
    // and the rest of the name has no credential word. "MaxOutputTokens" and
    // "ThinkingBudgetTokens" match, also in capitals from an environment variable. "ApiTokens",
    // "RefreshTokens", "BotToken", and "Tokens" alone do not.
    private static bool IsTokenCountName(string name)
    {
        if (name.Length <= TokenCountWord.Length || !name.EndsWith(TokenCountWord, StringComparison.OrdinalIgnoreCase))
            return false;

        var stem = name[..^TokenCountWord.Length];
        return TokenCountWords.Any(word => stem.EndsWith(word, StringComparison.OrdinalIgnoreCase))
               && !ConfigCredentialRules.IsCredentialName(stem);
    }

    // The counter words of the output redactor, and "budget" for a thinking budget.
    private static readonly string[] TokenCountWords = [.. SecretOutputRedactor.CounterWords, "budget"];

    // At most nine digits: a longer run of digits can be an account id or a numeric key.
    private static bool IsShortCount(string? value)
        => value is { Length: > 0 and <= 9 }
           && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);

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

    private static bool IsIndex(string segment)
        => int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private static HashSet<string> FindSensitivePropertyNames(Assembly[] assemblies)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var assembly in assemblies)
        {
            if (assembly.GetName().Name?.StartsWith("Netclaw.", StringComparison.Ordinal) != true)
                continue;

            Type?[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                // The types that loaded still count. A type that did not load cannot bind config.
                types = ex.Types;
            }

            foreach (var type in types)
            {
                if (type is null)
                    continue;

                foreach (var property in type.GetProperties())
                {
                    if (HoldsSensitiveString(property.PropertyType))
                        names.Add(property.Name);
                }
            }
        }

        return names;
    }

    private sealed record SensitiveNameScan(int AssemblyCount, HashSet<string> Names);

    // A SensitiveString, or a collection of them such as Dictionary<string, SensitiveString>.
    private static bool HoldsSensitiveString(Type type)
        => (Nullable.GetUnderlyingType(type) ?? type) == typeof(SensitiveString)
           || (type.IsGenericType && type.GetGenericArguments().Any(HoldsSensitiveString))
           || (type.IsArray && HoldsSensitiveString(type.GetElementType()!));
}

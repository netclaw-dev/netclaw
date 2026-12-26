// -----------------------------------------------------------------------
// <copyright file="ProviderCredentialWriter.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using Netclaw.Cli.Json;
using Netclaw.Configuration;
using Netclaw.Configuration.Secrets;
using Netclaw.Providers;
using Netclaw.Providers.OAuth;

namespace Netclaw.Cli.Config;

/// <summary>
/// Single entry point for writing provider credentials (OAuth tokens or API keys)
/// to netclaw.json + secrets.json. Used by both InitWizardViewModel and
/// ProviderManagerViewModel to avoid duplicating credential persistence logic.
/// </summary>
/// <remarks>
/// <para>
/// <b>OAuthTokenExpiry</b> goes to <c>secrets.json</c> with the OAuth tokens, through
/// <see cref="OAuthTokenPersistence.PersistTokens"/>. A <c>netclaw.json</c> write restarts the
/// daemon, and a refresh must not do that. <see cref="SecretsFileWriter.IsPlaintextLeaf"/> keeps
/// that one leaf unencrypted, because the <c>IConfiguration</c> binder cannot read an encrypted
/// <see cref="DateTimeOffset"/> and fails with a <c>ModelConfigurationException</c>.
/// </para>
/// </remarks>
internal static class ProviderCredentialWriter
{
    /// <summary>
    /// Write a provider entry to netclaw.json and persist credentials to secrets.json.
    /// Merges into existing config, preserving other providers and sections.
    /// </summary>
    /// <param name="paths">Netclaw paths for config + secrets files.</param>
    /// <param name="providerName">The user-facing provider name (config key).</param>
    /// <param name="providerType">Provider type key (e.g. "openai", "anthropic").</param>
    /// <param name="authMethod">Authentication method used.</param>
    /// <param name="endpoint">Custom endpoint, or null to use descriptor default.</param>
    /// <param name="oauthResult">OAuth tokens if auth method is OAuth, null otherwise.</param>
    /// <param name="apiKey">API key if auth method is ApiKey, null otherwise.</param>
    /// <param name="registry">Provider registry for looking up default endpoints.</param>
    /// <param name="protector">Secrets protector override. When null, creates one from paths.</param>
    /// <param name="vendorOptions">Provider-owned non-secret options for netclaw.json.</param>
    internal static void WriteProvider(
        NetclawPaths paths,
        string providerName,
        string providerType,
        AuthMethod authMethod,
        string? endpoint,
        OAuthDeviceFlowResult? oauthResult,
        string? apiKey,
        ProviderDescriptorRegistry? registry = null,
        ISecretsProtector? protector = null,
        IReadOnlyDictionary<string, object?>? vendorOptions = null)
    {
        if (authMethod == AuthMethod.ApiKey && string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("API key authentication requires a nonblank API key.", nameof(apiKey));

        if (authMethod == AuthMethod.None && !string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("No authentication cannot include an API key.", nameof(apiKey));

        paths.EnsureDirectoriesExist();

        // Build provider config entry in netclaw.json
        var (config, secrets) = ConfigFileHelper.LoadConfigFiles(paths);
        var providers = ConfigFileHelper.GetOrCreateSection(config, "Providers");

        // Configuration keys are case-insensitive: "Local" beside "local" fails the next load.
        providerName = ConfigFileHelper.ResolveName(providers.Keys, providerName);
        ConfigFileHelper.RequireNameWithoutColon(providerName, "Use another provider name.");
        ConfigFileHelper.RequireNoColonKeyOfProvider(config, secrets, providerName);

        var providerEntry = new Dictionary<string, object>
        {
            ["Type"] = providerType
        };

        if (authMethod != AuthMethod.None)
            providerEntry["AuthMethod"] = authMethod.ToString();

        // Resolve endpoint: explicit > descriptor default > empty
        if (string.IsNullOrWhiteSpace(endpoint) && registry is not null
            && registry.TryGet(providerType, out var descriptor))
            endpoint = descriptor.DefaultEndpoint;

        if (!string.IsNullOrWhiteSpace(endpoint))
            providerEntry["Endpoint"] = endpoint;

        if (vendorOptions is not null && vendorOptions.Count > 0)
            providerEntry["VendorOptions"] = vendorOptions;

        // Another provider type cannot use the secrets of the old one.
        var typeChanges = providers.GetValueOrDefault(providerName) is JsonElement { ValueKind: JsonValueKind.Object } old
            && old.TryGetKey(nameof(ProviderEntry.Type), out var oldType)
            && !string.Equals(oldType.ToString(), providerType, StringComparison.OrdinalIgnoreCase);

        providers[providerName] = providerEntry;
        ConfigFileHelper.WriteConfigFile(paths.NetclawConfigPath, config);

        // Write credentials to secrets.json
        var effectiveProtector = protector ?? SecretsProtection.CreateProtector(paths);

        if (oauthResult is not null)
        {
            OAuthTokenPersistence.PersistTokens(
                paths, providerName, oauthResult, effectiveProtector);
        }
        else if (authMethod == AuthMethod.None || !string.IsNullOrWhiteSpace(apiKey))
        {
            var secretProviders = ConfigFileHelper.GetOrCreateSection(secrets, "Providers");
            if (authMethod == AuthMethod.None && !secretProviders.ContainsKey(providerName))
                return;

            // The daemon reads no secret from an entry that is not an object.
            if (typeChanges || secretProviders.GetValueOrDefault(providerName) is not JsonElement { ValueKind: JsonValueKind.Object })
                secretProviders.Remove(providerName);

            var secret = ConfigFileHelper.GetOrCreateSection(secretProviders, providerName);
            RemoveSignIn(secret);
            if (authMethod == AuthMethod.None)
                secret.Remove(nameof(ProviderEntry.ApiKey));
            else
                secret[nameof(ProviderEntry.ApiKey)] = apiKey!;

            if (secret.Count == 0)
                secretProviders.Remove(providerName);

            SecretsFileWriter.Write(paths.SecretsPath, secrets,
                options: JsonDefaults.Indented, protector: effectiveProtector);
        }
    }

    /// <summary>Removes the sign-in from the secrets of a provider. The other secrets, such as VendorOptions, stay.</summary>
    internal static void RemoveSignIn(Dictionary<string, object> providerSecrets)
    {
        providerSecrets.Remove(nameof(ProviderEntry.OAuthAccessToken));
        providerSecrets.Remove(nameof(ProviderEntry.OAuthRefreshToken));
        providerSecrets.Remove(nameof(ProviderEntry.OAuthAccountId));
        providerSecrets.Remove(nameof(ProviderEntry.OAuthTokenExpiry));
    }
}

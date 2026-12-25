// -----------------------------------------------------------------------
// <copyright file="OAuthTokenPersistence.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Netclaw.Configuration;
using Netclaw.Configuration.Secrets;

namespace Netclaw.Providers.OAuth;

/// <summary>
/// Helpers for persisting and loading OAuth tokens to/from secrets.json.
/// Uses <see cref="SecretsFileWriter"/> for encrypted writes and
/// config-binding-compatible field names matching <see cref="ProviderEntry"/>.
/// </summary>
public static class OAuthTokenPersistence
{
    /// <summary>
    /// Persist OAuth tokens and their expiry to secrets.json for the given provider name,
    /// in one update. Merges into existing secrets content, preserving other providers' entries.
    /// This method never touches netclaw.json: a netclaw.json write restarts the daemon.
    /// </summary>
    public static void PersistTokens(
        NetclawPaths paths,
        string providerName,
        OAuthDeviceFlowResult result,
        ISecretsProtector protector)
    {
        paths.EnsureDirectoriesExist();

        SecretsFileWriter.Update(paths.SecretsPath, (root, _) =>
        {
            var providers = root["Providers"]?.AsObject() ?? [];
            root["Providers"] = providers;

            var providerNode = providers[providerName]?.AsObject() ?? [];
            providers[providerName] = providerNode;

            providerNode.Remove(nameof(ProviderEntry.ApiKey));
            providerNode[nameof(ProviderEntry.OAuthAccessToken)] = result.AccessToken.Value;

            // Preserve any previously-stored refresh token / account id when the new
            // result omits them. An OAuth response that doesn't echo refresh_token means
            // "keep using the existing one" (RFC 6749 §5.1), and a partial refresh that
            // lacks the ChatGPT account id must not wipe a value the Codex backend still
            // requires.
            if (result.RefreshToken is not null)
                providerNode[nameof(ProviderEntry.OAuthRefreshToken)] = result.RefreshToken.Value;

            if (result.AccountId is not null)
                providerNode[nameof(ProviderEntry.OAuthAccountId)] = result.AccountId.Value;

            // Same write as the tokens, so a reader never sees new tokens with an old expiry.
            // JSON null, not a removed key: secrets.json layers after netclaw.json, so null hides
            // a retired netclaw.json value. SecretsFileWriter.IsPlaintextLeaf keeps this leaf readable.
            providerNode[nameof(ProviderEntry.OAuthTokenExpiry)] =
                result.ExpiresAt?.ToString("o", CultureInfo.InvariantCulture);

            return (root, 0);
        }, protector);
    }

    /// <summary>
    /// Load OAuth tokens from secrets.json for the given provider name.
    /// Returns null if no OAuth tokens are stored for this provider.
    /// Transparent decryption happens via <see cref="SensitiveStringTypeConverter"/>.
    /// </summary>
    public static OAuthDeviceFlowResult? LoadTokens(NetclawPaths paths, string providerName)
    {
        if (!File.Exists(paths.SecretsPath))
            return null;

        var secrets = ConfigJson.ParseSecrets(File.ReadAllText(paths.SecretsPath));
        if (secrets["Providers"] is not JsonObject providers || providers[providerName] is not JsonObject provider)
            return null;

        // Decrypt with the protector for this config's keys directory rather than the process-wide
        // SensitiveStringTypeConverter.Protector static (an ambient hook reserved for the
        // framework-instantiated converters, not a general service locator).
        var protector = SecretsProtection.CreateProtector(paths);

        var accessTokenStr = Read(nameof(ProviderEntry.OAuthAccessToken));
        if (string.IsNullOrWhiteSpace(accessTokenStr))
            return null;

        var refreshTokenStr = Read(nameof(ProviderEntry.OAuthRefreshToken));
        var accountIdStr = Read(nameof(ProviderEntry.OAuthAccountId));

        // A bad value fails loudly: the daemon binder rejects the same value at startup.
        var location = $"secrets.json Providers:{providerName}:OAuthTokenExpiry";
        if (provider[nameof(ProviderEntry.OAuthTokenExpiry)] is { } expiry && expiry.GetValueKind() is not JsonValueKind.String)
            throw new InvalidDataException($"{location} must be a string or null, not {expiry.GetValueKind()}.");

        var expiresAt = OAuthTokenExpiryStorage.Parse(Read(nameof(ProviderEntry.OAuthTokenExpiry)), location);

        return new OAuthDeviceFlowResult(
            new SensitiveString(accessTokenStr),
            refreshTokenStr is not null ? new SensitiveString(refreshTokenStr) : null,
            expiresAt,
            accountIdStr is not null ? new SensitiveString(accountIdStr) : null);

        string? Read(string key)
        {
            var value = provider[key]?.GetValue<string>();
            return value is not null && ISecretsProtector.IsEncrypted(value) ? protector.Unprotect(value) : value;
        }
    }
}

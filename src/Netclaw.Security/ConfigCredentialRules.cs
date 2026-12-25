// -----------------------------------------------------------------------
// <copyright file="ConfigCredentialRules.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.RegularExpressions;

namespace Netclaw.Security;

/// <summary>
/// The name and value rules that identify a credential in a configuration entry.
/// <c>netclaw doctor --fix</c> uses them to keep a credential, and the configuration source
/// report uses them to redact one.
/// </summary>
public static class ConfigCredentialRules
{
    // IsSecretKey is the output redactor's rule and stays the one source for what a secret key
    // name is. These are extra names that IsSecretKey does not cover but that are unambiguous as
    // config keys. IsSecretKey leaves a bare "pwd" alone, because PWD is the shell working
    // directory, but a config key "Pwd" holds a password. A bare "Key" is left alone: too many
    // ordinary settings are called that.
    private static readonly HashSet<string> CredentialNames =
        new(["pwd", "bearer", "pat"], StringComparer.OrdinalIgnoreCase);

    private static readonly Regex UrlWithPassword = new(@"://[^/\s:@]+:[^/\s@]+@", RegexOptions.Compiled);
    private static readonly Regex UrlWithUserInfo = new(@"://[^/\s@]+@", RegexOptions.Compiled);
    private static readonly Regex ChatWebhookUrl = new(
        @"hooks\.slack\.com/(services|workflows)/|discord(app)?\.com/api/webhooks/",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>True when the name of a configuration key says that it holds a credential.</summary>
    public static bool IsCredentialName(string name)
        => SecretOutputRedactor.IsSecretKey(name)
           || CredentialNames.Contains(name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal));

    /// <summary>
    /// True when <paramref name="value"/> is a URL that carries a credential: a DSN with user
    /// information, or a URL with a password or a chat webhook path.
    /// </summary>
    public static bool IsCredentialUrl(string name, string? value)
    {
        if (value is null)
            return false;

        if (name.EndsWith("Dsn", StringComparison.OrdinalIgnoreCase))
            return UrlWithUserInfo.IsMatch(value);

        return (name.EndsWith("Url", StringComparison.OrdinalIgnoreCase) || name.EndsWith("Uri", StringComparison.OrdinalIgnoreCase))
               && (UrlWithPassword.IsMatch(value) || ChatWebhookUrl.IsMatch(value));
    }
}

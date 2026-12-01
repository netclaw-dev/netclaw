// -----------------------------------------------------------------------
// <copyright file="NetclawEnvironmentVariables.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Collections;

namespace Netclaw.Configuration;

/// <summary>
/// The rules for <c>NETCLAW_</c> environment variables. The daemon loads every variable with
/// this prefix, but only some of them are configuration.
/// </summary>
public static class NetclawEnvironmentVariables
{
    /// <summary>The prefix that the daemon configuration loader strips from each variable.</summary>
    public const string Prefix = "NETCLAW_";

    /// <summary>
    /// True for a variable that binds a configuration section, for example
    /// <c>NETCLAW_Models__Main__ModelId</c>. A control variable such as <c>NETCLAW_HOME</c> or
    /// <c>NETCLAW_DAEMON_ENDPOINT</c> has no <c>__</c>. It sets path or endpoint resolution,
    /// not the daemon configuration.
    /// </summary>
    public static bool IsConfigVariable(string name)
        => name.StartsWith(Prefix, StringComparison.Ordinal)
           && name.Contains("__", StringComparison.Ordinal);

    /// <summary>
    /// True for a key that the <c>NETCLAW_</c> provider loads from a configuration variable.
    /// The provider reads <c>__</c> as <c>:</c>, so a control variable gives a key with no
    /// separator.
    /// </summary>
    public static bool IsConfigKey(string key) => key.Contains(':', StringComparison.Ordinal);

    /// <summary>
    /// The name of the variable in <paramref name="environment"/> that sets
    /// <paramref name="key"/>. The provider matches the prefix and the key without case and
    /// reads <c>__</c> as <c>:</c>. When no variable matches, the result is the canonical name.
    /// </summary>
    public static string VariableNameFor(string key, IDictionary environment)
        => environment.Keys.OfType<string>()
               .FirstOrDefault(variable => variable.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
                   && string.Equals(variable[Prefix.Length..].Replace("__", ":", StringComparison.Ordinal), key, StringComparison.OrdinalIgnoreCase))
           ?? Prefix + key.Replace(":", "__", StringComparison.Ordinal);
}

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
    /// The name of the variable in <paramref name="environment"/> that sets <paramref name="key"/>.
    /// The provider matches the prefix and the key without case and reads <c>__</c> as <c>:</c>.
    /// Two variables can differ only in letter case. The provider keeps one value, so the result
    /// is the variable that holds <paramref name="winningValue"/>. When more than one variable
    /// holds it, the result names all of them, joined with " or ". When no variable matches, the
    /// result is the canonical name.
    /// </summary>
    public static string VariableNameFor(string key, string? winningValue, IDictionary environment)
    {
        var matches = new List<(string Name, string? Value)>();
        foreach (DictionaryEntry variable in environment)
        {
            if (variable.Key is string name
                && name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
                && string.Equals(name[Prefix.Length..].Replace("__", ":", StringComparison.Ordinal), key, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add((name, variable.Value as string));
            }
        }

        if (matches.Count == 0)
            return Prefix + key.Replace(":", "__", StringComparison.Ordinal);

        var winners = matches.Where(match => match.Value == winningValue).Select(match => match.Name).ToList();
        if (winners.Count == 1)
            return winners[0];

        // The value does not pick one variable. Show every candidate, so the operator sees it.
        var candidates = winners.Count > 1 ? winners : matches.Select(match => match.Name).ToList();
        candidates.Sort(StringComparer.Ordinal);
        return string.Join(" or ", candidates);
    }
}

// -----------------------------------------------------------------------
// <copyright file="ConfigSourceReport.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
namespace Netclaw.Configuration;

/// <summary>
/// Wire types for the daemon configuration source report (<c>GET /api/config</c>).
/// The daemon builds the report from its live configuration, so the report shows the
/// daemon environment, not the shell environment of the CLI.
/// </summary>
public static class ConfigSourceReport
{
    public sealed class Response : IWireType
    {
        public required List<Entry> Entries { get; init; }
    }

    /// <summary>One leaf key that a Netclaw layer holds.</summary>
    public sealed class Entry : IWireType
    {
        /// <summary>The configuration path with <c>:</c> separators, in the spelling of the winning provider.</summary>
        public required string Key { get; init; }

        /// <summary>The effective value. Null when <see cref="IsHidden"/> is true or the layer holds no value.</summary>
        public string? Value { get; init; }

        public required ConfigValueSource Source { get; init; }

        /// <summary>The variable name when <see cref="Source"/> is <see cref="ConfigValueSource.Environment"/>.</summary>
        public string? EnvironmentVariable { get; init; }

        /// <summary>
        /// True when the report does not show the value: a credential, or free text that can hold one.
        /// </summary>
        public bool IsHidden { get; init; }

        /// <summary>True when an edit to a file cannot change the value, because an environment variable sets it.</summary>
        public bool IsReadOnly { get; init; }

        /// <summary>The lower-priority layers that also hold the key. The report never carries their values.</summary>
        public required List<ConfigValueSource> ShadowedSources { get; init; }
    }

    /// <summary>The body of a 404 from <c>GET /api/config/entry?key=</c>: no layer holds the key.</summary>
    public sealed class KeyNotFound : IWireType
    {
        public required string Key { get; init; }

        public required string Error { get; init; }
    }
}

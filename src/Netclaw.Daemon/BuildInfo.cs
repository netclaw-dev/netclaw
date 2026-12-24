// -----------------------------------------------------------------------
// <copyright file="BuildInfo.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Reflection;

namespace Netclaw.Daemon;

/// <summary>
/// Daemon-specific <see cref="Configuration.BuildInfo"/> facade.
/// Reads from the daemon assembly and delegates to the shared implementation.
/// </summary>
internal static class BuildInfo
{
    private static readonly Assembly Assembly = typeof(BuildInfo).Assembly;

    /// <summary>
    /// Semver version prefix from Directory.Build.props (e.g. "0.1.0").
    /// </summary>
    public static string Version { get; } =
        Netclaw.Configuration.BuildInfo.GetVersion(Assembly);

    /// <summary>
    /// Full semver including any prerelease suffix (e.g. "0.19.0-beta.1"), read from
    /// the daemon assembly's informational version. What the update check compares.
    /// </summary>
    public static string FullVersion { get; } =
        Netclaw.Configuration.BuildInfo.GetFullVersion(Assembly);

    /// <summary>
    /// Short git commit hash (first 7 chars of the SHA embedded by SourceLink),
    /// or "unknown" if the assembly was built outside a git repository.
    /// </summary>
    public static string CommitHash { get; } =
        Netclaw.Configuration.BuildInfo.ResolveCommitHash(Assembly);

    /// <summary>
    /// UTC time of the publish in ISO-8601 format. A binary that did not come from
    /// <c>dotnet publish</c> reports "local-build". "unknown" means that the
    /// attribute is missing.
    /// </summary>
    public static string BuildTimestamp { get; } =
        Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "BuildTimestamp")?.Value ?? "unknown";
}

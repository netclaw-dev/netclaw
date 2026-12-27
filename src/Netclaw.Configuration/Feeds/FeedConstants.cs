// -----------------------------------------------------------------------
// <copyright file="FeedConstants.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
namespace Netclaw.Configuration.Feeds;

/// <summary>
/// Compile-time constants for the Netclaw feed infrastructure.
/// Feed URLs are not user-configurable in MVP.
/// </summary>
public static class FeedConstants
{
    /// <summary>
    /// URL for the binary releases manifest.
    /// Binary assets are hosted on the dedicated releases domain, not the skills feed domain.
    /// </summary>
    public const string BinaryManifestUrl = "https://releases.netclaw.dev/manifest.json";

    /// <summary>
    /// URL for the binary releases manifest signature (minisign detached signature).
    /// </summary>
    public const string BinaryManifestSignatureUrl = "https://releases.netclaw.dev/manifest.json.sig";

    /// <summary>
    /// HTTP timeout for binary feed manifest fetches.
    /// Slightly longer than skill feed since binary manifests may be larger.
    /// </summary>
    public static readonly TimeSpan BinaryFeedHttpTimeout = TimeSpan.FromSeconds(10);
}

// -----------------------------------------------------------------------
// <copyright file="InboxWriter.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Security;

namespace Netclaw.Actors.Protocol;

/// <summary>
/// Writes inbound attachment bytes into a session's <c>inbox/</c>
/// subdirectory with filesystem-level collision suffixing and atomic
/// moves. Channel adapters call this from their ingress pipeline
/// after the attachment has been downloaded, content-scanned, and
/// audience-gated. Callers are responsible for ensuring the directory
/// exists (use <see cref="SessionDirectoryHelper.GetOrCreateInboxDirectory"/>).
/// </summary>
public static class InboxWriter
{
    /// <summary>
    /// Maximum number of collision-resolution suffixes attempted before
    /// giving up. A single session with 99 same-named files is already
    /// pathological; higher counts indicate a misconfiguration or
    /// abuse.
    /// </summary>
    public const int MaxCollisionSuffix = 99;

    /// <summary>
    /// Thrown when collision-resolution suffixing exhausts
    /// <see cref="MaxCollisionSuffix"/> attempts and no free filename
    /// remains. Channel adapters SHALL translate this into a loud,
    /// user-visible rejection reply rather than silently dropping the
    /// attachment.
    /// </summary>
    public sealed class CollisionExhaustedException(string baseName)
        : InvalidOperationException(
            $"Exhausted {MaxCollisionSuffix} collision suffixes for filename '{baseName}' in inbox/");

    /// <summary>
    /// Reserves a unique path in <paramref name="inboxDir"/> for the
    /// given sanitized filename. If the filename already exists on
    /// disk, tries <c>foo_1.ext</c>, <c>foo_2.ext</c>, … up to
    /// <see cref="MaxCollisionSuffix"/>. Returns the full path of the
    /// reserved slot. Callers SHALL move a complete file to this path.
    /// Reservation is a best-effort
    /// check against the filesystem at call time; concurrent writers
    /// in the same session would race, but channel binding actors
    /// process inbound messages serially, so collisions here are
    /// cross-turn only.
    /// </summary>
    public static string ReserveUniquePath(string inboxDir, string safeFilename)
    {
        if (string.IsNullOrWhiteSpace(safeFilename))
            throw new ArgumentException("safeFilename must be non-empty", nameof(safeFilename));

        var candidate = Path.Combine(inboxDir, safeFilename);
        if (!File.Exists(candidate))
            return candidate;

        var nameOnly = Path.GetFileNameWithoutExtension(safeFilename);
        var extension = Path.GetExtension(safeFilename);

        for (var i = 1; i <= MaxCollisionSuffix; i++)
        {
            var suffixed = $"{nameOnly}_{i}{extension}";
            var full = Path.Combine(inboxDir, suffixed);
            if (!File.Exists(full))
                return full;
        }

        throw new CollisionExhaustedException(safeFilename);
    }

    /// <summary>
    /// Moves an existing temp file into the inbox with filename sanitization
    /// and collision resolution. Used by the streaming download path where the
    /// file is already fully written to a temp path in the same directory.
    /// The move is an atomic rename (same filesystem guaranteed by caller).
    /// </summary>
    public static string SanitizeReserveAndMove(
        string inboxDir,
        string rawFilename,
        string sourceTempPath)
    {
        var safeName = FilenameSanitizer.Sanitize(rawFilename);
        var targetPath = ReserveUniquePath(inboxDir, safeName);
        File.Move(sourceTempPath, targetPath);
        return targetPath;
    }
}

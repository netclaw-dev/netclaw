// -----------------------------------------------------------------------
// <copyright file="AtomicFile.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Runtime.InteropServices;

namespace Netclaw.Configuration;

/// <summary>
/// Atomic file writes for config, secrets, and the paired-device registry. Content is written
/// to a sibling temporary file, flushed to disk, optionally permission-hardened, and then renamed
/// over the destination. The rename is atomic on POSIX (<c>rename(2)</c>) and Windows
/// (<c>MoveFileEx</c> replace), so a crash, an interrupted write, or a concurrent reader can never
/// observe a partially-written or truncated file — the destination is always either the old content
/// or the complete new content. Last-writer-wins between two concurrent writers is acceptable
/// (callers that must not race serialize their writes separately); this type only guarantees that
/// no write ever corrupts the file.
/// </summary>
public static class AtomicFile
{
    /// <summary>
    /// Write <paramref name="contents"/> to <paramref name="path"/> atomically. Parent directories
    /// are created as needed. When <paramref name="hardenTempPermissions"/> is supplied it runs on
    /// the temporary file BEFORE the rename, so the destination is never momentarily exposed with
    /// looser permissions than the final file.
    /// </summary>
    public static void WriteAllText(string path, string contents, Action<string>? hardenTempPermissions = null)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        // Temp lives in the same directory as the destination so File.Move is a same-filesystem
        // atomic rename rather than a copy+delete (which would not be atomic across volumes).
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(contents);
                writer.Flush();
                stream.Flush(flushToDisk: true); // fsync the new content before it replaces the old file
            }

            hardenTempPermissions?.Invoke(temp);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            // Failure before the rename leaves the destination untouched; clean up the temp so a
            // partial write never lingers next to the real file. Cleanup is best-effort — a delete
            // failure must not mask the original write exception, which we rethrow.
            TryDeleteTemp(temp);
            throw;
        }
    }

    /// <summary>
    /// Write <paramref name="contents"/> to <paramref name="path"/> atomically.
    /// The method observes cancellation before it replaces the destination.
    /// </summary>
    public static async Task WriteAllTextAsync(
        string path,
        string contents,
        Action<string> hardenTempPermissions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hardenTempPermissions);
        cancellationToken.ThrowIfCancellationRequested();

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var streamOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 4096,
                Options = FileOptions.Asynchronous,
            };
            if (!OperatingSystem.IsWindows())
                streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            await using (var stream = new FileStream(temp, streamOptions))
            await using (var writer = new StreamWriter(stream))
            {
                await writer.WriteAsync(contents.AsMemory(), cancellationToken);
                await writer.FlushAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            hardenTempPermissions(temp);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDeleteTemp(temp);
            throw;
        }
    }

    /// <summary>
    /// Calls <paramref name="write"/> with the file that <paramref name="path"/> means. A symbolic link is followed,
    /// so the file it points at is rewritten and the link stays a link. When the target cannot take a new file, see
    /// <see cref="CanReplaceLink"/>, the link itself is replaced. Any other write error is thrown: a replaced link
    /// is detached from its file, and a full disk is no reason for that.
    /// </summary>
    internal static void WriteThroughLink(string path, Action<string> write)
    {
        ArgumentNullException.ThrowIfNull(write);

        // ResolveLinkTarget is wrong for a relative target in a linked folder: it removes the ".." first.
        var target = new FileInfo(path).LinkTarget is null ? path : HomeIdentity.Canonical(path);
        try
        {
            write(target);
        }
        catch (Exception ex) when (target != path && CanReplaceLink(ex))
        {
            write(path);
        }
    }

    /// <summary>Replaces the text of a file. The file keeps its Unix mode, and a symbolic link stays a link.</summary>
    internal static void ReplaceText(string path, string contents)
        => WriteThroughLink(path, file => WriteAllText(file, contents, temp => CopyUnixMode(file, temp)));

    // .NET on Unix puts the errno in IOException.HResult. These values are the same on Linux and macOS.
    private const int BusyErrno = 16;
    private const int ReadOnlyFileSystemErrno = 30;

    /// <summary>
    /// True for the write errors that mean the link's target cannot take the file: permission
    /// denied, a read-only file system, or a busy file (a single-file bind mount).
    /// </summary>
    internal static bool CanReplaceLink(Exception ex)
        => ex is UnauthorizedAccessException
           || (ex is IOException { HResult: BusyErrno or ReadOnlyFileSystemErrno } && !OperatingSystem.IsWindows());

    // Deletes a leftover temp file, returning whether it succeeded. The expected IO/access failures
    // are turned into a false result rather than propagating, so a failed cleanup never masks a more
    // important exception that is already in flight at the call site.
    private static bool TryDeleteTemp(string temp)
    {
        if (!File.Exists(temp))
            return true;

        try
        {
            File.Delete(temp);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Gives <paramref name="temp"/> the permission bits of <paramref name="source"/> when that file
    /// exists (Linux/macOS). Pass it as the harden callback so a rewrite does not widen the mode of a
    /// file an operator made owner-only, for example a netclaw.json that holds a token.
    /// </summary>
    public static void CopyUnixMode(string source, string temp)
    {
        if (!OperatingSystem.IsWindows() && File.Exists(source))
            File.SetUnixFileMode(temp, File.GetUnixFileMode(source));
    }

    /// <summary>
    /// Restrict a file to owner-only read/write (chmod 600) on Linux/macOS; a no-op on Windows,
    /// which relies on user-profile ACLs. Pass as the harden callback to <see cref="WriteAllText"/>
    /// when writing secrets.json or devices.json so those files are never group/world-readable.
    /// </summary>
    public static void HardenOwnerOnly(string path)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && File.Exists(path))
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}

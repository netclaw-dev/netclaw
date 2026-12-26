// -----------------------------------------------------------------------
// <copyright file="SecretsFileWriter.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Netclaw.Configuration.Secrets;

namespace Netclaw.Configuration;

/// <summary>
/// Centralizes all writes to secrets.json, enforcing owner-only file permissions
/// on Unix systems (chmod 600). On Windows, relies on user-profile ACLs.
/// When an <see cref="ISecretsProtector"/> is provided, encrypts all plaintext
/// string leaf values in the JSON tree except the one that <see cref="IsPlaintextLeaf"/>
/// names (values already prefixed with <c>ENC:</c> are skipped — idempotent).
/// </summary>
public static class SecretsFileWriter
{
    private static readonly TimeSpan SecretsLockTimeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions DefaultJsonOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>
    /// Write JSON content to the secrets file, creating parent directories as needed.
    /// On Linux/macOS, the file is set to owner-only read/write (chmod 600).
    /// </summary>
    public static void Write(string secretsPath, string json, ISecretsProtector protector)
    {
        using var secretsLock = AcquireSecretsLock(secretsPath, CancellationToken.None);
        WriteUnlocked(secretsPath, json, protector);
    }

    /// <summary>
    /// Read the latest secrets document and replace it while holding a path-scoped lock.
    /// Returning a null updated root leaves the file unchanged. A secret that cannot be decrypted, for example
    /// after the key files are lost, keeps its <c>ENC:</c> text, so an operator can still save a new value.
    /// </summary>
    /// <remarks>
    /// Do not use this to read a secret: it needs a config folder that can take the lock file, and it does not
    /// report an unreadable value. Use <see cref="DecryptJsonLeaves"/>.
    /// </remarks>
    public static TResult Update<TResult>(
        string secretsPath,
        Func<JsonObject, bool, (JsonObject? UpdatedRoot, TResult Result)> update,
        ISecretsProtector protector,
        JsonSerializerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);

        using var secretsLock = AcquireSecretsLock(secretsPath, cancellationToken);
        var fileExists = File.Exists(secretsPath);
        var root = fileExists
            ? ReadUnlocked(secretsPath, protector)
            : [];

        var outcome = update(root, fileExists);
        if (outcome.UpdatedRoot is not null)
            WriteUnlocked(secretsPath, outcome.UpdatedRoot.ToJsonString(options ?? DefaultJsonOptions), protector);

        return outcome.Result;
    }

    private static JsonObject ReadUnlocked(string secretsPath, ISecretsProtector protector)
    {
        ArgumentNullException.ThrowIfNull(protector);
        var root = ConfigJson.ParseSecrets(File.ReadAllText(secretsPath));
        DecryptNode(root, secret =>
        {
            try
            {
                return protector.Unprotect(secret);
            }
            catch (CryptographicException)
            {
                return secret;
            }
        });
        return root;
    }

    private static void WriteUnlocked(string secretsPath, string json, ISecretsProtector protector)
    {
        ArgumentNullException.ThrowIfNull(protector);
        json = EncryptJsonLeaves(json, protector);

        // A secret beside the same secret in colon form, such as "Providers:my:ApiKey", is a duplicate, and the
        // daemon would not start. When the old text does not load either, this write can be the repair.
        if (ConfigJson.FindLoadError(json) is not null
            && (!File.Exists(secretsPath) || ConfigJson.FindLoadError(File.ReadAllText(secretsPath)) is null))
        {
            ConfigJson.RequireLoads(json, Path.GetFileName(secretsPath));
        }

        // Atomic rename, with owner-only perms applied to the temp BEFORE it becomes the
        // destination so secrets.json is never momentarily world-readable.
        AtomicFile.WriteThroughLink(secretsPath, file => AtomicFile.WriteAllText(file, json, hardenTempPermissions: SetOwnerOnlyPermissions));
    }

    /// <summary>
    /// Serialize a dictionary to JSON and write it to the secrets file with hardened permissions.
    /// </summary>
    public static void Write(string secretsPath, Dictionary<string, object> secrets,
        ISecretsProtector protector, JsonSerializerOptions? options = null)
    {
        var json = JsonSerializer.Serialize(secrets, options ?? DefaultJsonOptions);
        Write(secretsPath, json, protector);
    }

    // <secrets-plaintext-leaf>
    /// <summary>
    /// Policy data. The one secrets.json leaf that stays unencrypted is
    /// <c>Providers.&lt;name&gt;.OAuthTokenExpiry</c>: a JSON path of exactly three segments.
    /// The daemon binds it to <see cref="ProviderEntry.OAuthTokenExpiry"/> through a plain JSON
    /// configuration source, and the binder cannot read <c>ENC:</c> ciphertext as a date.
    /// The value is refresh timing, not a credential. Segments match without case, as the binder does.
    /// Every other leaf, at any depth or under any other section, is encrypted.
    /// </summary>
    public static bool IsPlaintextLeaf(IReadOnlyList<string> path)
    {
        // The count has its own statement. Stryker rolls back the whole statement when its
        // Count() to Sum() mutant does not compile, and the length mutant would go with it.
        var segmentCount = path.Count;
        if (segmentCount != 3)
            return false;

        return string.Equals(path[0], "Providers", StringComparison.OrdinalIgnoreCase)
               && string.Equals(path[2], "OAuthTokenExpiry", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldEncrypt(string value, IReadOnlyList<string> path)
        => !ISecretsProtector.IsEncrypted(value) && !IsPlaintextLeaf(path);
    // </secrets-plaintext-leaf>

    /// <summary>
    /// Walk a JSON tree and encrypt all non-<c>ENC:</c> string leaf values.
    /// Already-encrypted values are left untouched (idempotent).
    /// </summary>
    private static string EncryptJsonLeaves(string json, ISecretsProtector protector)
    {
        var node = JsonNode.Parse(json);
        if (node is null)
            return json;

        EncryptNode(node, protector, []);
        return node.ToJsonString(DefaultJsonOptions);
    }

    /// <summary>
    /// Walk a JSON tree and decrypt all <c>ENC:</c>-prefixed string leaf values.
    /// Non-encrypted values are left untouched (idempotent).
    /// </summary>
    public static string DecryptJsonLeaves(string json, ISecretsProtector protector)
    {
        var node = ConfigJson.Parse(json);
        DecryptNode(node, protector.Unprotect);
        return node.ToJsonString(DefaultJsonOptions);
    }

    /// <summary>
    /// Count encrypted vs plaintext string leaf values in a JSON document.
    /// </summary>
    public static (int Encrypted, int Plaintext) CountEncryptionStatus(string json)
    {
        // Read-only: comments and trailing commas load, as they do for the daemon.
        var node = ConfigJson.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        int encrypted = 0, plaintext = 0;
        CountNode(node, [], ref encrypted, ref plaintext);
        return (encrypted, plaintext);
    }

    private static void EncryptNode(JsonNode node, ISecretsProtector protector, List<string> path)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj.ToArray())
                {
                    path.Add(key);
                    if (child is JsonValue val && val.TryGetValue<string>(out var s))
                    {
                        if (ShouldEncrypt(s, path))
                            obj[key] = protector.Protect(s);
                    }
                    else if (child is not null)
                    {
                        EncryptNode(child, protector, path);
                    }

                    path.RemoveAt(path.Count - 1);
                }
                break;

            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                {
                    path.Add(i.ToString(CultureInfo.InvariantCulture));
                    var item = arr[i];
                    if (item is JsonValue val && val.TryGetValue<string>(out var s))
                    {
                        if (ShouldEncrypt(s, path))
                            arr[i] = protector.Protect(s);
                    }
                    else if (item is not null)
                    {
                        EncryptNode(item, protector, path);
                    }

                    path.RemoveAt(path.Count - 1);
                }
                break;
        }
    }

    private static void DecryptNode(JsonNode node, Func<string, string> decrypt)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj.ToArray())
                {
                    if (child is JsonValue val && val.TryGetValue<string>(out var s))
                    {
                        if (ISecretsProtector.IsEncrypted(s))
                            obj[key] = decrypt(s);
                    }
                    else if (child is not null)
                    {
                        DecryptNode(child, decrypt);
                    }
                }
                break;

            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                {
                    var item = arr[i];
                    if (item is JsonValue val && val.TryGetValue<string>(out var s))
                    {
                        if (ISecretsProtector.IsEncrypted(s))
                            arr[i] = decrypt(s);
                    }
                    else if (item is not null)
                    {
                        DecryptNode(item, decrypt);
                    }
                }
                break;
        }
    }

    private static void CountNode(JsonNode node, List<string> path, ref int encrypted, ref int plaintext)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj)
                {
                    path.Add(key);
                    if (child is JsonValue val && val.TryGetValue<string>(out var s))
                    {
                        // The exempt leaf is neither an encrypted secret nor an unencrypted one.
                        if (ISecretsProtector.IsEncrypted(s))
                            encrypted++;
                        else if (!IsPlaintextLeaf(path))
                            plaintext++;
                    }
                    else if (child is not null)
                    {
                        CountNode(child, path, ref encrypted, ref plaintext);
                    }

                    path.RemoveAt(path.Count - 1);
                }
                break;

            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                {
                    path.Add(i.ToString(CultureInfo.InvariantCulture));
                    var item = arr[i];
                    if (item is JsonValue val && val.TryGetValue<string>(out var s))
                    {
                        if (ISecretsProtector.IsEncrypted(s))
                            encrypted++;
                        else if (!IsPlaintextLeaf(path))
                            plaintext++;
                    }
                    else if (item is not null)
                    {
                        CountNode(item, path, ref encrypted, ref plaintext);
                    }

                    path.RemoveAt(path.Count - 1);
                }
                break;
        }
    }

    /// <summary>
    /// Set owner-only permissions (chmod 600) on Unix. No-op on Windows.
    /// </summary>
    internal static void SetOwnerOnlyPermissions(string path) => AtomicFile.HardenOwnerOnly(path);

    /// <summary>
    /// Serializes read-modify-write against one secrets file. The gate is for the threads of this process,
    /// and the lock file beside secrets.json is for the other processes, such as a CLI command during a token
    /// refresh of the daemon. The lock covers a change only when the caller uses <see cref="Update"/>: a
    /// <see cref="Write(string, string, ISecretsProtector)"/> of a copy that was read before can still lose data.
    /// </summary>
    private static IDisposable AcquireSecretsLock(string secretsPath, CancellationToken cancellationToken)
    {
        var path = ResolveFolderLink(secretsPath);
        var gate = Gates.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));
        if (!gate.Wait(SecretsLockTimeout, cancellationToken))
            throw new TimeoutException($"Timed out waiting to update secrets file '{secretsPath}'.");

        try
        {
            return new SecretsLock(gate, ApprovalStoreFileAccess.Instance.AcquireLock(path + ".lock", SecretsLockTimeout));
        }
        catch (Exception ex)
        {
            gate.Release();
            if (ex is ApprovalStoreException)
                throw new IOException($"Cannot lock '{path}.lock' to update the secrets: {ex.InnerException?.Message ?? ex.Message}", ex);
            throw;
        }
    }

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>
    /// Two spellings of the same file must share one lock, so a symlinked config directory
    /// does not hand concurrent writers separate locks and lose an update. Only the
    /// immediate parent is resolved; a symlink deeper in the path is not a shape
    /// <see cref="NetclawPaths"/> produces.
    /// </summary>
    private static string ResolveFolderLink(string secretsPath)
    {
        var fullPath = Path.GetFullPath(secretsPath);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException("Secrets path has no parent directory.");
        if (Directory.Exists(directory))
        {
            directory = new DirectoryInfo(directory).ResolveLinkTarget(returnFinalTarget: true)?.FullName
                        ?? directory;
        }

        return Path.Combine(directory, Path.GetFileName(fullPath));
    }

    private sealed class SecretsLock(SemaphoreSlim gate, FileStream lockFile) : IDisposable
    {
        public void Dispose()
        {
            lockFile.Dispose();
            gate.Release();
        }
    }
}

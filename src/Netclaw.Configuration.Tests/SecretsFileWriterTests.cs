// -----------------------------------------------------------------------
// <copyright file="SecretsFileWriterTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Netclaw.Configuration.Secrets;
using Netclaw.Tests.Utilities;
using Xunit;

namespace Netclaw.Configuration.Tests;

public sealed class SecretsFileWriterTests : IDisposable
{
    private readonly DisposableTempDir _dir = new();
    private readonly string _secretsPath;

    public SecretsFileWriterTests()
    {
        _secretsPath = Path.Combine(_dir.Path, "secrets.json");
    }

    public void Dispose()
    {
        _dir.Dispose();
    }

    [Fact]
    public void Write_creates_file_with_correct_content()
    {
        var json = """{"key": "value"}""";
        SecretsFileWriter.Write(_secretsPath, json, new NullSecretsProtector());

        Assert.True(File.Exists(_secretsPath));
        Assert.Contains("key", File.ReadAllText(_secretsPath), StringComparison.Ordinal);
    }

    [Fact]
    public void Write_sets_chmod_600_on_linux()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return; // Skip on Windows

        SecretsFileWriter.Write(_secretsPath, """{"test": true}""", new NullSecretsProtector());

        var mode = File.GetUnixFileMode(_secretsPath);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
    }

    // An operator can keep secrets.json in another folder and link to it. A save must change that file, not detach it.
    [Fact]
    public void A_save_through_a_symbolic_link_changes_the_target_and_keeps_the_link()
    {
        if (OperatingSystem.IsWindows())
            return; // a symbolic link needs a privilege there

        var target = LinkTheSecretsFile("""{"Slack": {"BotToken": "old"}}""");

        SecretsFileWriter.Write(_secretsPath, """{"Slack": {"BotToken": "new"}}""", new NullSecretsProtector());

        Assert.Equal(target, new FileInfo(_secretsPath).LinkTarget);
        Assert.Equal("new", JsonNode.Parse(File.ReadAllText(target))!["Slack"]!["BotToken"]!.GetValue<string>());
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(target));
        Assert.Equal([target], Directory.GetFiles(Path.GetDirectoryName(target)!));
    }

    // GNU stow makes this layout. The ".." of the link starts at the real folder, not at the linked one.
    [Fact]
    public void A_save_through_a_relative_link_in_a_linked_folder_changes_the_file_that_the_daemon_reads()
    {
        if (OperatingSystem.IsWindows())
            return; // a symbolic link needs a privilege there

        var dotfiles = Path.Combine(_dir.Path, "dotfiles", "netclaw", "config");
        var home = Path.Combine(_dir.Path, "home");
        Directory.CreateDirectory(dotfiles);
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(Path.Combine(_dir.Path, "dotfiles", "private"));
        File.WriteAllText(Path.Combine(_dir.Path, "dotfiles", "private", "secrets.json"), """{"key": "old"}""");
        File.CreateSymbolicLink(Path.Combine(dotfiles, "secrets.json"), Path.Combine("..", "..", "private", "secrets.json"));
        Directory.CreateSymbolicLink(Path.Combine(home, "config"), dotfiles);
        var secretsPath = Path.Combine(home, "config", "secrets.json");

        SecretsFileWriter.Write(secretsPath, """{"key": "new"}""", new NullSecretsProtector());

        Assert.Contains("new", File.ReadAllText(secretsPath), StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_dir.Path, "private")));
    }

    // For example a secret that a container mounts read-only. The save replaces the link, as it does for netclaw.json.
    [Fact]
    public void A_save_replaces_a_symbolic_link_to_a_folder_that_is_read_only()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
            return; // needs POSIX permissions and a non-root user

        var target = LinkTheSecretsFile("""{"key": "old"}""");
        var folder = Path.GetDirectoryName(target)!;
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            SecretsFileWriter.Write(_secretsPath, """{"key": "new"}""", new NullSecretsProtector());
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Null(new FileInfo(_secretsPath).LinkTarget);
        Assert.Contains("new", File.ReadAllText(_secretsPath), StringComparison.Ordinal);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_secretsPath));
        Assert.Contains("old", File.ReadAllText(target), StringComparison.Ordinal);
    }

    private string LinkTheSecretsFile(string json)
    {
        var target = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir.Path, "dotfiles")).FullName, "netclaw-secrets.json");
        File.WriteAllText(target, json);
        File.CreateSymbolicLink(_secretsPath, target);
        return target;
    }

    [Fact]
    public void Write_creates_parent_directories()
    {
        var nestedPath = Path.Combine(_dir.Path, "nested", "deep", "secrets.json");
        SecretsFileWriter.Write(nestedPath, """{}""", new NullSecretsProtector());

        Assert.True(File.Exists(nestedPath));
    }

    [Fact]
    public void Write_with_protector_encrypts_leaf_values()
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        var protector = SecretsProtection.CreateProtector(paths);

        var json = """{"ApiKey": "sk-secret123", "Nested": {"Token": "tok-abc"}}""";
        SecretsFileWriter.Write(_secretsPath, json, protector);

        var result = File.ReadAllText(_secretsPath);
        Assert.DoesNotContain("sk-secret123", result, StringComparison.Ordinal);
        Assert.DoesNotContain("tok-abc", result, StringComparison.Ordinal);
        Assert.Contains("ENC:", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Write_with_protector_does_not_double_encrypt()
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        var protector = SecretsProtection.CreateProtector(paths);

        var json = """{"ApiKey": "sk-secret123"}""";

        // Encrypt once
        SecretsFileWriter.Write(_secretsPath, json, protector);
        var firstPass = File.ReadAllText(_secretsPath);

        // Encrypt again (should be idempotent)
        SecretsFileWriter.Write(_secretsPath, firstPass, protector);
        var secondPass = File.ReadAllText(_secretsPath);

        Assert.Equal(firstPass, secondPass);
    }

    [Fact]
    public void DecryptJsonLeaves_round_trips_with_encrypt()
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        var protector = SecretsProtection.CreateProtector(paths);

        var json = """{"ApiKey": "sk-secret123", "Nested": {"Token": "tok-abc", "Expiry": "2026-03-21"}}""";

        // Encrypt via Write
        SecretsFileWriter.Write(_secretsPath, json, protector);
        var encrypted = File.ReadAllText(_secretsPath);
        Assert.Contains("ENC:", encrypted, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-secret123", encrypted, StringComparison.Ordinal);

        // Decrypt
        var decrypted = SecretsFileWriter.DecryptJsonLeaves(encrypted, protector);
        Assert.Contains("sk-secret123", decrypted, StringComparison.Ordinal);
        Assert.Contains("tok-abc", decrypted, StringComparison.Ordinal);
        Assert.Contains("2026-03-21", decrypted, StringComparison.Ordinal);
        Assert.DoesNotContain("ENC:", decrypted, StringComparison.Ordinal);
    }

    [Fact]
    public void DecryptJsonLeaves_leaves_plaintext_untouched()
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        var protector = SecretsProtection.CreateProtector(paths);

        var json = """{"plain": "hello", "nested": {"also_plain": "world"}}""";
        var result = SecretsFileWriter.DecryptJsonLeaves(json, protector);

        Assert.Contains("hello", result, StringComparison.Ordinal);
        Assert.Contains("world", result, StringComparison.Ordinal);
    }

    [Fact]
    public void CountEncryptionStatus_counts_correctly()
    {
        var json = """{"plain": "hello", "encrypted": "ENC:abc123", "nested": {"also_plain": "world"}}""";
        var (encrypted, plaintext) = SecretsFileWriter.CountEncryptionStatus(json);

        Assert.Equal(1, encrypted);
        Assert.Equal(2, plaintext);
    }

    [Fact]
    public void CountEncryptionStatus_empty_json_returns_zero()
    {
        var (encrypted, plaintext) = SecretsFileWriter.CountEncryptionStatus("{}");
        Assert.Equal(0, encrypted);
        Assert.Equal(0, plaintext);
    }

    private const string Expiry = "2026-06-01T01:00:00.0000000+00:00";

    [Fact]
    public void Write_keeps_a_provider_token_expiry_unencrypted()
    {
        SecretsFileWriter.Write(_secretsPath, $$"""
            {
              "Providers": { "copilot": { "OAuthTokenExpiry": "{{Expiry}}", "OAuthRefreshToken": "refresh-1", "OAuthAccessToken": "access-1", "ApiKey": "sk-1", "OAuthAccountId": "acct-1" } },
              "providers": { "Work": { "oauthtokenexpiry": "{{Expiry}}" } },
              "Other": { "copilot": { "OAuthTokenExpiry": null } }
            }
            """, new PrefixProtector());

        var root = JsonNode.Parse(File.ReadAllText(_secretsPath))!.AsObject();
        var entry = root["Providers"]!["copilot"]!.AsObject();
        Assert.Equal(Expiry, entry["OAuthTokenExpiry"]!.GetValue<string>());
        Assert.Equal("ENC:refresh-1", entry["OAuthRefreshToken"]!.GetValue<string>());
        Assert.Equal("ENC:access-1", entry["OAuthAccessToken"]!.GetValue<string>());
        Assert.Equal("ENC:acct-1", entry["OAuthAccountId"]!.GetValue<string>());
        Assert.Equal("ENC:sk-1", entry["ApiKey"]!.GetValue<string>());
        Assert.Equal(Expiry, root["providers"]!["Work"]!["oauthtokenexpiry"]!.GetValue<string>());
        Assert.Null(root["Other"]!["copilot"]!["OAuthTokenExpiry"]);
    }

    [Theory]
    [InlineData("""{"McpOAuthTokens":{"srv":{"ExpiresAt":"X"}}}""", "McpOAuthTokens.srv.ExpiresAt")]
    [InlineData("""{"OAuthTokenExpiry":"X"}""", "OAuthTokenExpiry")]
    [InlineData("""{"Providers":{"OAuthTokenExpiry":"X"}}""", "Providers.OAuthTokenExpiry")]
    [InlineData("""{"Providers":{"copilot":{"VendorOptions":{"OAuthTokenExpiry":"X"}}}}""", "Providers.copilot.VendorOptions.OAuthTokenExpiry")]
    [InlineData("""{"Channels":{"copilot":{"OAuthTokenExpiry":"X"}}}""", "Channels.copilot.OAuthTokenExpiry")]
    [InlineData("""{"Providers":{"copilot":{"Tags":["OAuthTokenExpiry"]}}}""", "Providers.copilot.Tags.0")]
    [InlineData("""{"Providers:copilot:OAuthTokenExpiry":"X"}""", "Providers:copilot:OAuthTokenExpiry")]
    [InlineData("""{"Providers":{"copilot":{"OAuthRefreshToken":"X"}}}""", "Providers.copilot.OAuthRefreshToken")]
    public void Write_encrypts_every_other_leaf(string json, string leafPath)
    {
        SecretsFileWriter.Write(_secretsPath, json, new PrefixProtector());

        JsonNode? node = JsonNode.Parse(File.ReadAllText(_secretsPath));
        // A flattened root key is one segment, so it is not split.
        var segments = leafPath.Contains(':', StringComparison.Ordinal) ? new[] { leafPath } : leafPath.Split('.');
        foreach (var segment in segments)
        {
            node = node is JsonArray array
                ? array[int.Parse(segment, System.Globalization.CultureInfo.InvariantCulture)]
                : node![segment];
        }

        Assert.Equal("ENC:", node!.GetValue<string>()[..4]);
    }

    // The daemon does not start with the same secret in two forms.
    [Fact]
    public void Write_refuses_a_text_that_the_daemon_cannot_load()
    {
        SecretsFileWriter.Write(_secretsPath, """{"Slack:BotToken":"old"}""", new PrefixProtector());
        var before = File.ReadAllText(_secretsPath);

        var error = Assert.Throws<ConfigWriteRefusedException>(() => SecretsFileWriter.Update(_secretsPath, (root, _) =>
        {
            root["Slack"] = new JsonObject { ["BotToken"] = "new" };
            return (root, 0);
        }, new PrefixProtector(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("Slack:BotToken", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(_secretsPath));
    }

    // The file has two duplicates, and one command can remove one of them.
    [Fact]
    public void Write_can_repair_one_of_two_duplicates()
    {
        File.WriteAllText(_secretsPath, """{"A":{"X":"1","Y":"1"},"A:X":"2","A:Y":"2"}""");

        SecretsFileWriter.Update(_secretsPath, (root, _) =>
        {
            root.Remove("A:X");
            return (root, 0);
        }, new PrefixProtector(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(JsonNode.Parse(File.ReadAllText(_secretsPath))!.AsObject().ContainsKey("A:X"));
    }

    [Fact]
    public void Write_leaves_an_encrypted_token_expiry_as_it_is()
    {
        SecretsFileWriter.Write(_secretsPath,
            """{"Providers":{"copilot":{"OAuthTokenExpiry":"ENC:abc"}}}""", new PrefixProtector());

        var entry = JsonNode.Parse(File.ReadAllText(_secretsPath))!["Providers"]!["copilot"]!;
        Assert.Equal("ENC:abc", entry["OAuthTokenExpiry"]!.GetValue<string>());
    }

    [Fact]
    public void Update_saves_an_encrypted_token_expiry_from_an_old_write_unencrypted()
    {
        File.WriteAllText(_secretsPath,
            """{"Providers":{"copilot":{"OAuthTokenExpiry":"ENC:2026-06-01T01:00:00.0000000+00:00"}}}""");
        string? seen = null;

        SecretsFileWriter.Update(_secretsPath, (root, _) =>
        {
            seen = root["Providers"]!["copilot"]!["OAuthTokenExpiry"]!.GetValue<string>();
            return (root, 0);
        }, new PrefixProtector(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(Expiry, seen);
        var entry = JsonNode.Parse(File.ReadAllText(_secretsPath))!["Providers"]!["copilot"]!;
        Assert.Equal(Expiry, entry["OAuthTokenExpiry"]!.GetValue<string>());
    }

    [Fact]
    public void CountEncryptionStatus_does_not_count_the_token_expiry_as_plaintext()
    {
        var (encrypted, plaintext) = SecretsFileWriter.CountEncryptionStatus(
            $$$$"""{"Providers":{"copilot":{"OAuthTokenExpiry":"{{{{Expiry}}}}","OAuthRefreshToken":"ENC:x","Other":"plain"}}}""");

        Assert.Equal(1, encrypted);
        Assert.Equal(1, plaintext);
    }

    /// <summary>Marks each protected value with the real <c>ENC:</c> prefix. No key, so the tests read the plaintext back.</summary>
    private sealed class PrefixProtector : ISecretsProtector
    {
        public string Protect(string plaintext) => "ENC:" + plaintext;
        public string Unprotect(string ciphertext) => ciphertext["ENC:".Length..];
    }

    // The lock file works between processes: a second handle gets the same answer as a second process.
    [Fact]
    public void Update_keeps_other_processes_out_until_the_new_file_is_in_place()
    {
        // Another process can use another spelling of the config folder.
        var spelling = _secretsPath;
        if (!OperatingSystem.IsWindows()) // a symbolic link needs a privilege there
        {
            var link = Path.Combine(_dir.Path, "link");
            Directory.CreateSymbolicLink(link, Path.GetDirectoryName(_secretsPath)!);
            spelling = Path.Combine(link, Path.GetFileName(_secretsPath));
        }

        SecretsFileWriter.Update(spelling, (root, _) =>
        {
            Assert.Throws<ApprovalStoreException>(TakeLockOfAnotherProcess);
            root["Slack"] = "new";
            return (root, 0);
        }, new PrefixProtector(), cancellationToken: TestContext.Current.CancellationToken);

        TakeLockOfAnotherProcess();
    }

    [Fact]
    public void Write_and_update_without_the_lock_fail_and_change_nothing()
    {
        File.WriteAllText(_secretsPath, """{"Slack":"old"}""");
        // No process can lock a folder, so the writer does not wait.
        Directory.CreateDirectory(_secretsPath + ".lock");

        Assert.Throws<IOException>(() => SecretsFileWriter.Write(_secretsPath, """{"Slack":"new"}""", new PrefixProtector()));
        Assert.Throws<IOException>(() => SecretsFileWriter.Update(_secretsPath, (_, _) => (new JsonObject(), 0),
            new PrefixProtector(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("""{"Slack":"old"}""", File.ReadAllText(_secretsPath));
    }

    [Fact]
    public void A_lock_that_another_process_holds_is_worth_a_wait()
    {
        var lockPath = _secretsPath + ".lock";
        var wait = TimeSpan.FromMilliseconds(200);
        using var held = ApprovalStoreFileAccess.Instance.AcquireLock(lockPath, TimeSpan.Zero);
        var clock = Stopwatch.StartNew();

        Assert.Throws<ApprovalStoreException>(() => ApprovalStoreFileAccess.Instance.AcquireLock(lockPath, wait));

        // The system clock that measures the wait has steps of up to 16 ms.
        Assert.True(clock.Elapsed > wait / 2, $"The wait took only {clock.Elapsed}.");
    }

    // Only a lock that another process holds is worth a wait. A read-only file system, for example, stays read-only.
    [Fact]
    public async Task A_lock_file_that_cannot_exist_fails_without_a_wait()
    {
        var tooLong = Path.Combine(_dir.Path, new string('a', 300));

        await Assert.ThrowsAsync<ApprovalStoreException>(() => Task
            .Run(() => ApprovalStoreFileAccess.Instance.AcquireLock(tooLong, TimeSpan.FromSeconds(20)), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    // The key files can be lost. Then the operator must be able to save a new value.
    [Fact]
    public void Update_keeps_a_secret_that_cannot_be_decrypted()
    {
        var paths = new NetclawPaths(_dir.Path);
        paths.EnsureDirectoriesExist();
        File.WriteAllText(_secretsPath, """{"Slack":"ENC:lost","Discord":"ENC:lost"}""");

        SecretsFileWriter.Update(_secretsPath, (root, _) =>
        {
            root["Slack"] = "new";
            return (root, 0);
        }, SecretsProtection.CreateProtector(paths), cancellationToken: TestContext.Current.CancellationToken);

        var saved = JsonNode.Parse(File.ReadAllText(_secretsPath))!;
        Assert.NotEqual("ENC:lost", saved["Slack"]!.GetValue<string>());
        Assert.Equal("ENC:lost", saved["Discord"]!.GetValue<string>());
    }

    private void TakeLockOfAnotherProcess()
        => ApprovalStoreFileAccess.Instance.AcquireLock(_secretsPath + ".lock", TimeSpan.Zero).Dispose();

    [Fact]
    public void Update_when_file_replacement_fails_propagates_and_keeps_previous_content()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return;

        SecretsFileWriter.Write(_secretsPath, """{"Existing":"keep"}""", new NullSecretsProtector());
        var before = File.ReadAllText(_secretsPath);
        var originalMode = File.GetUnixFileMode(_dir.Path);

        try
        {
            File.SetUnixFileMode(_dir.Path, UnixFileMode.UserRead | UnixFileMode.UserExecute);

            Assert.ThrowsAny<Exception>(() => SecretsFileWriter.Update<bool>(
                _secretsPath,
                (root, _) =>
                {
                    root["Existing"] = "lost";
                    return (root, true);
                },
                new NullSecretsProtector(),
                cancellationToken: TestContext.Current.CancellationToken));
        }
        finally
        {
            File.SetUnixFileMode(_dir.Path, originalMode);
        }

        Assert.Equal(before, File.ReadAllText(_secretsPath));
    }
}

// -----------------------------------------------------------------------
// <copyright file="ConfigStartupGapProcessTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Netclaw.Configuration;
using Netclaw.Daemon.Tests.Mcp;
using Netclaw.Tests.Utilities;
using Xunit;

namespace Netclaw.Daemon.Tests.Services;

// A cold daemon start must not share the runner with the parallel test pool.
// See McpSmokeChildProcessCollection for the measured failure.
[Collection(McpSmokeChildProcessCollection.Name)]
public sealed class ConfigStartupGapProcessTests
{
    public static TheoryData<string, StartupEdit> GapEdits => new()
    {
        { "changed_host", StartupEdit.Host },
        { "secrets_overlay", StartupEdit.NetclawEditWithSecretsOverlay },
        { "invalid_json", StartupEdit.InvalidJson }
    };

    [Theory]
    [MemberData(nameof(GapEdits))]
    public async Task Latest_config_reaches_the_real_host_across_watcher_start(string name, StartupEdit edit)
    {
        using var directory = new DisposableTempDir();
        var paths = new NetclawPaths(Path.Combine(directory.Path, "home"));
        var port = StandInDaemon.GetFreePort();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var token = deadline.Token;

        WriteConfig(paths, port, "127.0.0.1");
        await using var daemon = new OwnedDaemon(directory.Path, paths, port);
        await daemon.WaitForAsync(state => state.Starts == 1 && state.Watchers == 1, token);
        Assert.Equal("127.0.0.1", daemon.State.Host);
        Assert.Equal(1, await ReadGenerationAsync("127.0.0.1", port, token));

        await using (var gate = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = paths.SqliteDbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString()))
        {
            await gate.OpenAsync(token);
            await using (var mode = gate.CreateCommand())
            {
                mode.CommandText = "PRAGMA journal_mode=WAL";
                Assert.Equal("wal", await mode.ExecuteScalarAsync(token));
            }

            await using (var acquire = gate.CreateCommand())
            {
                acquire.CommandText = "BEGIN EXCLUSIVE";
                await acquire.ExecuteNonQueryAsync(token);
            }

            // WAL permits readers. Verify that this transaction excludes another writer before A starts.
            await AssertWalWriteGateAsync(gate.ConnectionString, token);
            WriteConfig(paths, port, "localhost");
            await daemon.WaitForAsync(state => state.Migrations == 2 || state.Rejections > 0, token);
            daemon.DrainEvents();
            Assert.Equal(0, daemon.State.Rejections);
            Assert.Equal(1, daemon.State.Watchers);
            Assert.Equal(1, daemon.State.Starts);

            // Program loaded A before this checkpoint. The memory schema UPDATE holds the new watcher behind the gate.
            ApplyEdit(paths, port, edit);

            await using var release = gate.CreateCommand();
            release.CommandText = "ROLLBACK";
            await release.ExecuteNonQueryAsync(token);
        }

        if (edit == StartupEdit.InvalidJson)
        {
            await daemon.WaitForAsync(state => state.Rejections == 1 && state.Starts == 2, token);
            Assert.Equal("localhost", daemon.State.Host);
            Assert.Equal(2, await ReadGenerationAsync("localhost", port, token));
            daemon.DrainEvents();
            Assert.Equal(2, daemon.State.Migrations);
            Assert.Equal(2, daemon.State.Watchers);
            Assert.Equal(2, daemon.State.Starts);
            Assert.Equal(1, daemon.State.Rejections);
            return;
        }

        const string expectedHost = "127.0.0.1";
        await daemon.WaitForAsync(state => (state.Host == expectedHost
            && state.Migrations >= 3 && state.Starts == state.Migrations)
            || state.Rejections > 0, token);
        Assert.Equal(0, daemon.State.Rejections);
        Assert.Equal(expectedHost, daemon.State.Host);
        var generation = await ReadGenerationAsync(expectedHost, port, token);
        Assert.True(generation >= 3, $"{name}: B must serve the readiness response after host generation A.");
        Assert.Equal(daemon.State.Migrations, generation);
        Assert.Equal(0, daemon.State.Rejections);
    }

    public enum StartupEdit
    {
        Host,
        NetclawEditWithSecretsOverlay,
        InvalidJson
    }

    private static void ApplyEdit(NetclawPaths paths, int port, StartupEdit edit)
    {
        switch (edit)
        {
            case StartupEdit.Host:
                WriteConfig(paths, port, "127.0.0.1");
                break;
            case StartupEdit.NetclawEditWithSecretsOverlay:
                // The config event must validate the higher-priority source too.
                WriteFile(paths.SecretsPath, """{ "Daemon": { "Host": "127.0.0.1" } }""");
                WriteFile(paths.NetclawConfigPath, File.ReadAllText(paths.NetclawConfigPath) + "\n// Gap edit\n");
                break;
            case StartupEdit.InvalidJson:
                WriteFile(paths.NetclawConfigPath, "{ invalid json");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(edit), edit, null);
        }
    }

    private static async Task AssertWalWriteGateAsync(string connectionString, CancellationToken token)
    {
        await using var probe = new SqliteConnection(connectionString);
        await probe.OpenAsync(token);
        await using var read = probe.CreateCommand();
        read.CommandText = "SELECT count(*) FROM schema_version";
        Assert.True(Convert.ToInt64(await read.ExecuteScalarAsync(token), CultureInfo.InvariantCulture) > 0);

        await using var write = probe.CreateCommand();
        write.CommandTimeout = 1;
        // A zero-row UPDATE still needs the write lock, as does the startup memory repair.
        write.CommandText = "UPDATE memory_documents SET recall_mode = recall_mode WHERE 0";
        var error = await Assert.ThrowsAsync<SqliteException>(() => write.ExecuteNonQueryAsync(token));
        Assert.Equal(5, error.SqliteErrorCode);
    }

    private static void WriteConfig(NetclawPaths paths, int port, string host)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(paths.NetclawConfigPath)!);
        var config = JsonSerializer.Serialize(new
        {
            configVersion = 1,
            Daemon = new { Host = host, Port = port },
            Memory = new { Enabled = false, Embeddings = new { Enabled = false } },
            SkillFeeds = new { Feeds = Array.Empty<object>() },
            ExternalSkills = new { Sources = Array.Empty<object>() },
            Logging = new { Console = new { Enabled = true } }
        });
        WriteFile(paths.NetclawConfigPath, config);
    }

    private static void WriteFile(string path, string content)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, content);
        File.Move(temporary, path, overwrite: true);
    }

    private static async Task<int> ReadGenerationAsync(string host, int port, CancellationToken token)
    {
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        using var response = await client.GetAsync($"http://{host}:{port}/api/health/ready", token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return int.Parse(Assert.Single(response.Headers.GetValues("X-Netclaw-Generation")), CultureInfo.InvariantCulture);
    }

    private sealed class OwnedDaemon : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly Channel<(string Signal, string At)> _events = Channel.CreateUnbounded<(string Signal, string At)>();
        private readonly Task _stdout;
        private readonly Task _stderr;
        private readonly Task _completion;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<string> _timeline = [];

        public LifecycleState State { get; private set; } = new(0, 0, 0, 0, "none");

        public OwnedDaemon(string directory, NetclawPaths paths, int port)
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "netclawd.dll"));
            foreach (var key in start.Environment.Keys.Where(key =>
                         key.StartsWith("NETCLAW_", StringComparison.OrdinalIgnoreCase)
                         || key.StartsWith("ASPNETCORE_", StringComparison.OrdinalIgnoreCase)
                         || key.StartsWith("OTEL_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            start.Environment["NETCLAW_HOME"] = paths.BasePath;
            start.Environment["NETCLAW_Daemon__Port"] = port.ToString(CultureInfo.InvariantCulture);
            start.Environment["HOME"] = directory;
            start.Environment["USERPROFILE"] = directory;
            start.Environment["XDG_CONFIG_HOME"] = Path.Combine(directory, ".config");
            start.Environment["DOTNET_NOLOGO"] = "1";
            foreach (var key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" })
                start.Environment[key] = "http://127.0.0.1:1";
            start.Environment["NO_PROXY"] = "127.0.0.1,localhost";
            start.Environment["no_proxy"] = start.Environment["NO_PROXY"];
            StandInDaemon.RequireDaemonBindPort(start.Environment);
            _process = Process.Start(start) ?? throw new InvalidOperationException("The test daemon did not start.");
            _stdout = ReadEventsAsync(_process.StandardOutput);
            _stderr = ReadEventsAsync(_process.StandardError);
            _completion = CompleteEventsAsync();
        }

        public async Task WaitForAsync(Func<LifecycleState, bool> predicate, CancellationToken token)
        {
            try
            {
                while (!predicate(State))
                    Apply(await _events.Reader.ReadAsync(token));
            }
            catch (ChannelClosedException closed)
            {
                var cause = closed.InnerException is null
                    ? "The daemon exited"
                    : $"The output reader failed ({closed.InnerException.Message})";
                Assert.Fail($"{cause} before the lifecycle checkpoint. {Describe()}");
            }
            catch (OperationCanceledException) when (!TestContext.Current.CancellationToken.IsCancellationRequested)
            {
                DrainEvents();
                Assert.Fail($"The daemon did not reach the lifecycle checkpoint. {Describe()}");
            }
        }

        private string Describe()
            => $"Counts and host: {State}; signals: {string.Join(", ", _timeline)}; now: {Elapsed()}; "
                + $"exit: {(_process.HasExited ? _process.ExitCode.ToString(CultureInfo.InvariantCulture) : "running")}.";

        private string Elapsed() => $"{_clock.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)}s";

        // The pipes reach end of file when the daemon exits. No signal can follow,
        // so a wait must fail at once and must not wait for the test deadline.
        private async Task CompleteEventsAsync()
        {
            try
            {
                await Task.WhenAll(_stdout, _stderr);
                await _process.WaitForExitAsync();
                _events.Writer.TryComplete();
            }
            catch (Exception error)
            {
                _events.Writer.TryComplete(error);
            }
        }

        public void DrainEvents()
        {
            while (_events.Reader.TryRead(out var signal))
                Apply(signal);
        }

        private void Apply((string Signal, string At) entry)
        {
            var signal = entry.Signal;
            _timeline.Add($"{signal}@{entry.At}");
            State = signal switch
            {
                "migration" => State with { Migrations = State.Migrations + 1 },
                "watcher" => State with { Watchers = State.Watchers + 1 },
                "started" => State with { Starts = State.Starts + 1 },
                "rejected" => State with { Rejections = State.Rejections + 1 },
                "shell" or "migrated" => State,
                _ => State with { Host = signal }
            };
        }

        private async Task ReadEventsAsync(StreamReader stream)
        {
            while (await stream.ReadLineAsync() is { } line)
            {
                // Keep only synthetic addresses and lifecycle signals. Do not retain daemon output.
                string? signal = null;
                if (line.Contains("Running SQLite schema migrations at", StringComparison.Ordinal))
                    signal = "migration";
                else if (line.Contains("Selected native shell", StringComparison.Ordinal))
                    signal = "shell";
                else if (line.Contains("SQLite schema migration complete", StringComparison.Ordinal))
                    signal = "migrated";
                else if (line.Contains("Config hot-reload watching:", StringComparison.Ordinal))
                    signal = "watcher";
                else if (line.Contains("Application started.", StringComparison.Ordinal))
                    signal = "started";
                else if (line.Contains("Config validation failed.", StringComparison.Ordinal))
                    signal = "rejected";
                else if (line.Contains("Now listening on:", StringComparison.Ordinal))
                    signal = new[] { "127.0.0.1", "localhost" }
                        .SingleOrDefault(host => line.Contains($"http://{host}:", StringComparison.Ordinal));

                if (signal is not null)
                    await _events.Writer.WriteAsync((signal, Elapsed()));
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await _process.WaitForExitAsync(timeout.Token);
                await _completion.WaitAsync(timeout.Token);
            }
            finally
            {
                _process.Dispose();
            }
        }
    }

    private sealed record LifecycleState(int Migrations, int Watchers, int Starts, int Rejections, string Host);
}

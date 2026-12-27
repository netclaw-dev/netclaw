// -----------------------------------------------------------------------
// <copyright file="UpdateCommandTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Net;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Netclaw.Cli.Daemon;
using Netclaw.Cli.Update;
using Netclaw.Configuration;
using Netclaw.Configuration.Feeds;
using Netclaw.Configuration.Security;
using Netclaw.Tests.Utilities;
using NSec.Cryptography;
using Xunit;

namespace Netclaw.Cli.Tests.Cli;

public sealed class UpdateCommandTests : IDisposable
{
    /// <summary>
    /// xunit.v3 <c>SkipUnless</c> hook for tests that simulate Windows
    /// file-lock failures by revoking directory write permission. The
    /// simulation is POSIX-only (<c>File.SetUnixFileMode</c>) and is
    /// ineffective for root, which bypasses directory permission bits.
    /// </summary>
    public static bool CanSimulateFileLock =>
        !OperatingSystem.IsWindows() && Environment.UserName != "root";

    private readonly DisposableTempDir _dir = new();
    private readonly NetclawPaths _paths;
    private readonly Key _testSigningKey;
    private readonly byte[] _testPublicKeyBlob;

    public UpdateCommandTests()
    {
        _paths = new NetclawPaths(_dir.Path);
        _paths.EnsureDirectoriesExist();

        _testSigningKey = Key.Create(SignatureAlgorithm.Ed25519,
            new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });

        var pubKeyRaw = _testSigningKey.Export(KeyBlobFormat.RawPublicKey);
        _testPublicKeyBlob = new byte[42];
        _testPublicKeyBlob[0] = 0x45;
        _testPublicKeyBlob[1] = 0x64;
        byte[] testKeyId = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];
        Array.Copy(testKeyId, 0, _testPublicKeyBlob, 2, 8);
        Array.Copy(pubKeyRaw, 0, _testPublicKeyBlob, 10, 32);

        MinisignVerifier.TestPublicKeyOverride = _testPublicKeyBlob;
        UpdateCheckService.ResetCache();
    }

    public void Dispose()
    {
        MinisignVerifier.TestPublicKeyOverride = null;
        UpdateCommand.TestHttpMessageHandlerFactory = null;
        UpdateCommand.TestDaemonProcessManagerFactory = null;
        UpdateCommand.TestSystemdUserServiceFactory = null;
        UpdateCheckService.ResetCache();
        _testSigningKey.Dispose();
        _dir.Dispose();
    }

    [Fact]
    public async Task StopDaemonForUpdateAsync_UsesSystemd_WhenServiceOwnsLifecycle()
    {
        var manager = new FakeDaemonUpdateProcessManager();
        manager.EnqueueStatus(Running());
        manager.EnqueueStatus(NotRunning());
        var runner = new FakeSystemCommandRunner();
        runner.Enqueue(Active());
        runner.Enqueue(MainPid("123\n"));
        runner.Enqueue(new SystemCommandResult(0, string.Empty));
        var systemd = CreateSystemdService(runner);

        var result = await UpdateCommand.StopDaemonForUpdateAsync(manager, systemd, Running());

        Assert.True(result.Success);
        Assert.Equal(UpdateDaemonOwner.SystemdUserService, result.Owner);
        Assert.Equal(
            [
                ("systemctl", "--user is-active netclaw.service"),
                ("systemctl", "--user show netclaw.service -p MainPID"),
                ("systemctl", "--user stop netclaw.service")
            ],
            runner.Commands);
        Assert.Equal(0, manager.StopCalls);
        Assert.Equal(0, manager.StartCalls);
    }

    [Fact]
    public async Task StopDaemonForUpdateAsync_StopsDetachedDaemon_WhenSystemdStopLeavesDaemonRunning()
    {
        var manager = new FakeDaemonUpdateProcessManager();
        manager.EnqueueStatus(Running());
        manager.EnqueueStatus(Running());
        var runner = new FakeSystemCommandRunner();
        runner.Enqueue(Active());
        runner.Enqueue(MainPid("123\n"));
        runner.Enqueue(new SystemCommandResult(0, string.Empty));
        var systemd = CreateSystemdService(runner);

        var result = await UpdateCommand.StopDaemonForUpdateAsync(manager, systemd, Running());

        Assert.True(result.Success);
        Assert.Equal(UpdateDaemonOwner.SystemdUserService, result.Owner);
        Assert.Equal(
            [
                ("systemctl", "--user is-active netclaw.service"),
                ("systemctl", "--user show netclaw.service -p MainPID"),
                ("systemctl", "--user stop netclaw.service")
            ],
            runner.Commands);
        Assert.Equal(1, manager.StopCalls);
        Assert.Equal("update", manager.StopReasons.Single());
    }

    [Fact]
    public async Task StopDaemonForUpdateAsync_Fails_WhenSystemdOwnershipIsUnknown()
    {
        var manager = new FakeDaemonUpdateProcessManager();
        manager.EnqueueStatus(Running());
        var runner = new FakeSystemCommandRunner();
        runner.Enqueue(new SystemCommandResult(1, "Failed to connect to bus"));
        var systemd = CreateSystemdService(runner);

        var result = await UpdateCommand.StopDaemonForUpdateAsync(manager, systemd, Running());

        Assert.False(result.Success);
        Assert.Equal(UpdateDaemonOwner.None, result.Owner);
        Assert.Contains("Could not determine", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(("systemctl", "--user stop netclaw.service"), runner.Commands);
        Assert.Equal(0, manager.StopCalls);
    }

    [Fact]
    public async Task StopDaemonForUpdateAsync_UsesDetachedLifecycle_WhenSystemdDoesNotOwnDaemon()
    {
        var manager = new FakeDaemonUpdateProcessManager();
        manager.EnqueueStatus(Running());
        var runner = new FakeSystemCommandRunner();
        runner.Enqueue(new SystemCommandResult(3, string.Empty));
        var systemd = CreateSystemdService(runner);

        var result = await UpdateCommand.StopDaemonForUpdateAsync(manager, systemd, Running());

        Assert.True(result.Success);
        Assert.Equal(UpdateDaemonOwner.DetachedProcess, result.Owner);
        Assert.DoesNotContain(("systemctl", "--user stop netclaw.service"), runner.Commands);
        Assert.Equal(1, manager.StopCalls);
        Assert.Equal("update", manager.StopReasons.Single());
    }

    [Fact]
    public async Task StopDaemonAsync_ReportsNotRunning_WithoutTouchingTheUnit_WhenNoDaemonRunsForAHomeOtherThanTheDefault()
    {
        // The unit may be serving the default home; a scratch home with nothing running has nothing to stop.
        var manager = new FakeDaemonUpdateProcessManager { StopResult = new DaemonResult.NotRunning("Daemon is not running.") };
        var runner = new FakeSystemCommandRunner();
        var systemd = CreateSystemdService(runner, Path.Combine(_dir.Path, "scratch-home"));

        var result = await UpdateCommand.StopDaemonAsync(manager, systemd, "cli-stop", TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Daemon is not running.", result.Message);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task StopDaemonAsync_ReportsNotRunning_WhenTheDefaultHomesUnitIsInactiveAndNothingRuns()
    {
        var manager = new FakeDaemonUpdateProcessManager { StopResult = new DaemonResult.NotRunning("Daemon is not running.") };
        var runner = new FakeSystemCommandRunner();
        runner.Enqueue(new SystemCommandResult(3, string.Empty, StandardOutput: "inactive\n"));

        var result = await UpdateCommand.StopDaemonAsync(manager, CreateSystemdService(runner), "cli-stop", TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Daemon is not running.", result.Message);
        Assert.DoesNotContain(runner.Commands, c => c.Arguments.Contains("stop netclaw.service"));
    }

    [Fact]
    public async Task StopDaemonAsync_StopsTheUnit_WhenItCrashLoopsOnTheDefaultHomeWithNoDaemonRunning()
    {
        // F1: activating, MainPID=0, nothing running. "Daemon is not running." would leave the loop going
        // (and a reset would then wipe the home under the next restart).
        var manager = new FakeDaemonUpdateProcessManager();
        var runner = new FakeSystemCommandRunner();
        runner.Enqueue(Activating());
        runner.Enqueue(MainPid("0\n"));
        runner.Enqueue(new SystemCommandResult(0, string.Empty));

        var result = await UpdateCommand.StopDaemonAsync(manager, CreateSystemdService(runner), "cli-stop", TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal(UpdateDaemonOwner.SystemdUserService, result.Owner);
        Assert.Contains(("systemctl", "--user stop netclaw.service"), runner.Commands);
        Assert.Equal(0, manager.StopCalls);
    }

    [Fact]
    public async Task StopDaemonAsync_StopsTheUnitAndTheDetachedDaemon_WhenADetachedDaemonHoldsTheHomeAndTheUnitLoopsOnTheLock()
    {
        // F2: killing only the detached daemon lets the looping unit take the lock a few seconds later.
        var manager = new FakeDaemonUpdateProcessManager();
        manager.EnqueueStatus(Running());
        manager.EnqueueStatus(Running());
        var runner = new FakeSystemCommandRunner();
        runner.Enqueue(Activating());
        runner.Enqueue(MainPid("0\n"));
        runner.Enqueue(new SystemCommandResult(0, string.Empty));

        var result = await UpdateCommand.StopDaemonAsync(manager, CreateSystemdService(runner), "cli-stop", TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal(UpdateDaemonOwner.SystemdUserService, result.Owner);
        Assert.Contains(("systemctl", "--user stop netclaw.service"), runner.Commands);
        Assert.Equal(1, manager.StopCalls);
        Assert.Contains("Stopped systemd user service.", result.Message, StringComparison.Ordinal);
        Assert.Contains("detached stopped", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopDaemonAsync_Fails_AndSaysSo_WhenTheUnitStopsButTheDaemonProcessWillNotStop()
    {
        var manager = new FakeDaemonUpdateProcessManager { StopResult = new DaemonResult.Failed("Timed out waiting for daemon PID 123 to exit.") };
        manager.EnqueueStatus(Running());
        manager.EnqueueStatus(Running());
        var runner = new FakeSystemCommandRunner();
        runner.Enqueue(Activating());
        runner.Enqueue(MainPid("0\n"));
        runner.Enqueue(new SystemCommandResult(0, string.Empty));

        var result = await UpdateCommand.StopDaemonAsync(manager, CreateSystemdService(runner), "cli-stop", TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("systemd service stopped", result.Message, StringComparison.Ordinal);
        Assert.Contains("Timed out", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopDaemonAsync_Fails_WhenSystemdCannotStopTheUnit()
    {
        var manager = new FakeDaemonUpdateProcessManager();
        var runner = new FakeSystemCommandRunner();
        runner.Enqueue(Activating());
        runner.Enqueue(MainPid("0\n"));
        runner.Enqueue(new SystemCommandResult(1, "Access denied"));

        var result = await UpdateCommand.StopDaemonAsync(manager, CreateSystemdService(runner), "cli-stop", TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("systemd stop failed", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, manager.StopCalls);
    }

    [Fact]
    public async Task StopDaemonAsync_StopsTheProcessDirectly_WhenTheUnitIsAlreadyStopping()
    {
        // `systemctl --user stop` runs the unit's ExecStop (`netclaw daemon stop`). That inner
        // call must not ask systemd to stop the unit again; it terminates the process.
        var manager = new FakeDaemonUpdateProcessManager();
        manager.EnqueueStatus(Running());
        var runner = new FakeSystemCommandRunner();
        runner.Enqueue(new SystemCommandResult(3, string.Empty, StandardOutput: "deactivating\n"));
        var systemd = CreateSystemdService(runner);

        var result = await UpdateCommand.StopDaemonAsync(manager, systemd, "cli-stop", TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal(UpdateDaemonOwner.DetachedProcess, result.Owner);
        Assert.DoesNotContain(runner.Commands, c => c.Arguments.Contains("stop netclaw.service"));
        Assert.Equal("cli-stop", manager.StopReasons.Single());
    }

    [Fact]
    public async Task StopDaemonAsync_Fails_WhenSystemdOwnershipIsUnknown()
    {
        var manager = new FakeDaemonUpdateProcessManager();
        manager.EnqueueStatus(Running());
        var runner = new FakeSystemCommandRunner();
        runner.Enqueue(new SystemCommandResult(1, "Failed to connect to bus"));
        var systemd = CreateSystemdService(runner);

        var result = await UpdateCommand.StopDaemonAsync(manager, systemd, "cli-stop", TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(0, manager.StopCalls);
    }

    [Fact]
    public async Task StopDaemonAsync_Fails_WithoutStoppingAnything_WhenTheBusIsUnreachableAndNothingRuns()
    {
        var manager = new FakeDaemonUpdateProcessManager();
        var runner = new FakeSystemCommandRunner();
        runner.Enqueue(new SystemCommandResult(1, "Failed to connect to bus"));

        var result = await UpdateCommand.StopDaemonAsync(manager, CreateSystemdService(runner), "cli-stop", TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("Could not determine", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, manager.StopCalls);
    }

    [Fact]
    public async Task StartDaemonAsync_UsesSystemd_WhenServiceOwnsLifecycle()
    {
        var manager = new FakeDaemonUpdateProcessManager();
        var runner = new FakeSystemCommandRunner();
        runner.Enqueue(new SystemCommandResult(3, string.Empty));
        runner.Enqueue(new SystemCommandResult(0, string.Empty));
        runner.Enqueue(new SystemCommandResult(0, string.Empty));
        var systemd = CreateSystemdService(runner);

        var result = await UpdateCommand.StartDaemonAsync(manager, systemd);

        Assert.True(result.Success);
        Assert.Equal("--user start netclaw.service", runner.Commands.Last().Arguments);
        Assert.Equal(0, manager.StartCalls);
    }

    [Fact]
    public async Task StartDaemonAsync_SpawnsDetachedDaemon_WhenNoUnitOwnsIt()
    {
        var manager = new FakeDaemonUpdateProcessManager();
        var systemd = new SystemdUserService(
            SystemdUserService.DefaultHomePath,
            Path.Combine(_dir.Path, "missing.service"),
            new FakeSystemCommandRunner(),
            enabledOnThisPlatform: true);

        var result = await UpdateCommand.StartDaemonAsync(manager, systemd);

        Assert.True(result.Success);
        Assert.Equal(1, manager.StartCalls);
    }

    [Fact]
    public async Task StartDaemonAsync_ReportsTheRunningDaemon_AndDoesNotStartTheUnit_WhenADetachedDaemonHoldsTheHome()
    {
        // The unit's daemon would loop on "Another netclawd instance is already running".
        var manager = new FakeDaemonUpdateProcessManager();
        manager.EnqueueStatus(Running());
        manager.StartResult = new DaemonResult.AlreadyRunning("Daemon already running (PID 4242).");
        var runner = new FakeSystemCommandRunner();
        var systemd = CreateSystemdService(runner);

        var result = await UpdateCommand.StartDaemonAsync(manager, systemd);

        Assert.False(result.Success);
        Assert.Equal("Daemon already running (PID 4242).", result.Message);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task StopAndStart_LeaveTheUnitAlone_ForAHomeOtherThanTheDefault()
    {
        // NETCLAW_HOME=<scratch> netclaw daemon stop|start must act on the scratch home's own
        // daemon, never on the user's real unit, which only ever serves the default home.
        var manager = new FakeDaemonUpdateProcessManager();
        var runner = new FakeSystemCommandRunner();
        var unitPath = Path.Combine(_dir.Path, "netclaw.service");
        File.WriteAllText(unitPath, "[Service]\nExecStart=/opt/netclaw/netclawd\n");
        var systemd = new SystemdUserService(
            Path.Combine(_dir.Path, "scratch-home"), unitPath, runner, enabledOnThisPlatform: true);

        var stop = await UpdateCommand.StopDaemonAsync(manager, systemd, "cli-stop", TestContext.Current.CancellationToken);
        var start = await UpdateCommand.StartDaemonAsync(manager, systemd);

        Assert.True(stop.Success);
        Assert.Equal(UpdateDaemonOwner.DetachedProcess, stop.Owner);
        Assert.True(start.Success);
        Assert.Equal(1, manager.StopCalls);
        Assert.Equal(1, manager.StartCalls);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task StartDaemonAfterUpdateAsync_UsesSystemd_ForSystemdOwnedDaemon()
    {
        var manager = new FakeDaemonUpdateProcessManager();
        var runner = new FakeSystemCommandRunner();
        runner.Enqueue(new SystemCommandResult(0, string.Empty));
        var systemd = CreateSystemdService(runner);

        var result = await UpdateCommand.StartDaemonAfterUpdateAsync(
            UpdateDaemonOwner.SystemdUserService,
            manager,
            systemd);

        Assert.True(result.Success);
        Assert.Equal([("systemctl", "--user start netclaw.service")], runner.Commands);
        Assert.Equal(0, manager.StartCalls);
    }

    [Fact]
    public async Task StartDaemonAfterUpdateAsync_PropagatesSystemdStartFailure()
    {
        var manager = new FakeDaemonUpdateProcessManager();
        var runner = new FakeSystemCommandRunner();
        runner.Enqueue(new SystemCommandResult(1, "unit failed"));
        var systemd = CreateSystemdService(runner);

        var result = await UpdateCommand.StartDaemonAfterUpdateAsync(
            UpdateDaemonOwner.SystemdUserService,
            manager,
            systemd);

        Assert.False(result.Success);
        Assert.Contains("unit failed", result.Message, StringComparison.Ordinal);
        Assert.Equal([("systemctl", "--user start netclaw.service")], runner.Commands);
        Assert.Equal(0, manager.StartCalls);
    }

    [Fact]
    public async Task StartDaemonAfterUpdateAsync_UsesDetachedLifecycle_ForDetachedDaemon()
    {
        var manager = new FakeDaemonUpdateProcessManager();
        var runner = new FakeSystemCommandRunner();
        var systemd = CreateSystemdService(runner);

        var result = await UpdateCommand.StartDaemonAfterUpdateAsync(
            UpdateDaemonOwner.DetachedProcess,
            manager,
            systemd);

        Assert.True(result.Success);
        Assert.Equal(1, manager.StartCalls);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task RunAsync_BlocksInstall_WhenDisableSelfUpdateIsConfigured()
    {
        var manifest = CreateManifest("99.0.0", UpdateCheckService.GetCurrentRid());
        UpdateCommand.TestHttpMessageHandlerFactory = () => CreateSignedHandler(manifest);

        using var stdout = new StringWriter();
        var exitCode = await UpdateCommand.RunAsync(
            new CliContext(_paths, TimeProvider.System, TextReader.Null, stdout, TextWriter.Null),
            ["update"], true, UpdateChannel.Stable);

        Assert.Equal(1, exitCode);
        Assert.Contains("Self-update is disabled", stdout.ToString());
        Assert.Contains("Pull a newer container image to upgrade.", stdout.ToString());
    }

    [Theory]
    [InlineData(false, "download failed")]
    [InlineData(true, "checksum mismatch")]
    public async Task RunAsync_ReportsAssetFailureToSuppliedOutput_BeforeDaemonChange(
        bool respondWithAsset, string expectedMessage)
    {
        var manifest = CreateManifest("99.0.0", UpdateCheckService.GetCurrentRid());
        var handler = CreateSignedHandler(manifest);
        if (respondWithAsset)
            handler.AddByteResponse(manifest.Releases[0].Assets[0].Url, [1, 2, 3]);
        UpdateCommand.TestHttpMessageHandlerFactory = () => handler;
        UpdateCommand.TestDaemonProcessManagerFactory = (_, _) =>
            throw new InvalidOperationException("Asset failure must precede daemon access.");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var cli = new CliContext(_paths, new FakeTimeProvider(), TextReader.Null, stdout, stderr);

        var exitCode = await UpdateCommand.RunAsync(cli, ["update", "--force"], false, UpdateChannel.Stable);

        Assert.Equal(1, exitCode);
        Assert.Contains("Downloading netclaw", stdout.ToString());
        Assert.Contains(expectedMessage, stdout.ToString());
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public async Task RunAsync_UsesSuppliedHomeAndClock_AndDoesNotStopAnotherHomesUnit()
    {
        var manifest = CreateManifest("99.0.0", UpdateCheckService.GetCurrentRid());
        using var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
            zip.CreateEntry("readme.txt");
        var bytes = archive.ToArray();
        var original = manifest.Releases[0].Assets[0];
        var asset = new BinaryAsset
        {
            Component = original.Component,
            Rid = original.Rid,
            Url = original.Url.Replace(".tar.gz", ".zip", StringComparison.Ordinal),
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)),
            SizeBytes = bytes.Length
        };
        manifest.Releases[0].Assets[0] = asset;
        var handler = CreateSignedHandler(manifest);
        handler.AddByteResponse(asset.Url, bytes);
        UpdateCommand.TestHttpMessageHandlerFactory = () => handler;
        var time = new FakeTimeProvider();
        var manager = new FakeDaemonUpdateProcessManager { StopResult = new DaemonResult.Failed("test stop failed") };
        manager.EnqueueStatus(Running());
        var runner = new FakeSystemCommandRunner();
        runner.Enqueue(Active());
        runner.Enqueue(MainPid("456"));
        var managerCreated = false;
        var serviceCreated = false;
        UpdateCommand.TestDaemonProcessManagerFactory = (paths, clock) =>
        {
            Assert.Same(_paths, paths);
            Assert.Same(time, clock);
            managerCreated = true;
            return manager;
        };
        UpdateCommand.TestSystemdUserServiceFactory = paths =>
        {
            Assert.Same(_paths, paths);
            serviceCreated = true;
            var unitPath = Path.Combine(_dir.Path, "netclaw.service");
            File.WriteAllText(unitPath, "[Service]\nExecStart=/opt/netclaw/netclawd\n");
            return new SystemdUserService(paths.BasePath, unitPath, runner, enabledOnThisPlatform: true,
                environReader: _ => $"NETCLAW_HOME={SystemdUserService.DefaultHomePath}\0");
        };
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var cli = new CliContext(_paths, time, TextReader.Null, stdout, stderr);

        var exitCode = await UpdateCommand.RunAsync(cli, ["update", "--force"], false, UpdateChannel.Stable);

        Assert.Equal(1, exitCode);
        Assert.True(managerCreated);
        Assert.True(serviceCreated);
        Assert.Equal(1, manager.StopCalls);
        Assert.Equal(0, manager.StartCalls);
        Assert.DoesNotContain(runner.Commands, command => command.Arguments == "--user stop netclaw.service");
        Assert.Contains("Update aborted", stdout.ToString());
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Theory]
    [InlineData("beta", "beta")]
    [InlineData("stable", "stable")]
    public async Task RunAsync_PersistsChannel_WhenSwitched(string arg, string expectedWire)
    {
        var manifest = CreateManifest("99.0.0", UpdateCheckService.GetCurrentRid());
        UpdateCommand.TestHttpMessageHandlerFactory = () => CreateSignedHandler(manifest);

        using var stdout = new StringWriter();
        using var stdin = new StringReader("n\n");
        // An update is available; decline the install prompt so this exercises
        // only channel switching + persistence, not the download path.
        var exitCode = await UpdateCommand.RunAsync(
            new CliContext(_paths, TimeProvider.System, stdin, stdout, TextWriter.Null),
            ["update", "--channel", arg], false, UpdateChannel.Stable);

        Assert.Equal(0, exitCode);
        Assert.Equal(expectedWire, ReadPersistedChannel());
        Assert.Contains($"Update channel set to '{expectedWire}'", stdout.ToString());
    }

    [Fact]
    public async Task RunAsync_DoesNotPersistChannel_UnderCheck()
    {
        var manifest = CreateManifest("99.0.0", UpdateCheckService.GetCurrentRid());
        UpdateCommand.TestHttpMessageHandlerFactory = () => CreateSignedHandler(manifest);

        using var stdout = new StringWriter();
        var exitCode = await UpdateCommand.RunAsync(
            new CliContext(_paths, TimeProvider.System, TextReader.Null, stdout, TextWriter.Null),
            ["update", "--check", "--channel", "beta"],
            false,
            UpdateChannel.Stable);

        Assert.Equal(0, exitCode);
        // --check is read-only: the channel is previewed for this run, not written to disk.
        Assert.False(File.Exists(_paths.NetclawConfigPath));
        Assert.Contains("Checking 'beta' channel", stdout.ToString());
    }

    [Fact]
    public async Task RunAsync_RejectsUnknownChannel()
    {
        using var stderr = new StringWriter();
        var exitCode = await UpdateCommand.RunAsync(
            new CliContext(_paths, TimeProvider.System, TextReader.Null, TextWriter.Null, stderr),
            ["update", "--channel", "nightly"],
            false,
            UpdateChannel.Stable);

        Assert.Equal(1, exitCode);
        Assert.Contains("Unknown channel", stderr.ToString());
        Assert.False(File.Exists(_paths.NetclawConfigPath));
    }

    [Fact]
    public async Task RunAsync_Check_ReportsTimeoutAsNetworkFailure_WhenManifestFetchTimesOut()
    {
        var handler = new RoutedHandler(_ => Task.FromException<HttpResponseMessage>(HttpClientTimeout()));
        UpdateCommand.TestHttpMessageHandlerFactory = () => handler;

        var (exitCode, stdout, stderr) = await RunUpdateAsync("update", "--check");

        Assert.Equal(1, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains("Could not check for updates: Timed out after 10s fetching manifest from", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("tampering", stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_Update_AbortsAsNetworkFailure_WhenSignatureFetchFails(bool timeout)
    {
        var manifest = CreateManifest("99.0.0", UpdateCheckService.GetCurrentRid());
        var json = JsonSerializer.Serialize(manifest);
        var handler = new RoutedHandler(url => url == FeedConstants.BinaryManifestUrl
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) })
            : Task.FromException<HttpResponseMessage>(timeout
                ? HttpClientTimeout()
                : new HttpRequestException("Connection reset by peer")));
        UpdateCommand.TestHttpMessageHandlerFactory = () => handler;
        UpdateCommand.TestDaemonProcessManagerFactory = (_, _) =>
            throw new InvalidOperationException("An aborted update must not touch the daemon.");

        var (exitCode, stdout, stderr) = await RunUpdateAsync("update", "--force");

        Assert.Equal(1, exitCode);
        Assert.Contains("Could not check for updates:", stderr, StringComparison.Ordinal);
        Assert.Contains("manifest signature", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("tampering", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("Update available", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(handler.Requested, url => url == manifest.Releases[0].Assets[0].Url);
    }

    [Fact]
    public async Task RunAsync_Update_AbortsWithTamperingWarning_WhenSignatureDoesNotMatchManifest()
    {
        var manifest = CreateManifest("99.0.0", UpdateCheckService.GetCurrentRid());
        var json = JsonSerializer.Serialize(manifest);
        var forgedSignature = SignContent(json + " ");
        var handler = new RoutedHandler(url => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(url == FeedConstants.BinaryManifestUrl ? json : forgedSignature)
        }));
        UpdateCommand.TestHttpMessageHandlerFactory = () => handler;
        UpdateCommand.TestDaemonProcessManagerFactory = (_, _) =>
            throw new InvalidOperationException("An aborted update must not touch the daemon.");

        var (exitCode, stdout, stderr) = await RunUpdateAsync("update", "--force");

        Assert.Equal(1, exitCode);
        Assert.Contains("This may indicate tampering.", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("Update available", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(handler.Requested, url => url == manifest.Releases[0].Assets[0].Url);
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> RunUpdateAsync(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = await UpdateCommand.RunAsync(
            new CliContext(_paths, TimeProvider.System, TextReader.Null, stdout, stderr),
            args, false, UpdateChannel.Stable);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private static TaskCanceledException HttpClientTimeout()
        => new("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException());

    private sealed class RoutedHandler(Func<string, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _requested = new();

        public IReadOnlyCollection<string> Requested => _requested;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            _requested.Enqueue(url);
            return respond(url);
        }
    }

    private string? ReadPersistedChannel()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(_paths.NetclawConfigPath));
        return doc.RootElement.GetProperty("Daemon").GetProperty("UpdateChannel").GetString();
    }

    [Fact]
    public void CleanupBackupFile_DoesNotDelete_RunningImageBackup_OnWindows()
    {
        var backupPath = Path.Combine(_dir.Path, "netclaw.exe.backup");
        File.WriteAllText(backupPath, "old image");

        // The running process's backup is the very image this process executes
        // from; on Windows DeleteFile fails with UnauthorizedAccessException.
        // NTFS path comparison is case-insensitive, so pin that here — a
        // regression to Ordinal would leave the backup deleted.
        var runningBackupPath = Path.Combine(_dir.Path, "NETCLAW.EXE.BACKUP");
        UpdateCommand.CleanupBackupFile(backupPath, runningBackupPath, isWindows: true, error: TextWriter.Null);

        Assert.True(File.Exists(backupPath));
    }

    [Fact]
    public void SwapBinaryIntoPlace_ReplacesTarget_AndBacksUpOldBinary()
    {
        var sourcePath = Path.Combine(_dir.Path, "new.exe");
        var targetPath = Path.Combine(_dir.Path, "netclaw.exe");
        var backupPath = targetPath + ".backup";
        File.WriteAllText(sourcePath, "new image");
        File.WriteAllText(targetPath, "old image");

        UpdateCommand.SwapBinaryIntoPlace(sourcePath, targetPath, backupPath, TextWriter.Null);

        Assert.Equal("new image", File.ReadAllText(targetPath));
        Assert.Equal("old image", File.ReadAllText(backupPath));
    }

    [Fact]
    public void SwapBinaryIntoPlace_RestoresOldBinary_WhenNewBinaryMoveFails()
    {
        var sourcePath = Path.Combine(_dir.Path, "new.exe");
        var targetPath = Path.Combine(_dir.Path, "netclaw.exe");
        var backupPath = targetPath + ".backup";
        File.WriteAllText(sourcePath, "new image");
        File.WriteAllText(targetPath, "old image");

        // Make the final move fail after the old binary was backed up: the
        // install directory must never be left without an executable.
        File.Delete(sourcePath);

        Assert.ThrowsAny<Exception>(() => UpdateCommand.SwapBinaryIntoPlace(sourcePath, targetPath, backupPath, TextWriter.Null));
        // The old binary is rolled back into place; the backup is consumed by
        // the restore, so the install directory is left with a working binary.
        Assert.Equal("old image", File.ReadAllText(targetPath));
        Assert.False(File.Exists(backupPath));
    }

    [Fact(SkipUnless = nameof(CanSimulateFileLock), Skip = "POSIX-only permission simulation (ineffective on Windows or as root)")]
    [SlopwatchSuppress("SW001", "Simulates Windows file locks via POSIX directory permissions, which cannot run on Windows or as root.")]
    public void SwapBinaryIntoPlace_LeavesTargetIntact_WhenStaleBackupDeleteFails()
    {
        if (OperatingSystem.IsWindows())
            return; // SkipUnless gates the skip; this guard satisfies CA1416 for Unix-only APIs

        var sourcePath = Path.Combine(_dir.Path, "new.exe");
        var targetPath = Path.Combine(_dir.Path, "netclaw.exe");
        var backupPath = targetPath + ".backup";
        File.WriteAllText(sourcePath, "new image");
        File.WriteAllText(targetPath, "old image");
        File.WriteAllText(backupPath, "stale image");
        var dir = Path.GetDirectoryName(targetPath)!;
        var originalMode = File.GetUnixFileMode(dir);

        try
        {
            // Remove write permission on the directory so the stale-backup
            // delete fails with UnauthorizedAccessException — the same failure
            // class as an AV-locked file on Windows. The target must be left
            // untouched (no half-swap).
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

            Assert.ThrowsAny<Exception>(() => UpdateCommand.SwapBinaryIntoPlace(sourcePath, targetPath, backupPath, TextWriter.Null));
            Assert.Equal("old image", File.ReadAllText(targetPath));
            Assert.Equal("stale image", File.ReadAllText(backupPath));
        }
        finally
        {
            File.SetUnixFileMode(dir, originalMode);
        }
    }

    [Fact]
    public void CleanupBackupFile_Deletes_OtherComponentBackup_OnWindows()
    {
        var backupPath = Path.Combine(_dir.Path, "netclawd.exe.backup");
        File.WriteAllText(backupPath, "old image");
        var runningBackupPath = Path.Combine(_dir.Path, "netclaw.exe") + ".backup";

        UpdateCommand.CleanupBackupFile(backupPath, runningBackupPath, isWindows: true, error: TextWriter.Null);

        Assert.False(File.Exists(backupPath));
    }

    [Fact]
    public void CleanupBackupFile_Deletes_Backup_OnNonWindows()
    {
        var backupPath = Path.Combine(_dir.Path, "netclaw.backup");
        File.WriteAllText(backupPath, "old image");

        // POSIX allows unlinking a running image, so even the running
        // process's own backup is removed.
        UpdateCommand.CleanupBackupFile(backupPath, runningBackupPath: backupPath, isWindows: false, error: TextWriter.Null);

        Assert.False(File.Exists(backupPath));
    }

    [Fact(SkipUnless = nameof(CanSimulateFileLock), Skip = "POSIX-only permission simulation (ineffective on Windows or as root)")]
    [SlopwatchSuppress("SW001", "Simulates Windows file locks via POSIX directory permissions, which cannot run on Windows or as root.")]
    public void CleanupBackupFile_DoesNotThrow_WhenDeleteFails()
    {
        if (OperatingSystem.IsWindows())
            return; // SkipUnless gates the skip; this guard satisfies CA1416 for Unix-only APIs

        var backupPath = Path.Combine(_dir.Path, "netclaw.backup");
        File.WriteAllText(backupPath, "old image");
        var dir = Path.GetDirectoryName(backupPath)!;
        var originalMode = File.GetUnixFileMode(dir);
        using var error = new StringWriter();

        try
        {
            // Remove write permission on the directory so unlink fails with
            // UnauthorizedAccessException — the same failure class as deleting
            // a running image on Windows.
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

            UpdateCommand.CleanupBackupFile(backupPath, runningBackupPath: null, isWindows: false, error);

            // Warned, not crashed; the leftover self-heals on the next update.
            Assert.True(File.Exists(backupPath));
            Assert.Contains("warn: could not remove backup", error.ToString());
        }
        finally
        {
            File.SetUnixFileMode(dir, originalMode);
        }
    }

    [Theory]
    [MemberData(nameof(StartupUpdateSkippedCases))]
    public void ShouldRunStartupUpdateCheck_ReturnsFalse_ForInteractiveOrSelfUpdateFlows(string[] args)
    {
        Assert.False(UpdateCommand.ShouldRunStartupUpdateCheck(args[0], args));
    }

    [Theory]
    [MemberData(nameof(StartupUpdateAllowedCases))]
    public void ShouldRunStartupUpdateCheck_ReturnsTrue_ForNonInteractiveFlows(string[] args)
    {
        Assert.True(UpdateCommand.ShouldRunStartupUpdateCheck(args[0], args));
    }

    public static IEnumerable<object[]> StartupUpdateSkippedCases()
    {
        yield return [new[] { "init" }];
        yield return [new[] { "update" }];
        yield return [new[] { "secrets", "set", "Discord:BotToken", "token" }];
        yield return [new[] { "daemon", "stop" }];
        yield return [new[] { "chat" }];
        yield return [new[] { "chat", "-p", "hello" }];
        yield return [new[] { "sessions" }];
        yield return [new[] { "sessions", "--once" }];
        yield return [new[] { "stats", "--tui" }];
        yield return [new[] { "mcp", "tools" }];
        yield return [new[] { "mcp", "permissions" }];
        yield return [new[] { "provider" }];
        yield return [new[] { "model" }];
        yield return [new[] { "approvals" }];
        yield return [new[] { "approvals", "tui" }];
        yield return [new[] { "reminder", "ui" }];
        yield return [new[] { "reminder", "tui" }];
    }

    public static IEnumerable<object[]> StartupUpdateAllowedCases()
    {
        yield return [new[] { "status" }];
        yield return [new[] { "doctor" }];
        yield return [new[] { "stats", "--json" }];
        yield return [new[] { "mcp", "list" }];
        yield return [new[] { "mcp", "tools", "allow", "shell" }];
        yield return [new[] { "provider", "list" }];
        yield return [new[] { "model", "list" }];
        yield return [new[] { "approvals", "list" }];
        yield return [new[] { "reminder", "validate" }];
    }

    private FakeHttpMessageHandler CreateSignedHandler(BinaryFeedManifest manifest)
    {
        var handler = new FakeHttpMessageHandler();
        var json = JsonSerializer.Serialize(manifest);
        handler.AddResponse(FeedConstants.BinaryManifestUrl, HttpStatusCode.OK, json, "application/json");

        var sigContent = SignContent(json);
        handler.AddResponse(FeedConstants.BinaryManifestSignatureUrl, HttpStatusCode.OK, sigContent, "text/plain");

        return handler;
    }

    private string SignContent(string content)
    {
        var data = Encoding.UTF8.GetBytes(content);
        var signature = SignatureAlgorithm.Ed25519.Sign(_testSigningKey, data);

        var sigBlob = new byte[74];
        sigBlob[0] = 0x45;
        sigBlob[1] = 0x44;
        Array.Copy(_testPublicKeyBlob, 2, sigBlob, 2, 8);
        Array.Copy(signature, 0, sigBlob, 10, 64);

        return $"untrusted comment: test signature\n{Convert.ToBase64String(sigBlob)}\ntrusted comment: test\ndGVzdA==\n";
    }

    private static BinaryFeedManifest CreateManifest(string version, string rid)
    {
        return new BinaryFeedManifest
        {
            Latest = version,
            UpdatedAt = DateTimeOffset.UtcNow,
            Releases =
            [
                new BinaryRelease
                {
                    Version = version,
                    ReleasedAt = DateTimeOffset.UtcNow,
                    Assets =
                    [
                        new BinaryAsset
                        {
                            Component = "netclaw",
                            Rid = rid,
                            Url = $"https://releases.netclaw.dev/{version}/netclaw-{version}-{rid}.tar.gz",
                            Sha256 = "abc123",
                            SizeBytes = 50_000_000
                        }
                    ]
                }
            ]
        };
    }

    private static SystemCommandResult Active() => new(0, string.Empty, StandardOutput: "active\n");

    private static SystemCommandResult Activating() => new(3, string.Empty, StandardOutput: "activating\n");

    private static SystemCommandResult MainPid(string pid) =>
        new(0, string.Empty, StandardOutput: $"MainPID={pid.Trim()}\nEnvironment=DOTNET_ENVIRONMENT=Production\n");

    private static DaemonStatus Running() => new(true, 123, "Daemon running.");

    private static DaemonStatus NotRunning() => new(false, null, "Daemon is not running.");

    private SystemdUserService CreateSystemdService(FakeSystemCommandRunner runner, string? homePath = null)
    {
        var unitPath = Path.Combine(_dir.Path, "netclaw.service");
        File.WriteAllText(unitPath, "[Service]\nExecStart=/opt/netclaw/netclawd\n");
        return new SystemdUserService(homePath ?? SystemdUserService.DefaultHomePath, unitPath, runner, enabledOnThisPlatform: true);
    }

    private sealed class FakeDaemonUpdateProcessManager : IDaemonProcessLifecycle
    {
        private readonly Queue<DaemonStatus> _statuses = [];
        private DaemonStatus _lastStatus = NotRunning();

        public int StopCalls { get; private set; }

        public int StartCalls { get; private set; }

        public List<string> StopReasons { get; } = [];

        public DaemonResult StopResult { get; set; } = new DaemonResult.Succeeded("detached stopped");

        public DaemonResult StartResult { get; set; } = new DaemonResult.Succeeded("detached started");

        public void EnqueueStatus(DaemonStatus status) => _statuses.Enqueue(status);

        public DaemonStatus GetStatus()
        {
            if (_statuses.TryDequeue(out var status))
                _lastStatus = status;

            return _lastStatus;
        }

        public Task<DaemonResult> StopAsync(string reason, CancellationToken cancellationToken)
        {
            StopCalls++;
            StopReasons.Add(reason);
            return Task.FromResult(StopResult);
        }

        public DaemonResult Start()
        {
            StartCalls++;
            return StartResult;
        }
    }

    private sealed class FakeSystemCommandRunner : ISystemCommandRunner
    {
        private readonly Queue<SystemCommandResult> _results = [];

        public List<(string Command, string Arguments)> Commands { get; } = [];

        public void Enqueue(SystemCommandResult result) => _results.Enqueue(result);

        public Task<SystemCommandResult> RunAsync(string command, string arguments)
        {
            Commands.Add((command, arguments));
            return Task.FromResult(_results.Count == 0
                ? new SystemCommandResult(1, string.Empty)
                : _results.Dequeue());
        }
    }
}

/// <summary>
/// Supplies source-level Slopwatch suppressions without a runtime package dependency.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
internal sealed class SlopwatchSuppressAttribute(string ruleId, string reason) : Attribute
{
    public string RuleId { get; } = ruleId;

    public string Reason { get; } = reason;
}

// -----------------------------------------------------------------------
// <copyright file="DeviceRegistryTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Netclaw.Configuration;
using Netclaw.Daemon.Security;
using Netclaw.Tests.Utilities;
using Xunit;

namespace Netclaw.Daemon.Tests.Security;

/// <summary>
/// Unit tests for <see cref="DeviceRegistry"/>.
/// Uses a temporary directory so no real ~/.netclaw files are touched.
/// </summary>
public sealed class DeviceRegistryTests : IDisposable
{
    private readonly DisposableTempDir _dir = new();
    private readonly FakeTimeProvider _time;
    private readonly DeviceRegistry _registry;

    public DeviceRegistryTests()
    {
        _time = new FakeTimeProvider(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));

        var paths = new NetclawPaths(_dir.Path);
        _registry = new DeviceRegistry(paths, _time, NullLogger<DeviceRegistry>.Instance);
    }

    public void Dispose() => _dir.Dispose();

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static (string RawToken, PairedDevice Device) MakeDevice(string name, DateTimeOffset createdAt)
        => DeviceTestHelpers.MakeDevice(name, createdAt);

    // ── List ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task List_returns_empty_when_no_devices_file()
    {
        var devices = await _registry.ListAsync(TestContext.Current.CancellationToken);
        Assert.Empty(devices);
    }

    // ── Add ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Add_persists_device_readable_by_List()
    {
        var (_, device) = MakeDevice("laptop", _time.GetUtcNow());

        await _registry.AddAsync(device, TestContext.Current.CancellationToken);

        var result = await _registry.ListAsync(TestContext.Current.CancellationToken);
        Assert.Single(result);
        Assert.Equal("laptop", result[0].Name);
        Assert.Equal(device.TokenHash, result[0].TokenHash);
        Assert.Equal(device.Salt, result[0].Salt);
    }

    [Fact]
    public async Task Add_multiple_devices_all_appear_in_List()
    {
        var (_, d1) = MakeDevice("device-1", _time.GetUtcNow());
        var (_, d2) = MakeDevice("device-2", _time.GetUtcNow());

        await _registry.AddAsync(d1, TestContext.Current.CancellationToken);
        await _registry.AddAsync(d2, TestContext.Current.CancellationToken);

        var result = await _registry.ListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public async Task Add_duplicate_name_throws_case_insensitively()
    {
        var (_, original) = MakeDevice("Laptop", _time.GetUtcNow());
        var (_, duplicate) = MakeDevice("laptop", _time.GetUtcNow());

        await _registry.AddAsync(original, TestContext.Current.CancellationToken);

        var ex = await Assert.ThrowsAsync<DeviceNameConflictException>(
            () => _registry.AddAsync(duplicate, TestContext.Current.CancellationToken));

        Assert.Contains("already exists", ex.Message);
    }

    // ── Remove ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Remove_existing_device_returns_true_and_removes_it()
    {
        var (_, device) = MakeDevice("laptop", _time.GetUtcNow());
        await _registry.AddAsync(device, TestContext.Current.CancellationToken);

        var removed = await _registry.RemoveAsync("laptop", TestContext.Current.CancellationToken);

        Assert.True(removed);
        Assert.Empty(await _registry.ListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Remove_nonexistent_device_returns_false()
    {
        var removed = await _registry.RemoveAsync("does-not-exist", TestContext.Current.CancellationToken);
        Assert.False(removed);
    }

    [Fact]
    public async Task Remove_is_case_insensitive()
    {
        var (_, device) = MakeDevice("Laptop", _time.GetUtcNow());
        await _registry.AddAsync(device, TestContext.Current.CancellationToken);

        var removed = await _registry.RemoveAsync("laptop", TestContext.Current.CancellationToken);

        Assert.True(removed);
        Assert.Empty(await _registry.ListAsync(TestContext.Current.CancellationToken));
    }

    // ── LookupAndUpdateLastUsed ──────────────────────────────────────────────

    [Fact]
    public async Task LookupAndUpdateLastUsed_valid_token_returns_matching_device()
    {
        var (rawToken, device) = MakeDevice("laptop", _time.GetUtcNow());
        await _registry.AddAsync(device, TestContext.Current.CancellationToken);

        var found = await _registry.LookupAndUpdateLastUsedAsync(rawToken, TestContext.Current.CancellationToken);

        Assert.NotNull(found);
        Assert.Equal("laptop", found!.Name);
    }

    [Fact]
    public async Task LookupAndUpdateLastUsed_wrong_token_returns_null()
    {
        var (_, device) = MakeDevice("laptop", _time.GetUtcNow());
        await _registry.AddAsync(device, TestContext.Current.CancellationToken);

        var wrongTokenBytes = RandomNumberGenerator.GetBytes(32);
        var wrongToken = Base64Url.EncodeToString(wrongTokenBytes);

        var found = await _registry.LookupAndUpdateLastUsedAsync(wrongToken, TestContext.Current.CancellationToken);
        Assert.Null(found);
    }

    [Fact]
    public async Task LookupAndUpdateLastUsed_malformed_token_returns_null()
    {
        var (_, device) = MakeDevice("laptop", _time.GetUtcNow());
        await _registry.AddAsync(device, TestContext.Current.CancellationToken);

        var found = await _registry.LookupAndUpdateLastUsedAsync("not-valid-base64url!!!", TestContext.Current.CancellationToken);
        Assert.Null(found);
    }

    [Fact]
    public async Task LookupAndUpdateLastUsed_returns_null_when_registry_empty()
    {
        var tokenBytes = RandomNumberGenerator.GetBytes(32);
        var rawToken = Base64Url.EncodeToString(tokenBytes);

        var found = await _registry.LookupAndUpdateLastUsedAsync(rawToken, TestContext.Current.CancellationToken);
        Assert.Null(found);
    }

    // ── LastUsedAt ───────────────────────────────────────────────────────────

    [Fact]
    public async Task LookupAndUpdateLastUsed_sets_timestamp_to_current_time()
    {
        var createdAt = _time.GetUtcNow();
        var (rawToken, device) = MakeDevice("laptop", createdAt);
        await _registry.AddAsync(device, TestContext.Current.CancellationToken);

        _time.Advance(TimeSpan.FromHours(2));
        await _registry.LookupAndUpdateLastUsedAsync(rawToken, TestContext.Current.CancellationToken);

        var devices = await _registry.ListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(_time.GetUtcNow(), devices[0].LastUsedAt);
    }

    [Fact]
    public async Task LookupAndUpdateLastUsed_does_not_write_for_unknown_token()
    {
        var (_, device) = MakeDevice("laptop", _time.GetUtcNow());
        var (unknownToken, _) = MakeDevice("does-not-exist", _time.GetUtcNow());
        await _registry.AddAsync(device, TestContext.Current.CancellationToken);
        var devicesPath = new NetclawPaths(_dir.Path).DevicesPath;
        var priorBytes = await File.ReadAllBytesAsync(devicesPath, TestContext.Current.CancellationToken);

        _time.Advance(TimeSpan.FromHours(2));
        var found = await _registry.LookupAndUpdateLastUsedAsync(unknownToken, TestContext.Current.CancellationToken);

        Assert.Null(found);
        Assert.Equal(priorBytes, await File.ReadAllBytesAsync(devicesPath, TestContext.Current.CancellationToken));
    }

    // ── File round-trip ──────────────────────────────────────────────────────

    [Fact]
    public async Task Devices_survive_registry_recreation()
    {
        var (rawToken, device) = MakeDevice("laptop", _time.GetUtcNow());
        await _registry.AddAsync(device, TestContext.Current.CancellationToken);

        // Recreate registry from the same path
        var paths = new NetclawPaths(_dir.Path);
        var registry2 = new DeviceRegistry(paths, _time, NullLogger<DeviceRegistry>.Instance);

        var found = await registry2.LookupAndUpdateLastUsedAsync(rawToken, TestContext.Current.CancellationToken);
        Assert.NotNull(found);
        Assert.Equal("laptop", found!.Name);
    }

    [Fact]
    public async Task List_returns_defensive_copy()
    {
        var (_, device) = MakeDevice("laptop", _time.GetUtcNow());
        await _registry.AddAsync(device, TestContext.Current.CancellationToken);

        var firstResult = await _registry.ListAsync(TestContext.Current.CancellationToken);
        var mutable = Assert.IsType<List<PairedDevice>>(firstResult);
        mutable.Clear();

        var secondResult = await _registry.ListAsync(TestContext.Current.CancellationToken);
        Assert.Single(secondResult);
        Assert.Equal("laptop", secondResult[0].Name);
    }
}

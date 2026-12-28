// -----------------------------------------------------------------------
// <copyright file="BootstrapDeviceSeeder.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Netclaw.Configuration;
using Netclaw.Configuration.Secrets;

namespace Netclaw.Daemon.Security;

/// <summary>
/// Seeds a one-shot local paired device/token before the first successful non-local
/// daemon start when no other remote authentication path exists yet.
/// </summary>
internal sealed class BootstrapDeviceSeeder
{
    private readonly NetclawPaths _paths;
    private readonly DeviceRegistry _deviceRegistry;
    private readonly BootstrapStateStore _bootstrapStateStore;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BootstrapDeviceSeeder> _logger;
    private readonly ISecretsProtector _protector;

    public BootstrapDeviceSeeder(
        NetclawPaths paths,
        DeviceRegistry deviceRegistry,
        BootstrapStateStore bootstrapStateStore,
        TimeProvider timeProvider,
        ILogger<BootstrapDeviceSeeder> logger,
        ISecretsProtector protector)
    {
        _paths = paths;
        _deviceRegistry = deviceRegistry;
        _bootstrapStateStore = bootstrapStateStore;
        _timeProvider = timeProvider;
        _logger = logger;
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    public async Task<bool> EnsureSeededAsync(DaemonConfig config, CancellationToken cancellationToken)
    {
        if (!config.ExposureMode.RequiresRemoteAuthentication())
            return false;

        if (_bootstrapStateStore.HasCompletedNonLocalBootstrap())
            return false;

        var devices = await _deviceRegistry.ListAsync(cancellationToken);
        if (devices.Count > 0)
            return false;

        if (HasDeviceToken())
            return false;

        var tokenBytes = RandomNumberGenerator.GetBytes(32);
        var rawToken = Base64Url.EncodeToString(tokenBytes);
        var saltBytes = RandomNumberGenerator.GetBytes(16);
        var saltHex = Convert.ToHexString(saltBytes).ToLowerInvariant();
        var tokenHash = PairedDevice.ComputeTokenHash(rawToken, saltHex);
        var now = _timeProvider.GetUtcNow();

        var device = new PairedDevice
        {
            Name = $"{Environment.MachineName}-bootstrap",
            IsBootstrapDevice = true,
            TokenHash = tokenHash,
            Salt = saltHex,
            CreatedAt = now,
            LastUsedAt = now,
        };

        await _deviceRegistry.AddAsync(device, cancellationToken);
        SecretsFileWriter.Update<bool>(_paths.SecretsPath, (root, fileExists) =>
        {
            if (!fileExists)
                root["configVersion"] = 1;
            root["DeviceToken"] = rawToken;
            return (root, true);
        }, _protector, cancellationToken: cancellationToken);
        _logger.LogInformation(
            "Seeded bootstrap paired device '{DeviceName}' for first non-local daemon start.",
            device.Name);
        return true;
    }

    public void MarkCompleted()
        => _bootstrapStateStore.MarkCompleted(_timeProvider);

    // Runs before the device is registered. An unreadable secrets.json stops the daemon here: a new file in
    // its place would delete every stored credential.
    private bool HasDeviceToken()
    {
        try
        {
            return File.Exists(_paths.SecretsPath)
                   && ConfigJson.Parse(SecretsFileWriter.DecryptJsonLeaves(File.ReadAllText(_paths.SecretsPath), _protector))
                       ["DeviceToken"]?.ToString() is { Length: > 0 };
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Couldn't read {_paths.SecretsPath}: {ex.Message} Fix the file, then start the daemon again.", ex);
        }
    }
}

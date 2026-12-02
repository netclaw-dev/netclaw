// -----------------------------------------------------------------------
// <copyright file="ChannelConfigShapeDoctorCheck.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Microsoft.Extensions.Configuration;
using Netclaw.Channels;
using Netclaw.Configuration;

namespace Netclaw.Cli.Doctor;

/// <summary>
/// Runs the channel shape rules of <see cref="RemoteChatChannelOptionsBinder"/>,
/// the same binder as daemon startup, over the layered configuration
/// (netclaw.json, secrets.json, NETCLAW_* variables). The schema check reads
/// only netclaw.json and cannot see a mixed shape across layers, a
/// DefaultChannelName in a version 2 section, or IDs that differ only in letter
/// case. The daemon refuses such a section, so doctor reports an error.
/// </summary>
public sealed class ChannelConfigShapeDoctorCheck(IConfiguration configuration) : IDoctorCheck
{
    private const string CheckName = "Channel Config Shape";

    public Task<DoctorCheckResult> RunAsync(CancellationToken cancellationToken = default)
    {
        if (RemoteChatChannelOptionsBinder.CheckShape(configuration) is { } error)
        {
            return Task.FromResult(DoctorCheckResult.Error(
                CheckName,
                "The daemon will not start: " + error,
                "Fix the keys that the message names. Use one channel shape per section."));
        }

        var configured = RemoteChatChannelConfigKeys.SectionNames.Any(name => configuration.GetSection(name).Exists());
        return Task.FromResult(DoctorCheckResult.Pass(
            CheckName,
            configured ? "Chat channel sections bind." : "No chat channel section is configured."));
    }
}

// -----------------------------------------------------------------------
// <copyright file="FakeMattermostProbe.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Cli.Mattermost;

namespace Netclaw.Cli.Tests.Tui;

public sealed class FakeMattermostProbe : IMattermostProbe
{
    // When null (default), ResolveChannelIdsAsync echoes every input as a resolved channel (mimics
    // "all valid ids/names resolve"). Set it to stage a specific resolved/unresolved outcome.
    public MattermostChannelResolutionResult? NextResolutionResult { get; set; }

    public int ResolveCallCount { get; private set; }

    public Task<MattermostChannelResolutionResult> ResolveChannelIdsAsync(
        string serverUrl, string botToken, IReadOnlyList<string> channelIds, CancellationToken ct = default)
    {
        ResolveCallCount++;
        return Task.FromResult(NextResolutionResult ?? new MattermostChannelResolutionResult(
            true,
            null,
            [.. channelIds.Select(id => new ResolvedMattermostChannel(id, id, id))],
            []));
    }
}

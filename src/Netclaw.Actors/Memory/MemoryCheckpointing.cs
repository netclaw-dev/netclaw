// -----------------------------------------------------------------------
// <copyright file="MemoryCheckpointing.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using Netclaw.Actors.Protocol;

namespace Netclaw.Actors.Memory;

public sealed record MemoryCheckpointRequest(
    SessionId SessionId,
    Protocol.TurnId? TurnId,
    CheckpointTriggerType TriggerType,
    int Priority,
    object Payload);

public sealed record MemoryCheckpointEnqueueResult(string CheckpointId);

public interface IMemoryCheckpointSink
{
    Task<MemoryCheckpointEnqueueResult> EnqueueAsync(MemoryCheckpointRequest request, CancellationToken ct = default);
}

public sealed class NullMemoryCheckpointSink : IMemoryCheckpointSink
{
    public static readonly NullMemoryCheckpointSink Instance = new();

    public Task<MemoryCheckpointEnqueueResult> EnqueueAsync(MemoryCheckpointRequest request, CancellationToken ct = default)
    {
        return Task.FromResult(new MemoryCheckpointEnqueueResult($"noop-{Guid.NewGuid():N}"));
    }
}

public sealed class SQLiteMemoryCheckpointSink(
    SQLiteMemoryStore store,
    TimeProvider timeProvider) : IMemoryCheckpointSink
{
    public async Task<MemoryCheckpointEnqueueResult> EnqueueAsync(MemoryCheckpointRequest request, CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var checkpointId = $"cp-{Guid.NewGuid():N}";

        var payloadJson = request.Payload is string s
            ? s
            : JsonSerializer.Serialize(request.Payload);

        await store.EnqueueCheckpointAsync(new SQLiteMemoryCheckpoint(
            CheckpointId: checkpointId,
            SessionId: request.SessionId.Value,
            TurnId: request.TurnId?.Value,
            TriggerType: request.TriggerType.ToWireValue(),
            Priority: request.Priority,
            Status: "pending",
            PayloadJson: payloadJson,
            RetryCount: 0,
            CreatedAtMs: now,
            UpdatedAtMs: now), ct);

        return new MemoryCheckpointEnqueueResult(checkpointId);
    }
}

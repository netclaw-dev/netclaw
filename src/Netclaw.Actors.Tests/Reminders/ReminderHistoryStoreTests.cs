// -----------------------------------------------------------------------
// <copyright file="ReminderHistoryStoreTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Json;
using System.Text.Json.Serialization;
using Netclaw.Actors.Reminders;
using Netclaw.Configuration;
using Netclaw.Tests.Utilities;
using Xunit;

namespace Netclaw.Actors.Tests.Reminders;

public class ReminderHistoryStoreTests : IDisposable
{
    private readonly DisposableTempDir _dir = new();
    private readonly ReminderHistoryStore _store;
    private static readonly ReminderId TestId = new("test-reminder");

    public ReminderHistoryStoreTests()
    {
        var paths = new NetclawPaths(_dir.Path);
        Directory.CreateDirectory(paths.RemindersDirectory);
        _store = new ReminderHistoryStore(paths);
    }

    public void Dispose()
    {
        _dir.Dispose();
    }

    [Fact]
    public async Task Append_creates_file_and_stores_record()
    {
        var record = MakeRecord(true);

        await _store.AppendAsync(TestId, record);

        var records = await _store.ReadAsync(TestId, 10);
        Assert.Single(records);
        Assert.Equal(record.SessionId, records[0].SessionId);
        Assert.True(records[0].Success);
    }

    [Fact]
    public async Task Read_returns_empty_list_when_file_absent()
    {
        var records = await _store.ReadAsync(new ReminderId("does-not-exist"), 10);
        Assert.Empty(records);
    }

    [Fact]
    public async Task Append_multiple_records_preserves_order()
    {
        for (var i = 0; i < 3; i++)
            await _store.AppendAsync(TestId, MakeRecord(true, $"session-{i}"));

        var records = await _store.ReadAsync(TestId, 10);
        Assert.Equal(3, records.Count);
        Assert.Equal("session-0", records[0].SessionId);
        Assert.Equal("session-2", records[2].SessionId);
    }

    [Fact]
    public async Task Delete_removes_history_file()
    {
        await _store.AppendAsync(TestId, MakeRecord(true));

        _store.DeleteHistory(TestId);

        var records = await _store.ReadAsync(TestId, 10);
        Assert.Empty(records);
    }

    [Fact]
    public void Delete_is_idempotent_when_file_absent()
    {
        // Should not throw
        _store.DeleteHistory(new ReminderId("never-existed"));
    }

    [Fact]
    public async Task Read_respects_maxRecords_limit()
    {
        for (var i = 0; i < 5; i++)
            await _store.AppendAsync(TestId, MakeRecord(true, $"session-{i}"));

        var records = await _store.ReadAsync(TestId, 3);
        Assert.Equal(3, records.Count);
        // Should return the 3 newest
        Assert.Equal("session-2", records[0].SessionId);
        Assert.Equal("session-4", records[2].SessionId);
    }

    [Fact]
    public async Task Denied_record_round_trips_as_denied()
    {
        await _store.AppendAsync(TestId, MakeRecord(false) with { ToolDenied = true });

        var record = Assert.Single(await _store.ReadAsync(TestId, 10));
        Assert.True(record.ToolDenied);
        Assert.Equal("denied", record.Status);
    }

    [Theory]
    [InlineData("true", "ok")]
    [InlineData("false", "failed")]
    public async Task History_written_before_the_denied_status_existed_still_loads(string success, string status)
    {
        // The exact line shape that 0.27.1 wrote: five properties, no toolDenied.
        await File.WriteAllTextAsync(
            HistoryPath(),
            $$"""{"firedAt":"2026-10-07T08:00:03+00:00","success":{{success}},"durationMs":42,"sessionId":"s","errorMessage":null}""" + "\n",
            TestContext.Current.CancellationToken);

        var record = Assert.Single(await _store.ReadAsync(TestId, 10));

        Assert.False(record.ToolDenied);
        Assert.Equal(status, record.Status);
    }

    // Readers of other versions load these lines, so each outcome keeps its exact bytes.
    [Fact]
    public async Task Each_run_outcome_writes_its_exact_history_line()
    {
        ReminderRunOutcome[] outcomes =
        [
            new ReminderRunOutcome.Succeeded(),
            new ReminderRunOutcome.Denied("no approval"),
            new ReminderRunOutcome.Failed("timed out"),
            // An exception can have a blank message. The row keeps it.
            new ReminderRunOutcome.Failed("")
        ];

        foreach (var outcome in outcomes)
        {
            var completed = new ReminderExecutionCompleted(
                Guid.NewGuid(), TestId, outcome, new DateTimeOffset(2026, 10, 7, 8, 0, 3, TimeSpan.Zero), DurationMs: 42, SessionId: "s");
            await _store.AppendAsync(TestId, completed.History);
        }

        const string head = """{"firedAt":"2026-10-07T08:00:03+00:00","success":""";
        Assert.Equal(
            [
                head + """true,"durationMs":42,"sessionId":"s","errorMessage":null,"toolDenied":false}""",
                head + """false,"durationMs":42,"sessionId":"s","errorMessage":"no approval","toolDenied":true}""",
                head + """false,"durationMs":42,"sessionId":"s","errorMessage":"timed out","toolDenied":false}""",
                head + """false,"durationMs":42,"sessionId":"s","errorMessage":"","toolDenied":false}"""
            ],
            await File.ReadAllLinesAsync(HistoryPath(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_denied_run_reads_as_failed_to_a_reader_without_the_denied_flag()
    {
        await _store.AppendAsync(TestId, MakeRecord(false) with { ToolDenied = true });

        var line = Assert.Single(await File.ReadAllLinesAsync(
            HistoryPath(), TestContext.Current.CancellationToken));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() }
        };
        var older = JsonSerializer.Deserialize<Release0271HistoryRecord>(line, options);

        Assert.NotNull(older);
        Assert.False(older.Success);
        Assert.Equal("test error", older.ErrorMessage);
    }

    private string HistoryPath()
        => Path.Combine(new NetclawPaths(_dir.Path).RemindersDirectory, $"{TestId.Value}.history.jsonl");

    // The HistoryRecord shape of release 0.27.1.
    private sealed record Release0271HistoryRecord(
        DateTimeOffset FiredAt,
        bool Success,
        long DurationMs,
        string SessionId,
        string? ErrorMessage);

    private static HistoryRecord MakeRecord(bool success, string? sessionId = null) =>
        new(
            FiredAt: DateTimeOffset.UtcNow,
            Success: success,
            DurationMs: 1234,
            SessionId: sessionId ?? "reminder/test-reminder/1234567890",
            ErrorMessage: success ? null : "test error");
}

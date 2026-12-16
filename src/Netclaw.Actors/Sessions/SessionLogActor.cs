// -----------------------------------------------------------------------
// <copyright file="SessionLogActor.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Actor;
using System.Text;
using System.Text.Json;
using Akka.Event;
using Netclaw.Actors.Protocol;
using Netclaw.Configuration;
using Netclaw.Tools;
using Netclaw.Actors.SubAgents;
using Netclaw.Security;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Sessions;

/// <summary>
/// Per-session writer actor for the canonical <c>session.log</c> file.
/// Created lazily by <see cref="SessionLogDispatcher"/> on first message and
/// stopped via <see cref="ReceiveTimeout"/> after idle. Receives session
/// audit messages (<see cref="SendUserMessage"/>, <see cref="SessionOutput"/>)
/// and pre-formatted diagnostic lines (<see cref="SessionLogDiagnostic"/>)
/// from the MEL logger provider, and is the sole writer to the file path
/// computed from the resolved session storage paths.
///
/// File handle lifecycle:
/// - Open once in <see cref="PreStart"/> with append mode + read-share.
/// - The high-volume diagnostic lines are flushed in batches (after a write burst or on a
///   periodic tick), not per line: now that the whole per-session log stream lands here, an
///   fsync per line would dominate. The audit transcript (user/assistant/tool/usage) is
///   flushed immediately instead, so a hard process death cannot drop the audit record's tail.
///   <see cref="FlushTick"/> is <c>INotInfluenceReceiveTimeout</c> so the flush cadence does
///   not keep an idle session alive.
/// - Close/dispose in <see cref="PostStop"/> (which flushes) — no retry loop needed since
///   the handle is kept open and single-writer is enforced by the actor mailbox.
/// </summary>
public sealed class SessionLogActor : ReceiveActor, IWithTimers
{
    // Flush after this many buffered writes (bounds the buffer under a burst) or on the
    // periodic tick (bounds tail latency for a trickle), whichever comes first.
    private const int FlushAfterWrites = 256;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(1);

    private readonly SessionId _sessionId;
    private readonly SessionLogPath _logPath;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _idleTimeout;
    private readonly ILoggingAdapter _log = Context.GetLogger();
    private StreamWriter? _writer;
    private int _unflushedWrites;
    private bool _flushFailing;

    // Thinking streams in small deltas, and a secret can span two of them, where no pattern sees
    // it. The deltas of one run are joined and written as one line when the run ends, so the
    // whole run is redacted at once.
    private readonly StringBuilder _thinkingRun = new();

    public ITimerScheduler Timers { get; set; } = null!;

    /// <summary>Creates a writer for one already resolved session log path.</summary>
    /// <param name="sessionId">The owning session.</param>
    /// <param name="logPath">The canonical path resolved for this writer.</param>
    /// <param name="timeProvider">The clock used for audit timestamps.</param>
    /// <param name="idleTimeout">The optional writer passivation timeout.</param>
    /// <returns>Actor properties for the resolved writer.</returns>
    public static Props CreatePropsForPath(
        SessionId sessionId,
        SessionLogPath logPath,
        TimeProvider timeProvider,
        TimeSpan? idleTimeout = null) =>
        Props.Create(() => new SessionLogActor(
            sessionId,
            logPath,
            timeProvider,
            idleTimeout ?? TimeSpan.FromMinutes(10)));

    /// <summary>Creates the sole writer for <paramref name="logPath"/>.</summary>
    /// <param name="sessionId">The owning session.</param>
    /// <param name="logPath">The canonical path resolved for this writer.</param>
    /// <param name="timeProvider">The clock used for audit timestamps.</param>
    /// <param name="idleTimeout">The writer passivation timeout.</param>
    public SessionLogActor(
        SessionId sessionId,
        SessionLogPath logPath,
        TimeProvider timeProvider,
        TimeSpan idleTimeout)
    {
        _sessionId = sessionId;
        _logPath = logPath;
        _timeProvider = timeProvider;
        _idleTimeout = idleTimeout;

        Receive<SendUserMessage>(OnUserMessage);
        Receive<SessionOutput>(OnOutput);
        Receive<SessionLogDiagnostic>(OnDiagnostic);
        Receive<FlushTick>(_ => Flush());
        Receive<ReceiveTimeout>(_ => Context.Stop(Self));
    }

    // Periodic flush signal. INotInfluenceReceiveTimeout so the 1s cadence never resets the
    // session's idle-stop timer.
    private sealed class FlushTick : INotInfluenceReceiveTimeout
    {
        public static readonly FlushTick Instance = new();
        private FlushTick() { }
    }

    protected override void PreStart()
    {
        base.PreStart();
        Context.SetReceiveTimeout(_idleTimeout);

        var logPath = _logPath.Value;
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);

        // Open once: append mode + read-share so concurrent readers (tail, diagnostics, tests)
        // can open the file without conflicting with our writer handle.
        // FileShare.Delete also lets log rotation / Directory.Delete proceed on Windows.
        var stream = new FileStream(
            logPath,
            FileMode.Append,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            useAsync: false);

        _writer = new StreamWriter(stream) { AutoFlush = false };
        Timers.StartPeriodicTimer("session-log-flush", FlushTick.Instance, FlushInterval);
    }

    protected override void PostStop()
    {
        try
        {
            WriteThinkingRun();
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Dropped thinking audit line for {Session}", _sessionId.Value);
        }

        // Flush explicitly first so a write failure is reported via Flush's rate-limited warning.
        // Dispose flushes again; guard it so a still-failing disk (the _flushFailing state) cannot
        // throw IOException out of PostStop and bury the real cause under Akka's PostStop noise.
        Flush();
        try
        {
            _writer?.Dispose();
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Failed to close session.log for {Session}", _sessionId.Value);
        }
        base.PostStop();
    }

    // Buffered write: lines accumulate in the StreamWriter buffer and are flushed in batches.
    // Used for the high-volume diagnostic lines, where an fsync per line would dominate.
    private void Write(string line)
    {
        _writer?.WriteLine(line);
        if (++_unflushedWrites >= FlushAfterWrites)
            Flush();
    }

    // Durable write for the audit transcript (user/assistant/tool/usage lines): flush immediately
    // so a hard process death (SIGKILL/OOM) cannot drop the security/audit record's tail. The
    // flush also drains any diagnostics buffered before this line, so audit lines are natural
    // flush points. Diagnostics themselves stay on the batched Write() path above.
    private void WriteDurable(string line)
    {
        Write(line);
        Flush();
    }

    // Every transcript line is redacted and framed here, in one place. The timestamp header is
    // added after framing, so content can never start a line that reads as a new transcript
    // entry. Diagnostic lines need neither step: they come from the log pipeline, which has
    // already redacted and framed them.
    private void WriteTranscript(string body)
        => WriteDurable($"[{_timeProvider.GetUtcNow():o}] {LogTextFraming.Frame(SecretOutputRedactor.RedactForLogging(body))}");

    private void WriteThinkingRun()
    {
        if (_thinkingRun.Length == 0)
            return;

        // Not clipped: the log held every delta in full before, and WriteTranscript redacts the
        // whole run at once.
        var run = _thinkingRun.ToString();
        _thinkingRun.Clear();
        WriteTranscript($"Thinking (streamed): {run}");
    }

    // Redact before truncating: a cut can split a secret into a fragment that no pattern matches.
    private static string Clip(string text)
        => TextTruncation.EllipsisAppend(SecretOutputRedactor.RedactForLogging(text), 1000);

    private void Flush()
    {
        // Nothing buffered AND not in a failing state → skip. While failing, fall through so the
        // periodic 1s tick keeps retrying the flush (the bytes are still in the StreamWriter
        // buffer) and becomes durable as soon as the disk recovers — even with no new writes.
        if (_unflushedWrites == 0 && !_flushFailing)
            return;

        try
        {
            _writer?.Flush();
            _unflushedWrites = 0;
            if (_flushFailing)
            {
                _flushFailing = false;
                _log.Info("session.log flushing recovered for {Session}", _sessionId.Value);
            }
        }
        catch (Exception ex)
        {
            // Reset the write-batch counter so writes don't trigger a per-line flush storm during a
            // persistent failure (full disk, locked file); _flushFailing stays set, so the 1s tick
            // keeps retrying until recovery. Warn once on onset, once on recovery.
            _unflushedWrites = 0;
            if (!_flushFailing)
            {
                _flushFailing = true;
                _log.Warning(ex, "Failed to flush session.log for {Session}; further flush failures suppressed until recovery", _sessionId.Value);
            }
        }
    }

    private void OnUserMessage(SendUserMessage msg)
    {
        try
        {
            WriteThinkingRun();
            var mediaNote = msg.MediaReferences.Count > 0
                ? $" (+{msg.MediaReferences.Count} media)"
                : string.Empty;
            WriteTranscript($"User: {Clip(msg.Content)}{mediaNote}");
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Dropped user message audit line for {Session}", _sessionId.Value);
        }
    }

    private void OnOutput(SessionOutput output)
    {
        try
        {
            if (output is ThinkingDeltaOutput thinkingDelta)
            {
                _thinkingRun.Append(thinkingDelta.Delta);
                return;
            }

            // Any other output ends the run, and the run is written before it to keep the order.
            WriteThinkingRun();
            var line = output switch
            {
                TextOutput { Notice: true } notice => $"Netclaw: {Clip(notice.Text)}",
                TextOutput text => $"Assistant: {Clip(text.Text)}",
                ToolCallOutput toolCall => FormatToolCall(toolCall),
                ToolResultOutput toolResult => $"Tool result: {toolResult.ToolName} (call={toolResult.CallId}) → {Clip(toolResult.Result)}",
                ThinkingOutput thinking => $"Thinking: {Clip(thinking.Text)}",
                UsageOutput usage => $"Usage: in={usage.InputTokens} out={usage.OutputTokens} cached={usage.CachedInputTokens} reasoning={usage.ReasoningTokens} context={usage.UsagePercent:P0}",
                TurnCompleted tc => $"Turn {tc.TurnNumber} {tc.Outcome.ToString().ToLowerInvariant()}",
                SessionTitleOutput title => $"Title set: {title.Title}",
                CompactionOutput compaction =>
                    $"Compaction: {compaction.MessagesBefore} → {compaction.MessagesAfter} messages " +
                    $"(keep={compaction.KeepCountUsed}, context={compaction.PreCompactionInputTokens}/{compaction.ContextWindowTokens} tokens)",
                SubAgentOutput sa when sa.Phase == SubAgentPhase.Started =>
                    $"SubAgent started: {sa.AgentName} (tools={sa.ToolCount})",
                SubAgentOutput sa =>
                    $"SubAgent completed: {sa.AgentName} (success={sa.Success}, outcome={sa.Outcome.ToString().ToLowerInvariant()}, reason={sa.OutcomeReason?.Value ?? "-"}, duration={sa.Duration.TotalSeconds:F1}s, findings={sa.FindingsCount}, memory={sa.MemoryDecision ?? "n/a"}{(string.IsNullOrWhiteSpace(sa.MemoryDecisionReason) ? string.Empty : $", memoryReason={sa.MemoryDecisionReason}")})",
                ErrorOutput error => $"Error [{error.Category}] (ref: {error.CorrelationId:N}): {error.Message}",
                FileOutput file => $"File: {file.FileName} ({file.MimeType})",
                _ => null
            };

            if (line is not null)
            {
                WriteTranscript(line);
            }
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Dropped session log audit line for {Session}", _sessionId.Value);
        }
    }

    private void OnDiagnostic(SessionLogDiagnostic diagnostic)
    {
        try
        {
            Write(diagnostic.Line);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Dropped diagnostic audit line for {Session}", _sessionId.Value);
        }
    }

    private static string FormatToolCall(ToolCallOutput toolCall)
    {
        var args = toolCall.ArgumentsJson is not null
            ? $" args={FormatArguments(toolCall.ArgumentsJson)}"
            : string.Empty;
        return $"Tool call: {toolCall.ToolName} (call={toolCall.CallId}){args}";
    }

    // session.log can leave the host through the log pipeline, so the raw
    // arguments text must never reach it. Text that does not parse as an
    // object is dropped, not written as it is.
    private static string FormatArguments(string argumentsJson)
    {
        try
        {
            return ToolCallLogFormatter.FormatArguments(
                JsonSerializer.Deserialize<Dictionary<string, object?>>(argumentsJson));
        }
        catch (JsonException)
        {
            return "<arguments unavailable>";
        }
    }
}

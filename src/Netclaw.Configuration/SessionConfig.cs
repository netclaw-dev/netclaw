// -----------------------------------------------------------------------
// <copyright file="SessionConfig.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Microsoft.Extensions.Configuration;

namespace Netclaw.Configuration;

/// <summary>
/// Operator-facing session configuration. Bound from the <c>Session</c> section
/// in <c>netclaw.json</c> at startup.
///
/// Model-derived properties (ModelId, ContextWindowTokens, modalities) live in
/// <see cref="ModelCapabilities"/>. Internal tuning constants live in
/// <see cref="SessionTuning"/> (accessible via <see cref="Tuning"/>).
/// </summary>
public sealed record SessionConfig
{
    /// <summary>
    /// Legacy configuration field. The runtime preserves the value but does not enforce a fixed iteration ceiling.
    /// Exact recurrence rules govern repeated work. Deadlines, cancellation, and authorization still apply.
    /// </summary>
    public int MaxToolIterationsPerTurn { get; init; } = 60;

    /// <summary>
    /// Idle seconds before the session memory observer triggers distillation.
    /// The observer watches the conversation stream and distills memories
    /// when the session goes quiet for this duration.
    /// </summary>
    public int MemoryObserverIdleSeconds { get; init; } = 90;

    /// <summary>
    /// How long a session can be idle before passivating.
    /// The actor saves a snapshot and stops itself; re-creation by
    /// <c>GenericChildPerEntityParent</c> on next message recovers state from journal.
    /// Default one hour. Set to <see cref="TimeSpan.Zero"/> to disable.
    /// </summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Timeout for the primary per-turn LLM streaming call.
    /// Prevents sessions from remaining stuck in Processing forever when a
    /// provider stream stalls under network/backpressure failure modes.
    /// </summary>
    public TimeSpan TurnLlmTimeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Per-tool-call inactivity budget. Each tool call is consumed as a stream
    /// under its own watchdog: the call must produce its first item within this
    /// budget, and each later item resets it. A non-streaming tool emits only
    /// its single result, so it must finish within this budget. Enforced per
    /// call, so a stuck tool is caught without affecting siblings in the batch.
    /// </summary>
    public TimeSpan ToolExecutionTimeout { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Timeout for sidecar LLM calls (title generation, observer
    /// summaries, and memory extraction). Increase this when running slower
    /// models to reduce false timeout failures during background tasks.
    /// </summary>
    public TimeSpan SidecarLlmTimeout { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Maximum inactivity timeout between consecutive LLM streaming deltas.
    /// The timer resets on every delta. Once the first delta arrives the watchdog
    /// switches from <see cref="PrefillTimeout"/> to this tighter budget.
    /// Falls back to <see cref="TurnLlmTimeout"/> if not explicitly configured.
    /// </summary>
    public TimeSpan FirstTokenTimeout { get; init; } = TimeSpan.FromSeconds(600);

    /// <summary>
    /// Maximum time to wait for the first streaming delta from the LLM (covers
    /// queue wait + prompt prefill). Generous default because self-hosted backends
    /// can be legitimately silent for 10+ minutes during slot contention and cold
    /// prefill of large contexts. After the first delta, the watchdog switches to
    /// <see cref="FirstTokenTimeout"/>.
    /// </summary>
    public TimeSpan PrefillTimeout { get; init; } = TimeSpan.FromSeconds(1800);

    /// <summary>
    /// Hard ceiling on time without substantive output. Reset only by real
    /// streaming tokens — content-free <c>prompt_progress</c> keepalives never
    /// extend it — so a backend that heartbeats forever without producing a token
    /// is killed once this elapses. This is the progress-aware bound that catches a
    /// wedged stream the liveness watchdog (<see cref="PrefillTimeout"/> /
    /// <see cref="FirstTokenTimeout"/>) cannot, because keepalives refresh those.
    /// Because it is only reset by real output, it also caps the
    /// wait-for-first-token window.
    /// </summary>
    public TimeSpan NoProgressTimeout { get; init; } = TimeSpan.FromSeconds(1200);

    /// <summary>
    /// Internal tuning constants. Bindable from config for development/testing
    /// but not part of the documented operator surface.
    /// </summary>
    public SessionTuning Tuning { get; init; } = new();

    /// <summary>
    /// Bind from an <see cref="IConfigurationSection"/> with backward-compatible
    /// int-seconds keys for timeouts. Enforces a minimum of 1 second per timeout.
    /// </summary>
    public static SessionConfig BindFromConfiguration(IConfigurationSection section)
    {
        var raw = section.Get<RawSessionConfig>() ?? new RawSessionConfig();
        var tuning = BindTuning(section);

        var turnLlmTimeout = TimeSpan.FromSeconds(Math.Max(1, raw.TurnLlmTimeoutSeconds));

        return new SessionConfig
        {
            MaxToolIterationsPerTurn = raw.MaxToolIterationsPerTurn,
            MemoryObserverIdleSeconds = raw.MemoryObserverIdleSeconds,
            IdleTimeout = raw.IdleTimeout,
            TurnLlmTimeout = turnLlmTimeout,
            ToolExecutionTimeout = TimeSpan.FromSeconds(Math.Max(1, raw.ToolExecutionTimeoutSeconds)),
            SidecarLlmTimeout = TimeSpan.FromSeconds(Math.Max(1, raw.SidecarLlmTimeoutSeconds)),
            // Explicit value → TurnLlmTimeout fallback (if customized) → default
            FirstTokenTimeout = raw.FirstTokenTimeoutSeconds > 0
                ? TimeSpan.FromSeconds(raw.FirstTokenTimeoutSeconds)
                : raw.TurnLlmTimeoutSeconds != 180 ? turnLlmTimeout : TimeSpan.FromSeconds(600),
            PrefillTimeout = raw.PrefillTimeoutSeconds > 0
                ? TimeSpan.FromSeconds(raw.PrefillTimeoutSeconds)
                : TimeSpan.FromSeconds(1800),
            NoProgressTimeout = raw.NoProgressTimeoutSeconds > 0
                ? TimeSpan.FromSeconds(raw.NoProgressTimeoutSeconds)
                : TimeSpan.FromSeconds(1200),
            Tuning = tuning,
        };
    }

    /// <summary>
    /// The <see cref="SessionTuning"/> keys that <see cref="BindTuning"/> also
    /// reads from the root of the <c>Session</c> section. A key in
    /// <c>Session.Tuning</c> wins over the root alias. The configVersion 1 → 2
    /// migration moves these aliases into <c>Session.Tuning</c>. Keep this list
    /// equal to the keys that <see cref="BindTuning"/> resolves.
    /// </summary>
    public static readonly IReadOnlyList<string> LegacyRootTuningAliases =
    [
        nameof(SessionTuning.CompactionThreshold),
        nameof(SessionTuning.SnapshotInterval),
        nameof(SessionTuning.KeepRecentToolResults),
        nameof(SessionTuning.MaxInlineToolResultChars),
        nameof(SessionTuning.DiscoveredToolRetentionTurns),
        nameof(SessionTuning.DiscoveredToolMaxCount),
        nameof(SessionTuning.KeepRecentMessages),
        nameof(SessionTuning.TitleGenerationInterval),
        nameof(SessionTuning.DeterministicRetrievalEnabled),
        nameof(SessionTuning.MemoryDistillationTurnInterval),
        nameof(SessionTuning.MaxToolDescriptionChars),
        nameof(SessionTuning.MaxToolSchemaWarnChars),
        nameof(SessionTuning.MinimumRecallCompositeScore),
    ];

    private static SessionTuning BindTuning(IConfigurationSection section)
    {
        var tuningSection = section.GetSection("Tuning");
        var nested = tuningSection.Get<SessionTuning>() ?? new SessionTuning();
        ValidateCheckIn(nested);

        return nested with
        {
            CompactionThreshold = ResolveValue(tuningSection, section, nameof(SessionTuning.CompactionThreshold), nested.CompactionThreshold),
            SnapshotInterval = ResolveValue(tuningSection, section, nameof(SessionTuning.SnapshotInterval), nested.SnapshotInterval),
            KeepRecentToolResults = ResolveValue(tuningSection, section, nameof(SessionTuning.KeepRecentToolResults), nested.KeepRecentToolResults),
            MaxInlineToolResultChars = ResolveValue(tuningSection, section, nameof(SessionTuning.MaxInlineToolResultChars), nested.MaxInlineToolResultChars),
            DiscoveredToolRetentionTurns = ResolveValue(tuningSection, section, nameof(SessionTuning.DiscoveredToolRetentionTurns), nested.DiscoveredToolRetentionTurns),
            DiscoveredToolMaxCount = ResolveValue(tuningSection, section, nameof(SessionTuning.DiscoveredToolMaxCount), nested.DiscoveredToolMaxCount),
            KeepRecentMessages = ResolveValue(tuningSection, section, nameof(SessionTuning.KeepRecentMessages), nested.KeepRecentMessages),
            TitleGenerationInterval = ResolveValue(tuningSection, section, nameof(SessionTuning.TitleGenerationInterval), nested.TitleGenerationInterval),
            DeterministicRetrievalEnabled = ResolveValue(tuningSection, section, nameof(SessionTuning.DeterministicRetrievalEnabled), nested.DeterministicRetrievalEnabled),
            MemoryDistillationTurnInterval = ResolveValue(tuningSection, section, nameof(SessionTuning.MemoryDistillationTurnInterval), nested.MemoryDistillationTurnInterval),
            MaxToolDescriptionChars = ResolveValue(tuningSection, section, nameof(SessionTuning.MaxToolDescriptionChars), nested.MaxToolDescriptionChars),
            MaxToolSchemaWarnChars = ResolveValue(tuningSection, section, nameof(SessionTuning.MaxToolSchemaWarnChars), nested.MaxToolSchemaWarnChars),
            MinimumRecallCompositeScore = ResolveValue(tuningSection, section, nameof(SessionTuning.MinimumRecallCompositeScore), nested.MinimumRecallCompositeScore),
        };
    }

    // A zero or negative value would ask for an update on every request or withdraw tools at once. A withdrawal
    // threshold below the status threshold would end a turn before the model got any ask. Fail at bind
    // time, so the daemon does not start with a check-in rule that misbehaves.
    private static void ValidateCheckIn(SessionTuning tuning)
    {
        if (tuning.CheckInStatusSeconds <= 0)
            throw new InvalidOperationException(
                $"Session:Tuning:{nameof(SessionTuning.CheckInStatusSeconds)} must be positive, but it is {tuning.CheckInStatusSeconds}.");
        if (tuning.CheckInWithdrawSeconds < tuning.CheckInStatusSeconds)
            throw new InvalidOperationException(
                $"Session:Tuning:{nameof(SessionTuning.CheckInWithdrawSeconds)} ({tuning.CheckInWithdrawSeconds}) must be at least " +
                $"Session:Tuning:{nameof(SessionTuning.CheckInStatusSeconds)} ({tuning.CheckInStatusSeconds}).");
    }

    private static T ResolveValue<T>(IConfigurationSection preferredSection, IConfigurationSection fallbackSection, string key, T fallback)
    {
        if (preferredSection[key] is not null)
            return preferredSection.GetValue<T>(key)!;

        if (fallbackSection[key] is not null)
            return fallbackSection.GetValue<T>(key)!;

        return fallback;
    }

    /// <summary>
    /// Raw config shape matching the JSON keys (int-seconds for timeouts).
    /// Used only by <see cref="BindFromConfiguration"/>.
    /// </summary>
    private sealed record RawSessionConfig
    {
        public int MaxToolIterationsPerTurn { get; init; } = 60;
        public int MemoryObserverIdleSeconds { get; init; } = 90;
        public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromHours(1);
        public int TurnLlmTimeoutSeconds { get; init; } = 180;
        public int ToolExecutionTimeoutSeconds { get; init; } = 90;
        public int SidecarLlmTimeoutSeconds { get; init; } = 90;
        public int FirstTokenTimeoutSeconds { get; init; }
        public int PrefillTimeoutSeconds { get; init; }
        public int NoProgressTimeoutSeconds { get; init; }
    }
}

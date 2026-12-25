// -----------------------------------------------------------------------
// <copyright file="PromptTelemetry.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Diagnostics.Metrics;

namespace Netclaw.Actors.Sessions;

public static class PromptTelemetry
{
    public const string MeterName = "Netclaw.Prompts";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> PromptTokens = Meter.CreateCounter<long>("netclaw.session.prompt.tokens");
    private static readonly Counter<long> PrefixTokens = Meter.CreateCounter<long>("netclaw.session.prompt.prefix_tokens");
    private static readonly Counter<long> PromptRequests = Meter.CreateCounter<long>("netclaw.session.prompt.requests");
    private static readonly Counter<long> InjectedTokens = Meter.CreateCounter<long>("netclaw.session.prompt.injected_tokens");

    private static readonly Histogram<long> ModelRequests = Meter.CreateHistogram<long>("netclaw.session.turn.model_requests");
    private static readonly Histogram<long> ToolCalls = Meter.CreateHistogram<long>("netclaw.session.turn.tool_calls");

    internal static void RecordTurn(long requests, long calls, string origin, SessionProtocol.TurnOutcome outcome)
    {
        var source = new KeyValuePair<string, object?>("origin", origin);
        var result = new KeyValuePair<string, object?>("outcome", outcome == SessionProtocol.TurnOutcome.Failed ? "failed" : "completed");
        ModelRequests.Record(requests, source, result);
        ToolCalls.Record(calls, source, result);
    }

    internal static bool PromptEnabled => PromptTokens.Enabled || PrefixTokens.Enabled || PromptRequests.Enabled || InjectedTokens.Enabled;

    internal static void RecordPrompt(IReadOnlyDictionary<string, int> tokens, int prefix, string change, int skills, int recall)
    {
        foreach (var (component, size) in tokens)
            PromptTokens.Add(size, new KeyValuePair<string, object?>("component", component));
        PrefixTokens.Add(prefix);
        PromptRequests.Add(1, new KeyValuePair<string, object?>("change", change));
        InjectedTokens.Add(skills, new KeyValuePair<string, object?>("component", "skill_index"));
        InjectedTokens.Add(recall, new KeyValuePair<string, object?>("component", "memory_recall"));
    }
}

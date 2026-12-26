// -----------------------------------------------------------------------
// <copyright file="TurnTelemetryTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Netclaw.Actors.Hosting;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Sessions;
using Netclaw.Actors.Tools;
using Netclaw.Configuration;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Tests.Sessions;

// The listener observes the process-wide meter.
[CollectionDefinition(nameof(TurnTelemetryTests), DisableParallelization = true)]
public class TurnTelemetryCollection;

[Collection(nameof(TurnTelemetryTests))]
public class TurnTelemetryTests(ITestOutputHelper output) : LlmSessionTestBase(output)
{
    private readonly FakeChatClient _client = new();

    protected override void ConfigureSessionServices(IServiceCollection services)
    {
        services.AddSingleton<IChatClientProvider>(new SingleClientProvider(_client));
        services.AddSingleton(new ModelCapabilities { ModelId = "fake-model", ContextWindowTokens = 128_000 });
        services.AddSingleton(new SessionConfig { Tuning = new SessionTuning { TitleGenerationInterval = 0 } });
        services.AddSingleton<ISystemPromptProvider>(new StaticSystemPromptProvider("Test."));
        services.AddSingleton<IToolExecutor>(new FakeToolExecutor());
        var tools = new ToolRegistry();
        tools.Register(AIFunctionFactory.Create(() => "result", "web_search"), "web_search");
        services.AddSingleton(tools);
    }

    [Fact]
    public async Task Each_turn_reports_its_own_dispatches_and_tool_requests()
    {
        _client.ToolCallsOnFirstCall =
        [
            new FunctionCallContent("call-A", "web_search", new Dictionary<string, object?> { ["query"] = "A" }),
            new FunctionCallContent("call-B", "web_search", new Dictionary<string, object?> { ["query"] = "B" }),
            new FunctionCallContent("call-C", "web_search", new Dictionary<string, object?> { ["query"] = "C" })
        ];
        var samples = new ConcurrentQueue<(string Name, long Value, string Labels)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, owner) =>
            {
                if (instrument.Meter.Name == PromptTelemetry.MeterName && instrument is Histogram<long>)
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            samples.Enqueue((instrument.Name, value, string.Join(",", tags.ToArray().Select(t => $"{t.Key}={t.Value}")))));
        listener.Start();

        var subscriber = CreateTestProbe("turn-metrics");
        var id = new SessionId("test-channel/turn-metrics");
        await JoinAsync(subscriber, id, OutputFilter.None);
        var ct = TestContext.Current.CancellationToken;
        await SendAsync(id, "Search", null);
        await subscriber.ExpectMsgAsync<TurnCompleted>(TimeSpan.FromSeconds(10), cancellationToken: ct);
        await SendAsync(id, "Reply", null);
        await subscriber.ExpectMsgAsync<TurnCompleted>(TimeSpan.FromSeconds(10), cancellationToken: ct);

        const string labels = "origin=interactive,outcome=completed";
        Assert.Equal(
            [
                ("netclaw.session.turn.model_requests", 2L, labels),
                ("netclaw.session.turn.tool_calls", 3L, labels),
                ("netclaw.session.turn.model_requests", 1L, labels),
                ("netclaw.session.turn.tool_calls", 0L, labels)
            ], samples.ToArray());
    }
}

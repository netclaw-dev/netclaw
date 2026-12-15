// -----------------------------------------------------------------------
// <copyright file="TurnCheckInSessionTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Actor;
using Akka.Hosting;
using Akka.TestKit;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Netclaw.Actors.Channels;
using Netclaw.Actors.Hosting;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Reminders;
using Netclaw.Actors.Sessions;
using Netclaw.Actors.Sessions.Handlers;
using Netclaw.Actors.Tools;
using Netclaw.Configuration;
using Netclaw.Security;
using Netclaw.Tools;
using Xunit;
using ChatRole = Microsoft.Extensions.AI.ChatRole;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Tests.Sessions;

/// <summary>
/// The check-in rule on a live session. Each tool run moves the fake clock one minute and then sends the check-in
/// tick, so the tick sees the silence of that point in the turn. The session gets the tick before the tool result,
/// because both come from the same thread in that order.
/// </summary>
public sealed class TurnCheckInSessionTests(ITestOutputHelper output) : LlmSessionTestBase(output)
{
    private const string PausedNudge = "Netclaw paused your tools";
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-15T16:02:00Z"));
    private readonly ScriptedChatClient _client = new();
    private readonly ClockToolExecutor _executor = new();

    protected override void ConfigureSessionServices(IServiceCollection services)
    {
        services.AddSingleton<TimeProvider>(_time);
        services.AddSingleton<IChatClientProvider>(new SingleClientProvider(_client));
        services.AddSingleton(new ModelCapabilities { ModelId = "fake-model", ContextWindowTokens = 1_000_000 });
        services.AddSingleton(new SessionConfig { Tuning = new SessionTuning { TitleGenerationInterval = 0 } });
        services.AddSingleton<ISystemPromptProvider>(new StaticSystemPromptProvider("You are a test assistant."));
        services.AddSingleton<IToolExecutor>(_executor);
        var registry = new ToolRegistry();
        registry.RegisterCore(AIFunctionFactory.Create((string path) => "notes", "read_notes"), "builtin");
        services.AddSingleton(registry);
    }

    [Fact]
    public async Task A_silent_tool_loop_gets_one_status_line_after_five_minutes()
    {
        var sessionId = new SessionId("check-in/status");
        _client.Respond = n => n <= 6 ? Calls(n) : Text("Done.");
        _executor.OnExecute = _ => MinuteThenTickAsync(sessionId);

        var outputs = await RunTurnAsync(sessionId, "Read the notes.");

        var notice = Assert.Single(Notices(outputs));
        Assert.Equal("Still working: 5 min so far, 5 tool calls. Latest step: Read notes part 5.", notice);
        Assert.Equal(6, _executor.Count);
        // The status line is for the person. The model never reads it.
        Assert.DoesNotContain(_client.Calls, static call => call.Messages.Any(static m => m.Text.Contains("Still working")));
    }

    [Fact]
    public async Task Preamble_text_from_the_model_restarts_the_silence()
    {
        var sessionId = new SessionId("check-in/preamble");
        // Response 3 arrives after two runs, at minute 2, and carries text for the person.
        _client.Respond = n => n switch
        {
            3 => Calls(n, text: "I found the plan file. I read the rest now."),
            <= 8 => Calls(n),
            _ => Text("Done.")
        };
        _executor.OnExecute = _ => MinuteThenTickAsync(sessionId);

        var outputs = await RunTurnAsync(sessionId, "Read the notes.");

        // Without the reset the status line comes at minute 5. With it, the line comes 5 minutes after minute 2.
        var notice = Assert.Single(Notices(outputs));
        Assert.StartsWith("Still working: 7 min so far, 7 tool calls.", notice);
    }

    [Fact]
    public async Task Person_input_that_joins_a_silent_turn_gets_a_status_line_at_once()
    {
        var sessionId = new SessionId("check-in/person-input");
        _client.Respond = n => n <= 2 ? Calls(n) : Text("Done.");
        _executor.OnExecute = async count =>
        {
            if (count != 2)
                return;
            _time.Advance(TimeSpan.FromMinutes(2));
            // The ack comes after the session handles the input, so the status line is out before the run ends.
            await SendAsync(sessionId, "hmm?", source: null);
        };

        var outputs = await RunTurnAsync(sessionId, "Read the notes.");

        var notice = Assert.Single(Notices(outputs));
        Assert.StartsWith("Still working: 2 min so far, 2 tool calls.", notice);
    }

    [Fact]
    public async Task Automation_input_that_waits_on_a_silent_turn_gets_no_status_line()
    {
        var sessionId = new SessionId("check-in/automation-input");
        _client.Respond = n => n <= 2 ? Calls(n) : Text("Done.");
        _executor.OnExecute = async count =>
        {
            if (count != 2)
                return;
            _time.Advance(TimeSpan.FromMinutes(2));
            await SendAsync(sessionId, "Reminder: check the build.", ReminderSource("fire-1"));
        };

        var subscriber = await JoinAsync(sessionId);
        await SendAsync(sessionId, "Read the notes.", source: null);
        // The reminder runs its own turn after the person turn.
        var outputs = await CollectAsync(subscriber, turns: 2);

        Assert.Empty(Notices(outputs));
    }

    [Fact]
    public async Task After_twenty_silent_minutes_the_next_request_has_no_tools_and_ignored_calls_never_run()
    {
        var sessionId = new SessionId("check-in/withdraw-calls");
        // The scripted model ignores the none mode and asks for a tool again.
        _client.Respond = Calls;
        _executor.OnExecute = _ => MinuteThenTickAsync(sessionId);

        var outputs = await RunTurnAsync(sessionId, "Read the notes.");

        Assert.Equal(20, _executor.Count);
        Assert.Equal(21, _client.Calls.Count);
        var withdrawn = _client.Calls[^1];
        Assert.IsType<NoneChatToolMode>(withdrawn.ToolMode);
        Assert.Contains("read_notes", withdrawn.ToolNames);
        Assert.Contains(PausedNudge, withdrawn.Messages[^1].Text);
        Assert.All(_client.Calls.SkipLast(1), static call => Assert.IsNotType<NoneChatToolMode>(call.ToolMode));

        Assert.DoesNotContain(outputs, static o => o is ErrorOutput);
        Assert.Equal(TurnOutcome.Completed, Assert.IsType<TurnCompleted>(outputs[^1]).Outcome);
        Assert.Equal(
            "I stopped after 20 min without an update, and I did not write a summary. Reply in this thread to continue the work.",
            Notices(outputs)[^1]);
    }

    [Fact]
    public async Task An_empty_reply_after_the_withdrawal_gets_no_retry_with_tools()
    {
        var sessionId = new SessionId("check-in/withdraw-empty");
        // The normal empty-reply retry would make one more request, and that request would have its tools again.
        _client.Respond = n => n <= 20 ? Calls(n) : new ChatMessage(ChatRole.Assistant, []);
        _executor.OnExecute = _ => MinuteThenTickAsync(sessionId);

        var outputs = await RunTurnAsync(sessionId, "Read the notes.");

        Assert.Equal(21, _client.Calls.Count);
        Assert.DoesNotContain(outputs, static o => o is ErrorOutput);
        Assert.StartsWith("I stopped after 20 min", Notices(outputs)[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task After_the_withdrawal_model_text_is_the_reply_and_the_nudge_stays_out_of_history()
    {
        var sessionId = new SessionId("check-in/withdraw-text");
        const string report = "I read 20 note files. I did not read part 21. Tell me if I should go on.";
        _client.Respond = n => n switch
        {
            <= 20 => Calls(n),
            21 => Calls(n, text: report),
            _ => Text("Going on.")
        };
        _executor.OnExecute = _ => MinuteThenTickAsync(sessionId);

        var outputs = await RunTurnAsync(sessionId, "Read the notes.");

        Assert.Equal(20, _executor.Count);
        Assert.Contains(outputs, static o => o is TextOutput { Notice: false, Text: report });
        Assert.DoesNotContain(Notices(outputs), static n => n.StartsWith("I stopped", StringComparison.Ordinal));

        _executor.OnExecute = _ => Task.CompletedTask;
        await RunTurnAsync(sessionId, "Yes, go on.");

        var next = _client.Calls[^1];
        Assert.IsNotType<NoneChatToolMode>(next.ToolMode);
        Assert.Contains(next.Messages, static m => m.Text.Contains(report));
        Assert.DoesNotContain(next.Messages, static m => m.Text.Contains(PausedNudge));
    }

    [Fact]
    public async Task A_long_loop_that_posts_progress_keeps_its_tools()
    {
        var sessionId = new SessionId("check-in/long-progress");
        // 60 rounds over 60 minutes. Every tenth response tells the person how far the work got.
        _client.Respond = n => n switch
        {
            <= 60 when n % 10 == 0 => Calls(n, text: $"Progress: {n} parts read."),
            <= 60 => Calls(n),
            _ => Text("All 60 parts read.")
        };
        _executor.OnExecute = _ => MinuteThenTickAsync(sessionId);

        var outputs = await RunTurnAsync(sessionId, "Read the notes.", TimeSpan.FromSeconds(60));

        Assert.Equal(60, _executor.Count);
        Assert.All(_client.Calls, static call => Assert.IsNotType<NoneChatToolMode>(call.ToolMode));
        Assert.Contains(outputs, static o => o is TextOutput { Notice: false, Text: "All 60 parts read." });
        Assert.Equal(TurnOutcome.Completed, Assert.IsType<TurnCompleted>(outputs[^1]).Outcome);
    }

    private async Task MinuteThenTickAsync(SessionId sessionId)
    {
        _time.Advance(TimeSpan.FromMinutes(1));
        var session = await Sys.ActorSelection($"/user/session-manager/{Uri.EscapeDataString(sessionId.Value)}")
            .ResolveOne(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        session.Tell(CheckInTick.Instance);
    }

    private async Task<IReadOnlyList<object>> RunTurnAsync(SessionId sessionId, string content, TimeSpan? timeout = null)
    {
        var subscriber = await JoinAsync(sessionId);
        await SendAsync(sessionId, content, source: null);
        return await CollectAsync(subscriber, turns: 1, timeout);
    }

    private async Task<TestProbe> JoinAsync(SessionId sessionId)
    {
        var subscriber = CreateTestProbe();
        await ActorRegistry.Get<SessionManagerActorKey>().Ask<SessionJoined>(new JoinSession(subscriber)
        {
            SessionId = sessionId, Filter = OutputFilter.Full
        }, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await subscriber.ExpectMsgAsync<SessionJoined>(cancellationToken: TestContext.Current.CancellationToken);
        return subscriber;
    }

    private Task<CommandAck> SendAsync(SessionId sessionId, string content, MessageSource? source)
        => ActorRegistry.Get<SessionManagerActorKey>().Ask<CommandAck>(new SendUserMessage
        {
            SessionId = sessionId, Content = content, Source = source
        }, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

    private static async Task<IReadOnlyList<object>> CollectAsync(TestProbe subscriber, int turns, TimeSpan? timeout = null)
    {
        var outputs = new List<object>();
        var completed = 0;
        await subscriber.FishForMessageAsync<object>(message =>
        {
            outputs.Add(message);
            return message is TurnCompleted && ++completed == turns;
        }, timeout ?? TimeSpan.FromSeconds(20), cancellationToken: TestContext.Current.CancellationToken);
        return outputs;
    }

    private static List<string> Notices(IEnumerable<object> outputs)
        => outputs.OfType<TextOutput>().Where(static o => o.Notice).Select(static o => o.Text).ToList();

    private static MessageSource ReminderSource(string fireKey) => new()
    {
        ChannelType = ChannelType.Slack,
        SenderId = new SenderId("reminder-system"),
        MessageId = fireKey,
        TurnId = new TurnId(fireKey),
        ReminderId = new ReminderId(fireKey),
        Audience = TrustAudience.Personal,
        Boundary = TrustBoundary.Personal,
        Principal = PrincipalClassification.VerifiedAutomation,
        Provenance = new SourceProvenance(TransportAuthenticity.LocalProcess, PayloadTaint.Trusted)
        {
            SourceKind = new SourceKind("reminder")
        },
        ReceivedAt = DateTimeOffset.Parse("2026-12-15T16:02:00Z")
    };

    // Distinct arguments on each call, so the recurrence guard never refuses one.
    private static ChatMessage Calls(int n) => Calls(n, text: null);

    private static ChatMessage Calls(int n, string? text)
    {
        var contents = new List<AIContent>();
        if (text is not null)
            contents.Add(new TextContent(text));
        contents.Add(new FunctionCallContent($"call-{n}", "read_notes", new Dictionary<string, object?>
        {
            ["path"] = $"notes-{n}.md",
            ["_rationale"] = $"Read notes part {n}."
        }));
        return new ChatMessage(ChatRole.Assistant, contents);
    }

    private static ChatMessage Text(string text) => new(ChatRole.Assistant, text);

    private sealed record ModelCall(IReadOnlyList<ChatMessage> Messages, ChatToolMode? ToolMode, IReadOnlyList<string> ToolNames);

    /// <summary>
    /// Answers each turn request (a request that offers tools) from <see cref="Respond"/>, by its number from 1.
    /// A request without tools is a side call, such as memory work, and gets a short text.
    /// </summary>
    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly object _gate = new();
        private readonly List<ModelCall> _calls = [];

        public Func<int, ChatMessage> Respond { get; set; } = static _ => new ChatMessage(ChatRole.Assistant, "Done.");

        public IReadOnlyList<ModelCall> Calls
        {
            get { lock (_gate) { return _calls.ToArray(); } }
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            if (options?.Tools is not { Count: > 0 } tools)
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "side reply")));

            int number;
            lock (_gate)
            {
                _calls.Add(new ModelCall(messages.ToArray(), options.ToolMode, tools.Select(static t => t.Name).ToArray()));
                number = _calls.Count;
            }
            return Task.FromResult(new ChatResponse(Respond(number)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var update in response.ToChatResponseUpdates())
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class ClockToolExecutor : IToolExecutor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public Func<int, Task> OnExecute { get; set; } = static _ => Task.CompletedTask;

        public Task AuthorizeAsync(FunctionCallContent call, ToolExecutionContext context, CancellationToken ct = default)
            => Task.CompletedTask;

        public async Task<string> ExecuteAsync(FunctionCallContent call, ToolExecutionContext context, CancellationToken ct = default)
        {
            await OnExecute(Interlocked.Increment(ref _count));
            return "notes";
        }
    }
}

/// <summary>Time that a pending approval waits is not silence.</summary>
public sealed class TurnCheckInApprovalWaitTests(ITestOutputHelper output) : ApprovalWaitTestBase(output)
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-15T16:02:00Z"));

    protected override void ConfigureSessionServices(IServiceCollection services)
    {
        base.ConfigureSessionServices(services);
        services.AddSingleton<TimeProvider>(_time);
    }

    [Fact]
    public async Task A_thirty_minute_approval_wait_posts_no_status_line_and_withdraws_no_tools()
    {
        var sessionId = new SessionId("check-in/approval-wait");
        var subscriber = CreateTestProbe();
        await JoinAsync(subscriber, sessionId, OutputFilter.Full);
        await ParkApprovalAsync(sessionId);

        _time.Advance(TimeSpan.FromMinutes(30));
        (await ResolveSessionAsync(sessionId)).Tell(CheckInTick.Instance);
        Answer(sessionId, approve: true);

        var outputs = new List<object>();
        await subscriber.FishForMessageAsync<object>(message =>
        {
            outputs.Add(message);
            return message is TurnCompleted;
        }, TimeSpan.FromSeconds(20), cancellationToken: TestContext.Current.CancellationToken);

        Assert.DoesNotContain(outputs, static o => o is TextOutput { Notice: true });
        Assert.All(FakeChat.ReceivedOptions, static options => Assert.IsNotType<NoneChatToolMode>(options?.ToolMode));
    }
}

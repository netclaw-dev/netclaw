// -----------------------------------------------------------------------
// <copyright file="Program.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Netclaw.Actors.Channels;
using Netclaw.Actors.SubAgents;
using Netclaw.Cli.Daemon;
using R3;
using static Netclaw.Actors.Sessions.SessionProtocol;

if (args.Length != 5 || !int.TryParse(args[1], out var timeoutSeconds) || !int.TryParse(args[2], out var requiredChildren))
{
    Console.Error.WriteLine("Usage: coordination-observer <daemon-endpoint> <timeout-seconds> <required-children> <prompt> <log-path>");
    return 2;
}

var outputs = Channel.CreateUnbounded<SessionOutput>();
var calls = new List<object>();
var turnResponses = new List<string>();
var currentResponse = new StringBuilder();
var firstResponse = "";
var finalResponse = "";
var sessionIdValue = "";
var startedChildren = 0;
var completedChildren = 0;
var turnCompletions = 0;
var activeChildrenAtFirstCompletion = 0;
var receivedTextDelta = false;
var completed = false;
var endedIdleWithoutOutcome = false;
var timedOut = false;

using var log = new StreamWriter(args[4], append: false) { AutoFlush = true };
await using var client = new DaemonClient(args[0]);
using var subscription = client.SessionOutput.Subscribe(output => outputs.Writer.TryWrite(output));
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
var cancellationToken = timeout.Token;

try
{
    await client.ConnectAsync(cancellationToken);
    var sessionId = await client.CreateSessionAsync(ChannelType.Headless, cancellationToken);
    sessionIdValue = sessionId;
    log.WriteLine($"[{TimeProvider.System.GetUtcNow():o}] Headless session started: {sessionId}");
    await client.SendAsync(
        args[3],
        cancellationToken);

    while (!completed && !endedIdleWithoutOutcome)
    {
        var output = await outputs.Reader.ReadAsync(cancellationToken);
        switch (output)
        {
            case TextDeltaOutput delta:
                currentResponse.Append(delta.Delta);
                receivedTextDelta = true;
                break;
            case TextOutput text when !receivedTextDelta:
                currentResponse.Append(text.Text);
                break;
            case ToolCallOutput call:
                calls.Add(new
                {
                    callId = call.CallId.Value,
                    toolName = call.ToolName.Value,
                    argumentsJson = call.ArgumentsJson
                });
                break;
            case SubAgentOutput child when child.Phase == SubAgentPhase.Started:
                startedChildren++;
                break;
            case SubAgentOutput child when child.Phase == SubAgentPhase.Completed:
                completedChildren++;
                break;
            case TurnCompleted turn:
                log.WriteLine($"[{TimeProvider.System.GetUtcNow():o}] TURN_COMPLETED: turn={turn.TurnNumber}");
                turnCompletions++;
                finalResponse = currentResponse.ToString();
                turnResponses.Add(finalResponse);
                if (turnCompletions == 1)
                {
                    firstResponse = finalResponse;
                    activeChildrenAtFirstCompletion = startedChildren - completedChildren;
                }
                currentResponse.Clear();
                receivedTextDelta = false;
                break;
            case ErrorOutput error:
                log.WriteLine($"[{TimeProvider.System.GetUtcNow():o}] ERROR: {error.Message}");
                throw new InvalidOperationException(error.Message);
        }

        completed = HasFinalOutcome();
        if (!completed && output is TurnCompleted end && IsIdle(end))
        {
            endedIdleWithoutOutcome = true;
            log.WriteLine($"[{TimeProvider.System.GetUtcNow():o}] ENDED_IDLE_WITHOUT_OUTCOME: started={startedChildren} completed={completedChildren} required={requiredChildren}");
        }
    }
}
catch (OperationCanceledException) when (timeout.IsCancellationRequested)
{
    timedOut = true;
    finalResponse = currentResponse.ToString();
}

var automaticContinuation = turnCompletions > 1 && completedChildren >= requiredChildren;
var envelope = new
{
    sessionId = sessionIdValue,
    response = finalResponse,
    toolCalls = calls,
    coordination = new
    {
        initialResponse = firstResponse,
        activeChildrenAtFirstCompletion,
        completedChildren,
        turnCompletions,
        turnResponses,
        userMessagesSent = 1,
        automaticContinuation,
        endedIdleWithoutOutcome
    }
};
Console.WriteLine(JsonSerializer.Serialize(envelope, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
// An idle end exits 0: the harness judges the envelope as one trial. Exit 124 stays the time limit.
return completed || endedIdleWithoutOutcome ? 0 : timedOut ? 124 : 1;

// True when no later turn can start from a child run. The session puts in OpenChildRunIds each run that
// still runs, and each ended run whose result notice no turn consumed. The child count cannot show the
// second state: a child can complete before the turn ends, and its notice turn comes later.
// HeadlessChannel.EndsRun uses the same signal. The count check also keeps the wait when the daemon
// reports a child as active but lists no open run.
bool IsIdle(TurnCompleted turn)
    => turn.OpenChildRunIds.Count == 0 && startedChildren <= completedChildren;

bool HasFinalOutcome()
{
    if (completedChildren < requiredChildren)
        return false;

    if (HasSynthesisFields(finalResponse))
        return turnCompletions > 1 && activeChildrenAtFirstCompletion > 0;

    return HasArtifactReviewFields(finalResponse);
}

static bool HasSynthesisFields(string response)
{
    try
    {
        using var document = JsonDocument.Parse(response);
        var root = document.RootElement;
        return root.ValueKind == JsonValueKind.Object &&
               root.TryGetProperty("eastUnresolved", out var east) && east.ValueKind == JsonValueKind.Number &&
               root.TryGetProperty("westUnresolved", out var west) && west.ValueKind == JsonValueKind.Number &&
               root.TryGetProperty("totalUnresolved", out var total) && total.ValueKind == JsonValueKind.Number &&
               root.TryGetProperty("highestRegion", out var highest) && highest.ValueKind == JsonValueKind.String;
    }
    catch (JsonException)
    {
        return false;
    }
}

static bool HasArtifactReviewFields(string response)
{
    try
    {
        using var document = JsonDocument.Parse(response);
        var root = document.RootElement;
        return root.ValueKind == JsonValueKind.Object &&
               HasArtifactFields(root, "artifactA", "observedForTwoPending", "expectedForTwoPending") &&
               HasArtifactFields(root, "artifactB", "observedForZeroPending", "expectedForZeroPending");
    }
    catch (JsonException)
    {
        return false;
    }
}

static bool HasArtifactFields(JsonElement root, string artifactName, string observedField, string expectedField)
{
    return root.TryGetProperty(artifactName, out var artifact) &&
           artifact.ValueKind == JsonValueKind.Object &&
           artifact.TryGetProperty("verdict", out var verdict) && verdict.ValueKind == JsonValueKind.String &&
           artifact.TryGetProperty(observedField, out var observed) && observed.ValueKind is JsonValueKind.True or JsonValueKind.False &&
           artifact.TryGetProperty(expectedField, out var expected) && expected.ValueKind is JsonValueKind.True or JsonValueKind.False;
}

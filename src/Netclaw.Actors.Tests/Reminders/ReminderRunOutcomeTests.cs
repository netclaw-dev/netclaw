// -----------------------------------------------------------------------
// <copyright file="ReminderRunOutcomeTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Actors.Channels;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Reminders;
using Netclaw.Configuration;
using Netclaw.Tools;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Tests.Reminders;

/// <summary>
/// Specs for <see cref="ReminderRunOutcome.OfCompletedTurn"/>. A row lists the tool results of the run in order.
/// <c>send</c> is the notification tool and <c>shell</c> is any other tool. Each result is <c>ok</c>, <c>error</c>
/// (the call ran and failed), or <c>denied</c> (authorization stopped the call).
/// </summary>
public sealed class ReminderRunOutcomeTests
{
    private const string NotSent = "failed: Channel delivery was required but no notification tool was invoked.";
    private const string SendError = "failed: Error: send";
    private const string SendDenied = "denied: Tool call denied (send_channel_message): no approval";
    private const string ShellDenied = "denied: Tool call denied (shell_execute): no approval";

    [Theory]
    // Channel delivery that the policy requires.
    [InlineData(DeliveryKind.Channel, true, "send:ok", "succeeded")]
    [InlineData(DeliveryKind.Channel, true, "", NotSent)]
    [InlineData(DeliveryKind.Channel, true, "send:error", SendError)]
    [InlineData(DeliveryKind.Channel, true, "send:error send:ok", "succeeded")]
    [InlineData(DeliveryKind.Channel, true, "shell:error send:ok", "succeeded")]
    // A denied notification is a denial. The last attempt decides.
    [InlineData(DeliveryKind.Channel, true, "send:denied", SendDenied)]
    [InlineData(DeliveryKind.Channel, true, "send:ok send:denied", SendDenied)]
    [InlineData(DeliveryKind.Channel, true, "send:denied send:error", SendError)]
    // Any denied call marks the run, also when the model then delivers. A delivery failure is still a failure.
    [InlineData(DeliveryKind.Channel, true, "shell:denied send:ok", ShellDenied)]
    [InlineData(DeliveryKind.Channel, true, "shell:denied send:denied", ShellDenied)]
    [InlineData(DeliveryKind.Channel, true, "shell:denied", NotSent)]
    [InlineData(DeliveryKind.Channel, true, "shell:denied send:error", SendError)]
    // Optional delivery: the model may send nothing, but a failed attempt is still a failure.
    [InlineData(DeliveryKind.Channel, false, "", "succeeded")]
    [InlineData(DeliveryKind.Channel, false, "send:error", SendError)]
    [InlineData(DeliveryKind.Channel, false, "shell:denied", ShellDenied)]
    // Without channel delivery no notification is expected.
    [InlineData(DeliveryKind.None, true, "", "succeeded")]
    [InlineData(DeliveryKind.None, true, "shell:denied", ShellDenied)]
    [InlineData(DeliveryKind.CurrentSession, true, "", "succeeded")]
    public void A_completed_turn_gets_one_outcome(DeliveryKind kind, bool deliveryRequired, string calls, string expected)
    {
        var output = new ExecutionOutputAccumulator(new ToolName("send_channel_message"));
        foreach (var call in calls.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            output.ProcessOutput(ResultOf(call));

        var outcome = ReminderRunOutcome.OfCompletedTurn(output, Definition(kind, deliveryRequired));

        Assert.Equal(expected, outcome switch
        {
            ReminderRunOutcome.Succeeded => "succeeded",
            ReminderRunOutcome.Denied denied => $"denied: {denied.Reason}",
            ReminderRunOutcome.Failed failed => $"failed: {failed.Reason}",
        });
    }

    private static ToolResultOutput ResultOf(string call)
    {
        var parts = call.Split(':');
        return new ToolResultOutput
        {
            SessionId = new SessionId("reminder/outcome"),
            CallId = new ToolCallId("call"),
            ToolName = new ToolName(parts[0] == "send" ? "send_channel_message" : "shell_execute"),
            Result = parts[1] switch
            {
                "ok" => "Message sent to channel C1.",
                "error" => $"Error: {parts[0]}",
                "denied" => "no approval",
                _ => throw new ArgumentException($"Unknown result '{call}'.", nameof(call))
            },
            FailureCode = parts[1] == "denied" ? ToolResultOutput.AccessDeniedFailureCode : null
        };
    }

    private static ReminderDefinition Definition(DeliveryKind kind, bool deliveryRequired) => new()
    {
        Id = new ReminderId("outcome"),
        Title = "Outcome",
        Instructions = "Do something.",
        Delivery = new ReminderDelivery { Kind = kind },
        DeliveryRequired = deliveryRequired,
        Schedule = new ReminderSchedule { Type = ReminderScheduleType.OneShot },
        Audience = TrustAudience.Team,
        Boundary = TrustBoundary.Team
    };
}

// -----------------------------------------------------------------------
// <copyright file="ExecutionOutputAccumulatorTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Netclaw.Actors.Channels;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Sessions.Handlers;
using Netclaw.Configuration;
using Netclaw.Tools;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Tests.Channels;

public sealed class ExecutionOutputAccumulatorTests
{
    private static readonly SessionId TestSessionId = new("test/session");
    private static readonly ToolName TestNotifyTool = new("send_channel_message");

    [Fact]
    public void TextDeltaOutput_accumulates_text()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);

        var action1 = acc.ProcessOutput(new TextDeltaOutput("Hello ") { SessionId = TestSessionId });
        var action2 = acc.ProcessOutput(new TextDeltaOutput("world") { SessionId = TestSessionId });

        Assert.Equal(OutputAction.Continue, action1);
        Assert.Equal(OutputAction.Continue, action2);
        Assert.Equal("Hello world", acc.GetAccumulatedText());
    }

    [Fact]
    public void TextOutput_accumulates_when_no_prior_delta()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);

        acc.ProcessOutput(new TextOutput("Full text") { SessionId = TestSessionId });

        Assert.Equal("Full text", acc.GetAccumulatedText());
    }

    [Fact]
    public void TextOutput_ignored_after_TextDeltaOutput()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);

        acc.ProcessOutput(new TextDeltaOutput("streamed") { SessionId = TestSessionId });
        acc.ProcessOutput(new TextOutput("assembled") { SessionId = TestSessionId });

        Assert.Equal("streamed", acc.GetAccumulatedText());
    }

    [Fact]
    public void TurnCompleted_returns_TurnCompleted_action()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);

        var action = acc.ProcessOutput(new TurnCompleted { SessionId = TestSessionId, TurnNumber = new Netclaw.Actors.Protocol.TurnNumber(1), OpenChildRunIds = [] });

        Assert.Equal(OutputAction.TurnCompleted, action);
    }

    [Fact]
    public void ErrorOutput_returns_Error_action_and_stores_details()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);
        var cause = new InvalidOperationException("inner");

        var action = acc.ProcessOutput(new ErrorOutput
        {
            SessionId = TestSessionId,
            Message = "Something failed",
            Category = ErrorCategory.ProviderFailure,
            Cause = cause
        });

        Assert.Equal(OutputAction.Error, action);
        Assert.Equal("Something failed", acc.LastErrorMessage);
        Assert.Equal(ErrorCategory.ProviderFailure, acc.LastErrorCategory);
        Assert.Same(cause, acc.LastErrorCause);
    }

    [Fact]
    public void BufferFlush_returns_Continue()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);

        var action = acc.ProcessOutput(new BufferFlush { SessionId = TestSessionId });

        Assert.Equal(OutputAction.Continue, action);
    }

    [Fact]
    public void Tracks_successful_notification_tool_result()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);

        acc.ProcessOutput(new ToolResultOutput
        {
            SessionId = TestSessionId,
            CallId = new Netclaw.Tools.ToolCallId("call-1"),
            ToolName = new Netclaw.Tools.ToolName("send_channel_message"),
            Result = "Message sent to channel C1."
        });

        Assert.True(acc.NotifyAttempted);
        Assert.False(acc.NotifyFailed);
    }

    [Fact]
    public void Tracks_failed_notification_tool_result()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);

        acc.ProcessOutput(new ToolResultOutput
        {
            SessionId = TestSessionId,
            CallId = new Netclaw.Tools.ToolCallId("call-2"),
            ToolName = new Netclaw.Tools.ToolName("send_channel_message"),
            Result = "Error: channel not found"
        });

        Assert.True(acc.NotifyAttempted);
        Assert.True(acc.NotifyFailed);
    }

    [Fact]
    public void Ignores_non_notification_tool_results()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);

        acc.ProcessOutput(new ToolResultOutput
        {
            SessionId = TestSessionId,
            CallId = new Netclaw.Tools.ToolCallId("call-3"),
            ToolName = new Netclaw.Tools.ToolName("web_search"),
            Result = "Found 5 results"
        });

        Assert.False(acc.NotifyAttempted);
    }

    // ── Denied call tests ───────────────────────────────────────────────────

    private static ToolResultOutput ToolResult(string tool, string result, string? failureCode = null) => new()
    {
        SessionId = TestSessionId,
        CallId = new Netclaw.Tools.ToolCallId($"call-{tool}"),
        ToolName = new Netclaw.Tools.ToolName(tool),
        Result = result,
        FailureCode = failureCode
    };

    [Fact]
    public void Denied_call_is_recorded_with_the_tool_and_what_it_was_told()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);

        acc.ProcessOutput(ToolResult(
            "shell_execute",
            "Tool access denied: shell_execute needs approval, and nobody can answer a prompt in an unattended run.",
            ToolResultOutput.AccessDeniedFailureCode));

        Assert.StartsWith("Tool call denied (shell_execute): Tool access denied:", acc.DeniedCallMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void First_denied_call_wins_and_the_detail_is_bounded()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);

        acc.ProcessOutput(ToolResult("shell_execute", new string('x', 5000), ToolResultOutput.AccessDeniedFailureCode));
        acc.ProcessOutput(ToolResult("file_write", "Tool access denied: later", ToolResultOutput.AccessDeniedFailureCode));

        Assert.StartsWith("Tool call denied (shell_execute)", acc.DeniedCallMessage, StringComparison.Ordinal);
        Assert.True(acc.DeniedCallMessage!.Length < 400);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid_meta_value")]
    public void Calls_that_were_not_denied_do_not_mark_the_run(string? failureCode)
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);

        acc.ProcessOutput(ToolResult("shell_execute", "Error executing tool: boom", failureCode));

        Assert.Null(acc.DeniedCallMessage);
    }

    // ── BuildNotifyFailureMessage tests ──────────────────────────────────────

    [Fact]
    public void No_failure_when_no_notify_instructions()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);

        var result = acc.BuildNotifyFailureMessage(requiresChannelDelivery: false, deliveryRequired: true);

        Assert.Null(result);
    }

    [Fact]
    public void Required_policy_fails_when_no_notification_sent()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);

        var result = acc.BuildNotifyFailureMessage(requiresChannelDelivery: true, deliveryRequired: true);

        Assert.Contains("no notification tool was invoked", result);
    }

    [Fact]
    public void Conditional_policy_succeeds_when_no_notification_sent()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);

        var result = acc.BuildNotifyFailureMessage(requiresChannelDelivery: true, deliveryRequired: false);

        Assert.Null(result);
    }

    [Fact]
    public void Succeeds_when_notification_attempted_and_succeeded()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);
        acc.ProcessOutput(new ToolResultOutput
        {
            SessionId = TestSessionId,
            CallId = new Netclaw.Tools.ToolCallId("call-ok"),
            ToolName = new Netclaw.Tools.ToolName("send_channel_message"),
            Result = "Message sent."
        });

        var result = acc.BuildNotifyFailureMessage(requiresChannelDelivery: true, deliveryRequired: true);

        Assert.Null(result);
    }

    [Fact]
    public void Fails_when_notification_attempted_and_errored()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);
        acc.ProcessOutput(new ToolResultOutput
        {
            SessionId = TestSessionId,
            CallId = new Netclaw.Tools.ToolCallId("call-err"),
            ToolName = new Netclaw.Tools.ToolName("send_channel_message"),
            Result = "Error: channel not found"
        });

        var result = acc.BuildNotifyFailureMessage(requiresChannelDelivery: true, deliveryRequired: false);

        Assert.Contains("channel not found", result);
    }

    // ── Calls that did not run ──────────────────────────────────────────────

    private static ToolResultOutput NotifyResult(string result, string? failureCode = null)
        => ToolResult(TestNotifyTool.Value, result, failureCode);

    private static ToolResultOutput RefusedNotifyRepeat()
        => NotifyResult(ToolCycleMessages.Correction, ToolResultOutput.RepeatRefusedFailureCode);

    [Fact]
    public void Refused_repeat_does_not_clear_an_earlier_failure()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);
        acc.ProcessOutput(NotifyResult("Error: channel not found"));
        acc.ProcessOutput(NotifyResult("Error: channel not found"));

        acc.ProcessOutput(RefusedNotifyRepeat());

        Assert.True(acc.NotifyFailed);
        Assert.Equal(
            "Error: channel not found",
            acc.BuildNotifyFailureMessage(requiresChannelDelivery: true, deliveryRequired: true));
    }

    [Fact]
    public void Refused_repeat_does_not_undo_an_earlier_delivery()
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);
        acc.ProcessOutput(NotifyResult("Message sent to channel C1."));

        acc.ProcessOutput(RefusedNotifyRepeat());

        Assert.Null(acc.BuildNotifyFailureMessage(requiresChannelDelivery: true, deliveryRequired: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Refused_repeat_alone_is_not_a_delivery(bool deliveryRequired)
    {
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);

        acc.ProcessOutput(RefusedNotifyRepeat());

        Assert.Equal(
            ToolCycleMessages.Correction,
            acc.BuildNotifyFailureMessage(requiresChannelDelivery: true, deliveryRequired));
    }

    [Theory]
    [InlineData(ToolResultOutput.AccessDeniedFailureCode)]
    [InlineData("invalid_rationale")]
    public void Notification_call_that_did_not_run_is_a_failure(string failureCode)
    {
        const string Refusal = "Tool access denied: send_channel_message needs approval.";
        var acc = new ExecutionOutputAccumulator(TestNotifyTool);

        acc.ProcessOutput(NotifyResult(Refusal, failureCode));

        Assert.Equal(Refusal, acc.BuildNotifyFailureMessage(requiresChannelDelivery: true, deliveryRequired: true));
    }
}

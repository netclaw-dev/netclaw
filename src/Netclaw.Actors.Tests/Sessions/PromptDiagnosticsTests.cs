// -----------------------------------------------------------------------
// <copyright file="PromptDiagnosticsTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Microsoft.Extensions.AI;
using Netclaw.Actors.Sessions;
using Xunit;

namespace Netclaw.Actors.Tests.Sessions;

public sealed class PromptDiagnosticsTests
{
    [Fact]
    public void Prefix_survives_user_reclassification_and_stops_at_a_changed_context()
    {
        var diagnostics = new PromptDiagnostics();
        var identity = new ChatMessage(ChatRole.System, "identity");
        var context = new ChatMessage(ChatRole.System, "abcdefgh");
        var question = new ChatMessage(ChatRole.User, "12345678");
        List<ChatMessage> messages = [identity, context, question];
        var first = diagnostics.Measure(messages, [], context);
        Assert.Equal("first", first.Change);
        Assert.Equal(0, first.PrefixTokens);
        Assert.Equal(2, first.Tokens["context"]);

        messages.Add(new ChatMessage(ChatRole.User, "next"));
        var next = diagnostics.Measure(messages, [], context);
        Assert.Equal("append", next.Change);
        Assert.Equal(6, next.PrefixTokens);
        Assert.Equal(2, next.Tokens["history"]);
        Assert.Equal(1, next.Tokens["user"]);

        messages[1] = new ChatMessage(ChatRole.System, "ABCDEFGH");
        var changed = diagnostics.Measure(messages, [], messages[1]);
        Assert.Equal("context", changed.Change);
        Assert.Equal(2, changed.PrefixTokens);
        Assert.Equal(1, changed.Tokens["user"]);
    }

    [Fact]
    public void Detects_tool_schema_and_result_changes_without_reporting_names_or_values()
    {
        var diagnostics = new PromptDiagnostics();
        var tool = AIFunctionFactory.Create((string input) => input, "private_tool");
        var other = AIFunctionFactory.Create((int input) => input, "private_tool");
        var result = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call", "abcd")]);
        var first = diagnostics.Measure([result], [tool], null);
        Assert.True(first.Tokens["tools"] > 0);
        Assert.Equal(2, first.Tokens["tool_results"]);
        Assert.Equal("same", diagnostics.Measure([result], [tool], null).Change);
        var changed = diagnostics.Measure([result], [other], null);
        Assert.Equal("tools", changed.Change);
        Assert.Equal(0, changed.PrefixTokens);
        var updated = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call", "efgh")]);
        Assert.Equal("tool_results", diagnostics.Measure([updated], [other], null).Change);
        Assert.Equal("truncated", diagnostics.Measure([], [other], null).Change);
    }
}

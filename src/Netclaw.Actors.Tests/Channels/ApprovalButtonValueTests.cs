// -----------------------------------------------------------------------
// <copyright file="ApprovalButtonValueTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Reflection;
using Netclaw.Actors.Jobs;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Sessions;
using Netclaw.Channels.Discord;
using Netclaw.Channels.Slack;
using Netclaw.Tools;
using SlackNet.Blocks;
using Xunit;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Actors.Tests.Channels;

/// <summary>
/// A button value must name its prompt exactly. A shortened call ID matches no open prompt, so the click has no effect.
/// </summary>
public sealed class ApprovalButtonValueTests
{
    private const string ChildRunId = "373d3d1d208c4e04a936247acffe8dec";

    // The requesters of a Slack turn: a Slack user ID, the sender of a background job result, and no sender.
    // The background job sender has 21 characters. It is the sender of the dead buttons in production.
    public static TheoryData<int, string?> SlackPrompts() => Prompts("U0123456789", BackgroundJobManagerActor.SystemSenderId, null);

    public static TheoryData<int, string?> DiscordPrompts() => Prompts("12345678901234567890", BackgroundJobManagerActor.SystemSenderId, null);

    [Theory]
    [MemberData(nameof(SlackPrompts))]
    public void Slack_buttons_keep_the_call_id_of_a_child_prompt(int promptNumber, string? senderId)
        => AssertSlackButtonsNameTheirPrompt(ChildPrompt(promptNumber, senderId));

    [Theory]
    [MemberData(nameof(DiscordPrompts))]
    public void Discord_buttons_keep_the_call_id_of_a_child_prompt(int promptNumber, string? senderId)
        => AssertDiscordButtonsNameTheirPrompt(ChildPrompt(promptNumber, senderId));

    [Fact]
    public void Encode_refuses_a_value_that_does_not_fit_the_channel()
    {
        // "call|deny|u-1" has 13 characters.
        Assert.Equal("call|deny|u-1", ApprovalButtonValueCodec.Encode("call", "deny", "u-1", maxLength: 13));
        Assert.Throws<ArgumentException>(() => ApprovalButtonValueCodec.Encode("call", "deny", "u-1", maxLength: 12));
    }

    // An older daemon posted these values, and its prompts stay in the threads.
    [Theory]
    [InlineData("call_abc|approve_once|123456789012345678", "call_abc", "approve_once", "123456789012345678")]
    [InlineData("call_abc|deny|", "call_abc", "deny", null)]
    [InlineData("call_abc|deny", "call_abc", "deny", null)]
    // The older daemon cut this call ID. The value still decodes, and the session refuses the unknown call as before.
    [InlineData(
        "373d3d1d208c4e04a936247acffe8dec/subagent-app|approve_assignment_repository_v1|background-job-system",
        "373d3d1d208c4e04a936247acffe8dec/subagent-app", "approve_assignment_repository_v1", "background-job-system")]
    public void A_value_from_an_older_daemon_still_decodes(string value, string callId, string optionKey, string? senderId)
    {
        Assert.True(ApprovalButtonValueCodec.TryDecode(value, out var decodedCallId, out var decodedKey, out var decodedSender));

        Assert.Equal(callId, decodedCallId);
        Assert.Equal(optionKey, decodedKey);
        Assert.Equal(senderId, decodedSender);
    }

    /// <summary>Every option key that a prompt can hold. A new key joins the list without a change here.</summary>
    internal static IReadOnlyList<ToolInteractionOption> AllOptions { get; } =
        [.. typeof(ApprovalOptionKeys)
            .GetProperties(BindingFlags.Public | BindingFlags.Static)
            .Where(static property => property.PropertyType == typeof(ApprovalOptionKey))
            .Select(static property => (ApprovalOptionKey)property.GetValue(null)!)
            .Select(static key => new ToolInteractionOption(key, ApprovalOptionKeys.LabelFor(key.Value)))];

    /// <summary>Slack permits 2000 characters in a button value. The value holds the sender ID also.</summary>
    internal static void AssertSlackButtonsNameTheirPrompt(ToolInteractionRequest request)
    {
        var buttons = SlackApprovalBlockBuilder.BuildApprovalBlocks(request)
            .OfType<ActionsBlock>()
            .SelectMany(static block => block.Elements)
            .Cast<Button>()
            .ToList();

        Assert.Equal(request.Options.Count, buttons.Count);
        foreach (var (option, button) in request.Options.Zip(buttons))
        {
            Assert.InRange(button.Value.Length, 1, 2000);
            Assert.True(SlackApprovalBlockBuilder.TryParseButtonValue(
                button.Value, out var callId, out var selectedKey, out var requesterSenderId));
            Assert.Equal(request.CallId.Value, callId);
            Assert.Equal(option.Key.Value, selectedKey);
            Assert.Equal(request.RequesterSenderId?.Value, requesterSenderId);
        }
    }

    /// <summary>
    /// Discord permits 100 characters in a <c>custom_id</c>. The value holds no sender ID: the session checks the click
    /// against the requester that it stored.
    /// </summary>
    internal static void AssertDiscordButtonsNameTheirPrompt(ToolInteractionRequest request)
    {
        var (_, buttons) = DiscordApprovalPromptBuilder.BuildButtonPrompt(request);

        Assert.Equal(request.Options.Count, buttons.Count);
        foreach (var (option, button) in request.Options.Zip(buttons))
        {
            Assert.InRange(button.CustomId.Length, 1, 100);
            Assert.True(ApprovalButtonValueCodec.TryDecode(
                button.CustomId, out var callId, out var selectedKey, out var requesterSenderId));
            Assert.Equal(request.CallId.Value, callId);
            Assert.Equal(option.Key.Value, selectedKey);
            Assert.Null(requesterSenderId);
        }
    }

    private static TheoryData<int, string?> Prompts(params string?[] senderIds)
    {
        var data = new TheoryData<int, string?>();
        foreach (var promptNumber in new[] { 1, 12, 123 })
        {
            foreach (var senderId in senderIds)
                data.Add(promptNumber, senderId);
        }

        return data;
    }

    private static ToolInteractionRequest ChildPrompt(int promptNumber, string? senderId) => new()
    {
        SessionId = new SessionId("test/child-prompt"),
        Kind = "approval",
        CallId = ChildApprovalPrompt.CreateCallId(ChildRunId, promptNumber),
        ToolName = new ToolName("shell_execute"),
        DisplayText = "MODE=fast ./build.sh",
        RequesterSenderId = senderId is null ? null : new SenderId(senderId),
        Lifetime = ToolInteractionLifetime.UntilClosed,
        Patterns = ["./build.sh"],
        CandidateVerbs = ["./build.sh"],
        Cwd = "/repo",
        Options = AllOptions
    };
}

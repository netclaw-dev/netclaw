// -----------------------------------------------------------------------
// <copyright file="ChildPromptExamples.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Reflection;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Sessions;
using Netclaw.Configuration;
using Netclaw.Tools;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Tests.Utilities;

/// <summary>Approval prompts of a child run, with the longest values that a button can hold.</summary>
internal static class ChildPromptExamples
{
    private const string ChildRunId = "373d3d1d208c4e04a936247acffe8dec";

    /// <summary>Every option key that a prompt can hold. A new key joins the list without a change here.</summary>
    public static IReadOnlyList<ToolInteractionOption> AllOptions { get; } =
        [.. typeof(ApprovalOptionKeys)
            .GetProperties(BindingFlags.Public | BindingFlags.Static)
            .Where(static property => property.PropertyType == typeof(ApprovalOptionKey))
            .Select(static property => (ApprovalOptionKey)property.GetValue(null)!)
            .Select(static key => new ToolInteractionOption(key, ApprovalOptionKeys.LabelFor(key.Value)))];

    /// <summary>A child prompt with <see cref="AllOptions"/>.</summary>
    public static ToolInteractionRequest Create(int promptNumber, string? senderId) => new()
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

    /// <summary>
    /// A child prompt in <paramref name="sessionId"/> that a system sender requested. The principal of a system sender
    /// lets any permitted person answer. Use a three-digit number for the longest call ID.
    /// </summary>
    public static ToolInteractionRequest CreateForSystemSender(SessionId sessionId, string systemSenderId, int promptNumber = 123)
        => Create(promptNumber, systemSenderId) with
        {
            SessionId = sessionId,
            RequesterPrincipal = PrincipalClassification.VerifiedAutomation
        };
}

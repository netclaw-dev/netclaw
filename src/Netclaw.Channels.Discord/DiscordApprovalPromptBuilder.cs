// -----------------------------------------------------------------------
// <copyright file="DiscordApprovalPromptBuilder.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text;
using Netclaw.Actors.Protocol;
using Netclaw.Actors.Sessions;
using Netclaw.Channels;
using Netclaw.Tools;
using static Netclaw.Actors.Sessions.SessionProtocol;

namespace Netclaw.Channels.Discord;

internal static class DiscordApprovalPromptBuilder
{
    private const string ComplexCommandHint = "_complex command — only one-shot approval available_";

    /// <summary>
    /// Discord rejects a message with more than 2000 characters of content.
    /// Then the user sees no prompt and the call does not run.
    /// </summary>
    internal const int MaxMessageChars = 2000;

    /// <summary>
    /// Display-text budget. With the field budgets below, the largest prompt
    /// (a verb list, the complex-command hint, and adopted context) stays under
    /// <see cref="MaxMessageChars"/>. Discord has the smallest limit, so this
    /// budget sets the command length that every approval prompt can show.
    /// </summary>
    internal const int MaxDisplayTextChars = ApprovalOptionKeys.MaxCommandTextChars;

    /// <summary>Discord rejects a button whose <c>custom_id</c> has more than 100 characters.</summary>
    private const int MaxCustomIdChars = 100;

    // Field budgets. A candidate verb can be the full text of one command, so
    // the header, the verb list, and the resolution line bound it again.
    private const int MaxToolNameChars = 100;
    private const int MaxHeaderVerbChars = 120;
    private const int MaxLocationChars = 160;
    private const int MaxListedVerbChars = 120;
    private const int MaxVerbListChars = 300;
    private const int VerbLineOverheadChars = 7;
    private const int MaxResolutionVerbsChars = 300;
    private const int MaxSpeakerListChars = 100;

    public static string BuildTextPrompt(ToolInteractionRequest request)
    {
        var sb = new StringBuilder();
        sb.AppendLine(request.ToolName.IsMcp ? "MCP tool approval required:" : "Netclaw approval required:");
        sb.Append("Tool: ").AppendLine(ToolNameText(request.ToolName.Value));
        sb.Append(request.ToolName.IsMcp ? "Invocation: " : "Action: ")
            .AppendLine(ApprovalDisplayTextFormatter.Truncate(request.DisplayText, MaxDisplayTextChars));
        if (!string.IsNullOrEmpty(request.Notes))
            sb.AppendLine(request.Notes);
        sb.AppendLine(BuildApproveHeader(request));

        var verbs = ResolveDisplayVerbs(request);
        if (!request.ToolName.IsMcp && verbs.Count > 1)
        {
            foreach (var verb in BoundVerbList(verbs))
                sb.Append("  • ").AppendLine(verb);
        }

        if (request.IsMessy)
            sb.AppendLine(ComplexCommandHint);

        AppendAdoptedContextSummary(sb, request);

        sb.AppendLine();
        sb.AppendLine("Reply with:");
        AppendReplyOptions(sb, request.Options);
        return FitMessage(sb.ToString().TrimEnd());
    }

    public static (string Text, IReadOnlyList<DiscordButtonSpec> Buttons) BuildButtonPrompt(
        ToolInteractionRequest request)
    {
        var sb = new StringBuilder();
        sb.Append(":lock: **")
            .Append(request.ToolName.IsMcp ? "MCP tool approval required" : "Tool approval required")
            .AppendLine("**");
        AppendToolSummary(sb, request);

        // A child prompt has buttons only (design D3, S7): a text answer could approve a command that the model text
        // did not describe, because parallel child prompts do not name the child.
        if (request.Lifetime != ToolInteractionLifetime.UntilClosed)
        {
            sb.AppendLine();
            sb.Append("You can also reply with ").Append(FormatReplyLetters(request.Options)).Append(" in this thread.");
        }

        // Discord hard-caps button labels at 80 characters. Labels MUST come from the
        // fixed `ApprovalOptionKeys` constants — do not interpolate runtime values
        // (paths, commands, tool names) into `option.Label` upstream.
        var buttons = request.Options
            .Select(option => new DiscordButtonSpec(
                CustomId: BuildButtonValue(request, option),
                Label: option.Label,
                Style: GetButtonStyle(option.Key.Value)))
            .ToList();

        return (FitMessage(sb.ToString().TrimEnd()), buttons);
    }

    public static string BuildResolvedPromptText(
        ToolInteractionRequest request,
        string selectedKey,
        string senderId)
    {
        var statusEmoji = selectedKey == ApprovalOptionKeys.Deny
            ? ":no_entry:"
            : ":white_check_mark:";

        var sb = new StringBuilder();
        sb.Append(statusEmoji)
            .Append(request.ToolName.IsMcp ? " **MCP tool approval resolved**" : " **Tool approval resolved**")
            .AppendLine();
        sb.Append("**Tool:** `").Append(ToolNameText(request.ToolName.Value)).AppendLine("`");
        sb.Append(request.ToolName.IsMcp ? "**Invocation:** `" : "**Action:** `")
            .Append(ApprovalDisplayTextFormatter.Truncate(request.DisplayText, MaxDisplayTextChars)).AppendLine("`");
        sb.Append("**").Append(BuildResolutionLine(request, selectedKey)).Append("**");
        sb.Append(" (by <@").Append(senderId).Append(">)");

        if (request.HasAdoptedContext)
        {
            sb.AppendLine();
            sb.Append("**Adopted context:** present").AppendLine();
            sb.Append("**Speakers:** `").Append(SpeakerList(request)).Append('`');
        }

        return FitMessage(sb.ToString());
    }

    /// <summary>
    /// Builds a resolved-state message body when the original
    /// <see cref="ToolInteractionRequest"/> is no longer available — e.g. the
    /// binding actor was passivated between posting the prompt and the user
    /// clicking a button. Sender's component payload still carries enough
    /// state (message ID + decision) to clear the buttons. When the persisted
    /// <see cref="Netclaw.Actors.Channels.PendingApprovalPromptTracked"/>
    /// carried <paramref name="toolName"/> + <paramref name="displayText"/>,
    /// the redraw includes the original tool name and request text; otherwise
    /// it falls back to a generic banner (pre-field journal entries). See
    /// issue #939.
    /// </summary>
    public static string BuildResolvedPromptTextWithoutRequest(
        string selectedKey,
        string senderId,
        string? toolName = null,
        string? displayText = null)
    {
        var statusEmoji = selectedKey == ApprovalOptionKeys.Deny
            ? ":no_entry:"
            : ":white_check_mark:";

        var sb = new StringBuilder();
        var isMcpTool = !string.IsNullOrEmpty(toolName) && new ToolName(toolName).IsMcp;
        sb.Append(statusEmoji)
            .Append(isMcpTool ? " **MCP tool approval resolved**" : " **Tool approval resolved**")
            .AppendLine();

        if (!string.IsNullOrEmpty(toolName) && !string.IsNullOrEmpty(displayText))
        {
            sb.Append("**Tool:** `").Append(ToolNameText(toolName)).AppendLine("`");
            sb.Append(isMcpTool ? "**Invocation:** `" : "**Action:** `")
                .Append(ApprovalDisplayTextFormatter.Truncate(displayText, MaxDisplayTextChars))
                .AppendLine("`");
        }

        sb.Append("**").Append(BuildGenericResolutionLine(selectedKey, isMcpTool)).Append("**");
        sb.Append(" (by <@").Append(senderId).Append(">)");

        return FitMessage(sb.ToString());
    }

    private static string BuildGenericResolutionLine(string selectedKey, bool isMcpTool)
        => isMcpTool
            ? ApprovalOptionKeys.CanonicalDecisionKey(selectedKey) switch
            {
                ApprovalOptionKeys.ApproveAlways or ApprovalOptionKeys.ApproveEverywhere => "Always allowed this MCP tool",
                ApprovalOptionKeys.ApproveSession => "Allowed this MCP tool for this chat",
                ApprovalOptionKeys.ApproveOnce => "Allowed once",
                ApprovalOptionKeys.Deny => "Denied",
                _ => "Resolved"
            }
            : ApprovalOptionKeys.CanonicalDecisionKey(selectedKey) switch
            {
                ApprovalOptionKeys.ApproveAlways => "Saved: always here",
                ApprovalOptionKeys.ApproveRepository => "Saved: this repository",
                ApprovalOptionKeys.ApproveEverywhere => "Saved: always anywhere",
                ApprovalOptionKeys.ApproveSession => "Saved for this chat",
                ApprovalOptionKeys.ApproveOnce => "Approved (no save)",
                ApprovalOptionKeys.Deny => "Denied",
                _ => "Resolved"
            };

    private static void AppendToolSummary(StringBuilder sb, ToolInteractionRequest request)
    {
        sb.Append("**Tool:** `").Append(ToolNameText(request.ToolName.Value)).AppendLine("`");
        sb.Append(request.ToolName.IsMcp ? "**Invocation:** `" : "**Action:** `")
            .Append(ApprovalDisplayTextFormatter.Truncate(request.DisplayText, MaxDisplayTextChars)).AppendLine("`");
        // Plain text on its own lines, outside the code span that holds the command.
        if (!string.IsNullOrEmpty(request.Notes))
            sb.AppendLine(request.Notes);
        sb.Append("**").Append(BuildApproveHeader(request)).AppendLine("**");

        var verbs = ResolveDisplayVerbs(request);
        if (!request.ToolName.IsMcp && verbs.Count > 1)
        {
            foreach (var verb in BoundVerbList(verbs))
                sb.Append("  • `").Append(verb).AppendLine("`");
        }

        if (request.IsMessy)
            sb.AppendLine(ComplexCommandHint);

        AppendAdoptedContextSummary(sb, request);
    }

    /// <summary>
    /// Header line mirroring the Slack builder. The "in &lt;dir&gt;" portion
    /// shows the most meaningful target directory the operator is being
    /// asked to trust — see SlackApprovalBlockBuilder.BuildApproveHeader
    /// for the priority order.
    /// </summary>
    private static string BuildApproveHeader(ToolInteractionRequest request)
    {
        if (request.ToolName.IsMcp)
            return "Allow this MCP tool invocation?";

        var verbs = ResolveDisplayVerbs(request);
        var location = ResolveHeaderLocation(request);

        // A request with no candidate has its full command text as its one
        // display verb. The request line already shows that text.
        if (request.IsMessy
            && request.Candidates.Count == 0
            && verbs.Count == 1
            && string.Equals(verbs[0], request.DisplayText, StringComparison.Ordinal))
        {
            return $"Approve this command in {location}?";
        }

        return verbs.Count == 1
            ? $"Approve {ApprovalDisplayTextFormatter.Truncate(verbs[0], MaxHeaderVerbChars)} in {location}?"
            : $"Approve in {location}?";
    }

    /// <summary>
    /// Single-line resolution message identical in form to the Slack builder
    /// — see SlackApprovalBlockBuilder.BuildResolutionLine for the spec
    /// reference.
    /// </summary>
    private static string BuildResolutionLine(ToolInteractionRequest request, string selectedKey)
    {
        if (request.ToolName.IsMcp)
        {
            return ApprovalOptionKeys.CanonicalDecisionKey(selectedKey) switch
            {
                ApprovalOptionKeys.ApproveAlways or ApprovalOptionKeys.ApproveEverywhere => $"Always allowed: {request.ToolName}",
                ApprovalOptionKeys.ApproveSession => $"Allowed for this chat: {request.ToolName}",
                ApprovalOptionKeys.ApproveOnce => "Allowed once",
                ApprovalOptionKeys.Deny => "Denied",
                _ => "Resolved"
            };
        }

        var verbs = ApprovalDisplayTextFormatter.Truncate(
            string.Join(", ", ResolveDisplayVerbs(request)),
            MaxResolutionVerbsChars);
        var location = ResolveHeaderLocation(request);

        return ApprovalOptionKeys.CanonicalDecisionKey(selectedKey) switch
        {
            ApprovalOptionKeys.ApproveAlways => $"Saved: {verbs} in {location}",
            ApprovalOptionKeys.ApproveRepository => $"Saved: {verbs} in this repository",
            ApprovalOptionKeys.ApproveEverywhere => $"Saved: {verbs} anywhere",
            ApprovalOptionKeys.ApproveSession => $"Saved for this chat: {verbs} in {location}",
            ApprovalOptionKeys.ApproveOnce => "Approved (no save)",
            ApprovalOptionKeys.Deny => "Denied",
            _ => "Resolved"
        };
    }

    private static string ResolveHeaderLocation(ToolInteractionRequest request)
        => ApprovalDisplayTextFormatter.Truncate(ResolveFullHeaderLocation(request), MaxLocationChars);

    private static string ResolveFullHeaderLocation(ToolInteractionRequest request)
    {
        var distinctDirs = request.Candidates
            .Where(c => !string.IsNullOrWhiteSpace(c.Directory))
            .Select(c => c.Directory!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (distinctDirs.Count == 1)
            return distinctDirs[0];

        if (distinctDirs.Count > 1)
            return $"{distinctDirs.Count} directories";

        if (string.IsNullOrWhiteSpace(request.Cwd))
            return "(no working directory)";

        return IsSessionOwnedPath(request.Cwd) ? "this session" : request.Cwd;
    }

    private static bool IsSessionOwnedPath(string cwd)
    {
        var normalized = cwd.Replace('\\', '/');
        return normalized.Contains("/.netclaw/sessions/", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> ResolveDisplayVerbs(ToolInteractionRequest request)
        => request.CandidateVerbs.Count > 0
            ? request.CandidateVerbs
            : request.Patterns;

    private static void AppendAdoptedContextSummary(StringBuilder sb, ToolInteractionRequest request)
    {
        if (!request.HasAdoptedContext)
            return;

        sb.Append("**Adopted context:** present").AppendLine();
        sb.Append("**Speakers:** `").Append(SpeakerList(request)).AppendLine("`");
    }

    private static string SpeakerList(ToolInteractionRequest request)
        => ApprovalDisplayTextFormatter.Truncate(string.Join(", ", request.AdoptedSpeakerIds), MaxSpeakerListChars);

    private static string ToolNameText(string toolName)
        => ApprovalDisplayTextFormatter.Truncate(toolName, MaxToolNameChars);

    private static IReadOnlyList<string> BoundVerbList(IReadOnlyList<string> verbs)
        => ApprovalDisplayTextFormatter.TruncateList(
            verbs, MaxListedVerbChars, MaxVerbListChars, VerbLineOverheadChars);

    /// <summary>
    /// The field budgets keep a prompt under <see cref="MaxMessageChars"/>;
    /// this last bound also covers a field that a later change adds without a
    /// budget.
    /// </summary>
    private static string FitMessage(string text)
        => ApprovalDisplayTextFormatter.Truncate(text, MaxMessageChars);

    private static void AppendReplyOptions(StringBuilder sb, IReadOnlyList<ToolInteractionOption> options)
    {
        for (var i = 0; i < options.Count; i++)
            sb.Append(GetReplyLetter(i)).Append(") ").AppendLine(options[i].Label);
    }

    private static string FormatReplyLetters(IReadOnlyList<ToolInteractionOption> options)
        => string.Join(", ", Enumerable.Range(0, options.Count).Select(i => $"`{GetReplyLetter(i)}`"));

    private static string GetReplyLetter(int index)
        => ((char)('A' + index)).ToString();

    /// <summary>
    /// Makes the <c>custom_id</c> of one button. The value omits the requester sender ID, because the longest option key
    /// (32) and a child prompt call ID (52 or more) leave at most 14 characters for it, and a snowflake has 17 to 20.
    /// Nothing reads that field: the binding and the session check a click against the requester that they stored.
    /// </summary>
    internal static string BuildButtonValue(ToolInteractionRequest request, ToolInteractionOption option)
        => ApprovalButtonValueCodec.Encode(
            request.CallId.Value, option.Key.Value, requesterSenderId: null, MaxCustomIdChars);

    private static DiscordButtonStyle GetButtonStyle(string optionKey)
    {
        if (ApprovalOptionKeys.IsDangerStyled(optionKey))
            return DiscordButtonStyle.Danger;
        if (optionKey == ApprovalOptionKeys.ApproveOnce)
            return DiscordButtonStyle.Success;
        return DiscordButtonStyle.Secondary;
    }
}

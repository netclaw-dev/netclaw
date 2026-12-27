// -----------------------------------------------------------------------
// <copyright file="SkillActivationRouter.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.RegularExpressions;
using Netclaw.Configuration;

namespace Netclaw.Actors.Skills;

/// <summary>
/// How a skill activates, as a closed set of cases. A caller matches on the case. Only a routed
/// skill names a subagent, and only invalid routing metadata carries a reason.
/// </summary>
public closed record SkillActivationDecision
{
    /// <summary>The skill has no routing metadata. The session injects the skill body.</summary>
    public sealed record Inline : SkillActivationDecision;

    /// <summary>The skill runs in the named subagent. The name has a valid form, but the caller must still find the profile.</summary>
    public sealed record Routed(string Subagent) : SkillActivationDecision;

    /// <summary>
    /// The routing metadata is present and invalid. The skill must not activate. <paramref name="Reason"/> is
    /// the operator-facing text.
    /// </summary>
    public sealed record Invalid(string Reason) : SkillActivationDecision;
}

public static partial class SkillActivationRouter
{
    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex SubagentNameRegex();

    public static SkillActivationDecision Resolve(SkillEntry skill)
    {
        if (!skill.HasSubagentRoutingMetadata)
            return new SkillActivationDecision.Inline();

        if (!string.IsNullOrWhiteSpace(skill.SubagentMetadataError))
        {
            return new SkillActivationDecision.Invalid(
                $"Skill '/{skill.Name}' has invalid metadata.subagent: {skill.SubagentMetadataError} "
                + $"Fix or remove metadata.subagent in {skill.FilePath}.");
        }

        var target = skill.Subagent?.Trim();
        if (string.IsNullOrWhiteSpace(target))
        {
            return new SkillActivationDecision.Invalid(
                $"Skill '/{skill.Name}' has invalid metadata.subagent: value is required. "
                + $"Fix or remove metadata.subagent in {skill.FilePath}.");
        }

        if (!IsValidSubagentName(target))
        {
            return new SkillActivationDecision.Invalid(
                $"Skill '/{skill.Name}' has invalid metadata.subagent '{target}': expected lowercase kebab-case name. "
                + $"Fix or remove metadata.subagent in {skill.FilePath}.");
        }

        return new SkillActivationDecision.Routed(target);
    }

    public static bool IsValidSubagentName(string value)
        => SubagentNameRegex().IsMatch(value);

    public static string UnknownTargetError(string skillName, string target)
        => $"Skill '/{skillName}' routes to subagent '{target}', but that subagent is not registered. "
           + "Add the missing subagent definition or fix metadata.subagent on the skill.";

    public static string InternalTargetError(string skillName, string target)
        => $"Skill '/{skillName}' routes to subagent '{target}', but that subagent is internal-only and not user-invocable. "
           + "Use a user-facing subagent or fix metadata.subagent on the skill.";
}

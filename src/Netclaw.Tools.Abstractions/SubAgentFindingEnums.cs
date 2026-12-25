// -----------------------------------------------------------------------
// <copyright file="SubAgentFindingEnums.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
namespace Netclaw.Tools;

public enum SubAgentFindingShape
{
    Conclusion,
    Worklog,
    Transcript
}

public enum SubAgentFindingDurability
{
    Durable,
    Transient
}

public enum SubAgentFindingReusability
{
    Reusable,
    TaskLocal
}

public enum SubAgentFindingSensitivity
{
    Normal,
    Secret
}

public enum SubAgentFindingRecallMode
{
    Auto,
    Searchable,
    Never
}

public static class SubAgentFindingEnumExtensions
{
    public static string ToWireValue(this SubAgentFindingSensitivity sensitivity)
        => sensitivity switch
        {
            SubAgentFindingSensitivity.Normal => "normal",
            SubAgentFindingSensitivity.Secret => "secret",
            _ => throw new ArgumentOutOfRangeException(nameof(sensitivity), sensitivity, null)
        };

    public static string ToWireValue(this SubAgentFindingRecallMode recallMode)
        => recallMode switch
        {
            SubAgentFindingRecallMode.Auto => "auto",
            SubAgentFindingRecallMode.Searchable => "searchable",
            SubAgentFindingRecallMode.Never => "never",
            _ => throw new ArgumentOutOfRangeException(nameof(recallMode), recallMode, null)
        };
}

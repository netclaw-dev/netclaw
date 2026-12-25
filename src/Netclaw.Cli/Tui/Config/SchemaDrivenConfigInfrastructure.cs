// -----------------------------------------------------------------------
// <copyright file="SchemaDrivenConfigInfrastructure.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
namespace Netclaw.Cli.Tui.Config;

internal enum ConfigFieldWidget
{
    EnumSelection,
    TextInput,
    PasswordInput,
}

internal enum ConfigStatusTone
{
    Neutral,
    Success,
    Warning,
    Error,
}

internal sealed record ConfigStatusMessage(string Text, ConfigStatusTone Tone);

internal sealed record ConfigValidationIssue(string? Path, string Message);

internal sealed record ConfigValidationSummary(IReadOnlyList<ConfigValidationIssue> Issues)
{
    public static readonly ConfigValidationSummary Empty = new([]);

    public IReadOnlyList<ConfigValidationIssue> IssuesFor(string path)
        => [.. Issues.Where(i => string.Equals(i.Path, path, StringComparison.Ordinal))];
}

internal sealed record ConfigEnumOption(string Value, string Label);

internal sealed record ProjectedConfigField(
    string Path,
    string Label,
    ConfigFieldWidget Widget,
    string? Placeholder);

// -----------------------------------------------------------------------
// <copyright file="ToolFrictionEvidenceContractTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.RegularExpressions;
using Xunit;

namespace Netclaw.Security.Tests;

public sealed partial class ToolFrictionEvidenceContractTests
{
    private const string FixtureFile = "tool-friction-fixtures.json";

    [Fact]
    public void Fixture_contains_no_raw_runtime_identity()
    {
        var text = File.ReadAllText(FixturePath());

        Assert.False(ContainsRawIdentity(text));
    }

    [Theory]
    [InlineData("D1234567890")]
    [InlineData("1234567890.123456")]
    [InlineData("operator@example.com")]
    [InlineData("/home/private-user/project")]
    [InlineData(@"C:\Users\private-user\project")]
    [InlineData("petabridge")]
    [InlineData("ghp_000000000000000000000000000000000000")]
    [InlineData("Authorization: Bearer example-credential-value")]
    [InlineData("api_key=examplecredentialvalue")]
    [InlineData("https://private.example.com/path")]
    [InlineData("--repo private-owner/private-project")]
    [InlineData("call_private")]
    [InlineData("2026-08-19T01:02:03Z")]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData("akka://netclaw/user/session")]
    [InlineData("[INF] raw daemon line")]
    [InlineData("\"rawPrompt\":\"private request\"")]
    [InlineData("\"rawResponse\":\"private result\"")]
    [InlineData("\"rawLogLine\":\"private log\"")]
    public void Pii_audit_detects_prohibited_identity_shapes(string value)
    {
        Assert.True(ContainsRawIdentity(value));
    }

    private static bool ContainsRawIdentity(string text)
        => SlackChannelPattern().IsMatch(text)
           || SlackThreadPattern().IsMatch(text)
           || EmailPattern().IsMatch(text)
           || PrivateHomePattern().IsMatch(text)
           || PrivateWindowsUserPattern().IsMatch(text)
           || KnownSourceIdentityPattern().IsMatch(text)
           || AccessTokenPattern().IsMatch(text)
           || BearerCredentialPattern().IsMatch(text)
           || CredentialAssignmentPattern().IsMatch(text)
           || UrlPattern().IsMatch(text)
           || RemoteRepositoryPattern().IsMatch(text)
           || CallIdPattern().IsMatch(text)
           || ExactTimestampPattern().IsMatch(text)
           || GuidPattern().IsMatch(text)
           || RawPayloadFieldPattern().IsMatch(text)
           || text.Contains("akka://", StringComparison.Ordinal)
           || text.Contains("[INF]", StringComparison.Ordinal);

    private static string FixturePath()
        => Path.Combine(AppContext.BaseDirectory, "ToolFrictionEvidence", FixtureFile);

    [GeneratedRegex(@"\bD[A-Z0-9]{10}\b", RegexOptions.CultureInvariant)]
    private static partial Regex SlackChannelPattern();

    [GeneratedRegex(@"\b\d{10}\.\d{6}\b", RegexOptions.CultureInvariant)]
    private static partial Regex SlackThreadPattern();

    [GeneratedRegex(@"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"/home/(?!user/|test/|foo/|dev/|runner/|gh-actions/|ci/)[a-zA-Z0-9_.-]+/", RegexOptions.CultureInvariant)]
    private static partial Regex PrivateHomePattern();

    [GeneratedRegex(@"[A-Za-z]:[\\/]Users[\\/](?!user[\\/]|test[\\/]|foo[\\/]|dev[\\/]|runner[\\/]|ci[\\/])[A-Za-z0-9_.-]+[\\/]", RegexOptions.CultureInvariant)]
    private static partial Regex PrivateWindowsUserPattern();

    [GeneratedRegex(@"petabridge|stannard|testlab|D0AC6", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KnownSourceIdentityPattern();

    [GeneratedRegex(
        @"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|xox[baprs]-[A-Za-z0-9-]{10,}|AKIA[0-9A-Z]{16}|eyJ[A-Za-z0-9_-]{20,}\.[A-Za-z0-9_-]{10,})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AccessTokenPattern();

    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9._~+/-]{8,}=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerCredentialPattern();

    [GeneratedRegex(
        @"[""']?(?:token|access[_-]?token|api[_-]?key|client[_-]?secret|password)[""']?\s*[:=]\s*[""']?(?!<)[A-Za-z0-9+/=_-]{8,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CredentialAssignmentPattern();

    [GeneratedRegex(@"https?://[A-Za-z0-9.-]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(
        @"(?:--repo\s+|gh\s+api\s+repos/|api\.github\.com/repos/)[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemoteRepositoryPattern();

    [GeneratedRegex(@"\bcall_[A-Za-z0-9_-]+\b", RegexOptions.CultureInvariant)]
    private static partial Regex CallIdPattern();

    [GeneratedRegex(
        @"\b20\d{2}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?Z?\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex ExactTimestampPattern();

    [GeneratedRegex(
        @"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex GuidPattern();

    [GeneratedRegex(
        @"[""'](?:raw)?(?:prompt|response|logLine)[""']\s*:",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RawPayloadFieldPattern();
}

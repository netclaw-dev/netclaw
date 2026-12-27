// -----------------------------------------------------------------------
// <copyright file="TypedDecisionGuardTests.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Netclaw.Actors.Tests.Conventions;

/// <summary>
/// Stops new production code that breaks the Typed Decision Rule. The written rule alone did not hold:
/// authors who had the rule still added a success flag beside nullable data, and still chose behavior
/// from the text of a message. The first shape lets the flag and the data disagree. The second shape
/// breaks when a person edits the text.
/// <para>
/// <c>typed-decision-baseline.json</c> lists the offenders that the repository accepts, each with a
/// reason. A reason starts with <c>wire shape</c>, <c>external text</c>, <c>stored marker</c>, or
/// <c>open</c>. An <c>open</c> entry waits for a repair. The guard fails for an offender that the baseline does not list. It also fails for an entry
/// that matches nothing, so the baseline only shrinks.
/// </para>
/// <para>
/// To write the baseline again, set <c>NETCLAW_UPDATE_TYPED_DECISION_BASELINE=1</c> and run this class.
/// The run keeps each reason that exists. It gives a new entry an empty reason, and the guard fails
/// until a person writes that reason.
/// </para>
/// </summary>
public sealed class TypedDecisionGuardTests
{
    private const string FlagResults = "flagResults";
    private const string TextDecisions = "textDecisions";
    private const string UpdateVariable = "NETCLAW_UPDATE_TYPED_DECISION_BASELINE";
    private const string BaselinePath = "src/Netclaw.Actors.Tests/Conventions/typed-decision-baseline.json";

    private static readonly Dictionary<string, string> Remedies = new()
    {
        [FlagResults] = "This record has an outcome flag beside nullable data. Use a `closed record` family with one case for each outcome.",
        [TextDecisions] = "This code selects behavior from display text. Use a typed fact, such as a failure code or a `closed record` case."
    };

    private static readonly Dictionary<string, string> AcceptedReasons = new()
    {
        [FlagResults] = "wire shape: <the protocol or file that needs it>",
        [TextDecisions] = "external text: <the source that gives no typed fact>"
    };

    // The names come from the outcome flags in the production code. A state flag, such as Enabled or
    // IsReady, is not an outcome.
    private static readonly Regex OutcomeFlag = new(
        "^(Is|Was|Has)?(Success|Successful|Succeeded|Ok|Working|Failed|Failure|Error|Found|NotFound|Valid|Invalid|Allowed|Denied|Accepted|Rejected)$",
        RegexOptions.Compiled);

    // The capital letter keeps names such as "context" out of the "Text" match. "ex" and "Exception"
    // match ex.ToString().Contains(...).
    private static readonly Regex DisplayTextName = new(
        "(Message|Error|Description|Result|Details?|Text|Content|Reason|Status|Summary|Output|Exception)$"
        + "|^_?(message|error|description|result|details?|text|content|reason|status|summary|output|exception|ex)$",
        RegexOptions.Compiled);

    private static readonly JsonSerializerOptions BaselineJson = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Lazy<CurrentState> Current = new(LoadCurrentState);

    [Theory]
    [InlineData(FlagResults)]
    [InlineData(TextDecisions)]
    public void Production_code_agrees_with_the_baseline(string rule)
    {
        var problems = Problems(rule, Current.Value.Offenders[rule], Current.Value.Baseline[rule]);

        Assert.True(problems.Count == 0, string.Join("\n\n", problems));
    }

    [Theory]
    [InlineData("record R(bool Success, string? Error);", true)]
    [InlineData("record struct R(bool IsAllowed, int? Code);", true)]
    [InlineData("record R { public bool Found { get; init; } public string? Tail { get; init; } }", true)]
    [InlineData("partial record R(bool Found); partial record R { public string? Tail { get; init; } }", true)]
    [InlineData("closed record Family { sealed record R(bool Success, string? Error) : Family; }", true)]
    // Two outcomes and no optional data.
    [InlineData("record R(bool Success, string Message);", false)]
    // The flag comes from the data, so the two cannot disagree.
    [InlineData("record R(string? Error) { public bool Success => Error is null; }", false)]
    // A state flag is not an outcome.
    [InlineData("record R(bool Enabled, string? Title);", false)]
    [InlineData("closed record R { sealed record Saved(string Id) : R; sealed record Refused(string? Hint) : R; }", false)]
    public void The_scan_finds_a_flag_result(string source, bool expected)
        => Assert.Equal(expected, FindFlagResults([Parse(source)]).Count == 1);

    [Fact]
    public void A_wire_shape_is_an_offender_with_its_full_type_name()
    {
        var found = FindFlagResults([Parse("namespace A.B; class Api { record ReplyDto<T>(bool Valid, string? Error); }")]);

        Assert.Equal("A.B.Api.ReplyDto<T>", Assert.Single(found).Key);
    }

    [Theory]
    [InlineData("if (result.StartsWith(\"Error\", StringComparison.Ordinal)) { }", true)]
    [InlineData("if (reply.StartsWith(\"Error:\")) { }", true)]
    [InlineData("var x = result.Message.Contains(\"already running\") ? 1 : 2;", true)]
    [InlineData("var x = log.Message?.Contains(\"Resumed session\") == true;", true)]
    [InlineData("var x = failure switch { var message when message.Contains(\"API key\") => 1, _ => 2 };", true)]
    [InlineData("if (StatusMessage.Value.Trim().StartsWith(\"Reset failed\")) { }", true)]
    [InlineData("if (fix.Description.Contains(LegacyFixName)) { }", true)]
    [InlineData("if (text.StartsWith($\"{Prefix} {Start}\")) { }", true)]
    [InlineData("var line = ex.Message; if (line.Contains(\"timed out\")) { }", true)]
    // Protocols, file formats, and tokens.
    [InlineData("if (contentType.Contains(\"json\")) { }", false)]
    [InlineData("if (arg.StartsWith(\"--force\")) { }", false)]
    [InlineData("if (url.StartsWith(\"https://\")) { }", false)]
    [InlineData("if (content.StartsWith(\"---\")) { }", false)]
    [InlineData("if (text.StartsWith(\"xoxb-\")) { }", false)]
    [InlineData("if (post.Text.Contains($\"<@{botId}>\")) { }", false)]
    [InlineData("if (context.Contains(\"name\")) { }", false)]
    // A search for a runtime value does not depend on fixed text.
    [InlineData("if (item.Description.Contains(query)) { }", false)]
    public void The_scan_finds_a_decision_from_text(string statement, bool expected)
        => Assert.Equal(expected, FindTextDecisions([Parse($"class C {{ void M() {{ {statement} }} }}")]).Count == 1);

    [Fact]
    public void The_same_expression_in_one_file_gets_one_key_for_each_place()
    {
        var root = Parse("class C { bool A => message.Contains(\"late\"); bool B => message.Contains( \"late\"); }", "src/C.cs");

        Assert.Equal(
            ["src/C.cs: message.Contains(\"late\")", "src/C.cs: message.Contains(\"late\") #2"],
            FindTextDecisions([root]).Keys);
    }

    [Fact]
    public void The_comparison_reports_new_offenders_old_entries_and_empty_reasons()
    {
        var problems = Problems(
            FlagResults,
            new() { ["A.New"] = "Success, Error?", ["A.Known"] = "Success, Error?", ["A.NoReason"] = "Success, Error?" },
            new() { ["A.Known"] = "wire shape", ["A.NoReason"] = "", ["A.Old"] = "wire shape" });

        Assert.Collection(problems,
            problem => Assert.Contains("A.New", problem),
            problem => Assert.Contains("\"A.Old\": \"wire shape\"", problem),
            problem => Assert.Contains("A.NoReason", problem));
    }

    [Fact]
    public void A_file_that_the_parser_cannot_read_fails_the_scan()
        => Assert.Throws<InvalidOperationException>(() => Parse("record R(bool Success, string? Error"));

    private static List<string> Problems(
        string rule,
        SortedDictionary<string, string> offenders,
        SortedDictionary<string, string> baseline)
    {
        var problems = new List<string>();
        foreach (var (key, detail) in offenders.Where(offender => !baseline.ContainsKey(offender.Key)))
            problems.Add($"""
                NEW OFFENDER: {key}
                Found: {detail}
                {Remedies[rule]}
                Read docs/architecture/typed-decisions.md.
                Only if this reason is true, add this entry to "{rule}" in {BaselinePath}:
                    {JsonLine(key, AcceptedReasons[rule])}
                """);

        foreach (var (key, reason) in baseline.Where(entry => !offenders.ContainsKey(entry.Key)))
            problems.Add($"""
                OLD BASELINE ENTRY: no production code matches this entry now.
                Delete this entry from "{rule}" in {BaselinePath}:
                    {JsonLine(key, reason)}
                """);

        // The template in the message above has a "<" placeholder. A copy of it is not a reason.
        foreach (var key in baseline.Where(entry => string.IsNullOrWhiteSpace(entry.Value) || entry.Value.Contains('<')).Select(entry => entry.Key))
            problems.Add($"NO REASON: write a short reason for this entry in {BaselinePath}:\n    {JsonLine(key, "")}");

        return problems;
    }

    private static SortedDictionary<string, string> FindFlagResults(IEnumerable<SyntaxNode> roots)
    {
        var offenders = NewMap();
        var records = roots
            .SelectMany(root => root.DescendantNodes().OfType<RecordDeclarationSyntax>())
            .GroupBy(FullTypeName);
        foreach (var record in records)
        {
            // The parts of a partial record are one type.
            var members = record.SelectMany(StoredMembers).ToList();
            var flags = members.Where(member => member.Type.ToString() is "bool" or "bool?" && OutcomeFlag.IsMatch(member.Name)).ToList();
            var optional = members.Except(flags).Where(member => member.Type is NullableTypeSyntax).ToList();
            if (flags.Count > 0 && optional.Count > 0)
                offenders.Add(record.Key, string.Join(", ", flags.Concat(optional).Select(member => $"{member.Type} {member.Name}")));
        }

        return offenders;
    }

    // A computed or abstract property holds no data, so it cannot disagree with the data.
    private static IEnumerable<(TypeSyntax Type, string Name)> StoredMembers(RecordDeclarationSyntax record)
    {
        foreach (var parameter in record.ParameterList?.Parameters ?? [])
        {
            if (parameter.Type is not null)
                yield return (parameter.Type, parameter.Identifier.Text);
        }

        foreach (var property in record.Members.OfType<PropertyDeclarationSyntax>())
        {
            var isStored = property.AccessorList is { } accessors
                && accessors.Accessors.All(accessor => accessor.Body is null && accessor.ExpressionBody is null)
                && !property.Modifiers.Any(SyntaxKind.AbstractKeyword)
                && !property.Modifiers.Any(SyntaxKind.StaticKeyword);
            if (isStored)
                yield return (property.Type, property.Identifier.Text);
        }
    }

    private static string FullTypeName(RecordDeclarationSyntax record)
        => string.Join('.', record.AncestorsAndSelf().Reverse().Select(node => node switch
        {
            BaseNamespaceDeclarationSyntax space => space.Name.ToString(),
            TypeDeclarationSyntax type => type.Identifier.Text + type.TypeParameterList,
            _ => null
        }).OfType<string>());

    // The scan does not ask for an `if` around the call. Each of these methods returns a bool, and a
    // helper such as `IsStopped(string message) => message.StartsWith("...")` is the same decision.
    private static SortedDictionary<string, string> FindTextDecisions(IEnumerable<SyntaxNode> roots)
    {
        var offenders = NewMap();
        foreach (var call in roots.SelectMany(root => root.DescendantNodes().OfType<InvocationExpressionSyntax>()))
        {
            if (!IsTextDecision(call))
                continue;

            SyntaxNode shown = call.Expression is MemberBindingExpressionSyntax ? ConditionalAccessOf(call) : call;
            var expression = Regex.Replace(Regex.Replace(shown.ToString(), @"\s+", " "), @"\( | (?=\.)", static match => match.Value.Trim());
            var key = $"{call.SyntaxTree.FilePath}: {expression}";
            var place = 1;
            while (!offenders.TryAdd(place == 1 ? key : $"{key} #{place}", $"line {call.GetLocation().GetLineSpan().StartLinePosition.Line + 1}"))
                place++;
        }

        return offenders;
    }

    private static bool IsTextDecision(InvocationExpressionSyntax call)
    {
        var method = SimpleName(call.Expression);
        if (method is not ("StartsWith" or "EndsWith" or "Contains")
            || call.ArgumentList.Arguments.FirstOrDefault()?.Expression is not { } argument
            || ReceiverOf(call) is not { } receiver)
            return false;

        // This is the prefix of a tool error. No protocol in this repository starts with it.
        if (method == "StartsWith" && FixedText(argument)?.StartsWith("Error", StringComparison.Ordinal) == true)
            return true;

        return (IsWords(FixedText(argument)) || IsConstantName(argument)) && HoldsDisplayText(receiver);
    }

    private static string? FixedText(ExpressionSyntax argument) => argument switch
    {
        LiteralExpressionSyntax { Token.Value: string text } => text,
        InterpolatedStringExpressionSyntax text => string.Concat(text.Contents.Select(static part =>
            part is InterpolatedStringTextSyntax fixedPart ? fixedPart.TextToken.ValueText : "X")),
        _ => null
    };

    // Words start with a letter. A markup marker ("---", "<@"), an option ("--force"), and a line end do
    // not. A token prefix ("xoxb-") ends with a hyphen. A URL has "://".
    private static bool IsWords(string? text)
        => text?.TrimStart(' ', '\n', '[', '(', '*', '"', '\'') is { Length: > 0 } words
            && char.IsLetter(words[0])
            && !words.EndsWith('-')
            && !words.Contains("://", StringComparison.Ordinal);

    // By convention, a capital first letter in each part means a constant: `FixName` or
    // `Resolver.Prefix`, but not `state.Query`.
    private static bool IsConstantName(ExpressionSyntax argument)
        => argument is IdentifierNameSyntax or MemberAccessExpressionSyntax
            && argument.ToString().Split('.').All(static part => char.IsUpper(part[0]));

    private static bool HoldsDisplayText(ExpressionSyntax receiver)
    {
        var source = Unwrap(receiver);
        if (SimpleName(source) is not { } name)
            return false;

        if (DisplayTextName.IsMatch(name))
            return true;

        // A local with another name: `var line = ex.Message;`.
        return source is IdentifierNameSyntax
            && source.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault() is { } member
            && member.DescendantNodes().OfType<VariableDeclaratorSyntax>().Any(local =>
                local.Identifier.Text == name
                && local.Initializer is { } initializer
                && SimpleName(Unwrap(initializer.Value)) is { } origin
                && DisplayTextName.IsMatch(origin));
    }

    // Removes the parts that keep the text the same: `(x.Message ?? "").Trim()` becomes `x.Message`.
    private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
    {
        while (true)
        {
            var inner = expression switch
            {
                ParenthesizedExpressionSyntax parenthesized => parenthesized.Expression,
                PostfixUnaryExpressionSyntax suppressed => suppressed.Operand,
                BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } coalesce => coalesce.Left,
                ConditionalAccessExpressionSyntax conditional => conditional.WhenNotNull,
                MemberAccessExpressionSyntax { Name.Identifier.Text: "Value" } wrapper => wrapper.Expression,
                InvocationExpressionSyntax call when SimpleName(call.Expression)
                    is "Trim" or "TrimStart" or "TrimEnd" or "ToLowerInvariant" or "ToUpperInvariant" or "ToString" or "AsSpan" => ReceiverOf(call),
                _ => null
            };
            if (inner is null)
                return expression;

            expression = inner;
        }
    }

    private static string? SimpleName(ExpressionSyntax expression) => expression switch
    {
        SimpleNameSyntax name => name.Identifier.Text,
        MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
        MemberBindingExpressionSyntax member => member.Name.Identifier.Text,
        InvocationExpressionSyntax call => SimpleName(call.Expression),
        _ => null
    };

    private static ExpressionSyntax? ReceiverOf(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax member => member.Expression,
        MemberBindingExpressionSyntax => ConditionalAccessOf(call).Expression,
        _ => null
    };

    private static ConditionalAccessExpressionSyntax ConditionalAccessOf(InvocationExpressionSyntax call)
        => call.Ancestors().OfType<ConditionalAccessExpressionSyntax>().First(access => access.WhenNotNull.Span.Contains(call.Span));

    // A parser that is older than the source loses types and calls, and the guard then sees no offender.
    private static SyntaxNode Parse(string source, string path = "")
    {
        var tree = CSharpSyntaxTree.ParseText(source, path: path);
        var error = tree.GetDiagnostics().FirstOrDefault(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return error is null
            ? tree.GetRoot()
            : throw new InvalidOperationException($"The typed decision guard cannot parse the source: {error}");
    }

    private static CurrentState LoadCurrentState()
    {
        var repoRoot = FindRepoRoot();
        var roots = ProductionFiles(repoRoot)
            .AsParallel()
            .AsOrdered()
            .Select(path => Parse(File.ReadAllText(path), Path.GetRelativePath(repoRoot, path).Replace('\\', '/')))
            .ToList();
        var offenders = new Dictionary<string, SortedDictionary<string, string>>
        {
            [FlagResults] = FindFlagResults(roots),
            [TextDecisions] = FindTextDecisions(roots)
        };

        var baselineFile = Path.Combine(repoRoot, BaselinePath);
        var baseline = JsonSerializer.Deserialize<Dictionary<string, SortedDictionary<string, string>>>(File.ReadAllText(baselineFile))
            ?? throw new InvalidOperationException($"{BaselinePath} is empty.");
        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            baseline = offenders.ToDictionary(
                rule => rule.Key,
                rule => NewMap(rule.Value.Keys.Select(key => KeyValuePair.Create(key, baseline[rule.Key].GetValueOrDefault(key, "")))));
            File.WriteAllText(baselineFile, JsonSerializer.Serialize(baseline, BaselineJson) + "\n");
        }

        return new CurrentState(offenders, baseline);
    }

    // The scan reads each project under src/, except:
    // - test projects: *Tests and Netclaw.Tests.Utilities
    // - build output: bin and obj (obj holds the generated protobuf code)
    // - generated files: *.g.cs and *.Designer.cs
    // The folders tests/, benchmarks/, samples/, tools/, and evals/ hold no production code.
    private static IEnumerable<string> ProductionFiles(string repoRoot)
        => Directory.EnumerateDirectories(Path.Combine(repoRoot, "src"))
            .Where(static project => !project.EndsWith("Tests", StringComparison.Ordinal)
                && !project.EndsWith("Tests.Utilities", StringComparison.Ordinal))
            .SelectMany(static project => Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories))
            .Where(static path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.EndsWith(".g.cs", StringComparison.Ordinal)
                && !path.EndsWith(".Designer.cs", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);

    private static string JsonLine(string key, string reason)
        => $"{JsonSerializer.Serialize(key, BaselineJson)}: {JsonSerializer.Serialize(reason, BaselineJson)}";

    private static SortedDictionary<string, string> NewMap(IEnumerable<KeyValuePair<string, string>>? entries = null)
        => new(new Dictionary<string, string>(entries ?? []), StringComparer.Ordinal);

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "IMPLEMENTATION_PLAN.md")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root from test output directory.");
    }

    private sealed record CurrentState(
        Dictionary<string, SortedDictionary<string, string>> Offenders,
        Dictionary<string, SortedDictionary<string, string>> Baseline);
}

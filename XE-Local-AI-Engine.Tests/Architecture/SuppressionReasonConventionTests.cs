namespace XE_Local_AI_Engine.Tests.Architecture;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using XE_Local_AI_Engine.Tests.Architecture.Support;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>Every analyzer suppression in enforced C# says why (<c>docs/wiki/16-code-conventions.md</c>).</summary>
/// <remarks>
///     A <c>#pragma warning disable</c> carries a same-line <c>// reason</c>; a <c>[SuppressMessage]</c> carries a
///     non-empty <c>Justification</c>, a string or a constant. Parsed with <see cref="CSharpSyntaxTree" />, so text
///     in strings and comments never counts. The <see cref="EnforcedSourceFiles" /> walk skips generated code,
///     EF migrations among it.
/// </remarks>
[Category(TestCategories.Unit)]
public sealed class SuppressionReasonConventionTests
{
    /// <summary>The same non-vacuity floor as the other guards that read this walk.</summary>
    private const int EnforcedFileFloor = 4200;

    /// <summary>Floors under today's counts: a scan that stopped seeing suppressions would otherwise pass.</summary>
    private const int ReasonedPragmaFloor = 300;

    private const int JustifiedAttributeFloor = 100;

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.CSharp14);

    private static readonly Lazy<Scan> Scanned = new(Walk, isThreadSafe: true);

    [Test]
    public void EverySuppression_SaysWhy()
    {
        var scan = Scanned.Value;

        AssertEx.True(scan.Files >= EnforcedFileFloor,
            $"Scanned {scan.Files} C# files, below the non-vacuity floor of {EnforcedFileFloor}.");
        AssertEx.True(scan.ReasonedPragmas >= ReasonedPragmaFloor,
            $"Found {scan.ReasonedPragmas} reasoned pragmas, below the floor of {ReasonedPragmaFloor}: the pragma search broke.");
        AssertEx.True(scan.JustifiedAttributes >= JustifiedAttributeFloor,
            $"Found {scan.JustifiedAttributes} justified [SuppressMessage] attributes, below the floor of "
            + $"{JustifiedAttributeFloor}: the attribute search broke.");

        AssertEx.Empty(scan.Offenders,
            "A suppression says why: '#pragma warning disable <ids> // <reason>' on the same line, or "
            + "[SuppressMessage(..., Justification = \"<reason>\")]. If the finding no longer fires, delete the "
            + "suppression instead (docs/wiki/16-code-conventions.md). Sites:"
            + Environment.NewLine + string.Join(Environment.NewLine, scan.Offenders));
    }

    [Test]
    [Arguments("#pragma warning disable CA2000\nvar x = 1;\n#pragma warning restore CA2000", 1)]
    [Arguments("class C\n{\n    void M()\n    {\n        #pragma warning disable CA1508, S2325\n    }\n}", 1)]
    [Arguments("#pragma warning disable CA2000 //\n", 1)]
    [Arguments("#pragma warning disable CA2000 //   \n", 1)]
    [Arguments("#pragma warning disable\n", 1)]
    [Arguments("#pragma warning disable CA2000 // the caller owns it\n", 0)]
    [Arguments("#pragma warning disable CA1822, S2325 // the compiler binds only this signature\n", 0)]
    [Arguments("#pragma warning restore CA2000\n", 0)]
    [Arguments("// #pragma warning disable CA2000\n", 0)]
    [Arguments("var s = \"#pragma warning disable CA2000\";", 0)]
    [Arguments("[SuppressMessage(\"Reliability\", \"CA2000\")] class C { }", 1)]
    [Arguments("[System.Diagnostics.CodeAnalysis.SuppressMessageAttribute(\"R\", \"CA2000\")] class C { }", 1)]
    [Arguments("[assembly: SuppressMessage(\"R\", \"CA2000\", Scope = \"member\")]", 1)]
    [Arguments("[SuppressMessage(\"R\", \"CA2000\", Justification = \"\")] class C { }", 1)]
    [Arguments("[SuppressMessage(\"R\", \"CA2000\", Justification = \"  \")] class C { }", 1)]
    [Arguments("[SuppressMessage(\n    \"R\",\n    \"CA2000\")]\nclass C { }", 1)]
    [Arguments("[SuppressMessage(\"R\", \"CA2000\", Justification = \"the caller owns it\")] class C { }", 0)]
    [Arguments("[SuppressMessage(\"R\", \"CA2000\", Justification = Reasons.Owned)] class C { }", 0)]
    [Arguments("[SuppressMessage(\n    \"R\",\n    \"CA2000\",\n    Justification = \"why\")]\nclass C { }", 0)]
    [Arguments("var s = \"[SuppressMessage(\\\"R\\\", \\\"CA2000\\\")]\";", 0)]
    public void TheScan_FlagsOnlyUnreasonedSuppressions(string source, int expected)
    {
        var found = Inspect(source).Offenders;

        AssertEx.Equal(expected, found.Count, $"Flagged: {string.Join("; ", found)}");
    }

    private static Scan Walk()
    {
        var files = 0;
        var reasonedPragmas = 0;
        var justifiedAttributes = 0;
        var offenders = new List<string>();

        foreach (var (path, relative) in EnforcedSourceFiles.All())
        {
            files++;
            var result = Inspect(File.ReadAllText(path));
            reasonedPragmas += result.ReasonedPragmas;
            justifiedAttributes += result.JustifiedAttributes;
            offenders.AddRange(result.Offenders.Select(offender => $"{relative} {offender}"));
        }

        return new Scan
        {
            Files = files,
            ReasonedPragmas = reasonedPragmas,
            JustifiedAttributes = justifiedAttributes,
            Offenders = offenders
        };
    }

    private static FileResult Inspect(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source, ParseOptions).GetRoot();
        var offenders = new List<string>();
        var reasonedPragmas = 0;
        var justifiedAttributes = 0;

        foreach (var pragma in root.DescendantTrivia(descendIntoTrivia: true)
                                   .Select(trivia => trivia.GetStructure())
                                   .OfType<PragmaWarningDirectiveTriviaSyntax>()
                                   .Where(pragma => pragma.DisableOrRestoreKeyword.IsKind(SyntaxKind.DisableKeyword)))
        {
            if (HasSameLineReason(pragma))
            {
                reasonedPragmas++;
            }
            else
            {
                offenders.Add(Describe(pragma));
            }
        }

        foreach (var attribute in root.DescendantNodes().OfType<AttributeSyntax>().Where(IsSuppressMessage))
        {
            if (HasJustification(attribute))
            {
                justifiedAttributes++;
            }
            else
            {
                offenders.Add(Describe(attribute));
            }
        }

        return new FileResult
        {
            ReasonedPragmas = reasonedPragmas,
            JustifiedAttributes = justifiedAttributes,
            Offenders = offenders
        };
    }

    /// <summary>The comment after the codes is trivia inside the directive, whichever token Roslyn hangs it on.</summary>
    private static bool HasSameLineReason(PragmaWarningDirectiveTriviaSyntax pragma) =>
        pragma.DescendantTrivia()
              .Any(trivia => trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)
                             && !string.IsNullOrWhiteSpace(trivia.ToString()[2..]));

    private static bool IsSuppressMessage(AttributeSyntax attribute)
    {
        var name = attribute.Name switch
        {
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            _ => string.Empty
        };

        return name is "SuppressMessage" or "SuppressMessageAttribute";
    }

    /// <summary>A literal must hold text; any other expression (a constant, <c>nameof</c>) is a reason kept elsewhere.</summary>
    private static bool HasJustification(AttributeSyntax attribute) =>
        attribute.ArgumentList?.Arguments
                 .Where(argument => argument.NameEquals?.Name.Identifier.ValueText == "Justification")
                 .Any(argument => argument.Expression is not LiteralExpressionSyntax literal
                                  || (literal.IsKind(SyntaxKind.StringLiteralExpression)
                                      && !string.IsNullOrWhiteSpace(literal.Token.ValueText)))
        ?? false;

    private static string Describe(SyntaxNode node)
    {
        var line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        var text = string.Join(' ', node.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return $"line {line}: {text}";
    }

    /// <summary>One file's counts and unreasoned sites.</summary>
    private sealed class FileResult
    {
        public required int ReasonedPragmas { get; init; }

        public required int JustifiedAttributes { get; init; }

        public required IReadOnlyList<string> Offenders { get; init; }
    }

    private sealed class Scan
    {
        public required int Files { get; init; }

        public required int ReasonedPragmas { get; init; }

        public required int JustifiedAttributes { get; init; }

        public required IReadOnlyList<string> Offenders { get; init; }
    }
}

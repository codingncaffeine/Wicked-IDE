using System.Text.Json;
using Wicked.App.Language;
using Wicked.Core.Lsp;
using Range = Wicked.Core.Lsp.Range;

namespace Wicked.Tests.Lsp;

/// <summary>The Problems list names a problem once, whoever reports it, and does not keep a build's word for a problem the language server has since taken back.</summary>
public sealed class ProblemsListTests
{
    // One spelling of the path on every system: the one the address of the file comes back as.
    private static readonly string Uri = LspPaths.ToUri(Path.Combine(Path.GetTempPath(), "wk-problems", "src", "main.ts"));
    private static readonly string File = LspPaths.ToPath(Uri)!;

    private static Diagnostic Problem(int line, int column, string message, string? source = "ts", object? code = null, DiagnosticSeverity severity = DiagnosticSeverity.Error) =>
        new(new Range(new Position(line, column), new Position(line, column + 3)), message, severity, code is null ? null : JsonSerializer.SerializeToElement(code), source);

    private static DocumentDiagnostics Reported(params Diagnostic[] items) => new(Uri, "typescript", 1, items);

    private static ProblemItem FromBuild(int line, string message, string? code = null, DiagnosticSeverity severity = DiagnosticSeverity.Error) =>
        new(File, severity, message, "tsc", code, line, 0);

    private static string Listed(ProblemsViewModel problems) =>
        string.Join(" | ", problems.Files.SelectMany(f => f.Items).Select(p => $"{p.Line + 1}: {p.Message} [{p.Origin}]"));

    [Fact]
    public void AProblemReportedTwiceIsListedOnce()
    {
        var problems = new ProblemsViewModel(null!);
        problems.Set(Uri, Reported(
            Problem(3, 6, "Type 'string' is not assignable to type 'number'.", code: 2322),
            Problem(3, 6, "Type 'string' is not assignable to type 'number'.", code: 2322),
            Problem(3, 6, "mismatched types", source: "other", code: "TS2322"),
            Problem(9, 2, "Cannot find name 'x'.", code: 2304),
            Problem(9, 8, "Cannot find name 'y'.", code: 2304)));
        // The exact repeat and the other source's word for the same code at the same place are gone; the two different
        // problems that share a code on one line are both there.
        Assert.Equal("4: Type 'string' is not assignable to type 'number'. [ts(2322)] | 10: Cannot find name 'x'. [ts(2304)] | 10: Cannot find name 'y'. [ts(2304)]", Listed(problems));
        Assert.Equal(3, problems.Errors);
    }

    [Fact]
    public void HintsAreNotProblems()
    {
        var problems = new ProblemsViewModel(null!);
        problems.Set(Uri, Reported(
            Problem(1, 0, "'old' is deprecated.", code: 6385, severity: DiagnosticSeverity.Hint),
            Problem(2, 0, "'unused' is declared but its value is never read.", code: 6133, severity: DiagnosticSeverity.Hint),
            Problem(5, 0, "Unreachable code detected.", code: 7027, severity: DiagnosticSeverity.Warning)));
        Assert.Equal("6: Unreachable code detected. [ts(7027)]", Listed(problems));
        Assert.Equal((0, 1, 0), (problems.Errors, problems.Warnings, problems.Infos));

        // Only hints: the file is not listed at all.
        problems.Set(Uri, Reported(Problem(1, 0, "'old' is deprecated.", severity: DiagnosticSeverity.Hint)));
        Assert.True(problems.IsEmpty);
    }

    [Fact]
    public void ABuildsCopyOfAServersProblemIsLeftOutAndDoesNotComeBackWhenTheFileIsFixed()
    {
        var problems = new ProblemsViewModel(null!);
        problems.Set(Uri, Reported(Problem(3, 6, "Type 'string' is not assignable to type 'number'.", code: 2322)));

        // The build finds the same problem (its own spelling of the code, no column) and one only it knows.
        problems.SetOwner("build", [FromBuild(3, "Type 'string' is not assignable to type 'number'.", "TS2322"), FromBuild(20, "Unused label.", "TS7028", DiagnosticSeverity.Warning)]);
        Assert.Equal("4: Type 'string' is not assignable to type 'number'. [ts(2322)] | 21: Unused label. [tsc(TS7028)]", Listed(problems));
        Assert.Equal((1, 1), (problems.Errors, problems.Warnings));

        // The line is fixed: the server takes its problem back, and the build's copy of it does not take its place.
        problems.Set(Uri, null);
        Assert.Equal("21: Unused label. [tsc(TS7028)]", Listed(problems));
        Assert.Equal((0, 1), (problems.Errors, problems.Warnings));

        // The next build is a new truth: what it finds is listed.
        problems.SetOwner("build", [FromBuild(3, "Type 'string' is not assignable to type 'number'.", "TS2322")]);
        Assert.Equal("4: Type 'string' is not assignable to type 'number'. [tsc(TS2322)]", Listed(problems));
        problems.SetOwner("build", []);
        Assert.True(problems.IsEmpty);
    }

    [Fact]
    public void TheSameWordsOnTheSameLineAreTheSameProblemWithoutACode()
    {
        var problems = new ProblemsViewModel(null!);
        problems.Set(Uri, Reported(Problem(7, 4, "use of undeclared identifier 'total'", source: "clang", code: null)));
        problems.SetOwner("build", [
            new ProblemItem(File, DiagnosticSeverity.Error, "Use of undeclared identifier  'total'.", "gcc", null, 7, 4),
            new ProblemItem(File, DiagnosticSeverity.Error, "use of undeclared identifier 'total'", "gcc", null, 8, 4),
        ]);
        // Line 8's is the build's own (another line); line 7's is the server's, once.
        Assert.Equal("8: use of undeclared identifier 'total' [clang] | 9: use of undeclared identifier 'total' [gcc]", Listed(problems));
    }
}

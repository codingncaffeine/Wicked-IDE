using System.Text.RegularExpressions;

namespace Wicked.Tests.Basics;

/// <summary>
/// Pieces of one line of text (the part before a match, the match, the part after) are written in the markup with nothing
/// between them. A line break between two pieces is drawn as a space, which showed as gaps around every match in the
/// References list.
/// </summary>
public sealed partial class MarkupSpacingTests
{
    [GeneratedRegex(@"(?:<Run\b[^>]*/>|</Run>)(\s+)<Run\b", RegexOptions.CultureInvariant)]
    private static partial Regex RunsApart();

    private static string Source()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Wicked.slnx"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Wicked.slnx not found above the test assembly"), "src");
    }

    [Fact]
    public void NoViewPutsSpaceBetweenThePiecesOfALine()
    {
        var found = new List<string>();
        var files = Directory.EnumerateFiles(Source(), "*.axaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)).ToList();
        Assert.True(files.Count > 20, $"only {files.Count} views were found under {Source()}");
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (Match m in RunsApart().Matches(text))
            {
                var line = text.AsSpan(0, m.Index).Count('\n') + 1;
                found.Add($"{Path.GetFileName(file)}:{line}");
            }
        }

        Assert.True(found.Count == 0, "Space between two pieces of a line (it is drawn as a gap): " + string.Join(", ", found));
    }

    [Theory]
    [InlineData("<Run Text=\"a\" />\n            <Run Text=\"b\" />", true)]
    [InlineData("<Run Text=\"a\" /> <Run Text=\"b\" />", true)]
    [InlineData("<Run>a</Run>\n<Run>b</Run>", true)]
    [InlineData("<Run Text=\"a\" /><Run Text=\"b\" />", false)]
    [InlineData("<Run Text=\"a\" />\n          </TextBlock>", false)]
    public void TheCheckSeesSpaceBetweenPiecesAndNothingElse(string markup, bool apart) => Assert.Equal(apart, RunsApart().IsMatch(markup));
}

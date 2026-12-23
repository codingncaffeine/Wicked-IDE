using Wicked.Core.Lsp;

namespace Wicked.App.Language;

/// <summary>One step of the way to a place in a file: a symbol, and the symbols at its level (itself included), in the order they stand in the file.</summary>
public sealed record SymbolStep(DocumentSymbol Symbol, IReadOnlyList<DocumentSymbol> Level);

/// <summary>The symbols around a place in a file, outermost first: the class, then the method inside it. The breadcrumb shows them.</summary>
public static class SymbolPath
{
    public static IReadOnlyList<SymbolStep> At(IReadOnlyList<DocumentSymbol> symbols, Position place)
    {
        var steps = new List<SymbolStep>();
        var level = symbols;
        while (level.Count > 0)
        {
            var ordered = level.OrderBy(s => s.Range.Start.Line).ThenBy(s => s.Range.Start.Character).ToList();
            // Of the symbols the place is in, the one that starts last: a server that lets two overlap means the inner one.
            if (ordered.LastOrDefault(s => Holds(s.Range, place)) is not { } around) break;
            steps.Add(new SymbolStep(around, ordered));
            level = around.Children;
        }

        return steps;
    }

    private static bool Holds(Wicked.Core.Lsp.Range range, Position place) =>
        (place.Line > range.Start.Line || place.Line == range.Start.Line && place.Character >= range.Start.Character)
        && (place.Line < range.End.Line || place.Line == range.End.Line && place.Character <= range.End.Character);
}

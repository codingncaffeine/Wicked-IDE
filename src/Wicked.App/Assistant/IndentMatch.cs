namespace Wicked.App.Assistant;

/// <summary>
/// An agent's edit whose lines are the file's but for their indentation (small models miscount spaces, and then send the same
/// guess again): the lines are found by their text, and the new ones are moved by the same amount.
/// </summary>
internal static partial class IndentMatch
{
    /// <summary>The two texts without the "12: " that <c>read_file</c> puts before a line; null when the old one has none.</summary>
    public static (string Old, string New)? WithoutLineNumbers(string oldText, string newText) =>
        LineNumber().IsMatch(oldText) ? (LineNumber().Replace(oldText, ""), LineNumber().Replace(newText, "")) : null;

    [System.Text.RegularExpressions.GeneratedRegex("^[0-9]+: ?", System.Text.RegularExpressions.RegexOptions.Multiline)]
    private static partial System.Text.RegularExpressions.Regex LineNumber();

    /// <summary>
    /// The file's own text for <paramref name="oldText"/> and <paramref name="newText"/> moved to match it. Null when no place, or
    /// more than one, has those lines, or when they are not all off by the same amount.
    /// </summary>
    public static (string Old, string New)? Find(string text, string oldText, string newText)
    {
        var file = text.Split('\n');
        var wanted = oldText.Trim('\n').Split('\n');
        if (wanted.All(string.IsNullOrWhiteSpace)) return null;
        var found = -1;
        for (var at = 0; at + wanted.Length <= file.Length; at++)
        {
            var same = true;
            for (var i = 0; same && i < wanted.Length; i++) same = file[at + i].AsSpan().Trim().SequenceEqual(wanted[i].AsSpan().Trim());
            if (!same) continue;
            if (found >= 0) return null;
            found = at;
        }

        if (found < 0) return null;
        var lines = file[found..(found + wanted.Length)];
        (string Sent, string Real)? shift = null;
        for (var i = 0; i < wanted.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(wanted[i])) continue;
            var (sent, real) = (Indent(wanted[i]), Indent(lines[i]));
            // What the two have in common at their end is the code's own nesting; the rest is what the model got wrong.
            while (sent.Length > 0 && real.Length > 0 && sent[^1] == real[^1]) (sent, real) = (sent[..^1], real[..^1]);
            if (shift is { } known && known != (sent, real)) return null;
            shift = (sent, real);
        }

        var (off, on) = shift!.Value;
        var moved = newText.Trim('\n').Split('\n').Select(l => string.IsNullOrWhiteSpace(l) ? l
            : l.StartsWith(off, StringComparison.Ordinal) ? on + l[off.Length..] : l.TrimStart());
        return (string.Join('\n', lines), newText.Trim('\n').Length == 0 ? "" : string.Join('\n', moved));
    }

    private static string Indent(string line) => line[..(line.Length - line.TrimStart().Length)];
}

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Wicked.Core.Chat;

/// <summary>A change already made, as the lines it touched read before and after.</summary>
public sealed record NextEditChange(string File, string Before, string After);

/// <summary>
/// What a next-edit model is asked: the last changes (oldest first), and a stretch of the file as it was before the newest
/// one and as it is now. The model answers with that stretch as it thinks it will be.
/// </summary>
public sealed record NextEditRequest(string Model, string File, IReadOnlyList<NextEditChange> Changes, string Original, string Current);

/// <summary>Predicts the next edit from the last ones, with a local model trained for that.</summary>
public interface INextEditEngine
{
    /// <summary>The stretch rewritten, or null when the answer did not come out whole.</summary>
    Task<string?> PredictAsync(NextEditRequest request, CancellationToken ct = default);
}

/// <summary>Lines [Start, Start + Count) of a stretch, to be replaced by <c>Lines</c>.</summary>
public sealed record NextEditHunk(int Start, int Count, IReadOnlyList<string> Lines);

/// <summary>
/// Next edits through the router's plain completion endpoint. The prompt is the published format of the Sweep Next-Edit
/// models (Apache-2.0): sections begun by a file separator token, the last of them left for the model to write.
/// </summary>
public sealed class NextEditEngine(ModelRuntime runtime, HttpClient http) : INextEditEngine
{
    private const string Separator = "<|file_sep|>";

    public async Task<string?> PredictAsync(NextEditRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var baseAddress = await runtime.EnsureLoadedAsync(request.Model, ct).ConfigureAwait(false);
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(baseAddress, "completion"))
        {
            Content = new StringContent(Body(request), Encoding.UTF8, new MediaTypeHeaderValue("application/json")),
        };
        try
        {
            using var response = await http.SendAsync(message, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new ChatException($"The engine answered {(int)response.StatusCode}");
            return Parse(text);
        }
        catch (HttpRequestException ex)
        {
            throw new ChatException($"The model engine did not answer ({ex.Message}). {runtime.RouterHint()}", ex);
        }
    }

    internal static string Prompt(NextEditRequest r)
    {
        var parts = new List<string>();
        foreach (var c in r.Changes) parts.AddRange([$"{Separator}{c.File}.diff", "original:", Plain(c.Before), "updated:", Plain(c.After)]);
        parts.AddRange([$"{Separator}original/{r.File}", Plain(r.Original), $"{Separator}current/{r.File}", Plain(r.Current), $"{Separator}updated/{r.File}"]);
        return string.Join('\n', parts);
    }

    /// <summary>Code that holds the separator itself would start a section of its own.</summary>
    private static string Plain(string text) => text.Replace(Separator, "<file_sep>", StringComparison.Ordinal);

    internal static string Body(NextEditRequest r) => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["model"] = r.Model,
        ["prompt"] = Prompt(r),
        // Room for the stretch and what is added to it: a token is seldom under two characters of code.
        ["n_predict"] = Math.Clamp(r.Current.Length / 2 + 128, 128, 1536),
        ["temperature"] = 0,
        ["cache_prompt"] = true,
        ["stream"] = false,
        ["stop"] = new[] { Separator, "</s>" },
    });

    internal static string? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        // Cut off by the limit, the rest of the stretch would read as deleted.
        if (root.TryGetProperty("stop_type", out var stop) && stop.GetString() == "limit") return null;
        return root.TryGetProperty("content", out var c) ? c.GetString()?.Replace("\r\n", "\n", StringComparison.Ordinal) : null;
    }
}

/// <summary>Turns a rewritten stretch into the edits worth offering.</summary>
public static class NextEdits
{
    /// <summary>The most lines one suggestion may add or take away: more is a rewrite, not a next edit.</summary>
    private const int MostLines = 12;

    /// <param name="current">The stretch as it is.</param>
    /// <param name="updated">The stretch as the model has it.</param>
    /// <param name="last">The newest change: a suggestion that only takes it back is dropped.</param>
    public static IReadOnlyList<NextEditHunk> Find(string current, string updated, NextEditChange? last = null)
    {
        var a = current.Split('\n');
        var b = updated.Trim('\n').Split('\n');
        // The answer loses the empty lines round the stretch; they are not deletions.
        var lead = a.TakeWhile(l => l.Trim().Length == 0).Count();
        var trail = lead == a.Length ? 0 : a.Reverse().TakeWhile(l => l.Trim().Length == 0).Count();
        if (lead == a.Length || b.All(l => l.Trim().Length == 0)) return [];
        b = [.. a[..lead], .. b.SkipWhile(l => l.Trim().Length == 0), .. a[(a.Length - trail)..]];
        return [.. Diff(a, b).Where(h => Worth(h, a, lead, last))];
    }

    private static bool Worth(NextEditHunk hunk, string[] a, int lead, NextEditChange? last)
    {
        if (hunk.Count > MostLines || hunk.Lines.Count > MostLines) return false;
        var removed = a.Skip(hunk.Start).Take(hunk.Count).ToList();
        // Blank lines and spaces at line ends are not an edit worth a keystroke.
        static string Text(IEnumerable<string> lines) => string.Join('\n', lines.Select(l => l.TrimEnd()).Where(l => l.Length > 0));
        if (Text(removed) == Text(hunk.Lines)) return false;
        // The stretch may begin in the middle of a file: lines put before it (an import, often) do not belong there.
        if (hunk.Count == 0 && hunk.Start <= lead) return false;
        if (last is null || last.Before.Trim().Length == 0 && hunk.Lines.Count > 0) return true;
        var undone = Text(removed).Length > 0 && Text(last.After.Split('\n')).Contains(Text(removed), StringComparison.Ordinal)
            && Text(last.Before.Split('\n')).Contains(Text(hunk.Lines), StringComparison.Ordinal);
        return !undone;
    }

    /// <summary>The lines that differ, by longest common subsequence (a stretch is a few dozen lines).</summary>
    internal static List<NextEditHunk> Diff(string[] a, string[] b)
    {
        var same = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
        {
            for (var j = b.Length - 1; j >= 0; j--) same[i, j] = a[i] == b[j] ? same[i + 1, j + 1] + 1 : Math.Max(same[i + 1, j], same[i, j + 1]);
        }

        var hunks = new List<NextEditHunk>();
        for (int i = 0, j = 0; i < a.Length || j < b.Length;)
        {
            if (i < a.Length && j < b.Length && a[i] == b[j])
            {
                i++;
                j++;
                continue;
            }

            var (start, from) = (i, j);
            while ((i < a.Length || j < b.Length) && !(i < a.Length && j < b.Length && a[i] == b[j]))
            {
                if (j >= b.Length || i < a.Length && same[i + 1, j] >= same[i, j + 1]) i++;
                else j++;
            }

            // Lines changed one for one are offered one at a time, so each can be read and taken by itself.
            if (i - start == j - from)
            {
                for (var k = 0; k < i - start; k++) hunks.Add(new NextEditHunk(start + k, 1, [b[from + k]]));
            }
            else hunks.Add(new NextEditHunk(start, i - start, b[from..j]));
        }

        return hunks;
    }
}

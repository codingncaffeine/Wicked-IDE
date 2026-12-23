using Avalonia.Input;
using Avalonia.Threading;
using Wicked.App.Editor;
using Wicked.Core;
using Wicked.Core.Chat;
using Wicked.Core.Settings;
using Wicked.Editor.Features;
using Wicked.Editor.Model;
using Wicked.Editor.Text;

namespace Wicked.App.Assistant;

/// <summary>
/// The next edit in one editor: after a change, a model trained for it is shown the change and the code around the caret,
/// then around the next place that still has the old name, and what it would change is drawn in the text. Tab goes there
/// and, once the caret is on its line, puts it in; Escape drops it. Ghost text at the caret comes first: while it shows,
/// nothing is suggested here.
/// </summary>
public sealed class NextEditSuggestions
{
    public const string Layer = "nextedit";
    private const int Around = 10;
    private const int MostCharacters = 6000;
    private const int MostChanges = 4;

    private readonly CodeEditor _editor;
    private readonly INextEditEngine _engine;
    private readonly Func<string?> _model;
    private readonly Func<string> _file;
    private readonly Func<WickedSettings> _settings;
    /// <summary>Whether ghost text is showing.</summary>
    private readonly Func<bool> _busy;
    private readonly DispatcherTimer _pause;
    private readonly List<NextEditChange> _changes = [];
    private Burst? _burst;
    private CancellationTokenSource? _cts;
    private bool _accepting;

    /// <summary>Edits in one place since the text was <c>Base</c>: [Start, BaseEnd) of it is now [Start, End).</summary>
    private sealed record Burst(Rope Base, int Start, int BaseEnd, int End);

    /// <summary>An edit offered: [Start, End) of the text becomes <c>Text</c>.</summary>
    public sealed record Offer(int Start, int End, string Text);

    public NextEditSuggestions(CodeEditor editor, INextEditEngine engine, Func<string?> model, Func<string> file, Func<WickedSettings> settings, Func<bool> busy)
    {
        (_editor, _engine, _model, _file, _settings, _busy) = (editor, engine, model, file, settings, busy);
        _pause = new DispatcherTimer();
        _pause.Tick += (_, _) =>
        {
            _pause.Stop();
            _ = RequestAsync();
        };
        editor.Document.Changed += OnChanged;
        editor.KeyPreviews.Add(OnKey);
        editor.Closed += () =>
        {
            editor.Document.Changed -= OnChanged;
            Dismiss();
        };
    }

    /// <summary>The edit shown now, or null.</summary>
    public Offer? Suggestion { get; private set; }

    /// <summary>A request finished: whether it found an edit to offer.</summary>
    public event Action<bool>? Answered;

    private void OnChanged(DocumentChange change)
    {
        Dismiss();
        if (change.Changes.IsEmpty || !_settings().NextEditSuggestions || !_editor.IsFocused && !_accepting) return;
        var start = change.Changes.Min(c => c.Offset);
        var end = change.Changes.Max(c => c.End);
        var delta = change.Changes.Sum(c => c.Delta);
        if (_burst is { } b && Near(change.Before, b, start, end))
        {
            // Outside the burst's stretch the two texts are the same, so what the change adds at either side is added to both.
            var newStart = Math.Min(b.Start, start);
            _burst = new Burst(b.Base, newStart, b.BaseEnd + Math.Max(0, end - b.End), Math.Max(b.End, end) + delta);
        }
        else
        {
            CloseBurst(change.Before);
            _burst = new Burst(change.Before, start, end, end + delta);
        }

        _pause.Interval = TimeSpan.FromMilliseconds(Math.Max(50, _settings().InlineSuggestDelay) + 150);
        _pause.Start();
    }

    private static bool Near(Rope text, Burst b, int start, int end) =>
        text.LineOf(start) <= text.LineOf(Math.Min(b.End, text.Length)) + 1 && text.LineOf(end) >= text.LineOf(b.Start) - 1;

    private void CloseBurst(Rope now)
    {
        if (_burst is { } b && Change(b, now) is { } made) _changes.Add(made);
        if (_changes.Count > MostChanges) _changes.RemoveRange(0, _changes.Count - MostChanges);
        _burst = null;
    }

    /// <summary>The whole lines a burst touched, before and after; null when they came out the same or are too many to show.</summary>
    private NextEditChange? Change(Burst b, Rope now)
    {
        static string Lines(Rope text, int start, int end)
        {
            var from = text.LineStart(text.LineOf(start));
            var last = text.LineOf(Math.Min(end, text.Length));
            return text.Substring(from, text.LineStart(last) + text.LineLength(last) - from);
        }

        if (b.BaseEnd - b.Start > MostCharacters || b.End - b.Start > MostCharacters) return null;
        var before = Lines(b.Base, b.Start, b.BaseEnd);
        var after = Lines(now, b.Start, b.End);
        return before == after ? null : new NextEditChange(_file(), before, after);
    }

    private async Task RequestAsync()
    {
        _cts?.Cancel();
        var doc = _editor.Document;
        if (_burst is not { } burst || doc.IsReadOnly || doc.Selections.Length != 1 || !doc.Primary.IsEmpty || _editor.InSnippet || _busy()) return;
        if (_model() is not { Length: > 0 } model) return;
        var text = doc.Text;
        if (Change(burst, text) is not { } made) return;
        var cts = _cts = new CancellationTokenSource();
        var version = doc.Version;
        var caret = text.LineOf(doc.Primary.Active);
        List<NextEditChange> changes = [.. _changes, made];
        Offer? offer = null;
        try
        {
            offer = await Task.Run(async () =>
            {
                var here = await AskAsync(model, changes, burst, text, caret, caret, cts.Token).ConfigureAwait(false);
                if (here is not null) return here;
                return LeftBehind(text, made, caret) is { } line ? await AskAsync(model, changes, burst, text, line, caret, cts.Token).ConfigureAwait(false) : null;
            }, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is ChatException or System.Text.Json.JsonException)
        {
            Log.Warn($"A next edit failed: {ex.Message}");
        }

        if (cts.IsCancellationRequested || doc.Version != version || _busy()) return;
        if (offer is not null) Show(offer);
        Answered?.Invoke(offer is not null);
    }

    /// <summary>Asks about the lines around one, and gives the edit in the answer nearest after the caret.</summary>
    private async Task<Offer?> AskAsync(string model, IReadOnlyList<NextEditChange> changes, Burst burst, Rope text, int line, int caret, CancellationToken ct)
    {
        var first = Math.Max(0, line - Around);
        var last = Math.Min(text.LineCount - 1, line + Around);
        var start = text.LineStart(first);
        var end = text.LineStart(last) + text.LineLength(last);
        if (end - start > MostCharacters) return null;
        var current = text.Substring(start, end - start);
        // The same lines before the newest change: its part put back, where the stretch holds all of it.
        var original = current;
        if (burst.Start >= start && burst.End <= end)
        {
            original = string.Concat(current.AsSpan(0, burst.Start - start), burst.Base.Substring(burst.Start, burst.BaseEnd - burst.Start), current.AsSpan(burst.End - start));
        }

        var answer = await _engine.PredictAsync(new NextEditRequest(model, _file(), changes, original, current), ct).ConfigureAwait(false);
        if (answer is null) return null;
        var hunks = NextEdits.Find(current, answer, changes[^1]);
        var hunk = hunks.FirstOrDefault(h => first + h.Start >= caret) ?? hunks.FirstOrDefault();
        if (hunk is null) return null;
        var at = first + hunk.Start;
        if (hunk.Count == 0)
        {
            // New lines go in after the line above them.
            var above = text.LineStart(at - 1) + text.LineLength(at - 1);
            return new Offer(above, above, "\n" + string.Join('\n', hunk.Lines));
        }

        var from = text.LineStart(at);
        var lastLine = at + hunk.Count - 1;
        var to = text.LineStart(lastLine) + text.LineLength(lastLine);
        if (hunk.Lines.Count > 0) return Narrow(text, from, to, string.Join('\n', hunk.Lines));
        // Lines that go take a line break with them.
        return lastLine + 1 < text.LineCount ? new Offer(from, text.LineStart(lastLine + 1), "") : new Offer(Math.Max(0, from - 1), to, "");
    }

    /// <summary>The edit without the text both sides share, grown to whole words so that what changes can be read.</summary>
    private static Offer Narrow(Rope text, int from, int to, string with)
    {
        var old = text.Substring(from, to - from);
        var head = 0;
        while (head < old.Length && head < with.Length && old[head] == with[head]) head++;
        var tail = 0;
        while (tail < old.Length - head && tail < with.Length - head && old[^(tail + 1)] == with[^(tail + 1)]) tail++;
        static bool Word(char c) => char.IsLetterOrDigit(c) || c == '_';
        while (head > 0 && Word(old[head - 1]) && (head < old.Length && Word(old[head]) || head < with.Length && Word(with[head]))) head--;
        while (tail > 0 && Word(old[^tail]) && (old.Length - tail > head && Word(old[^(tail + 1)]) || with.Length - tail > head && Word(with[^(tail + 1)]))) tail--;
        return new Offer(from + head, to - tail, with[head..(with.Length - tail)]);
    }

    /// <summary>The next line, round the end of the file, that still has a name the change took away; none within the lines already asked about.</summary>
    internal static int? LeftBehind(Rope text, NextEditChange change, int caret)
    {
        static HashSet<string> Names(string s) => [.. System.Text.RegularExpressions.Regex.Matches(s, @"[\p{L}_][\p{L}\p{N}_]{2,}").Select(m => m.Value)];
        var gone = Names(change.Before);
        gone.ExceptWith(Names(change.After));
        if (gone.Count == 0 || text.Length > 2_000_000) return null;
        for (var i = Around + 1; i < text.LineCount; i++)
        {
            var line = (caret + i) % text.LineCount;
            if (Math.Abs(line - caret) > Around && Names(text.Line(line)).Overlaps(gone)) return line;
        }

        return null;
    }

    private void Show(Offer offer)
    {
        Suggestion = offer;
        var doc = _editor.Document;
        var text = doc.Text;
        var line = text.LineOf(offer.Start);
        var lines = offer.Text.Split('\n');
        var shown = offer.Start == offer.End && lines.Length > 1 && lines[0].Length == 0
            ? $"  ⏎ {lines[1].Trim()}{(lines.Length > 2 ? $" +{lines.Length - 2} lines" : "")}"
            : lines.Length == 1 ? lines[0] : $"{lines[0]}  ⏎ +{lines.Length - 1} lines";
        // Drawn on the line where the change begins; a mark at the end of a line that goes would land on the next one.
        var at = Math.Min(offer.End, text.LineStart(line) + text.LineLength(line));
        List<InlineDecoration> inline = [];
        if (shown.Length > 0) inline.Add(new InlineDecoration(at, shown, InlineStyle.Ghost));
        var caretLine = text.LineOf(doc.Primary.Active);
        var tip = caretLine == line ? "Tab" : $"Tab: go to line {line + 1}";
        inline.Add(new InlineDecoration(text.LineStart(caretLine) + text.LineLength(caretLine), tip, InlineStyle.Hint, PadLeft: true));
        RangeDecoration[] removed = offer.End > offer.Start ? [new RangeDecoration(offer.Start, offer.End, RangeStyle.Removed)] : [];
        _editor.SetDecorations(Layer, new DecorationSet(removed, [], [], inline), doc.Version);
    }

    public void Dismiss()
    {
        _cts?.Cancel();
        _pause.Stop();
        if (Suggestion is null) return;
        Suggestion = null;
        _editor.SetDecorations(Layer, DecorationSet.Empty, _editor.Document.Version);
    }

    private bool OnKey(KeyEventArgs e)
    {
        if (Suggestion is not { } offer || _busy()) return false;
        if (e.Key == Key.Escape)
        {
            Dismiss();
            return true;
        }

        var doc = _editor.Document;
        if (e.Key != Key.Tab || e.KeyModifiers != KeyModifiers.None || _editor.InSnippet || doc.Selections.Length != 1 || !doc.Primary.IsEmpty) return false;
        var text = doc.Text;
        var caret = doc.Primary.Active;
        var line = text.LineOf(caret);
        if (line != text.LineOf(offer.Start))
        {
            // In a line's indentation Tab goes on indenting.
            if (caret > text.LineStart(line) && text.Substring(text.LineStart(line), caret - text.LineStart(line)).Trim().Length == 0) return false;
            doc.SetSelections([Selection.Caret(offer.Start)]);
            _editor.RevealCaret();
            Show(offer);
            return true;
        }

        _accepting = true;
        try
        {
            // A step of its own, so one Undo takes back the suggestion and nothing else. What it leaves asks for the next.
            doc.BreakUndoGroup();
            doc.Apply([new TextChange(offer.Start, offer.End - offer.Start, offer.Text)], [Selection.Caret(offer.Start + offer.Text.Length)]);
        }
        finally
        {
            _accepting = false;
        }

        _editor.RevealCaret();
        return true;
    }
}

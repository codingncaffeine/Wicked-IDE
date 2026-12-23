using System.Collections.Immutable;
using Avalonia.Threading;
using Wicked.App.Editor;
using Wicked.Core.Git;
using Wicked.Editor.Features;
using Wicked.Editor.Model;
using Wicked.Editor.Text;

namespace Wicked.App.Git;

/// <summary>
/// A merge conflict in an editor (VS Code's merge-conflict support): each side of every conflict has its own background,
/// and the line that opens a conflict carries what can be done with it, to click: Accept Current, Accept Incoming, Accept
/// Both and Compare. The same choices are commands for the conflict the caret is in and for the whole file. The markers
/// are found on a worker a moment after each change; a choice is one edit, so Undo brings the conflict back.
/// </summary>
public sealed class ConflictMarks
{
    public const string Layer = "conflicts";
    public const string AcceptCurrent = "Accept Current";
    public const string AcceptIncoming = "Accept Incoming";
    public const string AcceptBoth = "Accept Both";
    public const string Compare = "Compare";

    private readonly CodeEditor _editor;
    private readonly Action<string, string, string, string> _compare;
    private readonly DispatcherTimer _timer;
    private CancellationTokenSource? _work;

    /// <param name="editor">The editor whose text is watched for conflicts.</param>
    /// <param name="compare">Shows two texts side by side: the title, the file they are from, the current side's text and the incoming side's.</param>
    public ConflictMarks(CodeEditor editor, Action<string, string, string, string> compare)
    {
        _editor = editor;
        _compare = compare;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            _ = RefreshAsync();
        };
        void Changed(DocumentChange change)
        {
            _timer.Stop();
            _timer.Start();
        }

        editor.Document.Changed += Changed;
        // The document outlives its editors (a new one is made when the language changes): a closed editor lets go of it.
        editor.Closed += () =>
        {
            editor.Document.Changed -= Changed;
            _timer.Stop();
            _work?.Cancel();
        };
        var before = editor.InlayIsAction;
        editor.InlayIsAction = (line, text) => IsAction(line, text) || before?.Invoke(line, text) == true;
        editor.InlayClicked += (line, text) =>
        {
            if (IsAction(line, text)) Click(line, text);
        };
        _ = RefreshAsync();
    }

    /// <summary>The conflicts found in the text as it was last looked at (the marks on screen are theirs).</summary>
    public ImmutableArray<ConflictRegion> Regions { get; private set; } = [];

    /// <summary>The marks follow the text: raised after each look at it.</summary>
    public event Action? Changed;

    private static string[] Lines(Rope text) => text.ToString().Split('\n');

    private bool IsAction(int line, string text) =>
        text is AcceptCurrent or AcceptIncoming or AcceptBoth or Compare && Regions.Any(r => r.StartLine == line);

    private async Task RefreshAsync()
    {
        _work?.Cancel();
        var work = _work = new CancellationTokenSource();
        var doc = _editor.Document;
        var (text, version) = (doc.Text, doc.Version);
        var (regions, set) = await Task.Run(() =>
        {
            var found = ConflictParser.Parse(Lines(text));
            return (found, found.IsEmpty ? DecorationSet.Empty : Marks(text, found));
        });
        if (work.IsCancellationRequested || doc.Version != version) return;
        Regions = regions;
        _editor.SetDecorations(Layer, set, version);
        Changed?.Invoke();
    }

    private static DecorationSet Marks(Rope text, ImmutableArray<ConflictRegion> regions)
    {
        var lines = new List<LineDecoration>();
        var labels = new List<InlineDecoration>();
        foreach (var region in regions)
        {
            void Fill(int from, int to, LineStyle style)
            {
                for (var line = from; line < to; line++) lines.Add(new LineDecoration(DecorationSet.LineKey(text, line), style));
            }

            Fill(region.StartLine, region.CurrentEnd, LineStyle.ConflictCurrent);
            if (region.BaseLine is { } common) Fill(common, region.SeparatorLine, LineStyle.ConflictBase);
            Fill(region.IncomingFirst, region.EndLine + 1, LineStyle.ConflictIncoming);
            var end = text.LineStart(region.StartLine) + text.LineLength(region.StartLine);
            foreach (var label in new[] { AcceptCurrent, AcceptIncoming, AcceptBoth, Compare }) labels.Add(new InlineDecoration(end, label, InlineStyle.Action, PadLeft: true));
        }

        return new DecorationSet([], lines, [], labels);
    }

    private void Click(int line, string label)
    {
        if (label == Compare) CompareAt(line);
        else Accept(line, label == AcceptCurrent ? ConflictChoice.Current : label == AcceptIncoming ? ConflictChoice.Incoming : ConflictChoice.Both);
    }

    /// <summary>The conflict a line is in (its markers included), in the text as it stands now.</summary>
    private (string[] Lines, ConflictRegion Region)? At(int line)
    {
        var lines = Lines(_editor.Document.Text);
        foreach (var region in ConflictParser.Parse(lines))
        {
            if (line >= region.StartLine && line <= region.EndLine) return (lines, region);
        }

        return null;
    }

    private int CaretLine => _editor.Document.Text.LineOf(Math.Min(_editor.Document.Primary.Active, _editor.Document.Text.Length));

    /// <summary>Takes <paramref name="choice"/> for the conflict <paramref name="line"/> is in (the caret's when none is given). False when there is no conflict there.</summary>
    public bool Accept(int? line, ConflictChoice choice)
    {
        if (At(line ?? CaretLine) is not var (lines, region)) return false;
        Replace(lines, [(region, ConflictParser.Resolve(lines, region, choice))]);
        return true;
    }

    /// <summary>Takes <paramref name="choice"/> for every conflict in the file, as one edit. Returns how many there were.</summary>
    public int AcceptAll(ConflictChoice choice)
    {
        var lines = Lines(_editor.Document.Text);
        var regions = ConflictParser.Parse(lines);
        if (regions.IsEmpty) return 0;
        Replace(lines, [.. regions.Select(r => (r, ConflictParser.Resolve(lines, r, choice)))]);
        return regions.Length;
    }

    /// <summary>Each region's lines (markers and all) replaced by what was chosen for it: one edit, the caret at the first of them.</summary>
    private void Replace(string[] lines, IReadOnlyList<(ConflictRegion Region, IReadOnlyList<string> Kept)> choices)
    {
        var doc = _editor.Document;
        var text = doc.Text;
        var changes = new List<TextChange>();
        foreach (var (region, kept) in choices)
        {
            var start = text.LineStart(region.StartLine);
            var last = region.EndLine == lines.Length - 1;
            var end = last ? text.Length : text.LineStart(region.EndLine + 1);
            var replacement = string.Join('\n', kept);
            // Every kept line ends as the lines around it do; at the very end of the text there is no line break to keep.
            if (kept.Count > 0 && !last) replacement += "\n";
            changes.Add(new TextChange(start, end - start, replacement));
        }

        var caret = changes[0].Offset;
        doc.Apply(changes, [Selection.Caret(caret)]);
        _editor.Reveal(caret);
        _ = RefreshAsync();
    }

    /// <summary>Goes to the next conflict after the caret (or the one before it), around the ends. False when the file has none.</summary>
    public bool Go(int direction)
    {
        var regions = ConflictParser.Parse(Lines(_editor.Document.Text));
        if (regions.IsEmpty) return false;
        var line = CaretLine;
        var target = direction > 0
            ? regions.FirstOrDefault(r => r.StartLine > line) ?? regions[0]
            : regions.LastOrDefault(r => r.EndLine < line) ?? regions[^1];
        var at = _editor.Document.Text.LineStart(target.StartLine);
        _editor.Document.SetSelections([Selection.Caret(at)]);
        _editor.Reveal(at);
        return true;
    }

    /// <summary>The two sides of the conflict a line is in, side by side.</summary>
    public bool CompareAt(int? line)
    {
        if (At(line ?? CaretLine) is not var (lines, region)) return false;
        string Side(int from, int to) => string.Join('\n', lines.Skip(from).Take(to - from)) + "\n";
        var name = _editor.FilePath is { } path ? Path.GetFileName(path) : "Conflict";
        _compare($"{name}: Current Change ↔ Incoming Change", _editor.FilePath ?? name, Side(region.CurrentFirst, region.CurrentEnd), Side(region.IncomingFirst, region.EndLine));
        return true;
    }
}

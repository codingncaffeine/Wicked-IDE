using System.Collections.Specialized;
using Wicked.App.Git;
using Wicked.App.Shell;
using Wicked.App.Workbench;
using Wicked.Core.Git;
using Wicked.Editor.Features;
using Wicked.Editor.Model;

namespace Wicked.App.ViewModels;

/// <summary>Source control in the rest of the window: its log in Output, diffs as tabs, change marks in every editor's gutter.</summary>
public sealed partial class ShellViewModel
{
    public const string GitChannel = "Git";
    public const string GitLayer = "git";

    private readonly Dictionary<Document, (LineChangeTracker Tracker, int Tabs)> _trackers = [];

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void ShowSourceControl() => Navigate(Wicked.App.Shell.ShellRoutes.SourceControl);

    private void WireSourceControl()
    {
        SourceControl.Output.Lines.CollectionChanged += (_, e) =>
        {
            if (e.Action != NotifyCollectionChangedAction.Add || e.NewItems is null) return;
            foreach (GitOutputLine line in e.NewItems) Output.Write(GitChannel, line.Text);
        };
        SourceControl.OutputRequested += () => Navigate($"output/{GitChannel}");
        SourceControl.DiffRequested += OpenDiff;
        SourceControl.RepositoryChanged += _ => RefreshDiffs();
        // The Explorer and the tabs mark what Git and the Problems list know about each file.
        SourceControl.RepositoryChanged += repository => Workbench.Marks.SetGit(repository.Root, SourceControl.Status.Changes);
        Language.Problems.CountsChanged += () => Workbench.Marks.SetProblems(Language.Problems.FileCounts);
        Workbench.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(Workbench.Root) || Workbench.Root is not null) return;
            Workbench.Marks.SetGit(null, []);
            Workbench.Marks.SetIgnored(null, null);
        };
        Workbench.Saved += _ => RefreshDiffs();
        Workbench.PathChanged += _ => RefreshDiffs();
        SourceControl.RepositoryChanged += repository =>
        {
            foreach (var (tracker, _) in _trackers.Values)
            {
                if (tracker.Repository == repository) _ = tracker.RefreshBaseAsync();
            }
        };
        Workbench.TabOpened += TrackChanges;
        Workbench.TabOpened += tab =>
        {
            // A file's editor marks the merge conflicts in it and takes the choices made for them.
            if (tab.ViewFactory is not null) return;
            void Attach(Wicked.App.Editor.CodeEditor editor) => _conflictMarks.Add(editor, new ConflictMarks(editor, (title, path, current, incoming) =>
                Workbench.OpenView(title, () => new DiffEditorView(title, path, () => Task.FromResult(current), () => Task.FromResult(incoming), null, Settings))));
            if (tab.Editor is { } made && !_conflictMarks.TryGetValue(made, out _)) Attach(made);
            tab.EditorCreated += editor =>
            {
                if (!_conflictMarks.TryGetValue(editor, out _)) Attach(editor);
            };
        };
        Workbench.TabClosed += tab =>
        {
            if (!_trackers.TryGetValue(tab.Document, out var entry)) return;
            if (entry.Tabs > 1)
            {
                _trackers[tab.Document] = (entry.Tracker, entry.Tabs - 1);
                return;
            }

            _trackers.Remove(tab.Document);
            entry.Tracker.Dispose();
        };
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Wicked.App.Editor.CodeEditor, ConflictMarks> _conflictMarks = [];

    /// <summary>The merge conflicts of an editor (tests and the commands reach them here).</summary>
    public ConflictMarks? ConflictsOf(Wicked.App.Editor.CodeEditor editor) => _conflictMarks.TryGetValue(editor, out var marks) ? marks : null;

    /// <summary>The merge-conflict commands, for the conflict at the caret or every conflict of the active file (VS Code's ids and names).</summary>
    private IReadOnlyList<WorkbenchCommand> ConflictCommands()
    {
        Task Run(Func<ConflictMarks, bool> act, string nothing)
        {
            var done = Workbench.ActiveTab?.Editor is { } editor && ConflictsOf(editor) is { } marks && act(marks);
            if (!done) Notices.Post(new Wicked.Core.Notice("merge-conflict", nothing, Wicked.Core.NoticeKind.Info));
            return Task.CompletedTask;
        }

        const string None = "This file has no merge conflicts";
        const string NotHere = "The cursor is not in a merge conflict";
        return
        [
            new("merge-conflict.accept.current", "Merge Conflict", "Accept Current", null, () => Run(m => m.Accept(null, ConflictChoice.Current), NotHere)),
            new("merge-conflict.accept.incoming", "Merge Conflict", "Accept Incoming", null, () => Run(m => m.Accept(null, ConflictChoice.Incoming), NotHere)),
            new("merge-conflict.accept.both", "Merge Conflict", "Accept Both", null, () => Run(m => m.Accept(null, ConflictChoice.Both), NotHere)),
            new("merge-conflict.accept.all-current", "Merge Conflict", "Accept All Current", null, () => Run(m => m.AcceptAll(ConflictChoice.Current) > 0, None)),
            new("merge-conflict.accept.all-incoming", "Merge Conflict", "Accept All Incoming", null, () => Run(m => m.AcceptAll(ConflictChoice.Incoming) > 0, None)),
            new("merge-conflict.accept.all-both", "Merge Conflict", "Accept All Both", null, () => Run(m => m.AcceptAll(ConflictChoice.Both) > 0, None)),
            new("merge-conflict.next", "Merge Conflict", "Next Conflict", null, () => Run(m => m.Go(1), None)),
            new("merge-conflict.previous", "Merge Conflict", "Previous Conflict", null, () => Run(m => m.Go(-1), None)),
            new("merge-conflict.compare", "Merge Conflict", "Compare Current Conflict", null, () => Run(m => m.CompareAt(null), NotHere)),
        ];
    }

    /// <summary>A diff the Source Control panel asked for, opened as a side-by-side tab.</summary>
    private void OpenDiff(ScmDiffRequest request) => OpenDiff(request, null);

    private Wicked.App.Workbench.EditorTab OpenDiff(ScmDiffRequest request, Wicked.App.Workbench.EditorGroup? group)
    {
        request.Handled = true;
        var full = request.FullPath;
        // A comparison with a stash is named by the stash's place in the list, which the next stash changes: it is not brought back.
        var what = request.Kind switch { ScmDiffKind.WorkingVsIndex => "working", ScmDiffKind.IndexVsHead => "index", _ => "commit" };
        var comesBack = request.Kind != ScmDiffKind.Commit || request.Commit is { Length: >= 7 } commit && commit.All(Uri.IsHexDigit)
            ? new Wicked.Core.Settings.SessionTab(Wicked.Core.Settings.SessionTab.GitDiff, full)
            {
                Git = new Wicked.Core.Settings.SessionGitDiff(request.Repository.Root, request.Path, request.OriginalPath, what, request.Commit, request.Title),
            }
            : null;
        return Workbench.OpenView(request.Title, () => new DiffEditorView(request.Title, full, () => request.ReadOriginalAsync(), () => request.ReadModifiedAsync(),
            File.Exists(full) ? () => Workbench.OpenAsync(full) : null, Settings), group: group, comesBack: comesBack);
    }

    /// <summary>A Git comparison from the last session, read again from the repository as it is now.</summary>
    private async Task<Wicked.App.Workbench.EditorTab?> ReopenDiffAsync(Wicked.Core.Settings.SessionGitDiff diff, Wicked.App.Workbench.EditorGroup? group)
    {
        var environment = SourceControl.Environment;
        if (await Task.Run(() => GitRepository.OpenAsync(diff.Repository, environment)) is not { } repository) return null;
        var kind = diff.What switch { "working" => ScmDiffKind.WorkingVsIndex, "index" => ScmDiffKind.IndexVsHead, _ => ScmDiffKind.Commit };
        if (kind == ScmDiffKind.Commit && diff.Commit is null) return null;
        return OpenDiff(new ScmDiffRequest(repository, diff.File, diff.Original, kind, diff.Commit, diff.Title), group);
    }

    /// <summary>The gutter's change marks for a file in a repository: worked out on a worker as its text changes.</summary>
    private void TrackChanges(EditorTab tab)
    {
        if (tab.Path is not { } path || tab.ViewFactory is not null) return;
        var document = tab.Document;
        if (_trackers.TryGetValue(document, out var known))
        {
            _trackers[document] = (known.Tracker, known.Tabs + 1);
            return;
        }

        if (SourceControl.CreateTracker(path) is not { } tracker) return;
        _trackers[document] = (tracker, 1);
        long submitted = document.Version;
        tracker.MarksChanged += marks => _post(() =>
        {
            if (!_trackers.TryGetValue(document, out var entry) || entry.Tracker != tracker) return;
            var set = MarksOf(document.Text, marks, submitted, document.Version);
            foreach (var editor in Workbench.AllTabs.Where(t => ReferenceEquals(t.Document, document)).Select(t => t.Editor).OfType<Wicked.App.Editor.CodeEditor>())
            {
                editor.SetDecorations(GitLayer, set.Set, set.Version);
            }
        });
        tab.EditorCreated += editor =>
        {
            if (_trackers.TryGetValue(document, out var entry)) editor.SetDecorations(GitLayer, MarksOf(document.Text, entry.Tracker.Marks, submitted, document.Version).Set, document.Version);
        };
        document.Changed += change =>
        {
            if (!_trackers.TryGetValue(document, out var entry) || entry.Tracker != tracker) return;
            var text = change.After;
            submitted = change.Version;
            tracker.TextChanged(text.ToString);
        };
        _ = tracker.RefreshBaseAsync().ContinueWith(_ =>
        {
            var text = document.Text;
            tracker.TextChanged(text.ToString);
        }, TaskScheduler.Default);
    }

    /// <summary>Marks as gutter glyphs, for the text they were worked out on (the last one given to the tracker).</summary>
    private static (DecorationSet Set, long Version) MarksOf(Wicked.Editor.Text.Rope text, IEnumerable<LineChange> marks, long submitted, long current)
    {
        var glyphs = new List<GutterDecoration>();
        foreach (var m in marks)
        {
            var glyph = m.Kind switch
            {
                LineChangeKind.Added => GutterGlyph.Added,
                LineChangeKind.Modified => GutterGlyph.Modified,
                _ => GutterGlyph.Deleted,
            };
            // Lines removed after the last line: the wedge goes under it, at the line after when there is one.
            var line = m.Kind == LineChangeKind.DeletedBelow ? Math.Min(m.Line + 1, text.LineCount - 1) : m.Line;
            if (line < text.LineCount) glyphs.Add(new GutterDecoration(DecorationSet.LineKey(text, line), glyph));
        }

        return (DecorationSet.OfGutter(glyphs), Math.Min(submitted, current));
    }
}

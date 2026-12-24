using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Avalonia.Threading;
using Wicked.Core;
using Wicked.Core.Files;
using Wicked.App.Editor;
using Wicked.Editor.Features;
using Wicked.Editor.Model;
using Wicked.Editor.Syntax;
using Wicked.Editor.Text;

namespace Wicked.App.Workbench;

/// <summary>What the user chose when asked about unsaved changes.</summary>
public enum SaveChoice
{
    Save,
    DontSave,
    Cancel,
}

/// <summary>The dialogs the workbench needs; the window provides them.</summary>
public interface IWorkbenchDialogs
{
    Task<SaveChoice> AskSaveAsync(string message, string detail);

    Task<string?> PickFolderAsync();

    Task<IReadOnlyList<string>> PickFilesAsync();

    Task<string?> PickSaveFileAsync(string suggestedName);

    /// <summary>A yes-or-cancel question with the action named on its button ("Move to Trash").</summary>
    Task<bool> ConfirmAsync(string message, string detail, string confirm);

    /// <summary>A name typed by the user (a new file's, a rename's), or null when canceled.</summary>
    Task<string?> AskNameAsync(string prompt, string initial);

    /// <summary>
    /// A question with two named answers and Cancel: <see cref="SaveChoice.Save"/> for <paramref name="first"/> (the one
    /// offered by default), <see cref="SaveChoice.DontSave"/> for <paramref name="second"/>.
    /// </summary>
    Task<SaveChoice> AskChoiceAsync(string message, string detail, string first, string second) => AskSaveAsync(message, detail);
}

/// <summary>
/// The open folder, its files, and the editor groups with their tabs. Lives on the UI thread; every file read, write,
/// listing and scan is awaited from a worker, so nothing here waits on the disk.
/// </summary>
public sealed partial class Workbench : ObservableObject, IDisposable
{
    private readonly NoticeBoard _notices;
    private FileSystemWatcher? _watcher;
    private readonly HashSet<string> _changedPaths = [];
    private DispatcherTimer? _settle;
    private CancellationTokenSource? _indexing;

    public Workbench(NoticeBoard notices)
    {
        _notices = notices;
        Marks.Changed += OnMarksChanged;
        var first = new EditorGroup(this);
        Groups.Add(first);
        ActiveGroup = first;
        first.IsFocused = true;
    }

    public IWorkbenchDialogs? Dialogs { get; set; }

    /// <summary>Where the Trash is looked up (XDG_DATA_HOME); tests point it into their own folder.</summary>
    public Func<string, string?> TrashEnvironment { get; set; } = Environment.GetEnvironmentVariable;

    /// <summary>The user's snippets (the shell loads them).</summary>
    public SnippetLibrary? Snippets { get; set; }

    /// <summary>The settings in force; the shell sets them at start and whenever they change (<see cref="SettingsChanged"/>).</summary>
    public Wicked.Core.Settings.WickedSettings Settings
    {
        get => _settings;
        set
        {
            _settings = value;
            SettingsChanged?.Invoke();
        }
    }

    private Wicked.Core.Settings.WickedSettings _settings = new();

    /// <summary>The settings changed (the groups' breadcrumbs follow breadcrumbs.enabled).</summary>
    public event Action? SettingsChanged;

    public ObservableCollection<EditorGroup> Groups { get; } = [];

    [ObservableProperty]
    private EditorGroup _activeGroup;

    [ObservableProperty]
    private string? _root;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RootName))]
    private ExplorerNode? _explorerRoot;

    /// <summary>The open folder's name, in capitals, as the explorer heads its tree.</summary>
    public string RootName => ExplorerRoot?.Name.ToUpperInvariant() ?? "";

    /// <summary>The workspace's files for quick open, rebuilt on a worker after changes.</summary>
    public FileIndex? Index { get; private set; }

    public EditorTab? ActiveTab => ActiveGroup.Active;

    /// <summary>Folders opened before, newest first (the shell keeps them in the session); the welcome page lists them.</summary>
    public ObservableCollection<string> RecentFolders { get; } = [];

    /// <summary>Raised when a folder opens, so the shell can remember it.</summary>
    public event Action<string>? FolderOpened;

    /// <summary>The node the explorer should select (the active file, revealed); the explorer view follows it.</summary>
    [ObservableProperty]
    private ExplorerNode? _revealed;

    public IEnumerable<EditorTab> AllTabs => Groups.SelectMany(g => g.Tabs);

    /// <summary>Raised when the active tab, or the active tab's carets, change (the status bar listens).</summary>
    public event Action? ActiveEditorChanged;

    /// <summary>A tab was added to a group (a file opened, a split made); its document may already be open in another tab.</summary>
    public event Action<EditorTab>? TabOpened;

    /// <summary>A tab left its group (closed, or replaced as the preview).</summary>
    public event Action<EditorTab>? TabClosed;

    /// <summary>
    /// A tab was asked for and is to be looked at: a file opened with the keyboard, a view, a new file. Whatever covers the
    /// editors (the Settings sheet) gets out of its way. Not raised for a tab opened beside what the user is doing.
    /// </summary>
    public event Action? TabWanted;

    /// <summary>Runs before a file is written (format on save, code actions on save); the save waits for it.</summary>
    public Func<EditorTab, Task>? BeforeSave { get; set; }

    /// <summary>A tab's file was written.</summary>
    public event Action<EditorTab>? Saved;

    internal void TabAdded(EditorTab tab)
    {
        ShowMark(tab);
        TrackPlaces(tab);
        TabOpened?.Invoke(tab);
    }

    internal void TabRemoved(EditorTab tab)
    {
        // Closing the active file (or a preview replaced by the next) leaves a place: Back opens it again, as in VS Code.
        if (tab == _lastActive && !_navigating && tab.Path is not null && _carets.ContainsKey(tab))
        {
            History.Leaving(PlaceOf(tab));
            _lastActive = null;
        }

        _carets.Remove(tab);
        RememberClosed(tab);
        if (tab.Path is null) History.Forget(tab);
        TabClosed?.Invoke(tab);
    }

    internal void ActiveTabChanged()
    {
        var now = ActiveTab;
        if (!_navigating && _lastActive is { } left && left != now && _carets.ContainsKey(left)) History.Leaving(PlaceOf(left));
        _lastActive = now;
        OnPropertyChanged(nameof(ActiveTab));
        ActiveEditorChanged?.Invoke();
        if (ActiveTab?.Path is { } path && RevealsByItself(path)) _ = RevealAsync(path);
    }

    private (Dictionary<string, bool> Patterns, IgnoreRules Rules)? _revealExclude;

    /// <summary>
    /// Whether the Explorer follows a file that comes to the front (explorer.autoReveal): not when the setting is off, and
    /// not for a file in a folder explorer.autoRevealExclude names (node_modules), whose tree nobody asked to see unfolded.
    /// </summary>
    internal bool RevealsByItself(string path)
    {
        if (!Settings.ExplorerAutoReveal) return false;
        if (Root is not { } root || !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return true;
        var patterns = Settings.ExplorerAutoRevealExclude;
        if (_revealExclude is not { } known || !ReferenceEquals(known.Patterns, patterns))
        {
            // The patterns are read as a .gitignore reads its own: "**/node_modules" is that folder at any depth.
            var rules = new IgnoreRules();
            rules.AddGitignore("", patterns.Where(p => p.Value).Select(p => p.Key));
            _revealExclude = known = (patterns, rules);
        }

        // A file is left alone when it, or any folder on the way to it, matches.
        var parts = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar);
        for (var i = 1; i <= parts.Length; i++)
        {
            if (known.Rules.IsIgnored(string.Join('/', parts[..i]), isDirectory: i < parts.Length)) return false;
        }

        return true;
    }

    // ── Back and Forward, and the last edit ──────────────────────────────────────────────────────

    /// <summary>The places Back and Forward go to (Ctrl+Alt+- and Ctrl+Shift+-; Alt+Left and Alt+Right on Windows).</summary>
    public NavigationHistory History { get; } = new();

    /// <summary>Where the last edit in the active tab was made (Go to Last Edit Location).</summary>
    public NavigationPlace? LastEdit { get; private set; }

    private readonly Dictionary<EditorTab, (int Offset, int Line, long Version)> _carets = [];
    private EditorTab? _lastActive;
    private bool _navigating;

    private static NavigationPlace PlaceOf(EditorTab tab) => new(tab.Path, tab, tab.Document.Primary.Active);

    private void TrackPlaces(EditorTab tab)
    {
        var doc = tab.Document;
        _carets[tab] = (doc.Primary.Active, doc.Text.LineOf(doc.Primary.Active), doc.Version);
        doc.SelectionsChanged += () =>
        {
            if (!_carets.TryGetValue(tab, out var last)) return;
            var caret = doc.Primary.Active;
            var line = doc.Text.LineOf(Math.Min(caret, doc.Text.Length));
            // A jump of many lines over unchanged text (not typing) leaves a place behind.
            if (!_navigating && doc.Version == last.Version && Math.Abs(line - last.Line) >= NavigationHistory.JumpLines) History.Leaving(new NavigationPlace(tab.Path, tab, last.Offset));
            _carets[tab] = (caret, line, doc.Version);
        };
        doc.Changed += change =>
        {
            if (change.Changes.Length > 0 && ActiveTab == tab) LastEdit = new NavigationPlace(tab.Path, tab, change.Changes[^1].Offset + change.Changes[^1].Inserted.Length);
        };
    }

    /// <summary>Go Back: to the last place left; the present is kept for Go Forward.</summary>
    public Task GoBackAsync() => GoToAsync(History.Back(ActiveTab is { } here ? PlaceOf(here) : new NavigationPlace(null, null, 0)));

    public Task GoForwardAsync() => GoToAsync(History.Forward());

    public Task GoToLastEditAsync() => GoToAsync(LastEdit);

    private async Task GoToAsync(NavigationPlace? place)
    {
        if (place is null) return;
        _navigating = true;
        try
        {
            EditorTab? tab = null;
            if (place.Path is { } path) tab = await OpenAsync(path);
            else if (place.Tab is { } open && Groups.FirstOrDefault(g => g.Tabs.Contains(open)) is { } group)
            {
                Focus(group);
                group.Activate(open);
                tab = open;
            }

            if (tab is null) return;
            var offset = Math.Clamp(place.Offset, 0, tab.Document.Text.Length);
            tab.Document.SetSelections([Wicked.Editor.Model.Selection.Caret(offset)]);
            if (_carets.ContainsKey(tab)) _carets[tab] = (offset, tab.Document.Text.LineOf(offset), tab.Document.Version);
            tab.Editor?.Reveal(offset);
        }
        finally
        {
            _navigating = false;
        }
    }

    public void Focus(EditorGroup group)
    {
        foreach (var g in Groups) g.IsFocused = g == group;
        ActiveGroup = group;
        ActiveTabChanged();
    }

    // ── Folders ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>What the Explorer and the tabs show beside a file's name: its state in Git, its problems, whether it is ignored.</summary>
    public FileMarks Marks { get; } = new();

    /// <summary>The marks changed (on any thread): every name in the Explorer and every tab is looked up again, once for a burst.</summary>
    private void OnMarksChanged()
    {
        if (Interlocked.Exchange(ref _marksQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref _marksQueued, 0);
            ExplorerRoot?.RefreshMarks();
            foreach (var tab in AllTabs) ShowMark(tab);
        }, DispatcherPriority.Background);
    }

    private int _marksQueued;

    private void ShowMark(EditorTab tab)
    {
        if (tab.Path is not { } path || tab.ViewFactory is not null) return;
        var mark = Marks.Of(path, false);
        // A tab is no place for "ignored": the file is open because it matters now.
        (tab.Badge, tab.Tone) = (mark.Badge, mark.Tone == "ignored" ? "" : mark.Tone);
    }

    /// <summary>Asked before a folder opens; false leaves the window as it is.</summary>
    public Func<string, Task<bool>>? BeforeOpenFolder { get; set; }

    /// <summary>
    /// Awaited after <see cref="BeforeOpenFolder"/> said yes, whether or not the folder then opened (<see cref="Root"/> tells):
    /// the shell brings back what was open in it.
    /// </summary>
    public Func<string, Task>? AfterOpenFolder { get; set; }

    /// <summary>A file's tab was just made, before it is shown: the shell puts the caret where the file was left.</summary>
    public Action<EditorTab>? TabMade { get; set; }

    /// <summary>
    /// Opens a folder in this window, from anywhere (the launch, Open Folder, Open Recent, a new project). The same folder
    /// again changes nothing.
    /// </summary>
    public async Task OpenFolderAsync(string folder)
    {
        // One spelling per folder ("project/" and "project" are the same place): what is remembered for it is found by this path.
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (folder == Root) return;
        if (BeforeOpenFolder is { } before && !await before(folder)) return;
        try
        {
            if (!Directory.Exists(folder)) return;
            Root = folder;
            var node = new ExplorerNode(Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar)), folder, true, null) { Marks = Marks };
            ExplorerRoot = node;
            node.IsExpanded = true;
            Watch(folder);
            FolderOpened?.Invoke(folder);
        }
        finally
        {
            if (AfterOpenFolder is { } after) await after(folder);
        }

        await RebuildIndexAsync();
    }

    /// <summary>Opens each folder on the way to a file in the explorer and selects it (VS Code's explorer.autoReveal).</summary>
    public async Task RevealAsync(string path)
    {
        if (ExplorerRoot is not { } node || Root is not { } root || !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return;
        foreach (var part in Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar))
        {
            if (node.IsDirectory)
            {
                await node.EnsureLoadedAsync();
                node.IsExpanded = true;
            }

            var next = node.Children.FirstOrDefault(c => c.Name == part);
            if (next is null) return;
            node = next;
        }

        Revealed = node;
    }

    private async Task RebuildIndexAsync()
    {
        if (Root is not { } root) return;
        _indexing?.Cancel();
        var cts = _indexing = new CancellationTokenSource();
        try
        {
            Index = await Task.Run(() => FileIndex.Build(root, cts.Token), cts.Token);
            OnPropertyChanged(nameof(Index));
            Marks.SetIgnored(root, Index.Rules);
            Log.Info($"Indexed {Index.Files.Length} files under {root}");
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Watches the folder; changes are gathered for a quarter second, then acted on together.</summary>
    private void Watch(string folder)
    {
        _watcher?.Dispose();
        try
        {
            _watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            FileSystemEventHandler changed = (_, e) => Changed(e.FullPath, e.ChangeType);
            _watcher.Created += changed;
            _watcher.Deleted += changed;
            _watcher.Changed += changed;
            _watcher.Renamed += (_, e) =>
            {
                Changed(e.OldFullPath, WatcherChangeTypes.Deleted);
                Changed(e.FullPath, WatcherChangeTypes.Created);
            };
            _watcher.Error += (_, e) => Log.Warn($"Watching {folder} failed: {e.GetException().Message}");
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Warn($"Cannot watch {folder}: {ex.Message}");
            _notices.Post(new Notice("watch", "Wicked cannot watch this folder for changes; refresh by reopening it", NoticeKind.Warning));
        }
    }

    /// <summary>A file or folder under the open folder changed on disk (raised on the watcher's thread, git's own folder left out); Source Control listens.</summary>
    public event Action<string>? PathChanged;

    /// <summary>The same, with what happened to it: made, written or gone (a rename is the old name gone and the new one made). The language servers listen.</summary>
    public event Action<string, WatcherChangeTypes>? PathEvent;

    // On the watcher's thread: note the path, settle on the UI thread.
    private void Changed(string path, WatcherChangeTypes kind)
    {
        if (path.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.Ordinal)) return;
        PathChanged?.Invoke(path);
        PathEvent?.Invoke(path, kind);
        lock (_changedPaths) _changedPaths.Add(path);
        Dispatcher.UIThread.Post(() =>
        {
            _settle ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => _ = SettleAsync());
            _settle.Stop();
            _settle.Start();
        });
    }

    private async Task SettleAsync()
    {
        _settle?.Stop();
        string[] paths;
        lock (_changedPaths)
        {
            paths = [.. _changedPaths];
            _changedPaths.Clear();
        }

        if (ExplorerRoot is { } root)
        {
            foreach (var folder in paths.Select(p => Path.GetDirectoryName(p)!).Distinct())
            {
                if (root.Find(folder) is { } node) await node.RefreshAsync();
            }
        }

        foreach (var tab in AllTabs.Where(t => t.Path is not null && paths.Contains(t.Path)).ToList()) await ReloadIfChangedAsync(tab);
        await RebuildIndexAsync();
    }

    /// <summary>A file changed on disk: an unedited tab follows it; an edited one keeps the user's text and says so.</summary>
    internal async Task ReloadIfChangedAsync(EditorTab tab)
    {
        var path = tab.Path!;
        if (!File.Exists(path)) return;
        var stamp = await Task.Run(() => File.GetLastWriteTimeUtc(path));
        if (stamp == tab.LastWriteUtc) return;
        if (tab.IsDirty)
        {
            if (await ChangedOnDiskAsync(tab)) TellChangedOnDisk(tab);
            return;
        }

        var loaded = await TextFile.ReadAsync(path, true, CancellationToken.None);
        if (loaded.Kind != FileKind.Text) return;
        var (rope, lineBreak) = await Task.Run(() => TextLoading.Normalize(loaded.Text));
        if (tab.IsDirty) return; // typed in while the file was read
        tab.Document.LineBreak = lineBreak;
        tab.Document.ReplaceAll(rope);
        tab.Document.MarkSaved();
        OnDisk(tab, loaded.LastWriteUtc, tab.Document.Text);
    }

    /// <summary>Notes what a file holds on disk now, for every tab that shows its text (a file open in two groups has one text).</summary>
    private void OnDisk(EditorTab tab, DateTime stamp, Rope text)
    {
        tab.OnDisk(stamp, text);
        foreach (var twin in AllTabs.Where(t => t != tab && ReferenceEquals(t.Document, tab.Document))) twin.OnDisk(stamp, text);
    }

    /// <summary>The notice key of a file whose unsaved text and text on disk have both changed.</summary>
    public static string ChangedOnDiskKey(string path) => $"conflict:{path}";

    /// <summary>The route that shows a file's text on disk beside the tab's.</summary>
    public const string CompareRoute = "compare/";

    private void TellChangedOnDisk(EditorTab tab) => _notices.Post(new Notice(ChangedOnDiskKey(tab.Path!), $"{tab.Title} has changed on disk since you started editing it", NoticeKind.Warning,
        CompareRoute + tab.Path, Detail: "Saving will ask before it replaces what is on disk. Click to compare the two versions."));

    /// <summary>
    /// Whether the file now holds text this tab has neither read nor written: another program wrote it, a branch was checked
    /// out, or unsaved text came back over a file that has moved on. A new time alone is no change (a file that was only
    /// touched holds what the tab last saw), so the text decides; the tab then takes the new time.
    /// </summary>
    internal static async Task<bool> ChangedOnDiskAsync(EditorTab tab)
    {
        if (tab.Path is not { } path) return false;
        var known = tab.LastWriteUtc;
        var saved = tab.SavedText;
        var current = tab.Document.Text;
        try
        {
            var (changed, stamp, onDisk) = await Task.Run(async () =>
            {
                if (!File.Exists(path)) return (false, default(DateTime), (Rope?)null);
                var now = File.GetLastWriteTimeUtc(path);
                if (now == known) return (false, now, null);
                var loaded = await TextFile.ReadAsync(path, true, CancellationToken.None);
                if (loaded.Kind != FileKind.Text) return (true, now, null);
                var disk = TextLoading.Normalize(loaded.Text).Text;
                if (saved is not null && saved.SameText(disk)) return (false, loaded.LastWriteUtc, saved);
                return current.SameText(disk) ? (false, loaded.LastWriteUtc, disk) : (true, now, null);
            });
            if (!changed && onDisk is not null && tab.LastWriteUtc == known) tab.OnDisk(stamp, onDisk);
            return changed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // unreadable: the write that follows says why
        }
    }

    // ── Opening ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Opens a file for work done beside the user's own (the assistant changing it). The keyboard stays where it is. While the
    /// user is typing in an editor the tab is added behind that editor, so no key meant for one file lands in another;
    /// otherwise it comes to the front, to be watched.
    /// </summary>
    public Task<EditorTab?> OpenBesideAsync(string path) =>
        OpenAsync(path, focus: false, front: !AllTabs.Any(t => t.Editor is { IsKeyboardFocusWithin: true }));

    /// <summary>
    /// Opens a file in the active group (or brings its tab forward); <paramref name="preview"/> for a single click in the
    /// explorer. Without <paramref name="front"/> the tab is there but the one in front stays in front.
    /// </summary>
    public async Task<EditorTab?> OpenAsync(string path, bool preview = false, EditorGroup? group = null, bool focus = true, bool front = true)
    {
        group ??= ActiveGroup;
        path = Path.GetFullPath(path);
        if (focus) TabWanted?.Invoke();
        if (group.Tabs.FirstOrDefault(t => t.Path == path) is { } open)
        {
            if (!preview) open.IsPreview = false;
            if (!front && group.Active is not null) return open;
            open.FocusOnShow = focus;
            group.Activate(open);
            if (focus) group.Reshow(); // already in front (a double click after a click's preview): the keyboard still goes to it
            return open;
        }

        // An image opens in its preview, as in VS Code.
        if (Wicked.App.Previews.ImagePreviewView.Extensions.Contains(Path.GetExtension(path)))
        {
            var imagePath = path;
            return OpenView(Path.GetFileName(path), () => new Wicked.App.Previews.ImagePreviewView(imagePath), viewPath: path, group: group,
                comesBack: new Wicked.Core.Settings.SessionTab(Wicked.Core.Settings.SessionTab.File, path));
        }

        // A file that is open in another group is shown here on the same text: one file never has two texts in one window.
        if (AllTabs.FirstOrDefault(t => t.Path == path && t.ViewFactory is null) is { } elsewhere)
        {
            var twin = new EditorTab(path, elsewhere.Document, elsewhere.Language, elsewhere.Encoding, elsewhere.LastWriteUtc)
            {
                IsPreview = preview && Settings.EnablePreview, EditorConfig = elsewhere.EditorConfig, Indentation = elsewhere.Indentation,
                IndentationRead = elsewhere.IndentationRead, FocusOnShow = focus, SavedText = elsewhere.SavedText,
            };
            Track(twin);
            group.Add(twin, front);
            return twin;
        }

        LoadedText loaded;
        try
        {
            if (Wicked.Core.Remote.RemoteFolders.For(path) is { } remote) await Task.Run(() => remote.FetchAsync(path));
            loaded = await TextFile.ReadAsync(path, false, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _notices.Post(new Notice($"open:{path}", $"{Path.GetFileName(path)} could not be opened: {ex.Message}", NoticeKind.Error));
            return null;
        }

        if (loaded.Kind == FileKind.Binary)
        {
            _notices.Post(new Notice($"open:{path}", $"{Path.GetFileName(path)} is a binary file and is not opened as text", NoticeKind.Info));
            return null;
        }

        if (loaded.Kind == FileKind.TooLarge)
        {
            var choice = Dialogs is null ? SaveChoice.Cancel : await Dialogs.AskSaveAsync(
                $"{Path.GetFileName(path)} is {loaded.Length / (1024 * 1024)} MB", "Large files take more memory. Open it anyway?");
            if (choice != SaveChoice.Save) return null;
            loaded = await TextFile.ReadAsync(path, true, CancellationToken.None);
        }

        var (document, language, config, indentation) = await Task.Run(() =>
        {
            var (rope, lineBreak) = TextLoading.Normalize(loaded.Text);
            var config = EditorConfigResolver.Disk.Resolve(path);
            // .editorconfig's end_of_line is how the file is written from now on (on its next save), as its plugins do.
            return (new Document(rope, config.LineBreak ?? lineBreak), Languages.ForFile(path), config, IndentationGuess.Guess(rope));
        });

        var encoding = config.Charset switch
        {
            "utf-8" => new FileEncoding("utf-8", false),
            "utf-8-bom" => new FileEncoding("utf-8", true),
            "latin1" => new FileEncoding("latin1", false),
            "utf-16le" => new FileEncoding("utf-16le", true),
            "utf-16be" => new FileEncoding("utf-16be", true),
            _ => loaded.Encoding,
        };
        var tab = new EditorTab(path, document, language, encoding, loaded.LastWriteUtc)
        {
            IsPreview = preview && Settings.EnablePreview, EditorConfig = config, Indentation = indentation, IndentationRead = true, FocusOnShow = focus,
            SavedText = document.Text,
        };
        Track(tab);
        TabMade?.Invoke(tab);
        group.Add(tab, front);
        return tab;
    }

    /// <summary>
    /// A tab showing a view of its own (a diff), or the open one with the same title brought forward.
    /// <paramref name="comesBack"/> says how the next start brings it back, for the views that can come back.
    /// </summary>
    public EditorTab OpenView(string label, Func<Avalonia.Controls.Control> make, string? viewPath = null, EditorGroup? group = null, Wicked.Core.Settings.SessionTab? comesBack = null)
    {
        group ??= ActiveGroup;
        TabWanted?.Invoke();
        if (group.Tabs.FirstOrDefault(t => t.ViewFactory is not null && t.Label == label && t.ViewPath == viewPath) is { } open)
        {
            group.Activate(open);
            return open;
        }

        var tab = new EditorTab(null, new Document(Rope.Empty), null, FileEncoding.Utf8, default) { Label = label, ViewFactory = make, ViewPath = viewPath, ComesBack = comesBack };
        group.Add(tab);
        if (group != ActiveGroup) Focus(group);
        return tab;
    }

    public EditorTab NewFile()
    {
        TabWanted?.Invoke();
        var tab = new EditorTab(null, new Document(Rope.Empty), null, FileEncoding.Utf8, default);
        ActiveGroup.Add(tab);
        return tab;
    }

    // ── Auto save (files.autoSave, VS Code's four modes) ──────────────────────────────────────────

    private readonly Dictionary<EditorTab, DispatcherTimer> _autoSave = [];

    private WickedSettingsView SaveOptions => new(Settings.TrimTrailingWhitespace, Settings.InsertFinalNewline);

    /// <summary>After a delay: every edit restarts the tab's timer; when it fires the tab is saved (untitled tabs never are).</summary>
    private void Track(EditorTab tab) => tab.Document.Changed += change =>
    {
        if (Settings.AutoSave != "afterDelay" || tab.Path is null) return;
        if (!_autoSave.TryGetValue(tab, out var timer))
        {
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(100, Settings.AutoSaveDelay)) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (tab.IsDirty && AllTabs.Contains(tab)) _ = SaveAsync(tab, SaveOptions, auto: true);
            };
            _autoSave[tab] = timer;
        }

        timer.Interval = TimeSpan.FromMilliseconds(Math.Max(100, Settings.AutoSaveDelay));
        timer.Stop();
        timer.Start();
    };

    /// <summary>The editor lost the keyboard: saved when the setting says so.</summary>
    public void EditorLostFocus(EditorTab tab)
    {
        if (Settings.AutoSave == "onFocusChange" && tab.IsDirty && tab.Path is not null) _ = SaveAsync(tab, SaveOptions, auto: true);
    }

    /// <summary>The window lost focus: every edited file saved when the setting says so.</summary>
    public void WindowDeactivated()
    {
        if (Settings.AutoSave != "onWindowChange") return;
        foreach (var tab in AllTabs.Where(t => t.IsDirty && t.Path is not null).ToList()) _ = SaveAsync(tab, SaveOptions, auto: true);
    }

    public bool OpenRoute(string route)
    {
        if (!route.StartsWith("tab/", StringComparison.Ordinal)) return false;
        var path = route[4..];
        foreach (var group in Groups)
        {
            if (group.Tabs.FirstOrDefault(t => t.Path == path) is { } tab)
            {
                group.Activate(tab);
                return true;
            }
        }

        return false;
    }

    // ── Saving and closing ───────────────────────────────────────────────────────────────────────

    /// <summary>Shows a tab's text beside the file's text on disk (Compare Active File with Saved); the shell provides it.</summary>
    public Action<EditorTab>? CompareWithSaved { get; set; }

    /// <summary>
    /// Saves a tab; one never saved asks for a name. Returns false when nothing was saved. A file that has changed on disk
    /// since the tab read it is not written over unasked (<paramref name="overwrite"/>: the user already chose to).
    /// </summary>
    public async Task<bool> SaveAsync(EditorTab tab, WickedSettingsView? settings = null, bool auto = false, bool overwrite = false)
    {
        if (tab.ViewFactory is not null) return false; // a diff or another view: nothing of its own to save
        if (tab.Path is null) return await SaveAsAsync(tab, settings);
        if (!overwrite && await ChangedOnDiskAsync(tab))
        {
            if (tab.IsDirty)
            {
                // An automatic save never decides between two versions; a save made by hand offers the choice.
                if (auto || Dialogs is null)
                {
                    TellChangedOnDisk(tab);
                    return false;
                }

                var choice = await Dialogs.AskChoiceAsync($"{tab.Title} has changed on disk since you started editing it.",
                    "Saving will replace what's on disk with your version. If you aren't sure which one to keep, compare them first.", "Compare", "Overwrite");
                if (choice == SaveChoice.Save) CompareWithSaved?.Invoke(tab);
                if (choice != SaveChoice.DontSave) return false;
            }
            else
            {
                await ReloadIfChangedAsync(tab); // nothing of the user's to lose: the tab follows the file first
            }
        }

        // The project's .editorconfig has the last word on tidying a file it governs.
        settings = new WickedSettingsView(
            tab.EditorConfig.TrimTrailingWhitespace ?? settings?.TrimTrailingWhitespace ?? false,
            tab.EditorConfig.InsertFinalNewline ?? settings?.InsertFinalNewline ?? false);
        if (BeforeSave is { } beforeSave && !auto) await beforeSave(tab);
        var doc = tab.Document;
        if (settings?.TrimTrailingWhitespace == true) Edits.TrimTrailingWhitespace(doc, keepAtCarets: auto);
        if (settings?.InsertFinalNewline == true && doc.Text.Length > 0 && doc.Text[doc.Text.Length - 1] != '\n')
        {
            var keep = doc.Selections;
            doc.Apply([new TextChange(doc.Text.Length, 0, "\n")], keep);
        }

        // The text is captured now; edits made while it is written count as unsaved.
        var snapshot = new Document(doc.Text, doc.LineBreak);
        var path = tab.Path;
        var text = await Task.Run(() => Edits.ForSaving(snapshot));
        try
        {
            OnDisk(tab, await TextFile.WriteAsync(path, text, tab.Encoding, CancellationToken.None), snapshot.Text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _notices.Post(new Notice($"save:{path}", $"{tab.Title} could not be saved: {ex.Message}", NoticeKind.Error, $"tab/{path}"));
            return false;
        }

        if (ReferenceEquals(doc.Text, snapshot.Text)) doc.MarkSaved();
        if (Path.GetFileName(path) == ".editorconfig") EditorConfigResolver.Disk.Invalidate(Path.GetDirectoryName(path));
        _notices.Clear(ChangedOnDiskKey(path));
        _notices.Post(new Notice($"saved:{path}", $"Saved {tab.Title}", NoticeKind.Success));
        Saved?.Invoke(tab);
        return true;
    }

    public async Task<bool> SaveAsAsync(EditorTab tab, WickedSettingsView? settings = null)
    {
        if (Dialogs is null) return false;
        var path = await Dialogs.PickSaveFileAsync(tab.Title);
        if (path is null) return false;
        tab.Renamed(path);
        return await SaveAsync(tab, settings, overwrite: true); // the save dialog has asked about a file that is there already
    }

    /// <summary>Closes a tab, asking about unsaved changes. Returns false when the user canceled.</summary>
    public async Task<bool> CloseAsync(EditorTab tab, EditorGroup group)
    {
        if (tab.IsDirty)
        {
            var choice = Dialogs is null ? SaveChoice.Cancel : await Dialogs.AskSaveAsync($"Do you want to save the changes to {tab.Title}?", "Your changes will be lost if you don't save them.");
            if (choice == SaveChoice.Cancel) return false;
            if (choice == SaveChoice.Save && !await SaveAsync(tab)) return false;
        }

        group.Remove(tab);
        if (group.Tabs.Count == 0 && Groups.Count > 1) RemoveGroup(group);

        ActiveTabChanged();
        return true;
    }

    /// <summary>Before the window closes: one question for every unsaved tab. False when the user canceled.</summary>
    public async Task<bool> ConfirmCloseAllAsync()
    {
        var dirty = AllTabs.Where(t => t.IsDirty).ToList();
        if (dirty.Count == 0) return true;
        if (Dialogs is null) return false;
        var names = string.Join(", ", dirty.Take(5).Select(t => t.Title)) + (dirty.Count > 5 ? $" and {dirty.Count - 5} more" : "");
        var choice = await Dialogs.AskSaveAsync($"Do you want to save the changes to {dirty.Count} file{(dirty.Count == 1 ? "" : "s")}?", names);
        if (choice == SaveChoice.Cancel) return false;
        if (choice == SaveChoice.Save)
        {
            foreach (var tab in dirty)
            {
                if (!await SaveAsync(tab)) return false;
            }
        }

        return true;
    }

    // ── Files in the explorer ────────────────────────────────────────────────────────────────────

    /// <summary>A name the file system will take: not empty, no separators, not "." or "..".</summary>
    public static string? CheckName(string name)
    {
        name = name.Trim();
        if (name.Length == 0) return "A name is needed";
        if (name is "." or "..") return "That name is reserved";
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\')) return "A name cannot contain / or other reserved characters";
        return null;
    }

    /// <summary>New File in a folder: asks a name, makes the file on a worker, opens it.</summary>
    public async Task NewFileAsync(string folder)
    {
        if (Dialogs is null || await Dialogs.AskNameAsync("Name of the new file", "") is not { } name) return;
        if (CheckName(name) is { } problem) { _notices.Post(new Notice("files", problem, NoticeKind.Warning)); return; }
        var path = Path.Combine(folder, name.Trim());
        try
        {
            await Task.Run(() =>
            {
                if (File.Exists(path) || Directory.Exists(path)) throw new IOException($"{name} already exists");
                File.WriteAllBytes(path, []);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _notices.Post(new Notice("files", ex.Message, NoticeKind.Error));
            return;
        }

        await OpenAsync(path);
    }

    public async Task NewFolderAsync(string folder)
    {
        if (Dialogs is null || await Dialogs.AskNameAsync("Name of the new folder", "") is not { } name) return;
        if (CheckName(name) is { } problem) { _notices.Post(new Notice("files", problem, NoticeKind.Warning)); return; }
        var path = Path.Combine(folder, name.Trim());
        try
        {
            await Task.Run(() =>
            {
                if (File.Exists(path) || Directory.Exists(path)) throw new IOException($"{name} already exists");
                Directory.CreateDirectory(path);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _notices.Post(new Notice("files", ex.Message, NoticeKind.Error));
        }
    }

    /// <summary>Open to the Side: the file in the group to the right, made when there is none.</summary>
    public async Task OpenToSideAsync(string path) => await OpenAsync(path, preview: false, group: SideGroup());

    /// <summary>Split Editor (Ctrl+\): a group to the right showing the same file.</summary>
    public void SplitRight() => Split(SplitDirection.Right);

    /// <summary>Shows a file or folder in the desktop's file manager, without waiting for it.</summary>
    public static void Reveal(string path) => _ = Task.Run(() =>
    {
        try
        {
            var folder = Directory.Exists(path) ? path : Path.GetDirectoryName(path)!;
            var start = OperatingSystem.IsWindows() ? new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                : OperatingSystem.IsMacOS() ? new System.Diagnostics.ProcessStartInfo("open", ["-R", path])
                : new System.Diagnostics.ProcessStartInfo("xdg-open", [folder]);
            start.UseShellExecute = false;
            using var process = System.Diagnostics.Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Warn($"Could not show {path} in the file manager: {ex.Message}");
        }
    });

    /// <summary>F2: renames on a worker; open tabs of the file (or of files inside a renamed folder) follow it.</summary>
    public async Task RenameAsync(string path)
    {
        var name = Path.GetFileName(path);
        if (Dialogs is null || await Dialogs.AskNameAsync($"Rename {name}", name) is not { } newName || newName.Trim() == name) return;
        if (CheckName(newName) is { } problem) { _notices.Post(new Notice("files", problem, NoticeKind.Warning)); return; }
        var target = Path.Combine(Path.GetDirectoryName(path)!, newName.Trim());
        try
        {
            await Task.Run(() =>
            {
                if (File.Exists(target) || Directory.Exists(target)) throw new IOException($"{newName} already exists");
                if (Directory.Exists(path)) Directory.Move(path, target);
                else File.Move(path, target);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _notices.Post(new Notice("files", ex.Message, NoticeKind.Error));
            return;
        }

        foreach (var tab in AllTabs.Where(t => t.Path is not null).ToList())
        {
            if (tab.Path == path) tab.Renamed(target);
            else if (tab.Path!.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.Ordinal)) tab.Renamed(target + tab.Path[path.Length..]);
        }
    }

    /// <summary>Delete: asks, then moves the file or folder to the Trash on a worker (restorable, as in every file manager).</summary>
    public async Task TrashAsync(string path)
    {
        var name = Path.GetFileName(path);
        if (Dialogs is null || !await Dialogs.ConfirmAsync($"Move “{name}” to the Trash?", "You can restore it from the Trash.", "Move to Trash")) return;
        try
        {
            var env = TrashEnvironment;
            await Task.Run(() => Trash.MoveToTrashAsync(path, env));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _notices.Post(new Notice("files", $"{name} could not be moved to the Trash: {ex.Message}", NoticeKind.Error));
        }
    }

    // ── Groups ───────────────────────────────────────────────────────────────────────────────────


    public void FocusGroup(int index)
    {
        if (index < Groups.Count) Focus(Groups[index]);
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _indexing?.Cancel();
    }
}

/// <summary>The save-time settings the workbench reads (kept narrow so tests need no full settings object).</summary>
public sealed record WickedSettingsView(bool TrimTrailingWhitespace, bool InsertFinalNewline);

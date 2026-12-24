using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wicked.App.Chat;
using Wicked.App.Editor;
using Wicked.App.Language;
using Wicked.App.Shell;
using Wicked.Core;
using Wicked.Core.Models;
using Wicked.Core.Settings;
using Wicked.Editor.Model;
using Wicked.App.Workbench;
using Bench = Wicked.App.Workbench.Workbench;

namespace Wicked.App.ViewModels;

/// <summary>The side panels the rail opens.</summary>
public enum SidePanel
{
    Explorer,
    Search,
    SourceControl,
    Models,
    Outline,
    Testing,
    Debug,
    Extensions,

    /// <summary>A panel an extension added.</summary>
    Custom,
}

/// <summary>
/// The window's frame: which side panel is open, whether the assistant is showing, the footer's notice and the daemon's
/// state. Work that waits on anything (the daemon, the disk) runs on the thread pool and posts its result here.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Action<Action> _post;
    private readonly TimeSpan _daemonPoll;

    public ShellViewModel(WickedPaths paths, NoticeBoard? notices = null, Action<Action>? post = null, TimeSpan? daemonPoll = null)
    {
        Paths = paths;
        Notices = notices ?? new NoticeBoard();
        _post = post ?? (a => Dispatcher.UIThread.Post(a));
        _daemonPoll = daemonPoll ?? TimeSpan.FromSeconds(5);
        Notices.Changed += () => _post(RefreshNotice);
        Workbench = new Bench(Notices);
        HotExit = new Wicked.App.Workbench.HotExit(Workbench, Path.Combine(paths.State, "backups"), () => Settings.HotExit != "off");
        HotExit.CameBackOverNewerFile += tab => Notices.Post(new Notice(Bench.ChangedOnDiskKey(tab.Path!),
            $"{tab.Title} came back with unsaved changes, but the file on disk has changed since you made them", NoticeKind.Warning, Bench.CompareRoute + tab.Path,
            Detail: "Your unsaved text was written on an older version of this file. Saving will ask before it replaces what is on disk. Click to compare the two versions."));
        SourceControl = new Git.SourceControlViewModel(this, paths, Notices, _post);
        Workbench.ActiveEditorChanged += OnActiveEditorChanged;
        Workbench.TabWanted += UncoverEditors;
        Workbench.FolderOpened += folder => _ = RememberFolderAsync(folder);
        Workbench.AfterOpenFolder = RestoreFolderAsync;
        Workbench.CompareWithSaved = tab => CompareWithSaved(tab);
        WireSession();
        WireRemote();
        Workbench.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(Workbench.Root)) return;
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(WorkspaceName));
            OnPropertyChanged(nameof(CommandCenterText));
        };
        Output = new OutputLog();
        Language = new LanguageFeatures(Workbench, paths, Output, Notices)
        {
            IsDeclined = id => _session.DeclinedServers.Contains(id),
            Decline = id =>
            {
                if (_session.DeclinedServers.Contains(id)) return;
                _session = _session with { DeclinedServers = [.. _session.DeclinedServers, id] };
                _ = SaveSessionAsync();
            },
        };
        Search = new Wicked.App.Search.SearchViewModel(this);
        Outline = new OutlineViewModel(Language, Workbench);
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(IsOutline)) return;
            Outline.Active = IsOutline;
            if (IsOutline) _ = Outline.RefreshAsync();
        };
        Language.Problems.Opened += p => _ = OpenAtAsync(p.Path, p.Line, p.Column);
        Language.Problems.CountsChanged += () =>
        {
            if (BottomPanel[PanelIds.Problems] is { } tab) tab.Badge = Language.Problems.Total;
            OnPropertyChanged(nameof(ProblemsText));
            OnPropertyChanged(nameof(ProblemsTip));
        };
        BottomPanel.Add(PanelIds.Problems, "Problems", () => new Views.ProblemsView { DataContext = Language.Problems });
        BottomPanel.Add(PanelIds.Output, "Output", () => new Views.OutputView(Output, () => Settings, link => _ = FollowOutputLinkAsync(link)));
        BottomPanel.IsVisible = false;
        WireLanguage();
        WireSourceControl();
        WireAssistant();
        WireTerminal();
        WireTasks();
        Debugger = new Wicked.App.Debug.DebugController(this, paths, Notices, _post);
        // preLaunchTask: the task runs (or is found running) and the launch waits until it is ready, as in VS Code.
        Debugger.RunTask = async (label, ct) => await Tasks.RunTaskByLabelAsync(label, ct)
            ? null
            : $"The preLaunchTask \"{label}\" is not in tasks.json or did not finish successfully (its output is in the Output panel).";
        Debugger.RunInTerminal = RunDebuggedProgramAsync;
        Run = new Wicked.App.Debug.RunControl(this, Debugger, _post);
        WireExtensions();
        Commands = _builtInCommands = BuildCommands();
        QuickInput = new QuickInputViewModel(this);
        Models = new ModelsViewModel(paths, Notices);
        Assistant = AssistantServices.Resolve(paths, Models.Services);
        OutsideAgents = new Wicked.App.Assistant.OutsideAgents(this);
        Chat = new ChatViewModel(Assistant, new ShellChatHost(this));
        Models.AttachRuntime(Chat.Runtime);
        Models.UseInChatRequested += id =>
        {
            if (Chat.UseModel(id)) AssistantVisible = true;
        };
        Chat.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ChatViewModel.SelectedModel)) Models.ChatModelId = Chat.SelectedModel?.Id;
        };
        Models.ChatModelId = Chat.SelectedModel?.Id;
        Models.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ModelsViewModel.CurrentInstall)) Chat.Installing = Models.CurrentInstall;
        };
        ProjectIndex = new Wicked.App.Assistant.ProjectIndexing(Workbench, Assistant, paths, () => Settings, _post);
        Snippets = new SnippetLibrary(Path.Combine(paths.Config, "snippets"));
        Workbench.Snippets = Snippets;
        Models.RouteRequested += route => Navigate(route);
        SettingsSheet = new SettingsViewModel(this);
        Notifications = new NotificationsViewModel(this);
        WhatsNew = new WhatsNewViewModel(this);
        ApiLog = new ApiLogViewModel(paths);
        // The server's request log follows the daemon only while its tab is in view.
        BottomPanel.Add(PanelIds.ApiLog, "Server Log", () => new Views.ApiLogView { DataContext = ApiLog });
        BottomPanel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not (nameof(Shell.BottomPanel.Active) or nameof(Shell.BottomPanel.IsVisible))) return;
            if (BottomPanel.IsVisible && BottomPanel.Active?.Id == PanelIds.ApiLog) ApiLog.Start();
            else ApiLog.Stop();
        };
        Models.WhatsNewRequested += WhatsNew.Open;
        Keys = new KeyDispatcher(Commands);
        WriteSchemas();
        _ = Task.Run(() => WatchDaemonAsync(_stop.Token));
    }

    public Bench Workbench { get; }

    /// <summary>files.hotExit: unsaved files kept across closing the window (and a crash).</summary>
    public Wicked.App.Workbench.HotExit HotExit { get; }

    public IReadOnlyList<WorkbenchCommand> Commands { get; private set; }

    public QuickInputViewModel QuickInput { get; }

    /// <summary>The Outline panel: the active file's symbols.</summary>
    public OutlineViewModel Outline { get; }

    /// <summary>The Search panel.</summary>
    public Wicked.App.Search.SearchViewModel Search { get; }

    /// <summary>Asks the window to put the keyboard in the Search panel's query box.</summary>
    public event Action? SearchFocusRequested;

    /// <summary>The Output panel's channels (language servers, git, tasks, …).</summary>
    public OutputLog Output { get; }

    /// <summary>The language servers: problems, completion, hover, go to, rename, format.</summary>
    public LanguageFeatures Language { get; }

    /// <summary>The status bar's problem counts ("⊗ 2  ⚠ 5"), a click opens Problems.</summary>
    public string ProblemsText => $"{Language.Problems.Errors}  ·  {Language.Problems.Warnings}";

    public string ProblemsTip => $"{Language.Problems.Errors} errors, {Language.Problems.Warnings} warnings, {Language.Problems.Infos} infos — show Problems";

    [RelayCommand]
    private void ShowProblems() => BottomPanel.Toggle(PanelIds.Problems);

    /// <summary>Opens a file with the caret at a line and column (0-based), from Problems, a reference or a definition.</summary>
    public async Task OpenAtAsync(string path, int line, int column, int? endLine = null, int? endColumn = null)
    {
        var tab = await Workbench.OpenAsync(path);
        if (tab is null) return;
        var rope = tab.Document.Text;
        var start = LspText.OffsetOf(rope, new Wicked.Core.Lsp.Position(line, column));
        var end = endLine is int el ? LspText.OffsetOf(rope, new Wicked.Core.Lsp.Position(el, endColumn ?? 0)) : start;
        tab.Document.SetSelections([new Selection(start, end)]);
        if (tab.Editor is { } editor) editor.Select(start, end);
        else _post(() => tab.Editor?.Select(start, end));
    }

    /// <summary>
    /// A link in the Output panel was followed. An address opens in the browser. A file opens at the line and column its
    /// message names: a path is read from the open folder, where builds run, and a path written from somewhere below it
    /// (a task with a folder of its own) is matched to the one file of the project that ends the same way.
    /// </summary>
    internal async Task FollowOutputLinkAsync(Wicked.Core.Terminal.TerminalLink link)
    {
        if (link.Kind == Wicked.Core.Terminal.LinkKind.Url && !link.Target.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            _ = Task.Run(() => Wicked.App.Models.Opener.Open(link.Target));
            return;
        }

        var written = link.Kind == Wicked.Core.Terminal.LinkKind.Url && Uri.TryCreate(link.Target, UriKind.Absolute, out var uri) ? Uri.UnescapeDataString(uri.AbsolutePath) : link.Target;
        var (root, index) = (Workbench.Root, Workbench.Index);
        var path = await Task.Run(() =>
        {
            if (Wicked.App.Terminal.TerminalPanelViewModel.ResolvePath(written, root) is { } direct) return direct;
            if (root is null || index is null || Path.IsPathRooted(written)) return null;
            // The index names every file with forward slashes, whatever the system: the written path is read the same way.
            var tail = written.Replace('\\', '/').TrimStart('.', '/'); // not a path
            var same = index.Files.Where(f => f == tail || f.EndsWith("/" + tail, StringComparison.Ordinal)).Take(2).ToList(); // not a path
            return same.Count == 1 ? Path.GetFullPath(Path.Combine(root, same[0])) : null;
        });
        if (path is null)
        {
            Notices.Post(new Notice("output-link", $"{written} was not found in this folder", NoticeKind.Info));
            return;
        }

        await OpenAtAsync(path, Math.Max(0, (link.Line ?? 1) - 1), Math.Max(0, (link.Column ?? 1) - 1));
    }

    /// <summary>The panel under the editors: Problems, Output, Terminal and the rest.</summary>
    public BottomPanel BottomPanel { get; } = new();

    public ModelsViewModel Models { get; }

    // ── Source Control ──────────────────────────────────────────────────────────────────────────

    /// <summary>The Source Control panel: repositories, changes, commit box, graph, stashes.</summary>
    public Git.SourceControlViewModel SourceControl { get; }

    /// <summary>Shows a list of choices in the palette (the branch picker); typing filters it, Enter chooses.</summary>
    public void ShowList(string placeholder, IReadOnlyList<QuickItem> items, int selected)
    {
        QuickInput.OpenList(placeholder, items, selected, null);
        PaletteRequested?.Invoke("");
    }

    /// <summary>The open folder's index, for the agent's search by meaning.</summary>
    public Wicked.App.Assistant.ProjectIndexing ProjectIndex { get; }

    /// <summary>The user's own coding agents, run in the chat.</summary>
    public Wicked.App.Assistant.OutsideAgents OutsideAgents { get; }

    /// <summary>The Assistant panel.</summary>
    public ChatViewModel Chat { get; }

    /// <summary>Puts text on the clipboard; the window sets it (the clipboard belongs to a window).</summary>
    public Func<string, Task>? Clipboard { get; set; }

    /// <summary>Whether the model half may reach the network at start (off under <c>WICKED_OFFLINE</c>; a test world on loopback turns it on).</summary>
    public bool AllowNetwork { get; set; } = !Wicked.Core.Http.WickedHttp.IsOffline;

    public SettingsViewModel SettingsSheet { get; }

    /// <summary>The list behind the footer's "+N", and "What's new in your models".</summary>
    public NotificationsViewModel Notifications { get; }

    public WhatsNewViewModel WhatsNew { get; }

    /// <summary>The server's request log, for the bottom panel to mount (<c>ApiLogView</c>); it follows the daemon once <c>Start()</c> is called.</summary>
    public ApiLogViewModel ApiLog { get; }

    public KeyDispatcher Keys { get; private set; }

    public WickedSettings Settings { get; private set; } = new();

    /// <summary>A notice's route to a file that is not open yet (settings.json with an error) opens it.</summary>
    private async Task OpenFileRouteAsync(string path)
    {
        if (File.Exists(path)) await Workbench.OpenAsync(path);
    }

    private SessionState _session = new();

    // ── Commands ─────────────────────────────────────────────────────────────────────────────────

    private List<WorkbenchCommand> BuildCommands()
    {
        var bench = Workbench;
        Task Sync(Action a)
        {
            a();
            return Task.CompletedTask;
        }

        WickedSettingsView SaveSettings() => new(Settings.TrimTrailingWhitespace, Settings.InsertFinalNewline);
        return
        [
            new("workbench.action.files.newUntitledFile", "File", "New Text File", "Ctrl+N", () => Sync(() => bench.NewFile())),
            new("workbench.action.files.openFile", "File", "Open File...", "Ctrl+O", OpenFilesAsync),
            new("workbench.action.files.openFolder", "File", "Open Folder...", "Ctrl+K Ctrl+O", OpenFolderAsync),
            new("workbench.action.files.save", "File", "Save", "Ctrl+S", () => bench.ActiveTab is { } t ? bench.SaveAsync(t, SaveSettings()) : Task.CompletedTask),
            new("workbench.action.files.saveAs", "File", "Save As...", "Ctrl+Shift+S", () => bench.ActiveTab is { } t ? bench.SaveAsAsync(t, SaveSettings()) : Task.CompletedTask),
            new("workbench.action.files.saveAll", "File", "Save All", "Ctrl+K S", async () =>
            {
                foreach (var t in bench.AllTabs.Where(t => t.IsDirty).ToList()) await bench.SaveAsync(t, SaveSettings());
            }),
            // A pinned tab is not closed from the keyboard (VS Code's preventPinnedEditorClose): unpin it first.
            new("workbench.action.closeActiveEditor", "View", "Close Editor", "Ctrl+W", () => bench.ActiveTab is { IsPinned: false } t ? bench.CloseAsync(t, bench.ActiveGroup) : Task.CompletedTask),
            new("workbench.action.splitEditor", "View", "Split Editor Right", "Ctrl+OemPipe", () => Sync(bench.SplitRight)),
            new("workbench.action.focusFirstEditorGroup", "View", "Focus First Editor Group", "Ctrl+D1", () => Sync(() => bench.FocusGroup(0))),
            new("workbench.action.focusSecondEditorGroup", "View", "Focus Second Editor Group", "Ctrl+D2", () => Sync(() => bench.FocusGroup(1))),
            new("workbench.action.focusThirdEditorGroup", "View", "Focus Third Editor Group", "Ctrl+D3", () => Sync(() => bench.FocusGroup(2))),
            new("workbench.action.nextEditor", "View", "Next Editor", "Ctrl+PageDown", () => Sync(() => bench.ActiveGroup.Cycle(1))),
            new("workbench.action.previousEditor", "View", "Previous Editor", "Ctrl+PageUp", () => Sync(() => bench.ActiveGroup.Cycle(-1))),
            new("workbench.action.quickOpenNavigateNextInEditorPicker", "View", "Switch Editor", "Ctrl+Tab", () => Sync(() => SwitchEditor(1))),
            new("workbench.action.quickOpenNavigatePreviousInEditorPicker", "View", "Switch Editor Back", "Ctrl+Shift+Tab", () => Sync(() => SwitchEditor(-1))),
            new("workbench.action.toggleSidebarVisibility", "View", "Toggle Side Bar", "Ctrl+B", () => Sync(ToggleSidebar)),
            new("workbench.action.togglePanel", "View", "Toggle Panel", "Ctrl+J", () => Sync(() => BottomPanel.Toggle())),
            new("wicked.newProject", "File", "New Project…", null, () => NewProject.OpenAsync()),
            new("workbench.action.newWindow", "File", "New Window", "Ctrl+Shift+N", () =>
            {
                OpenNewWindow();
                return Task.CompletedTask;
            }),
            new("workbench.actions.view.problems", "View", "Show Problems", "Ctrl+Shift+M", () => Sync(() => BottomPanel.Toggle(PanelIds.Problems))),
            new("workbench.action.output.toggleOutput", "View", "Show Output", "Ctrl+Shift+U", () => Sync(() => BottomPanel.Toggle(PanelIds.Output))),
            new("workbench.action.toggleMaximizedPanel", "View", "Maximize Panel", null, () => Sync(() => BottomPanel.IsMaximized = !BottomPanel.IsMaximized)),
            new("wicked.toggleAssistant", "View", "Toggle Assistant", "Ctrl+L", () => Sync(ToggleAssistant)),
            new("workbench.view.explorer", "View", "Show Explorer", "Ctrl+Shift+E", () => Sync(() => Navigate(ShellRoutes.Explorer))),
            new("workbench.view.search", "View", "Show Search", "Ctrl+Shift+F", () => Sync(ShowSearch)),
            new("workbench.action.replaceInFiles", "Search", "Replace in Files", "Ctrl+Shift+H", () => Sync(() =>
            {
                Search.ShowReplace = true;
                ShowSearch();
            })),
            new("workbench.view.scm", "View", "Show Source Control", "Ctrl+Shift+G", () => Sync(() => Navigate(ShellRoutes.SourceControl))),
            new("wicked.showModels", "View", "Show Models", "Ctrl+Alt+M", () => Sync(() => Navigate(ShellRoutes.Models))),
            new("outline.focus", "View", "Show Outline", null, () => Sync(() => Navigate(ShellRoutes.Outline))),
            new("workbench.action.showCommands", "View", "Show All Commands", "Ctrl+Shift+P", () => Sync(() => OpenPalette(">"))),
            new("workbench.action.quickOpen", "Go", "Go to File...", "Ctrl+P", () => Sync(() => OpenPalette(""))),
            new("workbench.action.gotoLine", "Go", "Go to Line...", "Ctrl+G", () => Sync(() => OpenPalette(":"))),
            new("workbench.action.navigateBack", "Go", "Go Back", OperatingSystem.IsWindows() ? "Alt+Left" : "Ctrl+Alt+OemMinus", bench.GoBackAsync),
            new("workbench.action.navigateForward", "Go", "Go Forward", OperatingSystem.IsWindows() ? "Alt+Right" : "Ctrl+Shift+OemMinus", bench.GoForwardAsync),
            new("workbench.action.navigateToLastEditLocation", "Go", "Go to Last Edit Location", "Ctrl+K Ctrl+Q", bench.GoToLastEditAsync),
            new("editor.action.fontZoomIn", "Editor", "Editor Font Zoom In", null, () => UpdateSettingsAsync(st => st with { FontSize = Math.Min(72, st.FontSize + 1) })),
            new("editor.action.fontZoomOut", "Editor", "Editor Font Zoom Out", null, () => UpdateSettingsAsync(st => st with { FontSize = Math.Max(6, st.FontSize - 1) })),
            new("editor.action.fontZoomReset", "Editor", "Editor Font Zoom Reset", null, () => UpdateSettingsAsync(st => st with { FontSize = new WickedSettings().FontSize })),
            new("workbench.action.openSettings", "Preferences", "Open Settings", "Ctrl+OemComma", () => Sync(() => SettingsOpen = true)),
            new("workbench.action.openSettingsJson", "Preferences", "Open Settings (JSON)", null, OpenSettingsJsonAsync),
            new("workbench.action.selectTheme", "Preferences", "Color Theme", "Ctrl+K Ctrl+T", () => Sync(PickTheme)),
            new("wicked.selectCodeColors", "Preferences", "Code Colors", null, () => Sync(PickCodeColors)),
            new("wicked.openStylePack", "Preferences", "Open Style Pack (AXAML)", null, OpenStylePackAsync),
            new("workbench.action.focusNextPart", "View", "Focus Next Part", "F6", () => Sync(() => FocusPartRequested?.Invoke(1))),
            new("workbench.action.focusPreviousPart", "View", "Focus Previous Part", "Shift+F6", () => Sync(() => FocusPartRequested?.Invoke(-1))),
            new("workbench.action.importTheme", "Preferences", "Import a VS Code Color Theme...", null, ImportThemeAsync),
            new("editor.foldAll", "View", "Fold All", "Ctrl+K Ctrl+D0", () => Sync(() => Workbench.ActiveTab?.Editor?.FoldAll())),
            new("editor.unfoldAll", "View", "Unfold All", "Ctrl+K Ctrl+J", () => Sync(() => Workbench.ActiveTab?.Editor?.UnfoldAll())),
            new("editor.action.toggleWordWrap", "View", "Toggle Word Wrap", "Alt+Z", () => Sync(() => Workbench.ActiveTab?.Editor?.ToggleWordWrap())),
            new("editor.action.insertSnippet", "Snippets", "Insert Snippet", null, () => Sync(PickSnippet)),
            .. LanguageCommands(),
            .. TerminalCommands(),
            .. AssistantCommands(),
            .. ExtensionCommands(),
            new("workbench.action.openSnippets", "Snippets", "Configure Snippets", null, ConfigureSnippetsAsync),
            new("workbench.action.openGlobalKeybindings", "Preferences", "Open Keyboard Shortcuts", "Ctrl+K Ctrl+S", () => Sync(() => OpenShortcuts())),
            new("wicked.keymap.vscode", "Preferences", "Keymap: Visual Studio Code", null, () => UpdateSettingsAsync(s => s with { Keymap = Keymaps.VsCode })),
            new("wicked.keymap.jetbrains", "Preferences", "Keymap: JetBrains (IntelliJ IDEA, Rider, PyCharm)", null, () => UpdateSettingsAsync(s => s with { Keymap = Keymaps.JetBrains })),
            new("workbench.action.openGlobalKeybindingsFile", "Preferences", "Open Keyboard Shortcuts (JSON)", null, OpenKeybindingsJsonAsync),
            .. SourceControl.Commands,
            .. TaskCommands(),
            .. DebugCommands(),
            .. HelpCommands(),
            .. EditingCommands(),
            .. EditorActionCommands(),
            .. ViewCommands(),
            .. FileCommands(),
            .. ConflictCommands(),
            .. RemoteCommands(),
            .. PreviewCommands(),
            .. LayoutCommands(),
            .. GridCommands(),
        ];
    }

    // ── Settings, live ───────────────────────────────────────────────────────────────────────────

    /// <summary>The Settings sheet (Ctrl+,).</summary>
    [ObservableProperty]
    private bool _settingsOpen;

    [RelayCommand]
    private void CloseSettings() => SettingsOpen = false;

    /// <summary>
    /// A tab was asked for: the sheets that cover the editors close, so that what was asked for is not opened behind them
    /// (Keyboard Shortcuts from the Settings sheet, a file picked while the model catalog is up).
    /// </summary>
    private void UncoverEditors()
    {
        if (SettingsOpen) SettingsOpen = false;
        if (Models.Browse.IsOpen) Models.Browse.Close();
        if (Notifications.IsOpen) Notifications.IsOpen = false;
        if (WhatsNew.IsOpen) WhatsNew.IsOpen = false;
    }

    [RelayCommand]
    private void OpenSettings() => SettingsOpen = true;

    /// <summary>
    /// The texts this window wrote to settings.json lately (the newest last). The watcher's reload ignores any of them: with
    /// two quick changes, the first write's echo could be read before the second write landed and undid the second change.
    /// </summary>
    private readonly List<string> _ownWrites = [];

    /// <summary>One settings.json write at a time, in the order the changes were made.</summary>
    private readonly SemaphoreSlim _settingsWrite = new(1, 1);
    private FileSystemWatcher? _settingsWatcher;
    private DispatcherTimer? _settingsSettle;
    private DispatcherTimer? _keysSettle;

    /// <summary>Puts settings in force everywhere: the editor services (fonts, code colors), every editor, the workbench.</summary>
    public async Task ApplySettingsAsync(WickedSettings settings)
    {
        var keymapChanged = Settings.Keymap != settings.Keymap;
        Settings = settings;
        Workbench.Settings = settings;
        ProjectIndex?.SettingsChanged();
        Models.Configure(settings);
        Language.ApplySettings(settings);
        Terminal?.ApplySettings(settings);
        Chat.ApplySettings(settings);
        Extensions.Bridge.SettingsApplied(settings);
        if (keymapChanged)
        {
            lock (_commandGate) RebuildCommands();
        }

        OnPropertyChanged(nameof(Settings));
        LayoutSettingsChanged();
        var services = await EditorServices.Ready;
        ApplyTheme(EffectiveTheme(settings), services);
        services.Apply(settings);
        Language.ApplySettings(settings); // again, now the code colors are known: the semantic colors follow them
        foreach (var tab in Workbench.AllTabs) tab.Editor?.ApplySettings(settings);
    }

    /// <summary>A change from the Settings sheet or a command: applied now, written to settings.json on a worker.</summary>
    public async Task UpdateSettingsAsync(Func<WickedSettings, WickedSettings> change)
    {
        var before = Settings;
        var next = change(before);
        if (next == before) return;
        await ApplySettingsAsync(next);
        var text = System.Text.Json.JsonSerializer.Serialize(next, WickedSettings.Json) + "\n";
        lock (_ownWrites)
        {
            _ownWrites.Add(text);
            if (_ownWrites.Count > 16) _ownWrites.RemoveAt(0);
        }

        await _settingsWrite.WaitAsync();
        try
        {
            await Task.Run(() => Wicked.Core.Files.TextFile.WriteAsync(Paths.SettingsFile, text, Wicked.Core.Files.FileEncoding.Utf8, CancellationToken.None));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notices.Post(new Notice("settings", $"Settings could not be saved: {ex.Message}", NoticeKind.Error));
        }
        finally
        {
            _settingsWrite.Release();
        }

        await TellDaemonAsync(before, next);
    }

    /// <summary>A running daemon loads models too: when one of their settings changed, it reads settings.json again.</summary>
    private async Task TellDaemonAsync(WickedSettings before, WickedSettings next)
    {
        if (ModelOptionsFile.From(before) == ModelOptionsFile.From(next)) return;
        await Task.Run(async () =>
        {
            using var client = new DaemonClient(Paths.DaemonSocket, TimeSpan.FromSeconds(15));
            await client.ApplyAsync(CancellationToken.None);
        });
    }

    /// <summary>settings.json edited by hand (the code layer, D16): read again a moment after it changes, and applied.</summary>
    private void WatchSettings()
    {
        _settingsWatcher?.Dispose();
        try
        {
            Directory.CreateDirectory(Paths.Config);
            _settingsWatcher = new FileSystemWatcher(Paths.Config, "*.json") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
            FileSystemEventHandler changed = (_, e) => _post(() =>
            {
                if (string.Equals(e.Name, "keybindings.json", StringComparison.Ordinal))
                {
                    _keysSettle ??= new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) =>
                    {
                        _keysSettle!.Stop();
                        _ = ReloadKeybindingsAsync();
                    });
                    _keysSettle.Stop();
                    _keysSettle.Start();
                    return;
                }

                if (!string.Equals(e.Name, "settings.json", StringComparison.Ordinal)) return;
                _settingsSettle ??= new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => _ = ReloadSettingsAsync());
                _settingsSettle.Stop();
                _settingsSettle.Start();
            });
            _settingsWatcher.Changed += changed;
            _settingsWatcher.Created += changed;
            _settingsWatcher.Renamed += (_, e) => changed(this, e);
            _settingsWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Warn($"Cannot watch settings.json: {ex.Message}");
        }
    }

    /// <summary>keybindings.json read again and applied to both keymaps (the editor's and the workbench's).</summary>
    public async Task ReloadKeybindingsAsync()
    {
        var (bindings, problem) = await Wicked.Core.Settings.Keybindings.ReadAsync(Paths.KeybindingsFile, CancellationToken.None);
        if (problem is not null)
        {
            Notices.Post(new Notice("keybindings", problem, NoticeKind.Error, $"tab/{Paths.KeybindingsFile}"));
            return;
        }

        // A "when" clause that cannot be read keeps its key from applying anywhere: the file's owner is told which one.
        if (bindings.Select(b => Wicked.Core.Settings.WhenClause.Parse(b.When)).FirstOrDefault(w => w?.Problem is not null) is { } unread)
        {
            Notices.Post(new Notice("keybindings", $"keybindings.json: the \"when\" clause \"{unread.Text}\" could not be read ({unread.Problem}), so its key is not applied.", NoticeKind.Warning, $"tab/{Paths.KeybindingsFile}"));
        }
        else
        {
            Notices.Clear("keybindings");
        }

        SetUserBindings(bindings);
    }

    /// <summary>The Keyboard Shortcuts editor's list, made on first use and kept (it follows the key map as it changes).</summary>
    private ShortcutsViewModel? _shortcuts;

    /// <summary>Ctrl+K Ctrl+S: the Keyboard Shortcuts editor in a tab, as in VS Code.</summary>
    private Wicked.App.Workbench.EditorTab OpenShortcuts(Wicked.App.Workbench.EditorGroup? group = null)
    {
        _shortcuts ??= new ShortcutsViewModel(this);
        _shortcuts.Refresh();
        return Workbench.OpenView("Keyboard Shortcuts", () => new Views.ShortcutsView { DataContext = _shortcuts, OpenJson = OpenKeybindingsJsonAsync }, group: group,
            comesBack: new SessionTab(SessionTab.Shortcuts));
    }

    /// <summary>
    /// settings.json's and keybindings.json's schemas, written by a worker into the state folder for the JSON language server
    /// (completion, hovers and problems in both files, as in VS Code).
    /// </summary>
    private void WriteSchemas()
    {
        var ids = Commands.Select(c => c.Id).Concat(Wicked.App.Editor.EditorKeymap.Defaults.Select(d => d.Command.Id)).ToList();
        var folder = Path.Combine(Paths.State, "schemas");
        _ = Task.Run(async () =>
        {
            try
            {
                Directory.CreateDirectory(folder);
                var settings = Path.Combine(folder, "settings.schema.json");
                var keys = Path.Combine(folder, "keybindings.schema.json");
                await File.WriteAllTextAsync(settings, Wicked.Core.Settings.SettingsSchema.JsonSchema());
                await File.WriteAllTextAsync(keys, Wicked.Core.Settings.JsonSchemas.Keybindings(ids));
                Language.SchemaFiles = [(Paths.SettingsFile, settings), (Paths.KeybindingsFile, keys)];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"The settings schemas could not be written: {ex.Message}");
            }
        });
    }

    private async Task OpenKeybindingsJsonAsync()
    {
        var path = Paths.KeybindingsFile;
        if (!File.Exists(path))
        {
            const string Starter = "// Your key bindings, in VS Code's format. A binding adds keys to a command; \"-command\" removes a default.\n// For example: { \"key\": \"ctrl+shift+d\", \"command\": \"copyLinesDown\" }\n[\n]\n";
            await Task.Run(() => Wicked.Core.Files.TextFile.WriteAsync(path, Starter, Wicked.Core.Files.FileEncoding.Utf8, CancellationToken.None));
        }

        await Workbench.OpenAsync(path);
    }

    private async Task ReloadSettingsAsync()
    {
        _settingsSettle?.Stop();
        var path = Paths.SettingsFile;
        var text = await Task.Run(() => File.Exists(path) ? File.ReadAllText(path) : "");
        lock (_ownWrites)
        {
            if (_ownWrites.Contains(text)) return; // one of our own writes coming back, perhaps an older one
        }
        var (settings, problem) = await SettingsFile.ReadAsync(path, CancellationToken.None);
        if (problem is not null)
        {
            Notices.Post(new Notice("settings", problem, NoticeKind.Error, $"tab/{path}"));
            return;
        }

        Notices.Clear("settings");
        var before = Settings;
        await ApplySettingsAsync(settings);
        await TellDaemonAsync(before, settings);
        Notices.Post(new Notice("settings-applied", "Settings applied", NoticeKind.Success));
    }

    /// <summary>Opens settings.json in an editor, writing the current settings into it first when it does not exist yet.</summary>
    private async Task OpenSettingsJsonAsync()
    {
        var path = Paths.SettingsFile;
        if (!File.Exists(path)) await Task.Run(() => Wicked.Core.Files.TextFile.WriteAsync(path, System.Text.Json.JsonSerializer.Serialize(Settings, WickedSettings.Json) + "\n", Wicked.Core.Files.FileEncoding.Utf8, CancellationToken.None));
        await Workbench.OpenAsync(path);
    }

    /// <summary>Code colors: the code color palettes, each previewed as the selection moves, kept on Enter, undone on Escape.</summary>
    private void PickCodeColors()
    {
        var before = Settings;
        var names = new List<(string Value, string Label)> { ("", "Wicked Dark (the theme's own)") };
        names.AddRange(Wicked.Editor.Syntax.SyntaxService.Themes.Select(t => (t.ToString(), Friendly(t.ToString()))));
        var items = names.Select(n => new QuickItem(n.Label, n.Value == before.CodeColorTheme ? "current" : "", "",
            () => UpdateSettingsAsync(s => s with { CodeColorTheme = n.Value }),
            () => _ = ApplySettingsAsync(Settings with { CodeColorTheme = n.Value }))).ToList();
        var current = Math.Max(0, names.FindIndex(n => n.Value == before.CodeColorTheme));
        QuickInput.OpenList("Select a color theme for code (arrows preview it)", items, current, () => _ = ApplySettingsAsync(before));
        PaletteRequested?.Invoke("");
    }

    /// <summary>The user's snippets, loaded at start and kept current.</summary>
    public SnippetLibrary Snippets { get; }

    /// <summary>Insert Snippet: the active language's snippets in the palette; the chosen one goes in at the caret.</summary>
    private void PickSnippet()
    {
        if (Workbench.ActiveTab?.Editor is not { } editor) return;
        var items = Snippets.For(editor.Language?.Id).Select(snippet => new QuickItem(snippet.Name, snippet.Prefixes.IsDefaultOrEmpty ? snippet.Description : $"{string.Join(", ", snippet.Prefixes)}  {snippet.Description}", "", () =>
        {
            editor.InsertSnippet(snippet);
            editor.Focus();
            return Task.CompletedTask;
        })).ToList();
        QuickInput.OpenList(items.Count == 0 ? "No snippets for this language yet: run Snippets: Configure Snippets" : "Select a snippet", items, 0, null);
        PaletteRequested?.Invoke("");
    }

    /// <summary>Configure Snippets: the active language's snippet file, started with an example when it does not exist.</summary>
    private async Task ConfigureSnippetsAsync()
    {
        var language = Workbench.ActiveTab?.Language?.Id ?? "global";
        var path = Path.Combine(Snippets.Folder, language == "global" ? "global.code-snippets" : $"{language}.json");
        if (!File.Exists(path))
        {
            var starter = "{\n  // Snippets for " + language + ", in VS Code's format. $1, $2 are the places Tab moves to; $0 is where it ends.\n" +
                "  \"Example\": {\n    \"prefix\": \"ex\",\n    \"body\": [\"example(${1:value});\", \"$0\"],\n    \"description\": \"An example snippet\"\n  }\n}\n";
            await Task.Run(() => Wicked.Core.Files.TextFile.WriteAsync(path, starter, Wicked.Core.Files.FileEncoding.Utf8, CancellationToken.None));
        }

        await Workbench.OpenAsync(path);
    }

    /// <summary>"DarkPlus" as "Dark+", "OneDark" as "One Dark".</summary>
    public static string Friendly(string themeName) =>
        System.Text.RegularExpressions.Regex.Replace(themeName.Replace("Plus", "+"), "(?<=[a-z])(?=[A-Z])", " ");

    /// <summary>Asks the window to show the palette with a prefix typed (">" commands, ":" a line, "" files).</summary>
    public event Action<string>? PaletteRequested;

    public void OpenPalette(string prefix)
    {
        QuickInput.Open(prefix);
        PaletteRequested?.Invoke(prefix);
    }

    private async Task OpenFolderAsync()
    {
        if (Workbench.Dialogs is { } dialogs && await dialogs.PickFolderAsync() is { } folder) await OpenFolderAndRememberAsync(folder);
    }

    private async Task OpenFilesAsync()
    {
        if (Workbench.Dialogs is not { } dialogs) return;
        foreach (var file in await dialogs.PickFilesAsync()) await Workbench.OpenAsync(file);
    }

    /// <summary>Opens a folder in this window: what was open in it comes back, and it goes first in the recent list.</summary>
    public Task OpenFolderAndRememberAsync(string folder) => Workbench.OpenFolderAsync(folder);

    /// <summary>A folder opened (from anywhere): first in the recent list, and the session written.</summary>
    private async Task RememberFolderAsync(string folder)
    {
        _session = _session.WithRecent(folder);
        ShowRecent();
        await SaveSessionAsync();
    }

    /// <summary>
    /// The window is about to show another folder (or none): the files open in this one are remembered for when it opens
    /// again, unsaved ones are asked about, and its tabs close. False when the user canceled a question.
    /// </summary>
    private async Task<bool> LeaveFolderAsync()
    {
        await SaveSessionAsync();
        _openingFolder = true; // the tabs closing now are still what the folder comes back with
        try
        {
            await Workbench.CloseAllAsync();
        }
        finally
        {
            _openingFolder = false;
        }

        return !Workbench.AllTabs.Any();
    }

    /// <summary>
    /// A folder has opened here (<see cref="Bench.AfterOpenFolder"/>): the files that were open in it come back, then the
    /// unsaved text kept for it. Tabs the window already had (it had no folder) stay.
    /// </summary>
    private async Task RestoreFolderAsync(string folder)
    {
        try
        {
            if (Workbench.Root != folder) return;
            // What a window without a folder had open belongs to this folder from now on.
            if (_session.Grid.ContainsKey("")) _session = _session with { Grid = _session.Grid.Where(g => g.Key.Length > 0).ToDictionary(g => g.Key, g => g.Value) };
            if (Settings.RestoreSession) await ReopenTabsAsync(folder);
        }
        finally
        {
            _openingFolder = false;
        }

        if (Workbench.Root != folder || Settings.HotExit == "off") return;
        var active = Workbench.ActiveTab;
        // Unsaved text of tabs that were open before the folder was belongs to it from now on.
        await HotExit.RewriteAsync();
        // Unsaved files kept when this folder's window last closed come back, still unsaved; the file that was in front stays there.
        if (await HotExit.RestoreAsync() == 0 || active is null || Workbench.ActiveTab == active) return;
        if (Workbench.Groups.FirstOrDefault(g => g.Tabs.Contains(active)) is { } group) group.Activate(active);
        else if (active.Path is { } front) await Workbench.OpenAsync(front);
    }

    /// <summary>
    /// A folder's tabs as they stood when it was last open ("" for a window without a folder): the groups as they were split,
    /// the files, the views that can come back (a Markdown preview, a comparison, the Keyboard Shortcuts editor) in their
    /// order, the pinned ones pinned, and in each group the tab that was in front in front again. A file that is gone is
    /// passed over.
    /// </summary>
    private async Task ReopenTabsAsync(string folder)
    {
        // A window with nothing open gets its groups back as they were split; in one that has tabs, the folder's tabs join them.
        if (_session.Grid.GetValueOrDefault(folder) is { } grid && !Workbench.AllTabs.Any() && Workbench.Groups.Count == 1)
        {
            await ReopenGridAsync(grid);
            return;
        }

        // A session written before tabs were kept in order names only the files, the one in front last.
        var kept = _session.Tabs.GetValueOrDefault(folder)
            ?? (_session.OpenFiles.GetValueOrDefault(folder) is { Count: > 0 } files ? new SessionTabs([.. files.Select(f => new SessionTab(SessionTab.File, f))], files.Count - 1) : null);
        if (kept is null || kept.Items.Count == 0) return;
        var there = await Task.Run(() => kept.Items.Select(StillThere).ToList());
        Wicked.App.Workbench.EditorTab? front = null;
        for (var i = 0; i < kept.Items.Count; i++)
        {
            if (!there[i]) continue;
            var tab = await ReopenAsync(kept.Items[i], null);
            if (i == kept.Front) front = tab;
        }

        if (front is not null && Workbench.Groups.FirstOrDefault(g => g.Tabs.Contains(front)) is { } group) group.Activate(front);
    }

    /// <summary>The editor area as a session left it: its rows and columns, and each group's tabs in their order.</summary>
    private async Task ReopenGridAsync(SessionPart grid)
    {
        var there = await Task.Run(() =>
        {
            // By the part itself: two groups with the same tabs are equal as records.
            var found = new Dictionary<SessionPart, List<bool>>(ReferenceEqualityComparer.Instance);
            foreach (var part in grid.Groups()) found[part] = [.. (part.Tabs ?? []).Select(StillThere)];
            return found;
        });
        if (!there.Values.Any(g => g.Contains(true))) return;
        Wicked.App.Workbench.EditorGroup? active = null;
        var restored = new List<(Wicked.App.Workbench.EditorGroup Group, List<Wicked.App.Workbench.EditorTab> Tabs)>();
        foreach (var (group, part) in Workbench.ShapeGrid(grid))
        {
            if (part.Tabs is not { } items || !there.TryGetValue(part, out var found)) continue;
            Workbench.Focus(group);
            var back = new List<Wicked.App.Workbench.EditorTab>();
            Wicked.App.Workbench.EditorTab? front = null;
            for (var i = 0; i < items.Count; i++)
            {
                if (!found[i] || await ReopenAsync(items[i], group) is not { } tab || !group.Tabs.Contains(tab) || back.Contains(tab)) continue;
                back.Add(tab);
                if (i == part.Front) front = tab;
            }

            // A view brings its file along when the file is in no group yet (a preview left of its file): the order is put right.
            for (var i = 0; i < back.Count; i++) group.MoveWithin(back[i], i);
            if (front is not null) group.Activate(front);
            if (part.Active) active = group;
            restored.Add((group, back));
        }

        // A file a view brought along goes again once its own group has it: the view shows the same text there.
        foreach (var (group, tabs) in restored)
        {
            foreach (var extra in group.Tabs.Where(t => !tabs.Contains(t) && t.ViewFactory is null).ToList())
            {
                if (Workbench.AllTabs.Any(t => t != extra && ReferenceEquals(t.Document, extra.Document))) group.Remove(extra);
            }
        }

        Workbench.DropEmptyGroups();
        if (active is not null && Workbench.Groups.Contains(active))
        {
            Workbench.Focus(active);
            active.Reshow();
        }
    }

    /// <summary>Whether what a remembered tab shows is still there to show.</summary>
    private static bool StillThere(SessionTab? tab) => tab switch
    {
        null => false,
        { Kind: SessionTab.GitDiff } => tab.Git is { } git && Directory.Exists(git.Repository),
        _ => (tab.Path is null || File.Exists(tab.Path)) && (tab.Left is null || File.Exists(tab.Left)),
    };

    /// <summary>Opens one remembered tab in <paramref name="group"/> (null: the group in front), pinned when it was.</summary>
    private async Task<Wicked.App.Workbench.EditorTab?> ReopenAsync(SessionTab item, Wicked.App.Workbench.EditorGroup? group)
    {
        Wicked.App.Workbench.EditorTab? tab = null;
        switch (item.Kind)
        {
            case SessionTab.File when item.Path is { } path:
                tab = await Workbench.OpenAsync(path, group: group);
                break;
            case SessionTab.Preview when item.Path is { } path:
                // The preview shows the file's text as it is being edited, so the file has a tab too.
                if (await TextTabAsync(path, group) is { } source) tab = OpenMarkdownPreview(source, group);
                break;
            case SessionTab.Shortcuts:
                tab = OpenShortcuts(group);
                break;
            case SessionTab.Compare when item is { Path: { } right, Left: { } left }:
                tab = CompareFiles(left, right, group);
                break;
            case SessionTab.CompareSaved when item.Path is { } path:
                if (await TextTabAsync(path, group) is { } edited) tab = CompareWithSaved(edited, group);
                break;
            case SessionTab.GitDiff when item.Git is { } diff:
                tab = await ReopenDiffAsync(diff, group);
                break;
        }

        if (tab is not null && item.Pinned) Workbench.Groups.FirstOrDefault(g => g.Tabs.Contains(tab))?.SetPinned(tab, true);
        return tab;
    }

    /// <summary>The tab that holds a file's text, in whichever group it is; opened in <paramref name="group"/> when it is in none.</summary>
    private async Task<Wicked.App.Workbench.EditorTab?> TextTabAsync(string path, Wicked.App.Workbench.EditorGroup? group) =>
        Workbench.AllTabs.FirstOrDefault(t => t.Path == path && t.ViewFactory is null)
        ?? (await Workbench.OpenAsync(path, group: group) is { ViewFactory: null } opened ? opened : null);

    /// <summary>What a tab is to the next start, or null for one that does not come back (a review, an untitled file).</summary>
    private static SessionTab? Kept(Wicked.App.Workbench.EditorTab tab)
    {
        var kept = tab switch
        {
            { ViewFactory: null, Path: { } path } => new SessionTab(SessionTab.File, path),
            { ViewFactory: not null } => tab.ComesBack,
            _ => null,
        };
        return kept is null ? null : kept with { Pinned = tab.IsPinned };
    }

    /// <summary>The editor area as it stands, for the next start.</summary>
    private SessionPart GridNow()
    {
        Workbench.ReadSizes();
        return Shape(Workbench.Layout.Root);

        SessionPart Shape(Wicked.App.Workbench.LayoutNode node)
        {
            if (node is Wicked.App.Workbench.LayoutBranch branch)
            {
                return new SessionPart { Size = node.Size, Horizontal = branch.Horizontal, Parts = [.. branch.Children.Select(Shape)] };
            }

            var group = ((Wicked.App.Workbench.LayoutLeaf)node).Group;
            var tabs = new List<SessionTab>();
            var front = -1;
            foreach (var tab in group.Tabs)
            {
                if (Kept(tab) is not { } item) continue;
                if (tab == group.Active) front = tabs.Count;
                tabs.Add(item);
            }

            return new SessionPart { Size = node.Size, Tabs = tabs, Front = front, Active = group == Workbench.ActiveGroup };
        }
    }

    private void ShowRecent()
    {
        Workbench.RecentFolders.Clear();
        foreach (var folder in _session.RecentFolders.Take(6)) Workbench.RecentFolders.Add(folder);
    }

    // ── Settings and session ─────────────────────────────────────────────────────────────────────

    /// <summary>Reads settings and the last session on a worker, then reopens the last folder and its files.</summary>
    public async Task StartAsync(LaunchRequest? launch = null)
    {
        var (settings, problem) = await SettingsFile.ReadAsync(Paths.SettingsFile, CancellationToken.None);
        await Themes.LoadUserThemesAsync();
        await ApplySettingsAsync(settings);
        await StartStylePacksAsync();
        await ReloadKeybindingsAsync();
        await Snippets.LoadAsync();
        WatchSettings();
        StartExtensions();
        if (problem is not null) Notices.Post(new Notice("settings", problem, NoticeKind.Warning, $"tab/{Paths.SettingsFile}"));
        _session = await SessionState.ReadAsync(Paths.SessionFile, CancellationToken.None);
        RestorePanel();
        ShowRecent();
        _ = Models.StartAsync(AllowNetwork);
        Chat.Think = !_session.ChatAnswersRightAway;
        _ = Chat.StartAsync(_session.ChatConversation, _session.ChatModel);
        // A launch that names a folder starts in it, one that asks for a window of its own starts with none, and any other
        // start goes back to the folder of the last session. Opening a folder brings back what was open in it, its unsaved
        // text included, however the folder was named.
        var folder = launch is { Folders.Count: > 0 } ? launch.Folders[0]
            : launch is not { NewWindow: true } && Settings.RestoreSession ? _session.LastFolder : null;
        if (folder is not null && await Task.Run(() => Directory.Exists(folder))) await Workbench.OpenFolderAsync(folder);
        // A window without a folder gets back what the last such window had open, then its unsaved files.
        if (Workbench.Root is null && Settings.RestoreSession && launch is not { NewWindow: true })
        {
            _openingFolder = true; // the tabs of a moment in between are not the ones to remember
            try
            {
                await ReopenTabsAsync("");
            }
            finally
            {
                _openingFolder = false;
            }
        }

        if (Workbench.Root is null && Settings.HotExit != "off") await HotExit.RestoreAsync();
        if (launch is { IsEmpty: false }) StartedTabs = await OpenLaunchAsync(launch);
    }

    /// <summary>A folder is opening (or being left): the tabs of this moment are not the ones to remember for it.</summary>
    private bool _openingFolder;

    /// <summary>The window's size and state as it closes, for the next start.</summary>
    public void RememberWindow(double width, double height, bool maximized) => _session = _session with
    {
        WindowWidth = width > 0 ? width : _session.WindowWidth, WindowHeight = height > 0 ? height : _session.WindowHeight, WindowMaximized = maximized,
    };

    /// <summary>The widths the side bar and the assistant were dragged to, for the next start.</summary>
    public void RememberWidths(double sidebar, double assistant) => _session = _session with
    {
        SidebarWidth = sidebar > 0 ? sidebar : _session.SidebarWidth, AssistantWidth = assistant > 0 ? assistant : _session.AssistantWidth,
    };

    private readonly SemaphoreSlim _savingSession = new(1, 1);

    /// <summary>Remembers the open folder and files, where each file was left, and the panels (on a worker).</summary>
    public async Task SaveSessionAsync()
    {
        _sessionTimer?.Stop();
        if (!_openingFolder)
        {
            if (Workbench.Root is { } root)
            {
                var files = Workbench.AllTabs.Where(t => t.Path is not null && t.ViewFactory is null && t != Workbench.ActiveTab).Select(t => t.Path!).Distinct().ToList();
                if (Workbench.ActiveTab is { Path: { } active, ViewFactory: null }) files.Add(active);
                // Every tab that can come back, in the order they stand (a file shown in two groups once), and the one in front.
                var kept = new List<SessionTab>();
                var front = -1;
                foreach (var tab in Workbench.AllTabs)
                {
                    if (Kept(tab) is not { } item) continue;
                    var at = kept.FindIndex(item.SameTab);
                    if (at < 0)
                    {
                        kept.Add(item);
                        at = kept.Count - 1;
                    }

                    if (tab == Workbench.ActiveTab) front = at;
                }

                _session = _session with
                {
                    OpenFiles = new Dictionary<string, List<string>>(_session.OpenFiles) { [root] = files },
                    Tabs = new Dictionary<string, SessionTabs>(_session.Tabs) { [root] = new SessionTabs(kept, front) },
                };
            }

            // The groups as they are split, for this folder or for a window without one.
            _session = _session with { Grid = new Dictionary<string, SessionPart>(_session.Grid) { [Workbench.Root ?? ""] = GridNow() } };

            _session = _session.WithPlaces(Workbench.Root, [.. Workbench.AllTabs.Select(PlaceOf).OfType<FilePlace>()]);
        }

        _session = _session with
        {
            PanelVisible = BottomPanel.IsVisible, PanelTab = BottomPanel.Active?.Id, PanelHeight = BottomPanel.Height, ChatConversation = Chat.OpenConversation,
            ChatModel = Chat.ChosenModel ?? _session.ChatModel, ChatAnswersRightAway = !Chat.Think,
            SidebarHidden = !SidebarVisible, SideView = Panel.ToString(), AssistantHidden = !AssistantVisible,
        };
        // One write at a time, each with the newest state: of two at once, the older could be the one that stays.
        await _savingSession.WaitAsync();
        var session = _session;
        try
        {
            await Task.Run(() => session.WriteAsync(Paths.SessionFile, CancellationToken.None));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"The session could not be saved: {ex.Message}");
        }
        finally
        {
            _savingSession.Release();
        }
    }

    public IReadOnlyList<string> RecentFolders => _session.RecentFolders;

    // ── What is open, kept as it changes ─────────────────────────────────────────────────────────

    private DispatcherTimer? _sessionTimer;

    /// <summary>
    /// The session is written a moment after a tab opens, closes or comes forward and after a panel is shown or hidden, so
    /// that a crash or a kill loses none of it. A file's tab is put back where the file was left.
    /// </summary>
    private void WireSession()
    {
        Workbench.TabOpened += _ => SessionChanged();
        Workbench.TabClosed += tab =>
        {
            if (PlaceOf(tab) is { } place && !_openingFolder) _session = _session.WithPlaces(Workbench.Root, [place]);
            SessionChanged();
        };
        Workbench.ActiveEditorChanged += SessionChanged;
        Workbench.LayoutChanged += SessionChanged;
        Workbench.TabOpened += tab => tab.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Wicked.App.Workbench.EditorTab.IsPinned)) SessionChanged();
        };
        Workbench.TabMade = tab =>
        {
            if (tab.Path is not { } path || _session.PlaceOf(Workbench.Root, path) is not { } place) return;
            tab.Document.SetSelections([Selection.Caret(Math.Clamp(place.Caret, 0, tab.Document.Text.Length))]);
            void Show(Wicked.App.Editor.CodeEditor editor)
            {
                tab.EditorCreated -= Show;
                editor.ShowAtTop(place.Top);
            }

            tab.EditorCreated += Show;
        };
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SidebarVisible) or nameof(AssistantVisible) or nameof(Panel)) SessionChanged();
        };
    }

    /// <summary>Where a file's tab stands now; null for a tab that was never shown (what is remembered for its file stays).</summary>
    private static FilePlace? PlaceOf(Wicked.App.Workbench.EditorTab tab) =>
        tab is { Path: { } path, ViewFactory: null, Editor: { } editor } ? new FilePlace(path, tab.Document.Primary.Active, editor.TopLine) : null;

    private void SessionChanged()
    {
        if (_openingFolder || _stop.IsCancellationRequested) return;
        if (_sessionTimer is null)
        {
            _sessionTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            _sessionTimer.Tick += (_, _) => _ = SaveSessionAsync();
        }

        _sessionTimer.Stop();
        _sessionTimer.Start();
    }

    // ── The active editor in the status bar ──────────────────────────────────────────────────────

    private Document? _watched;

    [ObservableProperty]
    private string _caretText = "";

    /// <summary>The active file in the status bar, one clickable item each (as VS Code's): indentation, encoding, line breaks, language.</summary>
    [ObservableProperty]
    private string _documentText = "";

    [ObservableProperty]
    private string _indentText = "";

    [ObservableProperty]
    private string _encodingText = "";

    [ObservableProperty]
    private string _lineBreakText = "";

    [ObservableProperty]
    private string _languageText = "";

    private void OnActiveEditorChanged()
    {
        if (_watched is not null) _watched.SelectionsChanged -= UpdateCaret;
        // A tab that shows a view of its own (a comparison, a picture, a preview) is not a text file: the items that
        // describe one (line and column, indentation, encoding, line breaks, language) say nothing for it.
        var tab = Workbench.ActiveTab is { ViewFactory: null } text ? text : null;
        _watched = tab?.Document;
        if (_watched is not null) _watched.SelectionsChanged += UpdateCaret;
        UpdateCaret();
        IndentText = tab is null ? "" : tab.Editor?.Options is { } o ? (o.InsertSpaces ? $"Spaces: {o.TabSize}" : $"Tab Size: {o.TabSize}") : "Spaces: 4";
        EncodingText = tab?.Encoding.Label ?? "";
        LineBreakText = tab is null ? "" : tab.Document.LineBreak switch { "\r\n" => "CRLF", "\r" => "CR", _ => "LF" };
        LanguageText = tab is null ? "" : Wicked.Editor.Syntax.Languages.DisplayName(tab.Language?.Id ?? "plaintext");
        DocumentText = tab is null ? "" : string.Join("    ", IndentText, EncodingText, LineBreakText, LanguageText);
    }

    /// <summary>"Ln 12, Col 5", and how many characters are selected or how many carets there are.</summary>
    private void UpdateCaret()
    {
        if (_watched is not { } doc)
        {
            CaretText = "";
            return;
        }

        var (line, column) = doc.Text.Position(doc.Primary.Active);
        var text = $"Ln {line + 1}, Col {column + 1}";
        if (doc.Selections.Length > 1) text += $" ({doc.Selections.Length} selections)";
        else if (!doc.Primary.IsEmpty) text += $" ({doc.Primary.Length} selected)";
        CaretText = text;
    }

    public WickedPaths Paths { get; }

    public NoticeBoard Notices { get; }

    public string Title => Workbench.Root is { } root ? $"{Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar))} — Wicked" : "Wicked";

    public string WorkspaceName => Workbench.Root is { } root ? Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar)) : "";

    public string CommandCenterText => Workbench.Root is null ? "Search files, commands and models" : $"Search {WorkspaceName}";

    public string VersionText { get; } = "Wicked " + BuildInfo.Version.Split('+')[0];

    // ── Side panel and assistant ─────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsExplorer), nameof(IsSearch), nameof(IsSourceControl), nameof(IsModels), nameof(IsOutline), nameof(IsTesting), nameof(IsDebug), nameof(PanelTitle), nameof(PanelEmptyTitle), nameof(PanelEmptyText), nameof(ShowsPanelPlaceholder))]
    private SidePanel _panel = SidePanel.Explorer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsExplorer), nameof(IsSearch), nameof(IsSourceControl), nameof(IsModels), nameof(IsOutline), nameof(IsTesting), nameof(IsDebug))]
    private bool _sidebarVisible = true;

    [ObservableProperty]
    private bool _assistantVisible = true;

    public bool IsExplorer => SidebarVisible && Panel == SidePanel.Explorer;

    public bool IsSearch => SidebarVisible && Panel == SidePanel.Search;

    public bool IsSourceControl => SidebarVisible && Panel == SidePanel.SourceControl;

    public bool IsModels => SidebarVisible && Panel == SidePanel.Models;

    public bool IsOutline => SidebarVisible && Panel == SidePanel.Outline;
    public bool IsTesting => SidebarVisible && Panel == SidePanel.Testing;
    public bool IsDebug => SidebarVisible && Panel == SidePanel.Debug;

    /// <summary>Every side panel has its view now; kept for a panel added before its view is.</summary>
    public bool ShowsPanelPlaceholder => false;

    /// <summary>Ctrl+Shift+F: the Search panel with the editor's selection (a single line of it) as the query.</summary>
    private void ShowSearch()
    {
        if (Workbench.ActiveTab?.Document is { } doc && !doc.Primary.IsEmpty && doc.Primary.Length < 200)
        {
            var selected = doc.Text.Substring(doc.Primary.Start, doc.Primary.Length);
            if (!selected.Contains('\n')) Search.Query = selected;
        }

        Navigate(ShellRoutes.Search);
        SearchFocusRequested?.Invoke();
    }

    public string PanelTitle => Panel switch
    {
        SidePanel.Search => "SEARCH",
        SidePanel.SourceControl => "SOURCE CONTROL",
        SidePanel.Models => "MODELS",
        SidePanel.Outline => "OUTLINE",
        SidePanel.Testing => "TESTING",
        SidePanel.Debug => "RUN AND DEBUG",
        SidePanel.Extensions => "EXTENSIONS",
        SidePanel.Custom => ActiveCustomPanel?.Title.ToUpperInvariant() ?? "EXTENSION",
        _ => "EXPLORER",
    };

    public string PanelEmptyTitle => Panel switch
    {
        SidePanel.Search => "Nothing to search yet",
        SidePanel.SourceControl => "No repository",
        SidePanel.Models => "No models installed",
        _ => "No folder open",
    };

    public string PanelEmptyText => Panel switch
    {
        SidePanel.Search => "Open a folder to search across its files.",
        SidePanel.SourceControl => "Open a folder that is a Git repository to see its changes.",
        SidePanel.Models => "Models you install appear here, with their updates.",
        _ => "Open a folder to see its files here.",
    };

    /// <summary>The rail's buttons: the open panel's button closes the side bar, any other opens its panel.</summary>
    [RelayCommand]
    private void ShowPanel(SidePanel panel)
    {
        if (SidebarVisible && Panel == panel)
        {
            SidebarVisible = false;
            return;
        }

        Panel = panel;
        SidebarVisible = true;
        // A search is opened to be typed in.
        if (panel == SidePanel.Search) SearchFocusRequested?.Invoke();
    }

    [RelayCommand]
    private void ToggleSidebar() => SidebarVisible = !SidebarVisible;

    [RelayCommand]
    private void ToggleAssistant() => AssistantVisible = !AssistantVisible;

    /// <summary>File > New Project: a template, a name and a location (the palette, the welcome page, the empty explorer).</summary>
    public Projects.NewProjectViewModel NewProject => _newProject ??= new Projects.NewProjectViewModel(this);

    private Projects.NewProjectViewModel? _newProject;

    [RelayCommand]
    private Task StartNewProject() => NewProject.OpenAsync();

    public string? LastProjectLocation => _session.ProjectLocation;

    public void RememberProjectLocation(string location)
    {
        _session = _session with { ProjectLocation = location };
        _ = SaveSessionAsync();
    }

    /// <summary>The title bar's panel button (Ctrl+J): Problems, Output (a build's output), Terminal, Debug Console.</summary>
    [RelayCommand]
    private void TogglePanel() => BottomPanel.Toggle();

    /// <summary>The panel as the last session left it (layout, so whatever the restore setting says).</summary>
    private void RestorePanel()
    {
        if (Enum.TryParse<SidePanel>(_session.SideView, out var view) && view != SidePanel.Custom) Panel = view;
        SidebarVisible = !_session.SidebarHidden;
        AssistantVisible = !_session.AssistantHidden;
        if (_session.PanelHeight >= Shell.BottomPanel.MinHeight) BottomPanel.Height = _session.PanelHeight;
        if (!_session.PanelVisible) return;
        if (_session.PanelTab is { } tab && BottomPanel.Tabs.Any(t => t.Id == tab)) BottomPanel.Show(tab);
        else BottomPanel.IsVisible = true;
    }

    /// <summary>The footer's model status: the Models panel, where models are loaded and set up.</summary>
    [RelayCommand]
    private void ShowModelsStatus() => Navigate(ShellRoutes.Models);

    /// <summary>The footer's "+N": every waiting notice, with its buttons.</summary>
    [RelayCommand]
    private void OpenNotifications() => Notifications.IsOpen = true;

    /// <summary>Takes the user to <paramref name="route"/> (see <see cref="ShellRoutes"/>); false for a place this build does not know.</summary>
    public bool Navigate(string route)
    {
        if (Workbench.OpenRoute(route)) return true;
        if (route.StartsWith("tab/", StringComparison.Ordinal))
        {
            _ = OpenFileRouteAsync(route[4..]);
            return true;
        }

        if (route.StartsWith(Bench.CompareRoute, StringComparison.Ordinal))
        {
            if (Workbench.AllTabs.FirstOrDefault(t => t.Path == route[Bench.CompareRoute.Length..]) is { } changed) CompareWithSaved(changed);
            return true;
        }

        if (Debugger.TryNavigate(route)) return true;
        if (route.StartsWith(ConflictRoute, StringComparison.Ordinal))
        {
            OfferConflict(route[ConflictRoute.Length..]);
            return true;
        }

        if (route.StartsWith("lsp/install/", StringComparison.Ordinal))
        {
            OfferServerInstall(route["lsp/install/".Length..]);
            return true;
        }

        if (route.StartsWith("output/", StringComparison.Ordinal))
        {
            Output.Shown = Output.Channel(route["output/".Length..]);
            BottomPanel.Show(PanelIds.Output);
            return true;
        }

        switch (route)
        {
            case ShellRoutes.Explorer: Panel = SidePanel.Explorer; SidebarVisible = true; return true;
            case ShellRoutes.Search: Panel = SidePanel.Search; SidebarVisible = true; return true;
            case ShellRoutes.SourceControl: Panel = SidePanel.SourceControl; SidebarVisible = true; return true;
            case ShellRoutes.Models: Panel = SidePanel.Models; SidebarVisible = true; return true;
            case ShellRoutes.Outline: Panel = SidePanel.Outline; SidebarVisible = true; return true;
            case ShellRoutes.Testing: Panel = SidePanel.Testing; SidebarVisible = true; return true;
            case ShellRoutes.Debug: Panel = SidePanel.Debug; SidebarVisible = true; return true;
            case ShellRoutes.Extensions: Panel = SidePanel.Extensions; SidebarVisible = true; return true;
            case ShellRoutes.Assistant: AssistantVisible = true; return true;
            case ShellRoutes.SettingsModels: Models.Prompt = null; Models.Browse.Close(); SettingsOpen = true; SettingsSheet.RequestSection("models"); return true;
            case ShellRoutes.SettingsRuntime: Models.Prompt = null; Models.Browse.Close(); SettingsOpen = true; SettingsSheet.RequestSection("runtime"); return true;
            case ShellRoutes.SettingsServer: Models.Prompt = null; Models.Browse.Close(); SettingsOpen = true; SettingsSheet.RequestSection("server"); return true;
            case ShellRoutes.Notifications: Notifications.IsOpen = true; return true;
            case ShellRoutes.WhatsNew: WhatsNew.Open(); return true;
            case var url when url.StartsWith(ShellRoutes.UrlPrefix, StringComparison.Ordinal): return OpenWebAddress(url[ShellRoutes.UrlPrefix.Length..]);
            default:
                Log.Warn($"No place called '{route}' to go to");
                return false;
        }
    }

    /// <summary>Opens a web address in the browser; anything but http and https is refused (a notice's route is data, not a command).</summary>
    private bool OpenWebAddress(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return false;
        Models.OpenExternal(uri.AbsoluteUri);
        return true;
    }

    // ── The footer's notice ──────────────────────────────────────────────────────────────────

    [ObservableProperty]
    private Notice? _notice;

    [ObservableProperty]
    private string _moreNotices = "";

    public bool IsProgressNotice => Notice?.Kind == NoticeKind.Progress;

    /// <summary>The whole notice (the footer cuts a long one short), and where a click goes.</summary>
    public string? NoticeTip => Notice is null ? null : string.Join('\n', new[] { Notice.Text, Notice.Detail, Wicked.App.Language.ServerMessages.IsQuestion(Notice) ? "Click to answer" : Notice.UpdateAction is not null ? "Click for details" : Notice.Route is not null ? "Click to open it" : null }.Where(t => t is not null));

    /// <summary>The words on the button beside the footer's notice ("Update"), or null when it has none.</summary>
    public string? NoticeActionText => Notice?.UpdateAction?.Label;

    partial void OnNoticeChanged(Notice? value)
    {
        OnPropertyChanged(nameof(IsProgressNotice));
        OnPropertyChanged(nameof(NoticeTip));
        OnPropertyChanged(nameof(NoticeActionText));
    }

    /// <summary>The button beside the footer's notice: installs the update it is about.</summary>
    [RelayCommand]
    private Task RunNoticeAction() => Notice is { UpdateAction: { } action } notice ? Notifications.RunAsync(new NoticeRow(notice, Notifications), action.Id) : Task.CompletedTask;

    /// <summary>
    /// A click on the footer's notice: an update and a language server's question open the list, which says what it is
    /// and has its buttons; the rest go where they are dealt with.
    /// </summary>
    [RelayCommand]
    private void OpenNotice()
    {
        if (Notice is null) return;
        if (Notice.UpdateAction is not null || Wicked.App.Language.ServerMessages.IsQuestion(Notice)) Notifications.IsOpen = true;
        else if (Notice.Route is { } route) Navigate(route);
    }

    private void RefreshNotice()
    {
        Notice = Notices.Top;
        var more = Notices.Count - 1;
        MoreNotices = more > 0 ? $"+{more}" : "";
        Notifications.Refresh();
    }

    // ── The daemon ───────────────────────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DaemonText), nameof(ShowDaemon))]
    private bool? _daemonRunning;

    /// <summary>The footer shows the daemon only while it runs: not running is normal until the server is wanted (Settings > Server says either way).</summary>
    public bool ShowDaemon => DaemonRunning == true;

    public string DaemonText => DaemonRunning switch
    {
        true => "Daemon running",
        false => "Daemon not running",
        null => "Looking for the daemon…",
    };

    private async Task WatchDaemonAsync(CancellationToken ct)
    {
        using var client = new DaemonClient(Paths.DaemonSocket, TimeSpan.FromSeconds(3));
        using var timer = new PeriodicTimer(_daemonPoll);
        try
        {
            do
            {
                var running = await client.GetHealthAsync(ct).ConfigureAwait(false) is not null;
                _post(() => DaemonRunning = running);
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private bool _disposed;

    /// <summary>
    /// Stops everything this window started: its watchers and timers, its language servers, terminals and debug sessions,
    /// the indexing of its folder. Safe to call more than once.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sessionTimer?.Stop();
        _settingsSettle?.Stop();
        _settingsWatcher?.Dispose();
        _themes?.Dispose();
        StylePacks?.Dispose();
        Chat.Dispose();
        Debugger.Dispose();
        Snippets.Dispose();
        SourceControl.Dispose();
        DisposeTasks();
        Workbench.Dispose();
        _ = Language.DisposeAsync().AsTask();
        Terminal.Dispose();
        ApiLog.Dispose();
        ProjectIndex.Dispose();
        _ = OutsideAgents.DisposeAsync().AsTask();
        _ = Models.DisposeAsync().AsTask();
        _ = Extensions.DisposeAsync().AsTask();
        // Canceled, not disposed: work still on its way out reads the token, and it holds nothing to free.
        _stop.Cancel();
    }
}

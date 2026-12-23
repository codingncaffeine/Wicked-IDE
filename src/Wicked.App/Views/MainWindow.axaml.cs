using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Wicked.App.Shell;
using Wicked.App.ViewModels;
using Wicked.App.Workbench;
using Wicked.Core;

namespace Wicked.App.Views;

public partial class MainWindow : Window, IWorkbenchDialogs, Wicked.App.Editor.IKeyContext
{
    private const int SideColumn = 1;
    private const int AssistantColumn = 5;

    // The widths the user dragged the panels to, restored when a hidden panel comes back.
    private GridLength _sideWidth = new(260);
    private GridLength _assistantWidth = new(380);
    private ShellViewModel? _shell;
    private TaskCompletionSource<SaveChoice>? _dialog;
    private bool _closingConfirmed;

    /// <summary>The window's size when it is neither maximized nor full screen: what it goes back to, and what is remembered.</summary>
    private Size _normalSize;

    /// <summary>The window as it was left: its size, and maximized or not. Before it is shown, so it does not change size in sight.</summary>
    internal void RestoreSize(Wicked.Core.Settings.SessionState session)
    {
        if (session.WindowWidth >= MinWidth && session.WindowHeight >= MinHeight) (Width, Height) = (session.WindowWidth, session.WindowHeight);
        if (session.WindowMaximized) WindowState = WindowState.Maximized;
        // The panels at the widths they were dragged to (within what any window can show).
        if (session.SidebarWidth is >= 120 and <= 1200) _sideWidth = new GridLength(session.SidebarWidth);
        if (session.AssistantWidth is >= 200 and <= 1400) _assistantWidth = new GridLength(session.AssistantWidth);
        var columns = Body.ColumnDefinitions;
        if (columns[SideColumn].Width.Value > 0) columns[SideColumn].Width = _sideWidth;
        if (columns[AssistantColumn].Width.Value > 0) columns[AssistantColumn].Width = _assistantWidth;
    }

    /// <summary>The button takes room from the tabs, so it goes only when they would fit without it.</summary>
    private void ApplyPanelMore() => PanelMore.IsVisible = PanelTabsScroll.Extent.Width > PanelTabsScroll.Viewport.Width + (PanelMore.IsVisible ? PanelMore.Bounds.Width + 2 : 0.5);

    private void OnPanelMore(object? sender, RoutedEventArgs e)
    {
        if (_shell?.BottomPanel is not { } panel) return;
        var items = panel.Tabs.Select(t => new MenuItem { Header = t.Title, Command = panel.SelectCommand, CommandParameter = t, ToggleType = MenuItemToggleType.Radio, IsChecked = t.IsActive }).ToList();
        new ContextMenu { ItemsSource = items, Placement = PlacementMode.BottomEdgeAlignedRight }.Open(PanelMore);
    }

    public MainWindow()
    {
        StartupTimeline.Mark("platform window");
        AccessibleNames.Register();
        InitializeComponent();
        StartupTimeline.Mark("window XAML");
        WindowFrame.Apply(this);
        WindowFrame.Drags(this, TitleBar);
        InitMenuBar();
        // The tabs that do not fit are reached from a menu at the row's end.
        PanelTabsScroll.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollViewer.ExtentProperty || e.Property == ScrollViewer.ViewportProperty) ApplyPanelMore();
        };
        // Looked at once the state has settled: on some desktops a window being maximized is resized before it says so.
        SizeChanged += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (WindowState == WindowState.Normal) _normalSize = new Size(Width, Height);
        }, Avalonia.Threading.DispatcherPriority.Background);
        Opened += OnFirstOpened;
        Deactivated += (_, _) => _shell?.Workbench.WindowDeactivated();
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Bubble);
        // Files and folders dropped on the window open (the assistant's box takes its own drops, for pictures).
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            if (e.Handled) return;
            e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
        });
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (e.Handled || _shell is null) return;
            var paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];
            if (paths.Count == 0) return;
            e.Handled = true;
            _ = _shell.OpenDroppedAsync(paths);
        });
        // The mouse's side buttons go Back and Forward, as in VS Code and a browser.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
            if (_shell is null || kind is not (PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton2Pressed)) return;
            _ = kind == PointerUpdateKind.XButton1Pressed ? _shell.Workbench.GoBackAsync() : _shell.Workbench.GoForwardAsync();
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        // Escape answers an open dialog with Cancel, and closes the Settings sheet, before whatever has the keyboard sees it.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape && DialogLayer.IsVisible)
            {
                Answer(SaveChoice.Cancel);
                e.Handled = true;
                return;
            }

            // The second key of a chord is the chord's, as in VS Code: Ctrl+K Ctrl+Left focuses the left group, never moves the
            // editor's caret a word or reaches the terminal's shell. A second key no chord has is swallowed.
            if (_shell is not null && _shell.Keys.ChordPending && !DialogLayer.IsVisible && e.Key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin))
            {
                if (_shell.Keys.Match(e) is { } chord) _ = RunAsync(chord);
                e.Handled = true;
                return;
            }

            // The window's Shift+Alt keys (Format Document is Shift+Alt+F) before the menus' underlined letters: Avalonia would
            // take Shift+Alt+F for Alt+F and open the File menu. Keys the editor or the terminal keep are not the window's.
            if (_shell is not null && e.KeyModifiers == (KeyModifiers.Shift | KeyModifiers.Alt) && !DialogLayer.IsVisible
                && FocusManager?.GetFocusedElement() is not Terminal.TerminalView && !IsKeyRecorder() && _shell.Keys.Match(e) is { } shiftAlt)
            {
                _ = RunAsync(shiftAlt);
                e.Handled = true;
                return;
            }

            // Ctrl+Tab before keyboard navigation takes Tab: it opens the switcher, and while Ctrl is held Tab and Shift+Tab move
            // through it (letting go chooses, below).
            if (_shell is not null && e.Key == Key.Tab && e.KeyModifiers.HasFlag(KeyModifiers.Control) && !IsKeyRecorder())
            {
                if (_shell.QuickInput is { IsOpen: true, IsSwitcher: true }) _shell.QuickInput.Move(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
                else if (_shell.Keys.Match(e) is { } command) _ = RunAsync(command);
                else return;
                e.Handled = true;
                return;
            }

            // Escape twice in Zen Mode leaves it, as in VS Code (the first one still does its usual work).
            if (_shell is { ZenMode: true } && e.Key == Key.Escape)
            {
                var now = DateTime.UtcNow;
                if (now - _lastEscape < TimeSpan.FromMilliseconds(600)) _shell.ToggleZenMode();
                _lastEscape = now;
            }

            if (_shell is null || e.Key != Key.Escape) return;
            if (_shell.Models.Prompt is not null) return; // the question has its own Escape
            if (_shell.Models.RunSettings is not null) _shell.Models.RunSettings = null;
            else if (_shell.Chat.PromptEditor is not null) _shell.Chat.PromptEditor = null;
            else if (_shell.WhatsNew.IsOpen) _shell.WhatsNew.IsOpen = false;
            else if (_shell.NewProject.IsOpen) _shell.NewProject.CloseCommand.Execute(null);
            else if (_shell.Notifications.IsOpen) _shell.Notifications.IsOpen = false;
            else if (_shell.SettingsOpen) _shell.SettingsOpen = false;
            else return;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        // Letting go of Ctrl chooses the switcher's selected editor.
        AddHandler(KeyUpEvent, (_, e) =>
        {
            if (_shell is not { QuickInput: { IsOpen: true, IsSwitcher: true } } || e.Key is not (Key.LeftCtrl or Key.RightCtrl)) return;
            _ = _shell.QuickInput.ChooseAsync();
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        DataContextChanged += (_, _) =>
        {
            if (_shell is not null)
            {
                _shell.PropertyChanged -= OnShellChanged;
                _shell.PaletteRequested -= OnPaletteRequested;
            }

            _shell = DataContext as ShellViewModel;
            if (_shell is null) return;
            _shell.KeyContext = KeyContext;
            _shell.PropertyChanged += OnShellChanged;
            _shell.BottomPanel.PropertyChanged += (_, pe) =>
            {
                if (pe.PropertyName is nameof(BottomPanel.IsVisible) or nameof(BottomPanel.IsMaximized)) ApplyPanelRows();
                if (pe.PropertyName is nameof(BottomPanel.IsVisible) or nameof(BottomPanel.Active))
                {
                    // Opened by a command, the tab may be past the end of a row that is too narrow for all of them.
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (_shell?.BottomPanel.Active is { } open) PanelTabs.ContainerFromItem(open)?.BringIntoView();
                    }, Avalonia.Threading.DispatcherPriority.Loaded);
                }
            };
            ApplyPanelRows();
            _shell.PaletteRequested += OnPaletteRequested;
            _shell.FocusPartRequested += FocusPart;
            _shell.QuitRequested += Close;
            _shell.FullScreenRequested += on =>
            {
                if (on && WindowState != WindowState.FullScreen) _beforeFullScreen = WindowState;
                WindowState = on ? WindowState.FullScreen : _beforeFullScreen;
            };
            _shell.ActivateRequested += () =>
            {
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
            };
            _shell.SearchFocusRequested += () => Avalonia.Threading.Dispatcher.UIThread.Post(SearchPanel.FocusQuery, Avalonia.Threading.DispatcherPriority.Loaded);
            _shell.Workbench.Dialogs = this;
            _shell.Clipboard = text => Clipboard?.SetTextAsync(text) ?? Task.CompletedTask;
            ApplyColumns();
            ApplyMenuBar();
            ApplyChrome(_shell.Settings.TitleBarStyle == "native");
            Root.RowDefinitions[2].Height = new GridLength(_shell.ShowStatusBar ? 28 : 0);
            ApplyZoom(_shell.WindowZoom);
        };
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The sheet takes the keyboard when it opens (so typing does not go to the editor behind it) and gives it back.
        if (e.PropertyName == nameof(ShellViewModel.SettingsOpen) && _shell is not null)
        {
            var open = _shell.SettingsOpen;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                // The search over every setting has it, as in VS Code's Settings editor.
                if (open) this.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(n => n.Name == "SettingsSearch")?.Focus();
                else _shell.Workbench.ActiveTab?.Editor?.Focus();
            }, Avalonia.Threading.DispatcherPriority.Loaded);
        }

        if (e.PropertyName is nameof(ShellViewModel.SidebarVisible) or nameof(ShellViewModel.AssistantVisible) or nameof(ShellViewModel.ShowRail)) ApplyColumns();
        if (e.PropertyName == nameof(ShellViewModel.Settings) && _shell is not null) ApplyChrome(_shell.Settings.TitleBarStyle == "native");
        if (e.PropertyName == nameof(ShellViewModel.Settings)) ApplyMenuBar();
        if (e.PropertyName == nameof(ShellViewModel.ShowStatusBar) && _shell is not null) Root.RowDefinitions[2].Height = new GridLength(_shell.ShowStatusBar ? 28 : 0);
        if (e.PropertyName == nameof(ShellViewModel.WindowZoom) && _shell is not null) ApplyZoom(_shell.WindowZoom);
        if (e.PropertyName == nameof(ShellViewModel.PanelLocation)) ApplyPanelRows();

        // The assistant opens with the cursor in its composer (Ctrl+L, as in Cursor).
        if (e.PropertyName == nameof(ShellViewModel.AssistantVisible) && _shell is { AssistantVisible: true }) AssistantChat.FocusComposer();
    }

    /// <summary>A hidden panel gives its column back to the editor; shown again, it returns at the width it had.</summary>
    private void ApplyColumns()
    {
        if (_shell is null) return;
        var columns = Body.ColumnDefinitions;
        if (columns[SideColumn].Width.Value > 0) _sideWidth = columns[SideColumn].Width;
        if (columns[AssistantColumn].Width.Value > 0) _assistantWidth = columns[AssistantColumn].Width;
        columns[SideColumn].Width = _shell.SidebarVisible ? _sideWidth : new GridLength(0);
        columns[SideColumn + 1].Width = new GridLength(_shell.SidebarVisible ? 6 : 0);
        columns[AssistantColumn].Width = _shell.AssistantVisible ? _assistantWidth : new GridLength(0);
        columns[AssistantColumn - 1].Width = new GridLength(_shell.AssistantVisible ? 6 : 0);
        columns[0].Width = new GridLength(_shell.ShowRail ? 66 : 0); // the rail, hidden in Zen Mode
    }

    private DateTime _lastEscape;
    private WindowState _beforeFullScreen = WindowState.Normal;

    /// <summary>window.zoomLevel: everything inside the frame scaled; 1 is no transform at all, so nothing is resampled.</summary>
    private void ApplyZoom(double zoom) =>
        Zoom.LayoutTransform = Math.Abs(zoom - 1) < 0.001 ? null : new Avalonia.Media.ScaleTransform(zoom, zoom);

    /// <summary>
    /// window.titleBarStyle: the desktop's own frame (its title bar and buttons; Wicked's bar stays as a toolbar with the
    /// command center, without the caption buttons), or Wicked's drawn one.
    /// </summary>
    private void ApplyChrome(bool native)
    {
        if (native == _nativeChrome) return;
        _nativeChrome = native;
        ExtendClientAreaToDecorationsHint = !native;
        WindowDecorations = native ? WindowDecorations.Full : WindowDecorations.None;
        foreach (var button in TitleBar.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("caption"))) button.IsVisible = !native;
    }

    private bool _nativeChrome;

    /// <summary>
    /// The panel beside the editors (workbench.panel.defaultLocation): below them, or to their left or right. Hidden it takes
    /// no room, shown it has the size it was left at, maximized all of it.
    /// </summary>
    private void ApplyPanelRows()
    {
        if (_shell is null) return;
        var panel = _shell.BottomPanel;
        var side = _shell.PanelLocation is "left" or "right";
        var rows = EditorColumn.RowDefinitions;
        var columns = EditorColumn.ColumnDefinitions;
        if (!side && rows[2].Height.IsAbsolute && rows[2].Height.Value > 0 && !panel.IsMaximized) panel.Resized(rows[2].Height.Value);
        if (side && columns.Count == 3 && columns[PanelSlot()].Width is { IsAbsolute: true, Value: > 0 } width && !panel.IsMaximized) _panelWidth = width.Value;

        // The three parts in a row (bottom) or in columns (left: panel, gap, editor; right: editor, gap, panel).
        while (columns.Count < 3) columns.Add(new ColumnDefinition(0, GridUnitType.Pixel));
        int EditorAt() => side && _shell.PanelLocation == "left" ? 2 : 0;
        int PanelSlot() => _shell.PanelLocation == "left" ? 0 : 2;
        Grid.SetRow(Editor, 0);
        Grid.SetRow(DebugToolbar, 0);
        Grid.SetRow(PanelSplitter, side ? 0 : 1);
        Grid.SetRow(PanelArea, side ? 0 : 2);
        Grid.SetColumn(Editor, side ? EditorAt() : 0);
        Grid.SetColumn(DebugToolbar, side ? EditorAt() : 0);
        Grid.SetColumn(PanelSplitter, side ? 1 : 0);
        Grid.SetColumn(PanelArea, side ? PanelSlot() : 0);
        PanelSplitter.ResizeDirection = side ? Avalonia.Controls.GridResizeDirection.Columns : Avalonia.Controls.GridResizeDirection.Rows;

        var shown = panel.IsVisible;
        var editorSize = shown && panel.IsMaximized ? new GridLength(0) : GridLength.Star;
        var gap = new GridLength(shown && !panel.IsMaximized ? 6 : 0);
        var panelSize = !shown ? new GridLength(0) : panel.IsMaximized ? GridLength.Star : new GridLength(side ? _panelWidth : panel.Height);
        if (side)
        {
            rows[0].Height = GridLength.Star;
            rows[1].Height = new GridLength(0);
            rows[2].Height = new GridLength(0);
            columns[EditorAt()].Width = editorSize;
            columns[1].Width = gap;
            columns[PanelSlot()].Width = panelSize;
            columns[PanelSlot()].MinWidth = shown ? 200 : 0;
            rows[2].MinHeight = 0;
        }
        else
        {
            columns[0].Width = GridLength.Star;
            columns[1].Width = new GridLength(0);
            columns[2].Width = new GridLength(0);
            columns[2].MinWidth = 0;
            rows[0].Height = editorSize;
            rows[1].Height = gap;
            rows[2].Height = panelSize;
            rows[2].MinHeight = shown ? BottomPanel.MinHeight : 0;
        }
    }

    private double _panelWidth = 420;

    /// <summary>F6: the keyboard to the next part that is showing — the side bar, the editor, the panel, the assistant.</summary>
    private void FocusPart(int direction)
    {
        Control[] parts = [SidePanel, Editor, PanelArea, Assistant];
        var visible = parts.Where(p => p.IsEffectivelyVisible && p.Bounds.Width > 0 && p.Bounds.Height > 0).ToList();
        if (visible.Count == 0) return;
        var focused = FocusManager?.GetFocusedElement() as Visual;
        var at = visible.FindIndex(p => focused is not null && (ReferenceEquals(p, focused) || p.IsVisualAncestorOf(focused)));
        var next = visible[((at < 0 ? (direction > 0 ? -1 : 0) : at) + direction + visible.Count) % visible.Count];
        if (ReferenceEquals(next, Editor) && _shell?.Workbench.ActiveTab?.Editor is { } editor)
        {
            editor.Focus();
            return;
        }

        var target = next.GetVisualDescendants().OfType<InputElement>().FirstOrDefault(c => c.Focusable && c.IsEffectivelyVisible && c.IsEffectivelyEnabled);
        target?.Focus(NavigationMethod.Tab);
    }

    // ── Keys ─────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The keyboard is in a box that records keys (the Keyboard Shortcuts editor's): every key is its, none the window's.</summary>
    private bool IsKeyRecorder() => FocusManager?.GetFocusedElement() is StyledElement element && element.Classes.Contains("keyrecorder");

    /// <summary>
    /// The context keys a keybinding's "when" clause may name, by VS Code's names: where the keyboard is, what the active
    /// editor holds, and which parts of the window show. Null for a key Wicked does not have, which a clause reads as false.
    /// </summary>
    public string? KeyContext(string key)
    {
        static string Flag(bool on) => on ? "true" : "false";
        var focused = FocusManager?.GetFocusedElement() as Visual;
        var editor = focused as Wicked.App.Editor.CodeEditor ?? focused?.FindAncestorOfType<Wicked.App.Editor.CodeEditor>();
        switch (key)
        {
            case "isLinux": return Flag(OperatingSystem.IsLinux());
            case "isWindows": return Flag(OperatingSystem.IsWindows());
            case "isMac": return Flag(OperatingSystem.IsMacOS());
            case "terminalFocus": return Flag(focused is Terminal.TerminalView || focused?.FindAncestorOfType<Terminal.TerminalView>() is not null);
            case "filesExplorerFocus": return Flag(focused?.FindAncestorOfType<ExplorerView>() is not null);
            case "listFocus": return Flag(focused is ListBoxItem or TreeViewItem or ListBox or TreeView);
            case "textInputFocus" or "inputFocus" when focused is TextBox: return "true";
        }

        if (_shell is null) return editor?.KeyContext(key);
        switch (key)
        {
            case "inDebugMode": return Flag(_shell.Debugger.HasSession);
            case "sideBarVisible": return Flag(_shell.SidebarVisible);
            case "panelVisible": return Flag(_shell.BottomPanel.IsVisible);
            case "auxiliaryBarVisible": return Flag(_shell.AssistantVisible);
            case "inZenMode": return Flag(_shell.ZenMode);
            case "isFullscreen": return Flag(_shell.FullScreen);
            case "inQuickOpen": return Flag(_shell.QuickInput.IsOpen);
            case "explorerViewletVisible": return Flag(_shell.IsExplorer);
            case "searchViewletVisible": return Flag(_shell.IsSearch);
            case "editorIsOpen": return Flag(_shell.Workbench.ActiveTab is not null);
        }

        // What the active editor holds is asked of it even while the keyboard is elsewhere; its focus keys then say "false".
        return (editor ?? _shell.Workbench.ActiveTab?.Editor)?.KeyContext(key);
    }

    /// <summary>Keys the focused control left alone go to the workbench's commands (the editor takes its own first).</summary>
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || _shell is null || DialogLayer.IsVisible) return;

        if (_shell.Keys.Match(e) is not { } command) return;
        e.Handled = true;
        _ = RunAsync(command);
    }

    private static async Task RunAsync(WorkbenchCommand command)
    {
        try
        {
            await command.Run();
        }
        catch (Exception ex)
        {
            Log.Error($"The command {command.Id} failed", ex);
        }
    }

    private void OnPaletteRequested(string prefix) => Avalonia.Threading.Dispatcher.UIThread.Post(Palette.FocusQuery);

    private void OnCommandCenter(object? sender, RoutedEventArgs e) => _shell?.OpenPalette("");

    /// <summary>A status bar item that runs a command (its Tag): Ln/Col goes to a line, the encoding item picks one...</summary>
    private void OnStatusCommand(object? sender, RoutedEventArgs e)
    {
        if (_shell is not null && sender is Control { Tag: string id }) _ = _shell.RunCommandAsync(id);
    }

    // ── Dialogs ──────────────────────────────────────────────────────────────────────────────────

    public async Task<SaveChoice> AskChoiceAsync(string message, string detail, string first, string second)
    {
        var (saveLabel, dontSaveLabel) = (DialogSave.Content, DialogDontSave.Content);
        (DialogSave.Content, DialogDontSave.Content) = (first, second);
        try
        {
            return await AskSaveAsync(message, detail);
        }
        finally
        {
            (DialogSave.Content, DialogDontSave.Content) = (saveLabel, dontSaveLabel);
        }
    }

    public Task<SaveChoice> AskSaveAsync(string message, string detail)
    {
        _dialog?.TrySetResult(SaveChoice.Cancel);
        _dialog = new TaskCompletionSource<SaveChoice>();
        DialogMessage.Text = message;
        DialogDetail.Text = detail;
        DialogLayer.IsVisible = true;
        DialogSave.Focus();
        return _dialog.Task;
    }

    public async Task<bool> ConfirmAsync(string message, string detail, string confirm)
    {
        var saveLabel = DialogSave.Content;
        DialogSave.Content = confirm;
        DialogDontSave.IsVisible = false;
        try
        {
            return await AskSaveAsync(message, detail) == SaveChoice.Save;
        }
        finally
        {
            DialogSave.Content = saveLabel;
            DialogDontSave.IsVisible = true;
        }
    }

    public Task<string?> AskNameAsync(string prompt, string initial)
    {
        var answer = new TaskCompletionSource<string?>();
        if (_shell is null) return Task.FromResult<string?>(null);
        _shell.QuickInput.OpenPrompt(prompt, initial, text => answer.TrySetResult(text));
        Avalonia.Threading.Dispatcher.UIThread.Post(Palette.FocusQuery);
        return answer.Task;
    }

    private void Answer(SaveChoice choice)
    {
        DialogLayer.IsVisible = false;
        _dialog?.TrySetResult(choice);
        _dialog = null;
    }

    private void OnDialogSave(object? sender, RoutedEventArgs e) => Answer(SaveChoice.Save);

    private void OnDialogDontSave(object? sender, RoutedEventArgs e) => Answer(SaveChoice.DontSave);

    private void OnDialogCancel(object? sender, RoutedEventArgs e) => Answer(SaveChoice.Cancel);

    /// <summary>The desktop's folder picker (on Linux the portal's, else Avalonia's own); what it did is logged, as it varies by desktop.</summary>
    public async Task<string?> PickFolderAsync()
    {
        if (StorageProvider is not { CanPickFolder: true } storage)
        {
            Log.Warn("Folder picker: this desktop offers none");
            _shell?.Notices.Post(new Notice("folder-picker", "This desktop offers no folder picker: type the folder's path instead", NoticeKind.Warning));
            return null;
        }

        Log.Info($"Folder picker: asking {storage.GetType().Name}");
        var picked = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Open Folder", AllowMultiple = false, SuggestedStartLocation = await StartFolderAsync(storage) });
        Log.Info(picked.Count > 0 ? "Folder picker: a folder was chosen" : "Folder picker: canceled");
        return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
    }

    /// <summary>Where the folder picker opens: beside the open folder, where the user's other projects are; else the home folder.</summary>
    private async Task<IStorageFolder?> StartFolderAsync(IStorageProvider storage)
    {
        var root = _shell is { IsRemote: false } shell ? shell.Workbench.Root : null;
        var start = root is null ? null : Path.GetDirectoryName(root);
        return await storage.TryGetFolderFromPathAsync(start is { Length: > 0 } ? start : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }

    public async Task<IReadOnlyList<string>> PickFilesAsync()
    {
        if (StorageProvider is not { CanOpen: true } storage) return [];
        var picked = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Open File", AllowMultiple = true });
        return [.. picked.Select(f => f.TryGetLocalPath()).OfType<string>()];
    }

    public async Task<string?> PickSaveFileAsync(string suggestedName)
    {
        if (StorageProvider is not { CanSave: true } storage) return null;
        var picked = await storage.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "Save As", SuggestedFileName = suggestedName });
        return picked?.TryGetLocalPath();
    }

    // ── The window ───────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Closing: unsaved files are kept for next time (files.hotExit, VS Code's default) or, with it off, asked about once;
    /// the session is remembered, then the window really closes.
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_closingConfirmed || _shell is null) return;
        e.Cancel = true;
        _ = ConfirmCloseAsync();
    }

    private async Task ConfirmCloseAsync()
    {
        if (_shell is null) return;
        if (_shell.Settings.HotExit != "off") await _shell.HotExit.FlushAsync();
        else if (!await _shell.Workbench.ConfirmCloseAllAsync()) return;
        _shell.RememberWindow(_normalSize.Width, _normalSize.Height, WindowState == WindowState.Maximized || (WindowState == WindowState.FullScreen && _beforeFullScreen == WindowState.Maximized));
        var columns = Body.ColumnDefinitions;
        _shell.RememberWidths(columns[SideColumn].Width.Value > 0 ? columns[SideColumn].Width.Value : _sideWidth.Value, columns[AssistantColumn].Width.Value > 0 ? columns[AssistantColumn].Width.Value : _assistantWidth.Value);
        await _shell.SaveSessionAsync();
        await _shell.LeaveRemoteAsync();
        _closingConfirmed = true;
        Close();
    }

    private void OnMinimize(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnToggleMaximize(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        // A maximized window has no edge to resize from and no border to show.
        if (change.Property == WindowStateProperty && WindowDecorations == WindowDecorations.None)
        {
            Frame.BorderThickness = new Thickness(WindowState == WindowState.Normal ? 1 : 0);
        }
    }

    private void OnFirstOpened(object? sender, EventArgs e)
    {
        // Opened fires on every Show; this runs once.
        Opened -= OnFirstOpened;
        WindowingBackend.WindowOpened(this);
        StartupTimeline.Mark("shown");
        RequestAnimationFrame(_ => StartupTimeline.FirstFrame());
        FitToScreen();
        // On Wayland the scale arrives just after the window opens (1, then 1.5): the window is fitted again then.
        ScalingChanged += (_, _) => FitToScreen();
    }

    /// <summary>
    /// A window larger than the screen's working area (1440 × 900 on a 1080p laptop at 150%, 1280 × 720) is made to fit it,
    /// as VS Code's first window is, never smaller than the window's minimum. A maximized or full-screen window is left alone.
    /// </summary>
    internal void FitToScreen()
    {
        if (WindowState != WindowState.Normal) return;
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is not { } screen)
        {
            // Native Wayland names its screens a moment after the window opens: the window is fitted when they arrive.
            if (_waitingForAScreen) return;
            _waitingForAScreen = true;
            Log.Info("Window: no screen reported yet, so the window is fitted when one is");
            Screens.Changed += OnScreensChanged;
            return;
        }

        if (_waitingForAScreen)
        {
            _waitingForAScreen = false;
            Screens.Changed -= OnScreensChanged;
        }

        // The screen's area is in its own units at its own scaling: pixels on X11 and Windows, already logical on Wayland.
        if (Fit(new Size(Width, Height), new Size(MinWidth, MinHeight), screen.WorkingArea, screen.Scaling) is not { } fit) return;
        Log.Info($"Window: {Width} × {Height} does not fit the screen ({screen.WorkingArea} at scale {screen.Scaling}): {fit.Size.Width:0} × {fit.Size.Height:0}");
        // A Wayland window is not resized once it is on screen (the compositor owns its size): the compositor is asked to
        // maximize it, which always fits.
        if (WindowingBackend.Name == "native Wayland")
        {
            WindowState = WindowState.Maximized;
            return;
        }

        Width = fit.Size.Width;
        Height = fit.Size.Height;
        Position = fit.Position;
    }

    private bool _waitingForAScreen;

    private void OnScreensChanged(object? sender, EventArgs e) => FitToScreen();

    /// <summary>The size (in the window's units) and place (in the screen's pixels) that fit a window into a working area; null when it fits already.</summary>
    internal static (Size Size, PixelPoint Position)? Fit(Size window, Size minimum, PixelRect area, double scale)
    {
        var room = new Size(area.Width / scale, area.Height / scale);
        if (window.Width <= room.Width && window.Height <= room.Height) return null;
        var size = new Size(Math.Max(minimum.Width, Math.Min(window.Width, room.Width * 0.95)), Math.Max(minimum.Height, Math.Min(window.Height, room.Height * 0.95)));
        var position = new PixelPoint(area.X + (int)((area.Width - size.Width * scale) / 2), area.Y + (int)((area.Height - size.Height * scale) / 2));
        return (size, position);
    }
}

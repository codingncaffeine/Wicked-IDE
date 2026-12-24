using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Wicked.App.Editor;
using Wicked.App.Workbench;

namespace Wicked.App.Views;

/// <summary>One group: the tab strip and the active tab's editor (made once per tab and kept while it lives).</summary>
public partial class EditorGroupView : UserControl
{
    private EditorGroup? _group;

    public EditorGroupView()
    {
        InitializeComponent();
        TabStrip.AddHandler(PointerReleasedEvent, OnTabPointer, RoutingStrategies.Bubble, handledEventsToo: true);
        InitDrag();
        TabStrip.ContextRequested += OnTabContext;
        AddHandler(GotFocusEvent, (_, _) => _group?.Workbench.Focus(_group), handledEventsToo: true);
        // Out of the window, the view lets go of its editor so another view may show it, and of the file whose symbols it followed.
        DetachedFromVisualTree += (_, _) =>
        {
            Host.Content = null;
            FollowSymbols(null);
            FollowPath(null);
        };
        AttachedToVisualTree += (_, _) => _ = ShowActiveAsync();
        DataContextChanged += (_, _) =>
        {
            if (_group is not null) _group.PropertyChanged -= OnGroupChanged;
            _group = DataContext as EditorGroup;
            if (_group is not null)
            {
                _group.PropertyChanged += OnGroupChanged;
                _group.Workbench.RecentFolders.CollectionChanged += (_, _) =>
                {
                    if (_group?.Active is null) ShowRecent();
                };
                _group.Workbench.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(Wicked.App.Workbench.Workbench.Root)) ShowRecent();
                };
                _group.Workbench.SettingsChanged += () => ShowCrumbs(_group?.Active);
                _group.Workbench.Groups.CollectionChanged += (_, _) => Welcome.IsVisible = ShowsWelcome();
            }
            _ = ShowActiveAsync();
        };
    }

    private void OnGroupChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditorGroup.Active)) _ = ShowActiveAsync();
    }

    /// <summary>The welcome shows once, in the first group; another empty group (a split with nothing in it yet) stays clear.</summary>
    private bool ShowsWelcome() => _group is { Active: null } g && g.Workbench.Groups.FirstOrDefault() == g;

    /// <summary>Puts the active tab's editor in the host and gives it the keyboard.</summary>
    private async Task ShowActiveAsync()
    {
        var tab = _group?.Active;
        Welcome.IsVisible = ShowsWelcome();
        ShowCrumbs(tab);
        if (tab is null) ShowRecent();
        if (tab is null)
        {
            Host.Content = null;
            FindBar.IsVisible = false;
            return;
        }

        if (tab.CustomView is { } custom)
        {
            Adopt(custom);
            FindBar.IsVisible = false;
            return;
        }

        var services = await EditorServices.Ready;
        if (_group?.Active != tab) return;
        var fresh = tab.Editor is null;
        var editor = tab.EditorFor(services, _group.Workbench.Settings, _group.Workbench.Snippets);
        if (fresh)
        {
            var bench = _group.Workbench;
            editor.LostFocus += (_, _) => bench.EditorLostFocus(tab);
            editor.ContextMenuItems = () => Shell is { } shell ? Wicked.App.Shell.MenuBuilder.Build(shell, shell.EditorContextMenu()) : [];
        }

        Adopt(editor);
        ShowFind(editor);
        // Focus once the editor is in the window: a control not yet attached ignores Focus() without a word. Only the active
        // group's: when the grid is drawn again every group shows its editor, and the keyboard stays where it was.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_group?.Active == tab && _group.Workbench.ActiveGroup == _group && tab.FocusOnShow) editor.Focus();
            tab.FocusOnShow = true; // only the open that asked keeps the keyboard where it was

        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>The find widget belongs to the editor shown: it follows its open state and its query.</summary>
    private void ShowFind(CodeEditor editor)
    {
        if (_findOf is not null) _findOf.PropertyChanged -= OnFindChanged;
        _findOf = editor.Find;
        _findOf.PropertyChanged += OnFindChanged;
        FindBar.DataContext = _findOf;
        FindBar.IsVisible = _findOf.IsOpen;
    }

    private FindViewModel? _findOf;

    private void OnFindChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FindViewModel.IsOpen) && _findOf is not null) FindBar.IsVisible = _findOf.IsOpen;
    }

    private EditorTab? _pathOf;

    /// <summary>The tab whose path the crumbs show: when the file is renamed or saved under another name, they say the new one.</summary>
    private void FollowPath(EditorTab? tab)
    {
        if (ReferenceEquals(tab, _pathOf)) return;
        if (_pathOf is not null) _pathOf.PropertyChanged -= OnCrumbPathChanged;
        _pathOf = tab;
        if (tab is not null) tab.PropertyChanged += OnCrumbPathChanged;
    }

    private void OnCrumbPathChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditorTab.Path) && ReferenceEquals(sender, _group?.Active)) ShowCrumbs(_group?.Active);
    }

    /// <summary>The active file's place in the folder: one crumb per folder, the file last.</summary>
    private void ShowCrumbs(EditorTab? tab)
    {
        FollowPath(tab);
        var root = _group?.Workbench.Root;
        var path = tab?.Path;
        Crumbs.IsVisible = path is not null && _group?.Workbench.Settings.Breadcrumbs != false;
        if (path is null)
        {
            FollowSymbols(null);
            return;
        }

        var relative = root is not null && path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? Path.GetRelativePath(root, path) : path;
        var parts = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var items = new List<Control>();
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0) items.Add(CrumbSeparator());
            items.Add(new TextBlock { Text = parts[i], Classes = { i == parts.Length - 1 ? "crumb-last" : "crumb" } });
        }

        _pathCrumbs = items;
        _symbolsShown = null;
        FollowSymbols(Crumbs.IsVisible ? tab : null);
    }

    private Shell.Icon CrumbSeparator() => new() { Data = (Avalonia.Media.Geometry?)this.FindResource("Icon.ChevronRight"), Size = 12, Classes = { "crumbsep" } };

    // ── The symbols around the cursor, after the file in the breadcrumbs ─────────────────────────

    private List<Control> _pathCrumbs = [];
    private EditorTab? _symbolsOf;
    private Wicked.App.Language.LanguageFeatures? _symbolSource;
    private IReadOnlyList<Wicked.Core.Lsp.DocumentSymbol> _symbols = [];
    private string? _symbolsShown;
    private CancellationTokenSource? _symbolsAsked;
    private Avalonia.Threading.DispatcherTimer? _symbolsSettle;

    /// <summary>
    /// The breadcrumbs go on past the file: the class, then the method the cursor is in, as the file's language server
    /// names them. They follow the cursor, are read again a moment after typing stops, and each is a button that lists the
    /// symbols at its level. A tab the view no longer shows is let go of (null: every tab).
    /// </summary>
    private void FollowSymbols(EditorTab? tab)
    {
        if (!ReferenceEquals(_symbolsOf, tab))
        {
            if (_symbolsOf is { } left)
            {
                left.Document.SelectionsChanged -= DrawCrumbs;
                left.Document.Changed -= OnCrumbFileEdited;
            }

            if (_symbolSource is not null) _symbolSource.ServerReady -= OnCrumbServerReady;
            _symbolsSettle?.Stop();
            _symbolsAsked?.Cancel();
            _symbolsOf = tab;
            _symbols = [];
            _symbolSource = tab is null ? null : Shell?.Language;
            if (tab is not null)
            {
                tab.Document.SelectionsChanged += DrawCrumbs;
                tab.Document.Changed += OnCrumbFileEdited;
                if (_symbolSource is not null) _symbolSource.ServerReady += OnCrumbServerReady;
            }
        }

        DrawCrumbs();
        if (tab is not null) _ = ReadSymbolsAsync();
    }

    private void OnCrumbServerReady(Wicked.Editor.Model.Document document)
    {
        if (ReferenceEquals(_symbolsOf?.Document, document)) _ = ReadSymbolsAsync();
    }

    private void OnCrumbFileEdited(Wicked.Editor.Model.DocumentChange change)
    {
        _symbolsSettle ??= MakeSettle();
        _symbolsSettle.Stop();
        _symbolsSettle.Start();

        Avalonia.Threading.DispatcherTimer MakeSettle()
        {
            var timer = new Avalonia.Threading.DispatcherTimer(Avalonia.Threading.DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(600) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                _ = ReadSymbolsAsync();
            };
            return timer;
        }
    }

    private async Task ReadSymbolsAsync()
    {
        if (_symbolsOf is not { } tab || _symbolSource is not { } source) return;
        _symbolsAsked?.Cancel();
        var asked = _symbolsAsked = new CancellationTokenSource();
        var symbols = await source.DocumentSymbolsAsync(tab, asked.Token);
        if (asked.IsCancellationRequested || !ReferenceEquals(_symbolsOf, tab)) return;
        _symbols = symbols;
        DrawCrumbs();
    }

    /// <summary>The path's crumbs, then one for each symbol around the cursor. Drawn again only when they differ.</summary>
    private void DrawCrumbs()
    {
        var tab = _symbolsOf;
        var steps = tab is null || _symbols.Count == 0 ? [] : Wicked.App.Language.SymbolPath.At(_symbols, Wicked.App.Language.LspText.PositionOf(tab.Document.Text, tab.Document.Primary.Active));
        var shown = string.Join('\u001f', steps.Select(s => $"{s.Symbol.Kind}:{s.Symbol.Name}"));
        if (shown == _symbolsShown) return;
        _symbolsShown = shown;
        var items = new List<Control>(_pathCrumbs);
        foreach (var step in steps)
        {
            items.Add(CrumbSeparator());
            var crumb = new Button
            {
                Classes = { "crumb" },
                Tag = step,
                Content = new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    Spacing = 4,
                    Children =
                    {
                        new Shell.Icon { Data = (Avalonia.Media.Geometry?)this.FindResource(Wicked.App.Language.OutlineRow.IconFor(step.Symbol.Kind)), Size = 12 },
                        new TextBlock { Text = step.Symbol.Name, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center },
                    },
                },
            };
            Avalonia.Automation.AutomationProperties.SetName(crumb, step.Symbol.Name);
            ToolTip.SetTip(crumb, $"{Wicked.App.Language.LanguageFeatures.KindName(step.Symbol.Kind)} {step.Symbol.Name}: click for the symbols beside it");
            crumb.Click += OnSymbolCrumb;
            items.Add(crumb);
        }

        CrumbList.ItemsSource = items;
    }

    /// <summary>A symbol in the breadcrumbs was clicked: the symbols at its level are listed, itself marked, and the one picked is gone to.</summary>
    private void OnSymbolCrumb(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Wicked.App.Language.SymbolStep step } || Shell is not { } shell || _symbolsOf?.Path is not { } path) return;
        var items = step.Level.Select(s => new Wicked.App.ViewModels.QuickItem(s.Name, s.Detail ?? Wicked.App.Language.LanguageFeatures.KindName(s.Kind), "",
            () => shell.Language.OpenLocation is { } open ? open(path, s.SelectionRange) : Task.CompletedTask)).ToList();
        shell.ShowList("Go to a symbol beside " + step.Symbol.Name, items, Math.Max(0, step.Level.ToList().IndexOf(step.Symbol)));
    }

    /// <summary>The welcome page's recent folders: a click opens one.</summary>
    private void ShowRecent()
    {
        var bench = _group?.Workbench;
        var folders = bench?.RecentFolders.ToList() ?? [];
        Recent.IsVisible = folders.Count > 0 && bench?.Root is null;
        RecentList.ItemsSource = folders.Select(folder =>
        {
            var button = new Button { Classes = { "recent" }, Tag = folder, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
            button.Content = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar)) },
                    new TextBlock { Text = Path.GetDirectoryName(folder) ?? "", Classes = { "muted" }, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis },
                },
            };
            button.Click += (_, _) =>
            {
                if (bench is not null) _ = bench.OpenFolderAsync(folder);
            };
            return button;
        }).ToList();
    }

    /// <summary>A tab's right-click menu (closing, paths, pinning, splitting), for the tab under the pointer.</summary>
    private void OnTabContext(object? sender, ContextRequestedEventArgs e)
    {
        if (_group is null || Shell is not { } shell || TabAt(e.Source) is not { } tab) return;
        new ContextMenu { ItemsSource = Wicked.App.Shell.MenuBuilder.Build(shell, shell.TabContextMenu(tab, _group)), Placement = PlacementMode.Pointer }.Open(TabStrip);
        e.Handled = true;
    }

    private void OnTabPointer(object? sender, PointerReleasedEventArgs e)
    {
        if (FinishDrag(e)) return;
        if (_group is null || e.Source is not Avalonia.Visual source) return;
        var tabBorder = source.FindAncestorOfType<Border>(includeSelf: true);
        while (tabBorder is not null && !tabBorder.Classes.Contains("tab")) tabBorder = tabBorder.FindAncestorOfType<Border>();
        if (tabBorder?.Tag is not EditorTab tab) return;
        if (e.InitialPressMouseButton == MouseButton.Middle && !tab.IsPinned) _ = _group.Workbench.CloseAsync(tab, _group);
        else if (e.InitialPressMouseButton == MouseButton.Left && source.FindAncestorOfType<Button>(includeSelf: true) is null) _group.Activate(tab);
    }

    // The welcome page's two ways to start: the window's commands, so they behave as the palette's New Project and Ctrl+K Ctrl+O do.
    private void OnWelcomeNewProject(object? sender, RoutedEventArgs e) => _ = Shell?.Commands.First(c => c.Id == "wicked.newProject").Run();

    private void OnWelcomeOpenFolder(object? sender, RoutedEventArgs e) => _ = Shell?.Commands.First(c => c.Id == "workbench.action.files.openFolder").Run();

    private void OnWelcomeGetStarted(object? sender, RoutedEventArgs e) => Shell?.ShowGetStarted();

    private Wicked.App.ViewModels.ShellViewModel? Shell => TopLevel.GetTopLevel(this)?.DataContext as Wicked.App.ViewModels.ShellViewModel;

    /// <summary>
    /// Shows a tab's editor (or view) here; one moved from another group may still be in that group's host for a moment,
    /// and a control can have one parent, so it is taken from there first.
    /// </summary>
    private void Adopt(Control content)
    {
        if (content.Parent is ContentControl { } other && other != Host) other.Content = null;
        Host.Content = content;
    }

    private void OnClose(object? sender, RoutedEventArgs e)
    {
        if (_group is not null && (sender as Button)?.Tag is EditorTab tab) _ = _group.Workbench.CloseAsync(tab, _group);
        e.Handled = true;
    }

    private void OnUnpin(object? sender, RoutedEventArgs e)
    {
        if (_group is not null && (sender as Button)?.Tag is EditorTab tab) _group.SetPinned(tab, false);
        e.Handled = true;
    }
}

using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Wicked.App.Editor;
using Wicked.App.Shell;
using Wicked.App.Workbench;
using Wicked.Core;
using Wicked.Core.Lsp;
using Wicked.Core.Settings;
using Wicked.Editor.Features;
using Wicked.Editor.Model;
using Wicked.Editor.Text;
using Bench = Wicked.App.Workbench.Workbench;

namespace Wicked.App.Language;

/// <summary>
/// The language servers as the window uses them (Phase 9): a <see cref="LanguageServerHost"/> per folder, every open file
/// of a served language kept in step with its server, the diagnostics drawn in the editors and listed in Problems, and
/// the requests the editor features make (completion, hover, go to, rename, format, …). Lives on the UI thread; every
/// conversion of a server's answer runs on a worker and posts its result.
/// </summary>
public sealed partial class LanguageFeatures : ObservableObject, IAsyncDisposable
{
    public const string DiagnosticsLayer = "diagnostics";

    private readonly Bench _bench;
    private readonly WickedPaths _paths;
    private readonly OutputLog _output;
    private readonly NoticeBoard _notices;
    private readonly Action<Action> _post;
    private readonly Dictionary<string, LanguageServerHost> _hosts = new(StringComparer.Ordinal);
    private readonly Dictionary<Document, LanguageDocument> _documents = [];
    private WickedSettings _settings = new();
    private readonly HashSet<string> _toldMissing = [];

    public LanguageFeatures(Bench bench, WickedPaths paths, OutputLog output, NoticeBoard notices, Action<Action>? post = null)
    {
        _bench = bench;
        _paths = paths;
        _output = output;
        _notices = notices;
        _post = post ?? (a => Dispatcher.UIThread.Post(a));
        Messages = new ServerMessages(notices, ChannelName);
        Problems = new ProblemsViewModel(this);
        References = new ReferencesViewModel((path, line, column, endLine, endColumn) =>
            OpenLocation?.Invoke(path, new Wicked.Core.Lsp.Range(new Position(line, column), new Position(endLine, endColumn))) ?? Task.CompletedTask);
        bench.TabOpened += OnTabOpened;
        bench.TabClosed += OnTabClosed;
        bench.TabLanguageChanged += OnTabLanguageChanged;
        // Files that change on disk, straight from the watcher's thread to the servers that asked to hear of them.
        bench.PathEvent += (path, kind) =>
        {
            var type = kind switch
            {
                WatcherChangeTypes.Created => FileChangeType.Created,
                WatcherChangeTypes.Deleted => FileChangeType.Deleted,
                _ => FileChangeType.Changed,
            };
            foreach (var host in Volatile.Read(ref _watching))
            {
                if (IsUnder(path, host.Root)) host.FileChanged(path, type);
            }
        };
        bench.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Bench.ActiveTab)) ShowStatus();
        };
        bench.Saved += tab =>
        {
            if (_documents.TryGetValue(tab.Document, out var doc)) doc.Saved();
        };
        bench.BeforeSave = BeforeSaveAsync;
    }

    public ProblemsViewModel Problems { get; }

    /// <summary>What the servers tell and ask the user, as notices.</summary>
    public ServerMessages Messages { get; }

    /// <summary>A problem's "Fix" or "Explain" in its hover card, handed to the assistant (the shell sets it).</summary>
    public Action<Wicked.App.Editor.CodeEditor, Diagnostic, string>? ProblemAction { get; set; }

    /// <summary>Where Wicked installs servers of its own (the installer writes here; the locator looks here first).</summary>
    public string ServersFolder => Path.Combine(_paths.Data, "servers");

    /// <summary>The active file's language help in the status bar: the server's name, what it is doing, or that there is none.</summary>
    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private string _statusTip = "";

    /// <summary>The active file's language has a server Wicked knows, and it is not installed.</summary>
    [ObservableProperty]
    private bool _statusIsMissing;

    /// <summary>What a click on the status goes to: the install, or the server's own messages.</summary>
    public string? StatusRoute { get; private set; }

    /// <summary>Each server's last state, by its id.</summary>
    private readonly Dictionary<string, ServerStatus> _statuses = new(StringComparer.Ordinal);

    /// <summary>Whether the offer of a server was turned down, and how that is remembered; the shell sets both.</summary>
    public Func<string, bool> IsDeclined { get; set; } = _ => false;

    public Action<string> Decline { get; set; } = _ => { };

    /// <summary>Notices this class posts start with this, then the server's id.</summary>
    public const string NoticePrefix = "lsp:";

    /// <summary>Servers for files that read well without one: said in the status bar only, never as an offer.</summary>
    private static readonly HashSet<string> Minor = ["json", "html", "css", "yaml", "marksman", "taplo", "dockerfile", "cmake", "bash-language-server"];

    /// <summary>What a server is for, in the words of the person writing the code.</summary>
    public static string LanguageName(LanguageServerSpec spec) => spec.Id switch
    {
        "clangd" => "C and C++",
        "rust-analyzer" => "Rust",
        "csharp-ls" => "C#",
        "pyright" => "Python",
        "typescript" => "JavaScript and TypeScript",
        "typescript-language-server" => "JavaScript and TypeScript (projects on TypeScript 6 or earlier)",
        "gopls" => "Go",
        "bash-language-server" => "Shell script",
        "marksman" => "Markdown",
        "taplo" => "TOML",
        "zls" => "Zig",
        "jdtls" => "Java",
        "intelephense" => "PHP",
        "ruby-lsp" => "Ruby",
        _ => spec.Name,
    };

    public void ApplySettings(WickedSettings settings)
    {
        var serversChanged = !Equals(settings.Servers, _settings.Servers) || settings.LanguageServers != _settings.LanguageServers;
        // Called after the editor services take the settings' code colors (and again by a theme preview).
        var recolor = PaletteIsStale || settings.SemanticHighlighting != _settings.SemanticHighlighting;
        _settings = settings;
        if (recolor)
        {
            foreach (var tab in _bench.AllTabs) _ = UiFor(tab.Editor)?.RefreshSemanticAsync();
        }

        if (!serversChanged) return;
        foreach (var host in _hosts.Values) host.Disabled = DisabledServers();
    }

    public WickedSettings Settings => _settings;

    private HashSet<string> DisabledServers() =>
        _settings.Servers is { } servers ? [.. servers.Where(kv => !kv.Value.Enabled).Select(kv => kv.Key)] : [];

    // ── Documents ────────────────────────────────────────────────────────────────────────────────

    /// <summary>The language-server side of a tab's document, when its language has a server.</summary>
    public LanguageDocument? DocumentFor(Document document) => _documents.GetValueOrDefault(document);

    /// <summary>A document's server has started and knows the document: what was asked of it too early can be asked again (the breadcrumb's symbols).</summary>
    public event Action<Document>? ServerReady;

    public LanguageDocument? DocumentFor(EditorTab tab) => DocumentFor(tab.Document);

    private void OnTabOpened(EditorTab tab)
    {
        tab.EditorCreated += editor => OnEditorCreated(tab, editor);
        if (tab.Editor is { } made) OnEditorCreated(tab, made);
        OpenDocument(tab);
    }

    /// <summary>Change Language Mode: the document leaves its old language's server and joins the new one's.</summary>
    private void OnTabLanguageChanged(EditorTab tab)
    {
        OnTabClosed(tab);
        OpenDocument(tab);
        ShowStatus();
    }

    private void OpenDocument(EditorTab tab)
    {
        if (!_settings.LanguageServers || tab.Path is not { } path || tab.Language is not { } language) return;
        if (_documents.TryGetValue(tab.Document, out var known))
        {
            known.Tabs++;
            return;
        }

        if (!LanguageServerCatalog.For(language.Id).Any()) return;
        var host = HostFor(path);
        var doc = new LanguageDocument(tab.Document, path, language.Id) { Tabs = 1 };
        _documents[tab.Document] = doc;
        tab.Document.Changed += doc.Changed;
        _ = Task.Run(async () =>
        {
            var client = await host.ClientForAsync(language.Id).ConfigureAwait(false);
            _post(() =>
            {
                if (_documents.GetValueOrDefault(tab.Document) != doc) return;
                doc.Bind(client);
                if (client is null) return;
                ServerReady?.Invoke(doc.Document);
                ShowDiagnostics(doc);
                foreach (var editor in EditorsOf(doc.Document))
                {
                    _ = UiFor(editor)?.RefreshSemanticAsync();
                    _ = UiFor(editor)?.RefreshInlayHintsAsync();
                }
            });
        });
    }

    private void OnTabClosed(EditorTab tab)
    {
        if (!_documents.TryGetValue(tab.Document, out var doc) || --doc.Tabs > 0) return;
        _documents.Remove(tab.Document);
        tab.Document.Changed -= doc.Changed;
        _ = doc.DisposeAsync().AsTask();
    }

    /// <summary>A tab's editor made after its document opened (a background tab shown): it gets the marks already known.</summary>
    private void OnEditorCreated(EditorTab tab, CodeEditor editor)
    {
        editor.LanguageService = this;
        AttachUi(tab, editor);
        if (!_documents.TryGetValue(tab.Document, out var doc)) return;
        ShowDiagnostics(doc);
        if (doc.Client is null) return;
        _ = UiFor(editor)?.RefreshSemanticAsync();
        _ = UiFor(editor)?.RefreshInlayHintsAsync();
    }

    /// <summary>
    /// The texts word-based suggestions draw from, by editor.wordBasedSuggestions: this document, the open documents of its
    /// language (matchingDocuments, the default), or every open document.
    /// </summary>
    internal IReadOnlyList<Wicked.Editor.Text.Rope> WordSources(Document document, string mode)
    {
        if (mode == "currentDocument") return [document.Text];
        var language = _bench.AllTabs.FirstOrDefault(t => ReferenceEquals(t.Document, document))?.Language?.Id;
        var others = _bench.AllTabs.Where(t => !ReferenceEquals(t.Document, document) && t.Path is not null && (mode == "allDocuments" || t.Language?.Id == language))
            .Select(t => t.Document).Distinct().Select(d => d.Text);
        return [document.Text, .. others];
    }

    /// <summary>The editors that show a document (one per tab, a split shows it twice).</summary>
    internal IEnumerable<CodeEditor> EditorsOf(Document document) =>
        _bench.AllTabs.Where(t => ReferenceEquals(t.Document, document) && t.Editor is not null).Select(t => t.Editor!);

    // ── Hosts ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Wicked's own files and their schemas (settings.json, keybindings.json), for the JSON server; set once they are written.</summary>
    public IReadOnlyList<(string File, string Schema)> SchemaFiles { get; set; } = [];

    /// <summary>
    /// A server's command with the user's settings for it (<c>lsp.servers.&lt;id&gt;.settings</c>, its workspace/configuration);
    /// the JSON server also learns the schemas of Wicked's own files, as VS Code's does.
    /// </summary>
    private LanguageServerCommand ConfigureServer(LanguageServerSpec spec, LanguageServerCommand command) => Configured(spec, command, _settings, SchemaFiles);

    public static LanguageServerCommand Configured(LanguageServerSpec spec, LanguageServerCommand command, WickedSettings settings, IReadOnlyList<(string File, string Schema)> schemas)
    {
        var user = settings.Servers?.GetValueOrDefault(spec.Id)?.Settings;
        if (spec.Id != "json") return user is null ? command : command with { Settings = user };
        return command with
        {
            Settings = JsonSchemas.ServerSettings(user, schemas),
            InitializationOptions = command.InitializationOptions ?? JsonSchemas.ServerInitializationOptions,
        };
    }

    /// <summary>The host for a file: the open folder's when the file is inside it, else one for the file's own folder.</summary>
    private LanguageServerHost HostFor(string path)
    {
        // A library's source on the other side belongs to the project that led to it.
        var root = _bench.Root is { } r && (IsUnder(path, r) || Wicked.Core.Remote.RemoteFolders.For(path)?.Local == r) ? r : Path.GetDirectoryName(path)!;
        if (_hosts.TryGetValue(root, out var host)) return host;
        var commands = _settings.Servers?.Where(kv => kv.Value.Command is { Count: > 0 })
            .ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value.Command!);
        host = new LanguageServerHost(root, new ServerLocator(ServersFolder, userCommands: commands), Path.Combine(_paths.Logs, "lsp")) { Disabled = DisabledServers() };
        host.DiagnosticsChanged += uri => OnDiagnosticsChanged(host, uri);
        host.StatusChanged += status =>
        {
            // Here and now, not when the window gets to it: what the server says while it starts must not be taken for old.
            if (status.State == ServerState.Starting) Messages.Forget(status.ServerId);
            _post(() => OnStatus(status));
        };
        host.Output += (id, line) => _output.Write(ChannelName(id), line);
        host.ShowMessage = Messages.ShowAsync;
        host.Restarted += (id, client) => _post(() => Rebind(host, id, client));
        host.Configure = ConfigureServer;
        host.ApplyEdit = edit =>
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _post(() => _ = ApplyWorkspaceEditAsync(edit).ContinueWith(t => done.TrySetResult(t.IsCompletedSuccessfully && t.Result), TaskScheduler.Default));
            return done.Task;
        };
        _hosts[root] = host;
        Volatile.Write(ref _watching, [.. _hosts.Values]);
        return host;
    }

    /// <summary>The hosts as the watcher's thread reads them (the dictionary belongs to the UI thread).</summary>
    private LanguageServerHost[] _watching = [];

    /// <summary>Ends the servers of folders that are no longer reachable.</summary>
    public async Task CloseHostsAsync(Func<string, bool> which)
    {
        foreach (var (root, host) in _hosts.Where(h => which(h.Key)).ToList())
        {
            _hosts.Remove(root);
            Volatile.Write(ref _watching, [.. _hosts.Values]);
            foreach (var status in host.Statuses) Messages.Forget(status.ServerId);
            await host.DisposeAsync();
        }
    }

    private static bool IsUnder(string path, string root)
    {
        var full = Path.GetFullPath(root);
        if (!full.EndsWith(Path.DirectorySeparatorChar)) full += Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(full, StringComparison.Ordinal);
    }

    private static string ChannelName(string serverId) => LanguageServerCatalog.ById(serverId)?.Name is { } name ? $"{name} (language server)" : serverId;

    /// <summary>A server that came back: every document it served opens in it again.</summary>
    private void Rebind(LanguageServerHost host, string serverId, LanguageClient client)
    {
        foreach (var doc in _documents.Values)
        {
            if (host.Pick(doc.LanguageId)?.Spec.Id != serverId || HostFor(doc.Path) != host) continue;
            doc.Bind(client);
            ServerReady?.Invoke(doc.Document);
        }
    }

    private void OnStatus(ServerStatus status)
    {
        _statuses[status.ServerId] = status;
        ShowStatus();
        var key = NoticePrefix + status.ServerId;
        switch (status.State)
        {
            case ServerState.Missing:
                // Offered once a session, and it stays until it is answered: without the server there is no completion, no
                // error checking and no Go to Definition, which nothing else on the screen says.
                if (LanguageServerCatalog.ById(status.ServerId) is { } spec && !Minor.Contains(spec.Id) && !IsDeclined(spec.Id) && _toldMissing.Add(spec.Id)) Offer(spec, status.Detail);
                break;
            case ServerState.Failed:
                _notices.Post(new Notice(key, status.Detail ?? $"{status.Name} stopped", NoticeKind.Error, $"output/{ChannelName(status.ServerId)}"));
                break;
            default:
                _notices.Clear(key);
                break;
        }
    }

    /// <summary>The offer to install a server Wicked can install; for one it cannot, what is needed, in passing.</summary>
    private void Offer(LanguageServerSpec spec, string? detail) => _ = Task.Run(() => LanguageServerInstaller.MissingTool(spec)).ContinueWith(t => _post(() =>
    {
        var language = LanguageName(spec);
        var remote = _bench.Root is { } root && Wicked.Core.Remote.RemoteFolders.For(root) is not null;
        _notices.Post(remote || t.Result is not null
            ? new Notice(NoticePrefix + spec.Id, remote ? detail ?? "" : $"No completion or error checking for {language}: {t.Result}", NoticeKind.Info, $"lsp/install/{spec.Id}")
            : new Notice(NoticePrefix + spec.Id, $"Add code completion for {language}?", NoticeKind.Action, $"lsp/install/{spec.Id}",
                Actions: [new("update", "Install"), new("dismiss", "Not now")],
                Detail: $"Wicked installs {spec.Name} into its own folder. It also checks your code for errors as you type, and gives you Go to Definition, Rename and quick fixes."));
    }), TaskScheduler.Default);

    /// <summary>The status bar speaks for the active file: a server another file uses says nothing about this one.</summary>
    private void ShowStatus()
    {
        var language = _bench.ActiveTab?.Language?.Id;
        var status = language is null || !_settings.LanguageServers ? null
            : LanguageServerCatalog.For(language).Select(s => _statuses.GetValueOrDefault(s.Id)).Where(s => s is not null).OrderBy(s => s!.State == ServerState.Missing).FirstOrDefault();
        var name = status is not null && LanguageServerCatalog.ById(status.ServerId) is { } spec ? LanguageName(spec) : status?.Name;
        var missing = status?.State == ServerState.Missing;
        StatusIsMissing = missing && !Minor.Contains(status!.ServerId); // said in color only where it matters to the work
        StatusRoute = status is null ? null : missing ? $"lsp/install/{status.ServerId}" : $"output/{ChannelName(status.ServerId)}";
        StatusText = status?.State switch
        {
            ServerState.Running => status.IsLoading ? $"{name}: loading…" : status.Name,
            ServerState.Starting => $"{status.Name}: starting…",
            ServerState.Failed => $"{status.Name}: stopped",
            ServerState.Missing => $"Set up {name}",
            _ => "",
        };
        StatusTip = status?.State switch
        {
            ServerState.Missing => $"There is no completion or error checking for {name} yet. Click to add it.",
            null => "",
            ServerState.Running when status.IsLoading => $"{status.Name} is still reading the project. Completion and error checking for {name} start when it is done.",
            _ => $"{status.Name} checks and completes {name} files. Click to see its messages.",
        };
    }

    /// <summary>Restart Language Server: the active file's server stopped and started fresh, its documents opened again.</summary>
    public async Task RestartAsync(EditorTab? tab)
    {
        if (tab?.Path is not { } path || tab.Language is not { } language) return;
        var host = HostFor(path);
        if (host.Pick(language.Id) is not { } pick) return;
        await host.RestartAsync(pick.Spec.Id);
        var client = await Task.Run(() => host.ClientForAsync(language.Id));
        Rebind(host, pick.Spec.Id, client!);
    }

    // ── Diagnostics ──────────────────────────────────────────────────────────────────────────────

    private void OnDiagnosticsChanged(LanguageServerHost host, string uri)
    {
        var found = host.DiagnosticsFor(uri);
        _post(() =>
        {
            Problems.Set(uri, found);
            if (LspPaths.ToPath(uri) is not { } path) return;
            var doc = _documents.Values.FirstOrDefault(d => string.Equals(Path.GetFullPath(d.Path), Path.GetFullPath(path), StringComparison.Ordinal));
            if (doc is not null) ShowDiagnostics(doc, found);
        });
    }

    /// <summary>A document's problems as marks in its editors: worked out on a worker against the text they are about.</summary>
    private void ShowDiagnostics(LanguageDocument doc, DocumentDiagnostics? found = null)
    {
        found ??= _hosts.Values.Select(h => h.DiagnosticsFor(doc.Uri)).FirstOrDefault(d => d is not null);
        var items = found?.Items ?? [];
        // The version the server worked on; without one, the newest text it has.
        var (version, text) = found?.Version is int v && doc.TextAt(v) is { } at ? (v, at) : doc.Latest;
        _ = Task.Run(() => MarksFor(text, items)).ContinueWith(t => _post(() =>
        {
            if (!t.IsCompletedSuccessfully) return;
            foreach (var editor in EditorsOf(doc.Document)) editor.SetDecorations(DiagnosticsLayer, t.Result, version);
        }), TaskScheduler.Default);
    }

    internal static DecorationSet MarksFor(Rope text, IReadOnlyList<Diagnostic> items)
    {
        var ranges = new List<RangeDecoration>(items.Count);
        foreach (var d in items)
        {
            var (start, end) = LspText.OffsetsOf(text, d.Range);
            var style = d.Severity switch
            {
                DiagnosticSeverity.Warning => RangeStyle.Warning,
                DiagnosticSeverity.Information => RangeStyle.Info,
                DiagnosticSeverity.Hint => RangeStyle.Hint,
                _ => RangeStyle.Error,
            };
            ranges.Add(new RangeDecoration(start, end, style));
            if (d.Tags is { } tags)
            {
                if (tags.Contains(1)) ranges.Add(new RangeDecoration(start, end, RangeStyle.Unnecessary));
                if (tags.Contains(2)) ranges.Add(new RangeDecoration(start, end, RangeStyle.Deprecated));
            }
        }

        return DecorationSet.OfRanges(ranges);
    }

    /// <summary>The problems at an offset of a document, for the hover and the quick fixes (worst first).</summary>
    public IReadOnlyList<Diagnostic> DiagnosticsAt(LanguageDocument doc, int offset)
    {
        var found = _hosts.Values.Select(h => h.DiagnosticsFor(doc.Uri)).FirstOrDefault(d => d is not null);
        if (found is null) return [];
        var text = found.Version is int v && doc.TextAt(v) is { } at ? at : doc.Document.Text;
        return [.. found.Items.Where(d =>
        {
            var (s, e) = LspText.OffsetsOf(text, d.Range);
            return offset >= s && offset <= Math.Max(e, s + 1);
        }).OrderBy(d => d.Severity ?? DiagnosticSeverity.Error)];
    }

    /// <summary>All the problems of a document, for code actions over a range.</summary>
    public IReadOnlyList<Diagnostic> DiagnosticsOf(LanguageDocument doc) =>
        _hosts.Values.Select(h => h.DiagnosticsFor(doc.Uri)).FirstOrDefault(d => d is not null)?.Items ?? [];

    /// <summary>Installs a server into Wicked's folder, its progress in the Output panel, then opens the waiting files in it.</summary>
    public async Task InstallAsync(LanguageServerSpec spec)
    {
        var channel = ChannelName(spec.Id);
        var key = $"lsp:install:{spec.Id}";
        _notices.Clear(NoticePrefix + spec.Id);
        _notices.Post(new Notice(key, $"Setting up {LanguageName(spec)}…", NoticeKind.Progress, $"output/{channel}"));
        var installer = new LanguageServerInstaller(Wicked.Core.Http.WickedHttp.Shared, ServersFolder);
        try
        {
            await Task.Run(() => installer.InstallAsync(spec, new Progress<string>(line => _output.Write(channel, line))));
            _notices.Post(new Notice(key, $"{LanguageName(spec)} is set up", NoticeKind.Success));
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
        {
            _output.Write(channel, ex.Message);
            _notices.Post(new Notice(key, $"{spec.Name} was not installed: {ex.Message}", NoticeKind.Error, $"output/{channel}"));
            return;
        }

        _toldMissing.Remove(spec.Id);
        // The documents that were waiting for it: closed and opened again so they bind to the new server.
        foreach (var tab in _bench.AllTabs.Where(t => t.Language is { } l && spec.Languages.Contains(l.Id)).ToList())
        {
            if (_documents.ContainsKey(tab.Document)) continue;
            OnTabOpened(tab);
        }

        foreach (var (document, doc) in _documents.Where(d => spec.Languages.Contains(d.Value.LanguageId)).ToList())
        {
            if (doc.Client is not null) continue;
            var client = await Task.Run(() => HostFor(doc.Path).ClientForAsync(doc.LanguageId));
            doc.Bind(client);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var doc in _documents.Values) await doc.DisposeAsync();
        _documents.Clear();
        Volatile.Write(ref _watching, []);
        foreach (var host in _hosts.Values) await host.DisposeAsync();
        _hosts.Clear();
    }
}

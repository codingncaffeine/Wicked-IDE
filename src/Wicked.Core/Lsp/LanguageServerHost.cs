using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Wicked.Core.Lsp;

/// <summary>Where a server stands in this workspace, for the status bar and the Output log.</summary>
public enum ServerState
{
    /// <summary>No server is installed for the language (the catalog knows one that could be).</summary>
    Missing,

    Starting,

    Running,

    /// <summary>It crashed too often (five times in three minutes, VS Code's rule) or would not start; it stays down until asked again.</summary>
    Failed,

    Stopped,
}

/// <summary>A server's state in this workspace, and what to tell the user about it. <c>IsLoading</c>: it runs, but is still reading the project.</summary>
public sealed record ServerStatus(string ServerId, string Name, ServerState State, string? Detail = null, bool IsLoading = false);

/// <summary>A document's problems as its server last published them, with the server that sent them.</summary>
public sealed record DocumentDiagnostics(string Uri, string ServerId, int? Version, IReadOnlyList<Diagnostic> Items);

/// <summary>
/// Finds the program for a server: the user's own command first (<c>lsp.&lt;id&gt;.command</c>), then what Wicked installed
/// into its servers folder, then the system's PATH.
/// </summary>
public sealed class ServerLocator(string serversFolder, Func<string, string?>? env = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? userCommands = null)
{
    private readonly Func<string, string?> _env = env ?? Environment.GetEnvironmentVariable;

    public string ServersFolder { get; } = serversFolder;

    /// <summary>
    /// The command to run <paramref name="spec"/> here, or null when it is not installed. <paramref name="projectProgram"/>
    /// is the project's own copy of the server, which comes before Wicked's and the system's.
    /// </summary>
    public LanguageServerCommand? Find(LanguageServerSpec spec, string? projectProgram = null)
    {
        if (userCommands is not null && userCommands.TryGetValue(spec.Id, out var own) && own.Count > 0)
        {
            var program = Resolve(own[0]);
            return program is null ? null : new LanguageServerCommand(program, [.. own.Skip(1)]);
        }

        if (projectProgram is not null) return new LanguageServerCommand(projectProgram, spec.Arguments);
        foreach (var name in spec.Programs)
        {
            var installed = Installed(spec.Id, name);
            if (installed is not null) return new LanguageServerCommand(installed, spec.Arguments);
            var onPath = OnPath(name);
            // A program of the system's that goes by the right name may still be the wrong generation (a tsc from before
            // TypeScript was its own server): only a version the server's rule accepts counts.
            if (onPath is not null && (spec.Project is not { } fit || (NpmPackages.MajorOfProgram(onPath, fit.Package) is { } major && fit.Fits(major)))) return new LanguageServerCommand(onPath, spec.Arguments);
        }

        return null;
    }

    /// <summary>The command in a remote folder: the user's own, or the first of the server's programs found there.</summary>
    public LanguageServerCommand? FindThere(LanguageServerSpec spec, Remote.RemoteFolder folder)
    {
        if (userCommands is not null && userCommands.TryGetValue(spec.Id, out var own) && own.Count > 0) return new LanguageServerCommand(own[0], [.. own.Skip(1)]);
        return spec.Programs.FirstOrDefault(folder.Programs.Contains) is { } program ? new LanguageServerCommand(program, spec.Arguments) : null;
    }

    /// <summary>A server Wicked installed: its folder's <c>bin/&lt;name&gt;</c> (a launcher the installer wrote) or the program itself.</summary>
    private string? Installed(string id, string name)
    {
        var folder = Path.Combine(ServersFolder, id);
        if (!Directory.Exists(folder)) return null;
        foreach (var candidate in new[] { Path.Combine(folder, "bin", name), Path.Combine(folder, name) })
        {
            foreach (var withExe in Executables(candidate))
            {
                if (File.Exists(withExe)) return withExe;
            }
        }

        return null;
    }

    private string? Resolve(string program) => Path.IsPathRooted(program) ? (File.Exists(program) ? program : null) : OnPath(program);

    private string? OnPath(string name)
    {
        var path = _env("PATH");
        if (string.IsNullOrEmpty(path)) return null;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var candidate in Executables(Path.Combine(dir, name)))
            {
                if (File.Exists(candidate)) return candidate;
            }
        }

        return null;
    }

    private static IEnumerable<string> Executables(string path)
    {
        yield return path;
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) yield break;
        foreach (var ext in new[] { ".exe", ".cmd", ".bat" }) yield return path + ext;
    }
}

/// <summary>What is known of npm packages on disk without running npm: where a project's copy is, and which version.</summary>
public static class NpmPackages
{
    /// <summary>The copy of <paramref name="package"/> a file in <paramref name="folder"/> would get (node's rule: the nearest node_modules, from the folder up), and its major version.</summary>
    public static (string Folder, int Major)? Nearest(string folder, string package)
    {
        for (var dir = folder; !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            var candidate = Path.Combine(dir, "node_modules", package);
            if (MajorIn(candidate, package) is { } major) return (candidate, major);
        }

        return null;
    }

    /// <summary>The package's program as its project runs it: node_modules/.bin/&lt;name&gt; beside the package's folder.</summary>
    public static string? ProgramOf(string packageFolder, string program)
    {
        var bin = Path.Combine(Path.GetDirectoryName(packageFolder)!, ".bin", program);
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) bin += ".cmd";
        return File.Exists(bin) ? bin : null;
    }

    /// <summary>The major version of the <paramref name="package"/> that <paramref name="program"/> belongs to (through its links, up from where it really is), or null when it belongs to none.</summary>
    public static int? MajorOfProgram(string program, string package)
    {
        try
        {
            var real = File.ResolveLinkTarget(program, returnFinalTarget: true)?.FullName ?? program;
            for (var dir = Path.GetDirectoryName(real); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
            {
                if (MajorIn(dir, package) is { } major) return major;
                // A launcher beside node_modules (npm's .cmd on Windows, a global install's bin folder).
                if (MajorIn(Path.Combine(dir, "node_modules", package), package) is { } beside) return beside;
                if (MajorIn(Path.Combine(dir, "lib", "node_modules", package), package) is { } global) return global;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return null;
    }

    private static int? MajorIn(string packageFolder, string package)
    {
        var file = Path.Combine(packageFolder, "package.json");
        try
        {
            if (!File.Exists(file)) return null;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object || !root.TryGetProperty("name", out var name) || name.GetString() != package) return null;
            if (!root.TryGetProperty("version", out var version) || version.GetString() is not { } text) return null;
            return int.TryParse(text.AsSpan(0, Math.Max(0, text.IndexOf('.'))), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var major) ? major : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// The language servers of one open folder: a server starts the first time a document of its language opens, one process
/// per server for the whole folder; a server that dies is started again (and told about the open documents again by
/// whoever listens to <see cref="Restarted"/>) until it has crashed five times in three minutes. Diagnostics from every
/// server are kept by document. Nothing here runs on the caller's thread for long: starts and stops are tasks.
/// </summary>
public sealed class LanguageServerHost : IAsyncDisposable
{
    private static readonly TimeSpan CrashWindow = TimeSpan.FromMinutes(3);
    private const int CrashLimit = 5;

    private readonly ServerLocator _locator;
    private readonly string _logs;
    private readonly ConcurrentDictionary<string, Lazy<Task<LanguageClient?>>> _clients = new();
    private readonly ConcurrentDictionary<string, List<DateTime>> _crashes = new();
    private readonly ConcurrentDictionary<string, ServerStatus> _status = new();
    private readonly ConcurrentDictionary<string, DocumentDiagnostics> _diagnostics = new();
    private readonly TimeProvider _time;
    private int _disposed;

    public LanguageServerHost(string root, ServerLocator locator, string logFolder, TimeProvider? time = null)
    {
        Root = root;
        _locator = locator;
        _logs = logFolder;
        _time = time ?? TimeProvider.System;
    }

    public string Root { get; }

    /// <summary>Servers the user turned off (<c>lsp.&lt;id&gt;.enabled: false</c>) are never started.</summary>
    public IReadOnlySet<string> Disabled { get; set; } = new HashSet<string>();

    /// <summary>A document's diagnostics changed (its URI).</summary>
    public event Action<string>? DiagnosticsChanged;

    /// <summary>A server's state changed.</summary>
    public event Action<ServerStatus>? StatusChanged;

    /// <summary>A server came back after it died: its documents must be opened in it again.</summary>
    public event Action<string, LanguageClient>? Restarted;

    /// <summary>A server's log or message line (for the Output panel), with the server's id.</summary>
    public event Action<string, string>? Output;

    /// <summary>
    /// A server (its id) has something to tell the user, or to ask: answers with the action chosen, null when there was
    /// none to choose or the message was closed unanswered. Unset, the message is only a line of <see cref="Output"/>.
    /// </summary>
    public Func<string, ServerMessage, CancellationToken, Task<string?>>? ShowMessage { get; set; }

    /// <summary>The command a server starts with, given its settings and start options (the user's, and Wicked's own for some).</summary>
    public Func<LanguageServerSpec, LanguageServerCommand, LanguageServerCommand>? Configure { get; set; }

    /// <summary>A server asked the client to apply an edit (a refactoring it runs itself).</summary>
    public Func<WorkspaceEdit, Task<bool>>? ApplyEdit { get; set; }

    public IReadOnlyCollection<ServerStatus> Statuses => [.. _status.Values];

    public ServerStatus? StatusOf(string serverId) => _status.TryGetValue(serverId, out var s) ? s : null;

    /// <summary>
    /// The server that would serve <paramref name="languageId"/>: the first one in the catalog that fits this project and is
    /// installed, else the first that fits (missing).
    /// </summary>
    public (LanguageServerSpec Spec, LanguageServerCommand? Command)? Pick(string languageId)
    {
        LanguageServerSpec? first = null;
        LanguageServerSpec? last = null;
        var remote = Remote.RemoteFolders.For(Root);
        foreach (var spec in LanguageServerCatalog.For(languageId))
        {
            if (Disabled.Contains(spec.Id)) continue;
            string? projectProgram = null;
            if (spec.Project is { } fit)
            {
                if (remote is not null)
                {
                    // The project's packages stay on the other side, so which version is there is not known here: a server
                    // that is the package's own program is tried only when no other server for the language is found there.
                    if (fit.OwnProgram is not null)
                    {
                        last ??= spec;
                        continue;
                    }
                }
                else
                {
                    var copy = ProjectCopy(fit.Package);
                    if (copy is null ? !fit.WithoutIt : !fit.Fits(copy.Value.Major)) continue;
                    if (copy is not null && fit.OwnProgram is { } program) projectProgram = NpmPackages.ProgramOf(copy.Value.Folder, program);
                }
            }

            first ??= spec;
            if ((remote is not null ? _locator.FindThere(spec, remote) : _locator.Find(spec, projectProgram)) is { } command) return (spec, command);
        }

        if (last is not null && remote is not null && _locator.FindThere(last, remote) is { } found) return (last, found);
        first ??= last;
        return first is null ? null : (first, null);
    }

    private readonly ConcurrentDictionary<string, (DateTime Read, (string Folder, int Major)? Copy)> _copies = new();

    /// <summary>The project's own copy of an npm package (the nearest node_modules from the folder up), read again after a few seconds: an install changes it.</summary>
    private (string Folder, int Major)? ProjectCopy(string package)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        if (_copies.TryGetValue(package, out var known) && now - known.Read < TimeSpan.FromSeconds(5)) return known.Copy;
        var copy = NpmPackages.Nearest(Root, package);
        _copies[package] = (now, copy);
        return copy;
    }

    /// <summary>The running client for a language, starting its server on first use; null when none is installed or it failed.</summary>
    public async Task<LanguageClient?> ClientForAsync(string languageId, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || Pick(languageId) is not { } pick) return null;
        if (pick.Command is null)
        {
            SetStatus(new ServerStatus(pick.Spec.Id, pick.Spec.Name, ServerState.Missing,
                Remote.RemoteFolders.For(Root) is { } remote ? $"{pick.Spec.Name} was not found on {remote.Place.Target}. Install it there, then open the folder again." : MissingHint(pick.Spec)));
            return null;
        }

        var command = Configure?.Invoke(pick.Spec, pick.Command) ?? pick.Command;
        var lazy = _clients.GetOrAdd(pick.Spec.Id, _ => new Lazy<Task<LanguageClient?>>(() => StartAsync(pick.Spec, command)));
        var client = await lazy.Value.WaitAsync(ct).ConfigureAwait(false);
        return client is { IsRunning: true } ? client : null;
    }

    /// <summary>
    /// A file or folder under the root changed on disk (any thread; the IDE's own watcher says so): every running server that
    /// asked to hear about such files is told. Nothing is said for a folder that is somewhere else: its paths are not these.
    /// </summary>
    public void FileChanged(string path, FileChangeType type)
    {
        if (Volatile.Read(ref _disposed) != 0 || _clients.IsEmpty || Remote.RemoteFolders.For(Root) is not null) return;
        foreach (var lazy in _clients.Values)
        {
            if (lazy.IsValueCreated && lazy.Value.IsCompletedSuccessfully && lazy.Value.Result is { IsRunning: true, WatchesFiles: true } client) client.FileChanged(path, type);
        }
    }

    /// <summary>What to install, for a server that is missing.</summary>
    public static string MissingHint(LanguageServerSpec spec)
    {
        var how = spec.Install switch
        {
            InstallKind.GitHubRelease => "Wicked can install it",
            InstallKind.Npm => $"Wicked can install it with npm ({spec.Package})",
            InstallKind.DotnetTool => $"Wicked can install it with dotnet tool ({spec.Package})",
            InstallKind.Go => $"Wicked can install it with go install ({spec.Package})",
            _ => "install it with your package manager",
        };
        var packages = spec.SystemPackages.Count == 0 ? "" : " — packages: " + string.Join(", ", spec.SystemPackages.Select(kv => $"{kv.Key} {kv.Value}"));
        return $"{spec.Name} is not installed: {how}{packages}";
    }

    private async Task<LanguageClient?> StartAsync(LanguageServerSpec spec, LanguageServerCommand command)
    {
        SetStatus(new ServerStatus(spec.Id, spec.Name, ServerState.Starting));
        try
        {
            Directory.CreateDirectory(_logs);
            var client = await LanguageClient.StartAsync(command, Root, Path.Combine(_logs, $"lsp-{spec.Id}.log"), attach: starting =>
            {
                // From its first word: a server may say what is wrong before it has finished starting.
                starting.Message += (_, m) => Output?.Invoke(spec.Id, m.Message);
                starting.ShowMessage = (message, ct) => ShowMessage?.Invoke(spec.Id, message, ct) ?? Task.FromResult<string?>(null);
            }).ConfigureAwait(false);
            client.ApplyEdit = ApplyEdit;
            client.Diagnostics += (_, d) => OnDiagnostics(spec.Id, d, pulled: false);
            client.PulledDiagnostics += (_, d) => OnDiagnostics(spec.Id, d, pulled: true);
            client.Exited += (_, code) => OnExited(spec, command, client, code);
            void Up() => SetStatus(new ServerStatus(spec.Id, client.ServerName, ServerState.Running, command.Executable, client.Loading.IsLoading));
            client.Loading.Changed += () =>
            {
                if (client.IsRunning && !client.Stopping) Up();
            };
            Up();
            Output?.Invoke(spec.Id, $"Started {client.ServerName} ({command.Executable}) in {Root}");
            return client;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            Log.Warn($"Language server {spec.Id} did not start: {ex.Message}");
            Output?.Invoke(spec.Id, $"Could not start {spec.Name}: {ex.Message}");
            SetStatus(new ServerStatus(spec.Id, spec.Name, ServerState.Failed, ex.Message));
            _clients.TryRemove(spec.Id, out _);
            return null;
        }
    }

    private void OnExited(LanguageServerSpec spec, LanguageServerCommand command, LanguageClient client, int? code)
    {
        if (Volatile.Read(ref _disposed) != 0 || client.Stopping) return;
        ClearDiagnosticsOf(spec.Id);
        var now = _time.GetUtcNow().UtcDateTime;
        var crashes = _crashes.GetOrAdd(spec.Id, _ => []);
        int recent;
        lock (crashes)
        {
            crashes.Add(now);
            crashes.RemoveAll(t => now - t > CrashWindow);
            recent = crashes.Count;
        }

        Output?.Invoke(spec.Id, $"{spec.Name} exited (code {code?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"}).");
        if (recent >= CrashLimit)
        {
            _clients.TryRemove(spec.Id, out _);
            SetStatus(new ServerStatus(spec.Id, spec.Name, ServerState.Failed, $"{spec.Name} crashed {recent} times in the last 3 minutes and was not started again."));
            return;
        }

        // Started again in its place; the documents follow when it is up.
        var lazy = new Lazy<Task<LanguageClient?>>(() => StartAsync(spec, command));
        _clients[spec.Id] = lazy;
        _ = lazy.Value.ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && t.Result is { } fresh) Restarted?.Invoke(spec.Id, fresh);
        }, TaskScheduler.Default);
    }

    /// <summary>Stops one server and forgets its crashes (Restart Language Server); the next document starts it fresh.</summary>
    public async Task RestartAsync(string serverId)
    {
        _crashes.TryRemove(serverId, out _);
        if (_clients.TryRemove(serverId, out var lazy) && lazy.IsValueCreated && await lazy.Value.ConfigureAwait(false) is { } client)
        {
            client.Stopping = true;
            await client.DisposeAsync().ConfigureAwait(false);
        }

        ClearDiagnosticsOf(serverId);
        SetStatus(new ServerStatus(serverId, LanguageServerCatalog.ById(serverId)?.Name ?? serverId, ServerState.Stopped));
    }

    // ── Diagnostics ──────────────────────────────────────────────────────────────────────────────

    public IReadOnlyCollection<DocumentDiagnostics> AllDiagnostics => [.. _diagnostics.Values];

    public DocumentDiagnostics? DiagnosticsFor(string uri) => _diagnostics.TryGetValue(Key(uri), out var d) ? d : null;

    /// <summary>What a server sent by itself and what it gave when asked, per document: each replaces only its own earlier set.</summary>
    private readonly ConcurrentDictionary<string, (IReadOnlyList<Diagnostic> Pushed, IReadOnlyList<Diagnostic> Pulled)> _parts = new();

    private void OnDiagnostics(string serverId, PublishDiagnosticsParams p, bool pulled)
    {
        var key = Key(p.Uri);
        var (pushedNow, pulledNow) = _parts.AddOrUpdate(key,
            _ => pulled ? ([], p.Diagnostics) : (p.Diagnostics, []),
            (_, old) => pulled ? (old.Pushed, p.Diagnostics) : (p.Diagnostics, old.Pulled));
        IReadOnlyList<Diagnostic> all = pulledNow.Count == 0 ? pushedNow : pushedNow.Count == 0 ? pulledNow : Merged(pushedNow, pulledNow);
        if (all.Count == 0)
        {
            _parts.TryRemove(key, out _);
            _diagnostics.TryRemove(key, out _);
        }
        else
        {
            _diagnostics[key] = new DocumentDiagnostics(p.Uri, serverId, p.Version, all);
        }

        DiagnosticsChanged?.Invoke(p.Uri);
    }

    /// <summary>Both sets as one list; a problem a server reports both ways is listed once.</summary>
    private static List<Diagnostic> Merged(IReadOnlyList<Diagnostic> pushed, IReadOnlyList<Diagnostic> pulled)
    {
        var seen = new HashSet<(Range, string, DiagnosticSeverity?, string?)>();
        var all = new List<Diagnostic>(pushed.Count + pulled.Count);
        foreach (var d in pushed.Concat(pulled))
        {
            if (seen.Add((d.Range, d.Message, d.Severity, d.Source))) all.Add(d);
        }

        return all;
    }

    private void ClearDiagnosticsOf(string serverId)
    {
        foreach (var (key, d) in _diagnostics)
        {
            if (d.ServerId != serverId || !_diagnostics.TryRemove(key, out _)) continue;
            _parts.TryRemove(key, out _);
            DiagnosticsChanged?.Invoke(d.Uri);
        }
    }

    // Servers spell the same file's URI differently (an escaped colon, a drive letter's case); one key per file.
    private static string Key(string uri) => LspPaths.ToPath(uri) is { } path ? Path.GetFullPath(path) : uri;

    private void SetStatus(ServerStatus status)
    {
        _status[status.ServerId] = status;
        StatusChanged?.Invoke(status);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var running = new List<LanguageClient>();
        foreach (var lazy in _clients.Values)
        {
            if (!lazy.IsValueCreated) continue;
            try
            {
                if (await lazy.Value.ConfigureAwait(false) is { } c) running.Add(c);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
            }
        }

        _clients.Clear();
        foreach (var c in running) c.Stopping = true;
        await Task.WhenAll(running.Select(c => c.DisposeAsync().AsTask())).ConfigureAwait(false);
    }
}

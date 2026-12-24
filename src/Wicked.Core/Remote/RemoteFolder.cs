using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Wicked.Core.Lsp;

namespace Wicked.Core.Remote;

/// <summary>How a remote folder is doing.</summary>
public enum RemoteState
{
    Connected,

    /// <summary>The other side does not answer. Changes made here are kept and sent when it is back.</summary>
    Lost,

    Closed,
}

/// <summary>
/// A folder on another machine or in a container, worked on through a local copy: the editor, search and the index read the
/// copy at full speed, while programs (the terminal, language servers, git, tasks, the agent's commands) run where the
/// folder really is. The copy is compared with the real folder every few seconds and before and after each program, by
/// content; see <see cref="SyncPlan"/> for what may be written where. Everything here runs off the UI thread.
/// </summary>
public sealed partial class RemoteFolder : IAsyncDisposable
{
    /// <summary>Larger files stay on the other side.</summary>
    public const long LargestFile = 16L * 1024 * 1024;

    public const int MostFiles = 60_000;

    /// <summary>Folders of downloaded or generated files, which stay on the other side even without a .gitignore.</summary>
    private static readonly string[] LeftThere = [".git", ".svn", ".hg", "node_modules", "bower_components", ".venv", "__pycache__", ".gradle", ".vs"];

    private readonly RemoteShell _shell;
    private readonly RemoteAbilities _abilities;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _nudge = new(0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, SyncedFile> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _folders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenHere = new(StringComparer.Ordinal);
    private Dictionary<string, string> _there = new(StringComparer.Ordinal);
    private HashSet<string> _foldersThere = new(StringComparer.Ordinal);
    private Dictionary<string, string> _gitThere = new(StringComparer.Ordinal);
    private string _sum = "";
    private Task _loop = Task.CompletedTask;

    private FileStream? _lock;

    private RemoteFolder(RemotePlace place, string folder, RemoteShell shell, RemoteAbilities abilities)
    {
        Place = place;
        Folder = folder;
        Local = Path.Combine(folder, "files", SyncPlan.IsUsable(place.Name) && !place.Name.Contains('/', StringComparison.Ordinal) ? place.Name : "project");
        _shell = shell;
        _abilities = abilities;
    }

    public RemotePlace Place { get; }

    /// <summary>What belongs to this place on this PC: the copy, the notes on it, and files fetched from outside the folder.</summary>
    public string Folder { get; }

    /// <summary>The local copy, which the window opens.</summary>
    public string Local { get; }

    /// <summary>Where files from outside the folder (a library's sources) are put when they are opened.</summary>
    private string Outside => Path.Combine(Folder, "outside");

    public RemoteState State { get; private set; } = RemoteState.Connected;

    /// <summary>Why it is lost, for the user.</summary>
    public string Problem { get; private set; } = "";

    /// <summary>Files changed on both sides, relative to the folder.</summary>
    public ImmutableArray<string> Conflicts { get; private set; } = [];

    /// <summary>How many files are too large to be copied, or have names that this PC cannot hold.</summary>
    public int LeftOut { get; private set; }

    /// <summary>The state, the conflicts or what was left out changed (raised on a worker).</summary>
    public event Action? Changed;

    /// <summary>Something the user should hear about once (raised on a worker).</summary>
    public event Action<string>? Told;

    /// <summary>The programs found on the other side among those asked for.</summary>
    public ImmutableHashSet<string> Programs { get; private set; } = [];

    // ── Opening and closing ──────────────────────────────────────────────────────────────────────

    /// <summary>Where the local copies are kept.</summary>
    public static string Home(WickedPaths paths) => Path.Combine(paths.Data, "remote");

    /// <summary>The place a local copy belongs to, or null when the folder is not one.</summary>
    public static RemotePlace? PlaceOf(string local, WickedPaths paths)
    {
        var home = Home(paths) + Path.DirectorySeparatorChar;
        if (!local.StartsWith(home, StringComparison.Ordinal)) return null;
        var note = Path.Combine(home, local[home.Length..].Split(Path.DirectorySeparatorChar)[0], "place.txt");
        try
        {
            return File.Exists(note) ? RemotePlace.Parse(File.ReadAllText(note)) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>The place's folders at <paramref name="path"/> ("" for the home folder), and that path in full.</summary>
    public static async Task<(string Path, IReadOnlyList<string> Folders)> ListAsync(RemoteShell shell, string path, CancellationToken ct)
    {
        var go = path.Length == 0 ? "cd" : $"cd -- {RemoteShell.Quote(path)}";
        var text = await shell.TextAsync(go + " 2>/dev/null || { echo 'That folder does not exist or cannot be opened.' >&2; exit 91; }\npwd\nfor d in */ .[!.]*/; do [ -d \"$d\" ] && printf '%s\\n' \"${d%/}\"; done; true", ct).ConfigureAwait(false);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return (lines[0], [.. lines.Skip(1).Where(l => l != ".git")]);
    }

    /// <summary>Connects, copies what changed since the last time, and keeps both sides the same from then on.</summary>
    public static async Task<RemoteFolder> OpenAsync(RemotePlace place, WickedPaths paths, IReadOnlyDictionary<string, string?>? variables, IProgress<string>? progress, CancellationToken ct)
    {
        var shell = new RemoteShell(place, variables, Path.Combine(paths.Runtime, "remote"));
        FileStream? held = null;
        try
        {
            progress?.Report($"Connecting to {place.Target}...");
            var abilities = await shell.ConnectAsync(ct).ConfigureAwait(false);
            var folder = new RemoteFolder(place, Path.Combine(Home(paths), place.Key), shell, abilities);
            Directory.CreateDirectory(folder.Local);
            try
            {
                // Two windows on one copy would each take the other's work for the user's.
                folder._lock = new FileStream(Path.Combine(folder.Folder, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                throw new RemoteException("The folder is already open in another Wicked window.");
            }

            held = folder._lock;
            await File.WriteAllTextAsync(Path.Combine(folder.Folder, "place.txt"), place.ToString(), ct).ConfigureAwait(false);
            folder.ReadNotes();
            progress?.Report($"Copying {place.Name} from {place.Target}...");
            await folder.SyncAsync(ct).ConfigureAwait(false);
            await folder.FindProgramsAsync(ct).ConfigureAwait(false);
            RemoteFolders.Add(folder);
            folder._loop = Task.Run(folder.FollowAsync, CancellationToken.None);
            return folder;
        }
        catch
        {
            shell.Dispose();
            if (held is not null) await held.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task FindProgramsAsync(CancellationToken ct)
    {
        var names = LanguageServerCatalog.All.SelectMany(s => s.Programs).Distinct();
        var text = await _shell.TextAsync($"{PathLine()}for p in {string.Join(' ', names.Select(RemoteShell.Quote))}; do command -v \"$p\" >/dev/null 2>&1 && printf '%s\\n' \"$p\"; done; true", ct).ConfigureAwait(false);
        Programs = [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries)];
    }

    public async ValueTask DisposeAsync()
    {
        if (State == RemoteState.Closed) return;
        RemoteFolders.Remove(this);
        try
        {
            // What was saved a moment ago still goes over.
            if (State == RemoteState.Connected) await SyncAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            Log.Warn($"Remote: the last changes were not sent to {Place.Target}: {ex.Message}");
        }

        await EndAsync(_session).ConfigureAwait(false);
        State = RemoteState.Closed;
        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        _shell.Dispose();
        if (_lock is not null) await _lock.DisposeAsync().ConfigureAwait(false);
    }

    // ── Following ────────────────────────────────────────────────────────────────────────────────

    /// <summary>Something changed here, or a program there may have changed something: compare soon.</summary>
    public void Nudge()
    {
        if (_nudge.CurrentCount == 0) _nudge.Release();
    }

    private async Task FollowAsync()
    {
        var pause = TimeSpan.FromSeconds(2);
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                if (await _nudge.WaitAsync(pause, _stop.Token).ConfigureAwait(false)) await Task.Delay(150, _stop.Token).ConfigureAwait(false);
                var took = Stopwatch.StartNew();
                if (State == RemoteState.Lost) await _shell.ShareAsync(_stop.Token).ConfigureAwait(false);
                await SyncAsync(_stop.Token).ConfigureAwait(false);
                // A large folder on a slow line is compared less often, so that this never takes more than a small part of it.
                pause = TimeSpan.FromSeconds(Math.Clamp(took.Elapsed.TotalSeconds * 15, 2, 60));
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or FormatException)
            {
                pause = TimeSpan.FromSeconds(Math.Min(60, pause.TotalSeconds * 2));
                SetState(RemoteState.Lost, ex.Message);
            }
        }
    }

    private void SetState(RemoteState state, string problem)
    {
        if (State == RemoteState.Closed || State == state && Problem == problem) return;
        State = state;
        Problem = problem;
        if (state == RemoteState.Lost) Log.Warn($"Remote: {Place}: {problem}");
        Changed?.Invoke();
    }

    // ── Paths ────────────────────────────────────────────────────────────────────────────────────

    public bool Contains(string local) => IsUnder(local, Local) || IsUnder(local, Outside);

    private static bool IsUnder(string path, string folder) =>
        path.StartsWith(folder, StringComparison.Ordinal) && (path.Length == folder.Length || path[folder.Length] == Path.DirectorySeparatorChar);

    /// <summary>The path there of a file of the copy, or null when it is not part of it.</summary>
    public string? ToRemote(string local)
    {
        if (IsUnder(local, Local)) return Place.Root.TrimEnd('/') + Slashes(local[Local.Length..]) is { Length: > 0 } path ? path : "/"; // not a path of this PC
        return IsUnder(local, Outside) ? Slashes(local[Outside.Length..]) is { Length: > 0 } outside ? outside : "/" : null; // not a path of this PC
    }

    /// <summary>
    /// The path here of a file there. One outside the folder, or in a folder that is not copied, gets a path in a place of
    /// its own, and <see cref="FetchAsync"/> brings it.
    /// </summary>
    public string ToLocal(string remote)
    {
        var root = Place.Root.TrimEnd('/'); // not a path of this PC
        if (remote == root || remote.StartsWith(root + "/", StringComparison.Ordinal))
        {
            var relative = remote[root.Length..].Trim('/'); // not a path of this PC
            if (relative.Length == 0) return Local;
            if (!relative.Split('/').Any(LeftThere.Contains) || relative.StartsWith(".git/", StringComparison.Ordinal) || relative == ".git") return Path.Combine(Local, relative.Replace('/', Path.DirectorySeparatorChar)); // not a path of this PC
        }

        return Path.Combine(Outside, remote.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)); // not a path of this PC
    }

    private static string Slashes(string path) => OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;

    /// <summary>Every path of the copy in a word of a command line, as it is called there.</summary>
    public string Translate(string word)
    {
        if (!word.Contains(Folder, StringComparison.Ordinal)) return word;
        if (ToRemote(word) is { } whole) return whole;
        return word.Replace(Local, Place.Root.TrimEnd('/'), StringComparison.Ordinal).Replace(Outside, "", StringComparison.Ordinal); // not a path of this PC
    }

    /// <summary>Text a program printed there, with the folder called what it is called here (a compiler's messages, for the problems list).</summary>
    public string TextHere(string text) => Place.Root.Length > 1 ? text.Replace(Place.Root.TrimEnd('/') + "/", Local + Path.DirectorySeparatorChar, StringComparison.Ordinal) : text; // not a path of this PC

    /// <summary>Brings a file from outside the folder, to read. Nothing else is touched.</summary>
    public async Task FetchAsync(string local, CancellationToken ct = default)
    {
        if (!IsUnder(local, Outside) || ToRemote(local) is not { } remote || remote.Split('/').Contains("..")) return; // not a path of this PC
        using var content = new MemoryStream();
        await _shell.RunAsync($"head -c {LargestFile.ToString(CultureInfo.InvariantCulture)} -- {RemoteShell.Quote(remote)}", null, output => output.CopyToAsync(content, ct), ct).ConfigureAwait(false);
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        if (File.Exists(local)) File.SetAttributes(local, FileAttributes.Normal);
        await File.WriteAllBytesAsync(local, content.ToArray(), ct).ConfigureAwait(false);
        File.SetAttributes(local, FileAttributes.ReadOnly);
    }

    // ── Programs ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>What belongs to this PC and means nothing, or the wrong thing, on the other side.</summary>
    private static readonly HashSet<string> OwnVariables = new(StringComparer.Ordinal)
    {
        "PATH", "HOME", "PWD", "OLDPWD", "SHELL", "USER", "LD_LIBRARY_PATH", "DOTNET_ROOT", "GIT_ASKPASS", "SSH_ASKPASS", "SSH_ASKPASS_REQUIRE", "SSH_AUTH_SOCK", "WICKED_ASKPASS_DIR", "DISPLAY", "WAYLAND_DISPLAY",
    };

    private string PathLine() => _abilities.Path is { } path ? $"export PATH={RemoteShell.Quote(path)}\n" : "";

    private string Enter(string run, string directory, IEnumerable<KeyValuePair<string, string?>> variables)
    {
        var script = new StringBuilder(PathLine()).Append(CultureInfo.InvariantCulture, $"export {RunVariable}={run}\n");
        foreach (var (key, value) in variables)
        {
            if (value is null || OwnVariables.Contains(key) || !key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') || char.IsAsciiDigit(key[0])) continue;
            script.Append(CultureInfo.InvariantCulture, $"export {key}={RemoteShell.Quote(Translate(value))}\n");
        }

        return script.Append(CultureInfo.InvariantCulture, $"cd -- {RemoteShell.Quote(ToRemote(directory) ?? Place.Root)} || exit 127\n").ToString();
    }

    /// <summary>Marks everything a program started there, so that it can be found again.</summary>
    private const string RunVariable = "WICKED_RUN";

    private readonly string _session = Guid.NewGuid().ToString("n")[..12];
    private int _runs;

    private string NextRun() => $"{_session}-{Interlocked.Increment(ref _runs).ToString(CultureInfo.InvariantCulture)}:";

    /// <summary>
    /// Ends what is left there of a program whose end here is known. SSH passes the end on by itself; a container's
    /// programs go on when the command that started them is gone.
    /// </summary>
    internal async Task EndAsync(string run)
    {
        if (Place.IsSsh || State == RemoteState.Closed) return;
        var script = $$"""
            for s in TERM KILL; do
              found=
              for e in /proc/[0-9]*/environ; do
                if tr '\0' '\n' < "$e" 2>/dev/null | grep -q '^{{RunVariable}}={{run}}'; then p=${e%/environ}; kill -$s "${p#/proc/}" 2>/dev/null; found=1; fi
              done 2>/dev/null
              [ -n "$found" ] || break
              [ $s = KILL ] || sleep 2
            done
            true
            """;
        try
        {
            await _shell.TextAsync(script, new CancellationTokenSource(TimeSpan.FromSeconds(15)).Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            Log.Warn($"Remote: a program in {Place.Target} may still be running: {ex.Message}");
        }
    }

    /// <summary>
    /// Turns a program about to start in the copy into the same program started there. With <paramref name="stoppable"/> its
    /// input is a lifeline: when the input closes, which is what happens when the program here is ended, everything it
    /// started there is ended too.
    /// </summary>
    public void Redirect(ProcessStartInfo info, bool stoppable)
    {
        var words = new List<string> { Program(info.FileName) };
        words.AddRange(info.ArgumentList.Select(Translate));
        var own = Environment.GetEnvironmentVariables();
        var run = NextRun();
        var script = Enter(run, info.WorkingDirectory, info.Environment.Where(e => own[e.Key] as string != e.Value).ToList());
        var line = string.Join(' ', words.Select(RemoteShell.Quote));
        script += stoppable
            ? $$"""
              exec 3<&0
              if command -v setsid >/dev/null 2>&1; then setsid {{line}} </dev/null 3<&- & p=$!; g=-$p; else {{line}} </dev/null 3<&- & p=$!; g=$p; fi
              (cat <&3; kill -TERM $g; sleep 3; kill -KILL $g) >/dev/null 2>&1 & w=$!
              exec 3<&-
              wait $p; r=$?
              kill $w 2>/dev/null
              exit $r
              """
            : "exec " + line;
        var (file, args) = _shell.Command(script, terminal: false);
        info.FileName = file;
        info.ArgumentList.Clear();
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.WorkingDirectory = Folder;
        info.Environment[RunVariable] = run;
        _shell.Prepare(info.Environment);
    }

    private string Program(string file) => ToRemote(file) ?? (Path.IsPathRooted(file) ? Path.GetFileName(file) : file);

    /// <summary>
    /// The first of these programs that can be run there: a file of the copy (a project's own tool, which is not copied
    /// here) or a name on the PATH there. It is given back as it was asked for; null when none of them is there.
    /// </summary>
    public async Task<string?> FindProgramAsync(IReadOnlyList<string> candidates, CancellationToken ct)
    {
        var script = new StringBuilder(PathLine());
        for (var i = 0; i < candidates.Count; i++)
        {
            var found = $"{{ echo {i.ToString(CultureInfo.InvariantCulture)}; exit 0; }}\n";
            script.Append(ToRemote(candidates[i]) is { } there
                ? $"[ -x {RemoteShell.Quote(there)} ] && {found}"
                : $"command -v {RemoteShell.Quote(candidates[i])} >/dev/null 2>&1 && {found}");
        }

        script.Append("echo none\n");
        var said = (await _shell.TextAsync(script.ToString(), ct).ConfigureAwait(false)).Trim();
        return int.TryParse(said, NumberStyles.None, CultureInfo.InvariantCulture, out var at) && at < candidates.Count ? candidates[at] : null;
    }

    /// <summary>Whether a command ends well there (is a module installed, does a program answer). A lost connection is a no.</summary>
    public async Task<bool> RunsAsync(IReadOnlyList<string> words, CancellationToken ct)
    {
        try
        {
            await _shell.TextAsync(PathLine() + string.Join(' ', words.Select(RemoteShell.Quote)) + " >/dev/null 2>&1", ct).ConfigureAwait(false);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Where programs there write files that are read and thrown away (a test run's results).</summary>
    private const string TemporaryThere = "/tmp/wicked-";

    /// <summary>
    /// A path here that stands for a file in the other side's temporary folder: given to a program there it names that
    /// file, <see cref="FetchAsync"/> brings what the program wrote, and <see cref="DiscardAsync"/> removes it.
    /// </summary>
    public string Temporary(string name) => ToLocal(TemporaryThere + name);

    /// <summary>Removes a <see cref="Temporary"/> file or folder there and its copy here. One that cannot be removed is left.</summary>
    public async Task DiscardAsync(string local)
    {
        try
        {
            if (ToRemote(local) is { } there && there.StartsWith(TemporaryThere, StringComparison.Ordinal) && !there.Split('/').Contains("..") && State == RemoteState.Connected) // not a path of this PC
            {
                await _shell.TextAsync($"rm -rf -- {RemoteShell.Quote(there)}", new CancellationTokenSource(TimeSpan.FromSeconds(15)).Token).ConfigureAwait(false);
            }

            if (File.Exists(local))
            {
                File.SetAttributes(local, FileAttributes.Normal);
                File.Delete(local);
            }
            else if (Directory.Exists(local))
            {
                Directory.Delete(local, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Log.Debug($"Remote: {local} was not removed: {ex.Message}");
        }
    }

    /// <summary>The user's shell there, for a terminal: its program, its arguments and its environment here.</summary>
    public (string File, IReadOnlyList<string> Args, string WorkingDirectory, Action Ended) Terminal(string? directory, IReadOnlyDictionary<string, string> variables)
    {
        var told = variables.Where(v => v.Key is "TERM" or "COLORTERM" or "TERM_PROGRAM" or "TERM_PROGRAM_VERSION").Select(v => new KeyValuePair<string, string?>(v.Key, v.Value));
        var run = NextRun();
        var script = Enter(run, directory ?? Local, told) + """
            for s in "$SHELL" "$(command -v bash)" "$(command -v ash)" /bin/sh; do [ -n "$s" ] && [ -x "$s" ] && break; done
            export SHELL="$s"
            exec "$s" -i
            """;
        var (file, args) = _shell.Command(script, terminal: true);
        return (file, args, Folder, () => _ = EndAsync(run));
    }

    /// <summary>Adds what ssh needs to ask for a password.</summary>
    public void Prepare(IDictionary<string, string?> environment) => _shell.Prepare(environment);
}

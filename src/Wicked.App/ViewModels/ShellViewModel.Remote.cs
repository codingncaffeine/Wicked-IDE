using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wicked.App.Git;
using Wicked.App.Shell;
using Wicked.Core;
using Wicked.Core.Remote;

namespace Wicked.App.ViewModels;

/// <summary>Opening a folder on another machine or in a container, and what the window says about it while it is open.</summary>
public sealed partial class ShellViewModel
{
    private const string RemoteNotice = "remote";
    private const string ConflictRoute = "remote/conflict/";

    /// <summary>The remote folder this window works in, or null for a folder of this PC.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRemote), nameof(RemoteStatus), nameof(RemoteTip), nameof(RemoteIsLost))]
    private RemoteFolder? _remote;

    public bool IsRemote => Remote is not null;

    public bool RemoteIsLost => Remote?.State == RemoteState.Lost;

    public string RemoteStatus => Remote is not { } remote ? "" : remote.State == RemoteState.Lost ? $"{remote.Place.Label} (not connected)" : remote.Place.Label;

    public string RemoteTip => Remote is not { } remote ? "" : remote.State == RemoteState.Lost
        ? $"{remote.Problem}\nWicked keeps trying. What you save is sent when the connection is back."
        : $"{remote.Place.Root}\nThe terminal, language servers, Git, tasks and the agent's commands run there."
            + (remote.LeftOut > 0 ? $"\n{remote.LeftOut} large files are not copied to this PC." : "");

    private IReadOnlyList<WorkbenchCommand> RemoteCommands() =>
    [
        new("wicked.remote.openSsh", "File", "Open Folder over SSH...", null, () =>
        {
            ShowHosts();
            return Task.CompletedTask;
        }),
        new("wicked.remote.openContainer", "File", "Open Folder in a Container...", null, ShowContainersAsync),
    ];

    private void WireRemote()
    {
        Workbench.BeforeOpenFolder = PrepareFolderAsync;
        Workbench.PathChanged += _ => Remote?.Nudge();
        Workbench.Saved += _ => Remote?.Nudge();
    }

    // ── Picking a place ──────────────────────────────────────────────────────────────────────────

    private void ShowHosts()
    {
        var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");
        var items = RemotePlaces.Hosts(file).Select(h => new QuickItem(h, "from your SSH configuration", "", () => BrowseAsync(RemotePlace.Parse(h)!))).ToList();
        items.Add(new QuickItem("Another host...", "user@host or user@host:port", "", () =>
        {
            QuickInput.OpenPrompt("user@host or user@host:port", "", text =>
            {
                if (string.IsNullOrWhiteSpace(text)) return;
                if (RemotePlace.Parse(text) is { IsSsh: true } place) _ = place.Root.Length > 0 ? OpenPlaceAsync(place) : BrowseAsync(place);
                else Notices.Post(new Notice(RemoteNotice, $"\"{text.Trim()}\" is not a host name. Use user@host or user@host:port.", NoticeKind.Warning));
            });
            PaletteRequested?.Invoke("");
            return Task.CompletedTask;
        }));
        ShowList("Open a folder on which host?", items, 0);
    }

    private async Task ShowContainersAsync()
    {
        var containers = await RemotePlaces.ContainersAsync(_stop.Token);
        if (containers.Count == 0)
        {
            Notices.Post(new Notice(RemoteNotice, "No running containers were found. Start one with podman or docker first.", NoticeKind.Info));
            return;
        }

        ShowList("Open a folder in which container?", [.. containers.Select(c => new QuickItem(c.Place.Target, $"{c.Image} ({c.Place.Kind})", "", () => BrowseAsync(c.Place)))], 0);
    }

    /// <summary>The folders of a place, one level at a time, starting in the home folder.</summary>
    private async Task BrowseAsync(RemotePlace place)
    {
        Notices.Post(new Notice(RemoteNotice, $"Connecting to {place.Target}...", NoticeKind.Action));
        var shell = new RemoteShell(place, SourceControl.PasswordPrompts(), Path.Combine(Paths.Runtime, "remote"));
        try
        {
            await Task.Run(() => shell.ConnectAsync(_stop.Token));
            Notices.Clear(RemoteNotice);
            await ListAsync("");
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            shell.Dispose();
            if (ex is IOException) Notices.Post(new Notice(RemoteNotice, $"Could not connect to {place.Target}: {ex.Message}", NoticeKind.Error));
        }

        async Task ListAsync(string path)
        {
            IReadOnlyList<string> folders;
            try
            {
                (path, folders) = await Task.Run(() => RemoteFolder.ListAsync(shell, path, _stop.Token));
            }
            catch (Exception ex) when (ex is IOException)
            {
                Notices.Post(new Notice(RemoteNotice, ex.Message, NoticeKind.Warning));
                shell.Dispose();
                return;
            }

            string In(string name) => path == "/" ? "/" + name : $"{path}/{name}"; // not a path of this PC
            var items = new List<QuickItem> { new($"Open {path}", place.Label, "", () => OpenAsync(path)) };
            if (path != "/") items.Add(new QuickItem("..", "The folder above", "", () => ListAsync(In("..")))); // not a path of this PC
            items.AddRange(folders.Select(f => new QuickItem(f, "", "", () => ListAsync(In(f)))));
            items.Add(new QuickItem("Type a path...", "", "", () =>
            {
                QuickInput.OpenPrompt($"A folder on {place.Target}", path, text =>
                {
                    if (string.IsNullOrWhiteSpace(text)) shell.Dispose();
                    else _ = ListAsync(text.Trim());
                });
                PaletteRequested?.Invoke("");
                return Task.CompletedTask;
            }));
            QuickInput.OpenList($"Which folder on {place.Target}?", items, 0, shell.Dispose);
            PaletteRequested?.Invoke("");
        }

        Task OpenAsync(string path)
        {
            shell.Dispose();
            return OpenPlaceAsync(place with { Root = path });
        }
    }

    // ── Opening ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>Connects to a place, brings its folder over and opens it.</summary>
    public async Task OpenPlaceAsync(RemotePlace place)
    {
        if (await ConnectAsync(place) is { } folder) await Workbench.OpenFolderAsync(folder.Local);
    }

    /// <summary>
    /// A folder is about to open, from wherever: a local copy of a remote folder (a recent one, the last session's) is
    /// connected first, and not opened when that fails, since nothing in it would run where it belongs.
    /// </summary>
    private async Task<bool> PrepareFolderAsync(string folder)
    {
        // Another folder takes this window over: the one open now is left first, as closing it would leave it.
        var old = Workbench.Root;
        if (old is not null && !await LeaveFolderAsync()) return false;
        if (RemoteFolder.PlaceOf(folder, Paths) is { } place)
        {
            if (Remote?.Local != folder && await ConnectAsync(place) is null)
            {
                // The other side could not be reached: the folder that is still open gets its tabs back.
                if (old is not null) await RestoreFolderAsync(old);
                return false;
            }
        }
        else
        {
            await LeaveRemoteAsync();
        }

        _openingFolder = true;
        return true;
    }

    private async Task<RemoteFolder?> ConnectAsync(RemotePlace place)
    {
        if (Remote?.Place == place) return Remote;
        var progress = new Progress<string>(text => Notices.Post(new Notice(RemoteNotice, text, NoticeKind.Action)));
        RemoteFolder folder;
        try
        {
            folder = await Task.Run(() => RemoteFolder.OpenAsync(place, Paths, SourceControl.PasswordPrompts(), progress, _stop.Token));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            _post(() => Notices.Post(new Notice(RemoteNotice, $"Could not open {place.Root} on {place.Target}: {ex.Message}", NoticeKind.Error)));
            return null;
        }

        await LeaveRemoteAsync();
        Remote = folder;
        folder.Changed += () => _post(() => ShowRemote(folder));
        folder.Told += text => _post(() => Notices.Post(new Notice($"remote:{text}", text, NoticeKind.Warning)));
        _post(() =>
        {
            Notices.Clear(RemoteNotice);
            ShowRemote(folder);
        });
        return folder;
    }

    /// <summary>Sends what was saved last and ends the connection.</summary>
    public async Task LeaveRemoteAsync()
    {
        if (Remote is not { } remote) return;
        Remote = null;
        // Its files are only a copy: without the connection they would look saved and not be. Unsaved ones stay open.
        foreach (var group in Workbench.Groups.ToList())
        {
            foreach (var tab in group.Tabs.Where(t => t.Path is { } path && remote.Contains(path) && !t.IsDirty).ToList()) await Workbench.CloseAsync(tab, group);
        }

        await Language.CloseHostsAsync(remote.Contains);
        foreach (var path in _conflicts) Notices.Clear(ConflictRoute + path);
        _conflicts = [];
        await Task.Run(async () => await remote.DisposeAsync());
    }

    private IReadOnlyList<string> _conflicts = [];

    private void ShowRemote(RemoteFolder folder)
    {
        if (Remote != folder) return;
        OnPropertyChanged(nameof(RemoteStatus));
        OnPropertyChanged(nameof(RemoteTip));
        OnPropertyChanged(nameof(RemoteIsLost));
        var now = folder.Conflicts;
        foreach (var path in _conflicts.Except(now)) Notices.Clear(ConflictRoute + path);
        foreach (var path in now.Except(_conflicts)) Notices.Post(new Notice(ConflictRoute + path, $"{path} was changed both here and on {folder.Place.Target}. Choose which version to keep.", NoticeKind.Warning, ConflictRoute + path));
        _conflicts = now;
    }

    /// <summary>The choice for a file changed on both sides; nothing is written before it is made.</summary>
    private void OfferConflict(string path)
    {
        if (Remote is not { } remote) return;
        var file = Path.Combine(remote.Local, path.Replace('/', Path.DirectorySeparatorChar)); // not a path of this PC
        async Task Resolve(bool mine)
        {
            try
            {
                await Task.Run(() => remote.ResolveAsync(path, mine));
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                Notices.Post(new Notice(RemoteNotice, ex.Message, NoticeKind.Error));
            }
        }

        ShowList($"{path} was changed on both sides", [
            new QuickItem("Compare the two versions", "", "", () =>
            {
                var title = $"{Path.GetFileName(path)} ({remote.Place.Target}) ↔ {Path.GetFileName(path)}";
                Workbench.OpenView(title, () => new DiffEditorView(title, file, () => remote.ReadThereAsync(path), () => Wicked.App.Workbench.Workbench.SavedTextAsync(file), () => Workbench.OpenAsync(file), Settings));
                return Task.CompletedTask;
            }),
            new QuickItem("Keep my version", $"Replaces the file on {remote.Place.Target}", "", () => Resolve(true)),
            new QuickItem($"Use the version on {remote.Place.Target}", "Replaces the file here", "", () => Resolve(false)),
        ], 0);
    }

    /// <summary>The status bar's name of the place: its folder's conflicts, or where else to go.</summary>
    [RelayCommand]
    private void ShowRemoteMenu()
    {
        if (Remote is not { } remote) return;
        ShowList(remote.Place.ToString(),
        [
            .. remote.Conflicts.Select(p => new QuickItem($"Choose a version of {p}", "Changed on both sides", "", () =>
            {
                OfferConflict(p);
                return Task.CompletedTask;
            })),
            new QuickItem("New terminal there", "", "", () => RunCommandAsync("workbench.action.terminal.new")),
            new QuickItem("Close this folder", "Ends the connection", "", CloseFolderAsync),
        ], 0);
    }
}

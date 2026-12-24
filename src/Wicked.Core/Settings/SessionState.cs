using System.Text.Json;

namespace Wicked.Core.Settings;

/// <summary>What Wicked remembers between runs that is not a setting: the folders opened and what was open in them.</summary>
public sealed record SessionState
{
    /// <summary>Recently opened folders, newest first.</summary>
    public List<string> RecentFolders { get; init; } = [];

    /// <summary>The folder open when Wicked last closed.</summary>
    public string? LastFolder { get; init; }

    /// <summary>Per folder: the files open in it, the active one last.</summary>
    public Dictionary<string, List<string>> OpenFiles { get; init; } = [];

    /// <summary>
    /// Per folder: its tabs in the order they stood, and which one was in front: files, and the views that can come back (a
    /// Markdown preview, the Keyboard Shortcuts editor). Read in place of <see cref="OpenFiles"/> when the folder has an
    /// entry; that list is still written, for an older Wicked that opens the same profile.
    /// </summary>
    public Dictionary<string, SessionTabs> Tabs { get; init; } = [];

    /// <summary>
    /// Per folder ("" for a window without one): the editor area as it stood, with its splits, each group's tabs and the
    /// pinned ones among them. Read in place of <see cref="Tabs"/> by a window that has nothing open yet; that list is still
    /// written, for a Wicked that does not know this one.
    /// </summary>
    public Dictionary<string, SessionPart> Grid { get; init; } = [];

    /// <summary>Per folder ("" for a window without one): where each file was left, the one left last at the end.</summary>
    public Dictionary<string, List<FilePlace>> Places { get; init; } = [];

    /// <summary>How many files per folder keep their place.</summary>
    public const int PlacesKept = 200;

    /// <summary>Per folder: its breakpoints, exception filters, watch expressions and the launch configuration last chosen.</summary>
    public Dictionary<string, Wicked.Core.Debug.DebugWorkspaceState> Debug { get; init; } = [];

    public double WindowWidth { get; init; } = 1440;

    public double WindowHeight { get; init; } = 900;

    public bool WindowMaximized { get; init; }

    /// <summary>The panel under the editors as it was left: shown or not, its tab, its height (0: the default).</summary>
    public bool PanelVisible { get; init; }

    public string? PanelTab { get; init; }

    public double PanelHeight { get; init; }

    /// <summary>The side bar as it was left: hidden or not, the view it showed, its width (0: the default).</summary>
    public bool SidebarHidden { get; init; }

    public string? SideView { get; init; }

    public double SidebarWidth { get; init; }

    /// <summary>The assistant as it was left: hidden or not, its width (0: the default).</summary>
    public bool AssistantHidden { get; init; }

    public double AssistantWidth { get; init; }

    /// <summary>The chat open when Wicked closed: a conversation's id, "" for a fresh one (after New chat or /clear), null when
    /// not recorded (the newest conversation opens).</summary>
    public string? ChatConversation { get; init; }

    /// <summary>The model the user last picked for the chat; a fresh chat starts with it.</summary>
    public string? ChatModel { get; init; }

    /// <summary>Think is off in the chat: models that can think answer right away.</summary>
    public bool ChatAnswersRightAway { get; init; }

    /// <summary>The language servers whose offer was turned down; they are not offered again by themselves.</summary>
    public List<string> DeclinedServers { get; init; } = [];

    /// <summary>The folder the last new project was made in (New Project offers it again).</summary>
    public string? ProjectLocation { get; init; }

    /// <summary>The place of <paramref name="path"/> in <paramref name="folder"/> as it was left, or null.</summary>
    public FilePlace? PlaceOf(string? folder, string path) => Places.GetValueOrDefault(folder ?? "")?.FindLast(p => p.Path == path);

    /// <summary>The session with these places noted for <paramref name="folder"/> (each replaces the file's older one).</summary>
    public SessionState WithPlaces(string? folder, IReadOnlyList<FilePlace> places)
    {
        if (places.Count == 0) return this;
        var known = Places.GetValueOrDefault(folder ?? "") ?? [];
        var paths = places.Select(p => p.Path).ToHashSet(StringComparer.Ordinal);
        List<FilePlace> list = [.. known.Where(p => !paths.Contains(p.Path)), .. places];
        if (list.Count > PlacesKept) list.RemoveRange(0, list.Count - PlacesKept);
        return this with { Places = new Dictionary<string, List<FilePlace>>(Places) { [folder ?? ""] = list } };
    }

    public SessionState WithRecent(string folder)
    {
        List<string> recent = [folder, .. RecentFolders.Where(f => f != folder).Take(19)];
        // Places are kept for the folders still in the list (and for windows without one), so the file does not grow forever.
        return this with
        {
            RecentFolders = recent,
            LastFolder = folder,
            Places = Places.Where(p => p.Key.Length == 0 || recent.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value),
            Grid = Grid.Where(p => p.Key.Length == 0 || recent.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value),
        };
    }

    public static async Task<SessionState> ReadAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return new SessionState();
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<SessionState>(stream, WickedSettings.Json, ct).ConfigureAwait(false) ?? new SessionState();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            Log.Warn($"The session could not be read ({ex.Message}); starting fresh");
            return new SessionState();
        }
    }

    public Task WriteAsync(string path, CancellationToken ct) =>
        Files.TextFile.WriteAsync(path, JsonSerializer.Serialize(this, WickedSettings.Json) + "\n", Files.FileEncoding.Utf8, ct);
}

/// <summary>Where a file was left: the caret's offset and the first line in view.</summary>
public sealed record FilePlace(string Path, int Caret, int Top);

/// <summary>A folder's tabs as they stood, left to right, and the place in <see cref="Items"/> of the one in front (-1: none of them).</summary>
public sealed record SessionTabs(List<SessionTab> Items, int Front);

/// <summary>One tab to bring back: a file, a view of one, or a comparison.</summary>
/// <param name="Kind">One of the kinds named below; a kind this version does not know is skipped.</param>
/// <param name="Path">The file, the file a preview shows, or the file on the right of a comparison; null for a view that belongs to no file.</param>
public sealed record SessionTab(string Kind, string? Path = null)
{
    /// <summary>A file in its editor (a picture in its viewer).</summary>
    public const string File = "file";

    /// <summary>The Markdown preview of <see cref="Path"/>.</summary>
    public const string Preview = "preview";

    /// <summary>The Keyboard Shortcuts editor.</summary>
    public const string Shortcuts = "shortcuts";

    /// <summary>Two files side by side: <see cref="Left"/> and <see cref="Path"/>.</summary>
    public const string Compare = "compare";

    /// <summary>The text of <see cref="Path"/> on disk beside what its tab holds.</summary>
    public const string CompareSaved = "compare-saved";

    /// <summary>A file's changes in a Git repository: <see cref="Git"/> says which.</summary>
    public const string GitDiff = "git-diff";

    /// <summary>The tab was pinned.</summary>
    public bool Pinned { get; init; }

    /// <summary>The file on the left of a comparison of two files.</summary>
    public string? Left { get; init; }

    /// <summary>What a Git comparison shows.</summary>
    public SessionGitDiff? Git { get; init; }

    /// <summary>The same tab, whether pinned or not: a tab listed once is found by this.</summary>
    public bool SameTab(SessionTab other) => Kind == other.Kind && Path == other.Path && Left == other.Left && Git == other.Git;
}

/// <summary>A Git comparison to bring back.</summary>
/// <param name="Repository">The repository's folder.</param>
/// <param name="File">The file in it, with '/'.</param>
/// <param name="Original">Where a renamed file came from.</param>
/// <param name="What">"working" (the work tree against the index), "index" (the index against HEAD) or "commit".</param>
/// <param name="Commit">The commit, for "commit".</param>
/// <param name="Title">The tab's title.</param>
public sealed record SessionGitDiff(string Repository, string File, string? Original, string What, string? Commit, string Title);

/// <summary>
/// A part of the editor area: a group with its tabs, or a row or column of parts (<see cref="Parts"/>), each with its share
/// of the room.
/// </summary>
public sealed record SessionPart
{
    /// <summary>The part's share of its row or column.</summary>
    public double Size { get; init; } = 1;

    /// <summary>For a row or column: side by side (true) or one above another.</summary>
    public bool Horizontal { get; init; }

    /// <summary>The parts of a row or column; null for a group.</summary>
    public List<SessionPart>? Parts { get; init; }

    /// <summary>A group's tabs, left to right; null for a row or column.</summary>
    public List<SessionTab>? Tabs { get; init; }

    /// <summary>The place in <see cref="Tabs"/> of the tab in front (-1: none).</summary>
    public int Front { get; init; } = -1;

    /// <summary>The group the keyboard was in.</summary>
    public bool Active { get; init; }

    /// <summary>The groups in reading order.</summary>
    public IEnumerable<SessionPart> Groups() => Parts is { Count: > 0 } ? Parts.Where(p => p is not null).SelectMany(p => p.Groups()) : [this];
}

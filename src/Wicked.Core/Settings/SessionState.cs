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

    /// <summary>Per folder: its breakpoints, exception filters, watch expressions and the launch configuration last chosen.</summary>
    public Dictionary<string, Wicked.Core.Debug.DebugWorkspaceState> Debug { get; init; } = [];

    public double WindowWidth { get; init; } = 1440;

    public double WindowHeight { get; init; } = 900;

    public bool WindowMaximized { get; init; }

    /// <summary>The panel under the editors as it was left: shown or not, its tab, its height (0: the default).</summary>
    public bool PanelVisible { get; init; }

    public string? PanelTab { get; init; }

    public double PanelHeight { get; init; }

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

    public SessionState WithRecent(string folder) => this with
    {
        RecentFolders = [folder, .. RecentFolders.Where(f => f != folder).Take(19)],
        LastFolder = folder,
    };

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

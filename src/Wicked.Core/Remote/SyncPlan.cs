namespace Wicked.Core.Remote;

/// <summary>What to do about one file.</summary>
public enum SyncStep
{
    /// <summary>Both sides have the same text: note it.</summary>
    Same,
    Pull,
    Push,
    DeleteLocal,
    DeleteRemote,

    /// <summary>Changed on both sides: neither is touched until the user picks one.</summary>
    Conflict,

    /// <summary>Gone on both sides.</summary>
    Forget,
}

/// <summary>A file as it was when both sides last agreed.</summary>
/// <param name="Remote">Its size, times, mode and number there; empty when they could not be trusted to show the next change.</param>
/// <param name="Size">Its size here.</param>
/// <param name="Ticks">Its write time here.</param>
/// <param name="Hash">Its content.</param>
public sealed record SyncedFile(string Remote, long Size, long Ticks, string Hash);

/// <summary>
/// The rules for keeping a local copy and the real folder the same. Contents decide, never clocks: a file is only written
/// or deleted on one side when that side still has what both last agreed on.
/// </summary>
public static class SyncPlan
{
    /// <param name="agreed">The content both sides last had, or null.</param>
    /// <param name="local">The content here now, or null when the file is not here.</param>
    /// <param name="remote">The content there now, or null when the file is not there.</param>
    /// <param name="sawItHere">The file was here since the folder was opened, so its absence means that it was deleted. Otherwise the local copy is just incomplete.</param>
    public static SyncStep Decide(string? agreed, string? local, string? remote, bool sawItHere)
    {
        if (local == remote) return local is null ? SyncStep.Forget : SyncStep.Same;
        if (local is null) return remote == agreed && sawItHere ? SyncStep.DeleteRemote : SyncStep.Pull;
        if (remote is null) return local == agreed ? SyncStep.DeleteLocal : SyncStep.Push;
        if (remote == agreed) return SyncStep.Push;
        return local == agreed ? SyncStep.Pull : SyncStep.Conflict;
    }

    /// <summary>
    /// Whether a path from the other side may be used here: relative, inside the folder, no version-control internals, and a
    /// name both sides can hold.
    /// </summary>
    public static bool IsUsable(string path)
    {
        if (path.Length == 0 || path[0] == '/' || path.Contains('\\', StringComparison.Ordinal)) return false; // not a path of this PC
        foreach (var part in path.Split('/')) // not a path of this PC
        {
            if (part.Length == 0 || part is "." or ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase) || part.StartsWith(".wicked-", StringComparison.Ordinal)) return false;
            if (part.Any(char.IsControl)) return false;
            if (OperatingSystem.IsWindows() && (part.AsSpan().IndexOfAny("<>:\"|?*") >= 0 || part[^1] is '.' or ' ')) return false;
        }

        return true;
    }
}

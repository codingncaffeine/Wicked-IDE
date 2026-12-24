using System.Diagnostics;
using System.Text.Json;
using Avalonia.Threading;
using Wicked.Core;
using Wicked.Core.Files;
using Wicked.Editor.Syntax;

namespace Wicked.App.Workbench;

/// <summary>
/// An unsaved file's text as kept on disk until it is saved, closed or brought back. <c>Stamp</c> and <c>BaseHash</c> say
/// which text of the file the edits were made on (its time on disk and a hash of it), so that bringing them back can tell
/// when the file has moved on since; backups written before these existed have neither.
/// </summary>
public sealed record UnsavedBackup(string? Path, string? Folder, string Text, string LineBreak, string Encoding, bool Bom, string? Language, int ProcessId,
    DateTime? Stamp = null, string? BaseHash = null, int? Caret = null);

/// <summary>
/// files.hotExit, as VS Code has it on by default: the text of every unsaved file is kept in the profile a moment after each
/// edit (so a crash loses at most that moment), closing the window asks nothing, and the next window on the same folder
/// opens those files again, still unsaved. A file that is saved, or closed with an answer, loses its backup. Backups are
/// written and read on workers; a backup made by another window that is still running is left to it. Unsaved text that
/// comes back over a file that has changed since is still brought back, but the tab knows: it says so, and saving asks.
/// </summary>
public sealed class HotExit
{
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(1);

    private readonly Workbench _bench;
    private readonly string _folder;
    private readonly Func<bool> _enabled;
    private readonly Dictionary<EditorTab, (string Id, DispatcherTimer Timer)> _tabs = [];
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Wicked.Editor.Text.Rope, string> _hashes = [];
    private bool _exiting;

    public HotExit(Workbench bench, string folder, Func<bool> enabled)
    {
        _bench = bench;
        _folder = folder;
        _enabled = enabled;
        bench.TabOpened += OnOpened;
        bench.TabClosed += OnClosed;
    }

    private string FileOf(string id) => Path.Combine(_folder, id + ".json");

    private void OnOpened(EditorTab tab)
    {
        if (tab.ViewFactory is not null || _tabs.ContainsKey(tab)) return;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = Delay };
        var id = Guid.NewGuid().ToString("N");
        _tabs[tab] = (id, timer);
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _ = WriteAsync(tab);
        };
        void Later()
        {
            timer.Stop();
            timer.Start();
        }

        tab.Document.Changed += _ => Later();
        tab.Document.DirtyChanged += Later;
    }

    private void OnClosed(EditorTab tab)
    {
        if (!_tabs.Remove(tab, out var entry)) return;
        entry.Timer.Stop();
        // Closed with an answer (saved, or not saved on purpose): its backup goes. Closing the window keeps them.
        if (!_exiting) Delete(entry.Id);
    }

    /// <summary>Keeps the tab's text now, or drops its backup when it has nothing unsaved.</summary>
    private Task WriteAsync(EditorTab tab)
    {
        if (!_tabs.TryGetValue(tab, out var entry)) return Task.CompletedTask;
        if (!tab.IsDirty || !_enabled())
        {
            Delete(entry.Id);
            return Task.CompletedTask;
        }

        var text = tab.Document.Text;
        var saved = tab.SavedText;
        var backup = new UnsavedBackup(tab.Path, _bench.Root, "", tab.Document.LineBreak, tab.Encoding.Name, tab.Encoding.Bom, tab.Language?.Id, Environment.ProcessId,
            tab.Path is null ? null : tab.LastWriteUtc, null, tab.Document.Primary.Active);
        var file = FileOf(entry.Id);
        return Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(_folder);
                var temp = file + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(backup with { Text = text.ToString(), BaseHash = saved is null ? null : _hashes.GetValue(saved, Hash) }));
                File.Move(temp, file, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Keeping an unsaved file failed: {ex.Message}");
            }
        });
    }

    private void Delete(string id) => _ = Task.Run(() =>
    {
        try
        {
            File.Delete(FileOf(id));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    });

    /// <summary>The window is closing: every unsaved file is kept now, and no backup is dropped from here on.</summary>
    public async Task FlushAsync()
    {
        _exiting = true;
        foreach (var (tab, entry) in _tabs.ToList())
        {
            entry.Timer.Stop();
            await WriteAsync(tab);
        }
    }

    private static string Hash(Wicked.Editor.Text.Rope text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())));

    /// <summary>The folder changed under the open tabs (a first folder opened in a window that had none): their backups follow it.</summary>
    public async Task RewriteAsync()
    {
        foreach (var tab in _tabs.Keys.ToList()) await WriteAsync(tab);
    }

    /// <summary>A file's unsaved text came back although the file has changed on disk since that text was made.</summary>
    public event Action<EditorTab>? CameBackOverNewerFile;

    /// <summary>
    /// Brings back the unsaved files kept for this window's folder (those of a window with no folder, when it has none): each
    /// opens again with its unsaved text, the oldest first. Returns how many came back.
    /// </summary>
    public async Task<int> RestoreAsync()
    {
        var folder = _bench.Root;
        var found = await Task.Run(() =>
        {
            var list = new List<(string File, UnsavedBackup Backup, DateTime Written)>();
            if (!Directory.Exists(_folder)) return list;
            foreach (var file in Directory.EnumerateFiles(_folder, "*.json"))
            {
                try
                {
                    if (JsonSerializer.Deserialize<UnsavedBackup>(File.ReadAllText(file)) is { } backup && backup.Folder == folder && !Running(backup.ProcessId))
                        list.Add((file, backup, File.GetLastWriteTimeUtc(file)));
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                {
                    Log.Warn($"An unsaved file's backup {Path.GetFileName(file)} could not be read: {ex.Message}");
                }
            }

            return list.OrderBy(b => b.Written).ToList();
        });

        var back = 0;
        foreach (var (file, backup, written) in found)
        {
            // A tab of this window that is being edited keeps its text; the backup waits for a window that has none.
            if (backup.Path is { } taken && _bench.AllTabs.Any(t => t.Path == taken && t.IsDirty)) continue;
            // A file that is open in any group takes its text back there; it is not opened again in the group in front.
            EditorTab? tab = backup.Path is null ? _bench.NewFile()
                : _bench.AllTabs.FirstOrDefault(t => t.Path == backup.Path && t.ViewFactory is null)
                ?? (File.Exists(backup.Path) ? await _bench.OpenAsync(backup.Path) : _bench.OpenNew(backup.Path));
            if (tab is null) continue;
            if (backup.Path is null && backup.Language is { } language) _bench.ChangeLanguage(tab, Languages.ForName(language));
            var onDisk = tab.SavedText;
            var stamp = tab.LastWriteUtc;
            var (rope, same, moved) = await Task.Run(() =>
            {
                var text = Wicked.Editor.Text.TextLoading.Normalize(backup.Text).Text;
                if (onDisk is null) return (text, false, false);
                if (text.SameText(onDisk)) return (text, true, false);
                // The file is not the one these edits were made on: another time and another text (a backup from before
                // either was kept tells by its own time: a file written after it has moved on).
                var movedOn = backup.Stamp is { } made ? made != stamp && backup.BaseHash != Hash(onDisk) : stamp > written;
                return (text, false, movedOn);
            });
            if (!same)
            {
                tab.Encoding = new FileEncoding(backup.Encoding, backup.Bom);
                tab.Document.LineBreak = backup.LineBreak;
                tab.Document.ReplaceAll(rope);
                if (backup.Caret is { } caret) tab.Document.SetSelections([Wicked.Editor.Model.Selection.Caret(Math.Clamp(caret, 0, rope.Length))]);
                back++;
            }

            if (moved)
            {
                // The tab stands on the file as the edits knew it, so a save finds the newer one and asks.
                tab.LastWriteUtc = backup.Stamp ?? default;
                tab.SavedText = null;
                Log.Info($"Unsaved text of {backup.Path} came back; the file has changed on disk since it was made");
                CameBackOverNewerFile?.Invoke(tab);
            }

            _ = Task.Run(() => File.Delete(file));
        }

        return back;
    }

    /// <summary>Another Wicked that is still running made it (its own backups are its business).</summary>
    private static bool Running(int processId)
    {
        if (processId == Environment.ProcessId) return false;
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited && process.ProcessName.Contains("wicked", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }
}

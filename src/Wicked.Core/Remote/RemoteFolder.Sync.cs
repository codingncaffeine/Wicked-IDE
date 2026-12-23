using System.Collections.Immutable;
using System.Formats.Tar;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Wicked.Core.Files;

namespace Wicked.Core.Remote;

public sealed partial class RemoteFolder
{
    private const string Tab = "\t";

    private sealed record Here(long Size, long Ticks);

    /// <summary>
    /// One comparison of both sides, and what follows from it. Callers wait for each other; when it returns, what was saved
    /// here before the call is there, and what was there is here.
    /// </summary>
    public Task SyncAsync(CancellationToken ct = default)
    {
        // Callers that wait at the same time share the comparison that has not begun yet.
        lock (_waitingGate)
        {
            _waiting ??= Task.Run(CompareAsync, CancellationToken.None);
            return _waiting.WaitAsync(ct);
        }
    }

    private readonly Lock _waitingGate = new();
    private Task? _waiting;

    private async Task CompareAsync()
    {
        var ct = _stop.Token;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        lock (_waitingGate) _waiting = null;
        try
        {
            if (!Directory.Exists(Local)) throw new RemoteException("The local copy of the folder is gone. Open the folder again.");
            await ListAsync(ct).ConfigureAwait(false);
            // The ignore files first: they decide what the rest is.
            var changed = await PassAsync(p => p == ".gitignore" || p.EndsWith("/.gitignore", StringComparison.Ordinal), new IgnoreRules(), ct).ConfigureAwait(false); // not a path of this PC
            var rules = new IgnoreRules();
            foreach (var path in _there.Keys.Where(p => p == ".gitignore" || p.EndsWith("/.gitignore", StringComparison.Ordinal)).Order(StringComparer.Ordinal)) // not a path of this PC
            {
                var file = Full(path);
                if (File.Exists(file)) rules.AddGitignore(path.Length > 11 ? path[..^11] : "", await File.ReadAllLinesAsync(file, ct).ConfigureAwait(false));
            }

            changed |= await PassAsync(_ => true, rules, ct).ConfigureAwait(false);
            if (changed) WriteNotes();
            ShowGit();
            SetState(RemoteState.Connected, "");
        }
        finally
        {
            _gate.Release();
        }
    }

    private string Full(string path) => Path.Combine(Local, path.Replace('/', Path.DirectorySeparatorChar)); // not a path of this PC

    private string Go => $"cd -- {RemoteShell.Quote(Place.Root)} || {{ echo 'The folder {Place.Root.Replace("'", "", StringComparison.Ordinal)} does not exist there or cannot be opened.' >&2; exit 91; }}\n";

    /// <summary>A shell function that names a file's state, the same way the listing does.</summary>
    private string Sig => _abilities.FindPrints
        ? "sig() { find \"$1\" -maxdepth 0 -type f -printf '%s %T@ %C@ %m %i' 2>/dev/null; }\n"
        : $"sig() {{ [ -f \"$1\" ] && [ ! -L \"$1\" ] && {StatCommand("")} \"$1\" 2>/dev/null; }}\n";

    private string StatCommand(string prefix) => _abilities.BsdStat ? $"stat -f '{prefix}%z %m %c %Lp %i{(prefix.Length > 0 ? Tab + "%N" : "")}'" : $"stat -c '{prefix}%s %Y %Z %a %i{(prefix.Length > 0 ? Tab + "%n" : "")}'";

    /// <summary>Asks what is there. The whole list only comes over when it changed.</summary>
    private async Task ListAsync(CancellationToken ct)
    {
        var prune = "-name '.wicked-*' -prune -o -type d \\( " + string.Join(" -o ", LeftThere.Select(n => $"-name {n}")) + " \\) -prune -o";
        var list = _abilities.FindPrints
            ? $"find . {prune} -type f -printf 'f\\t%s %T@ %C@ %m %i\\t%p\\n' -o -type d -printf 'd\\t-\\t%p\\n'"
            : $"find . {prune} -type f -exec {StatCommand("f" + Tab)} {{}} +; find . {prune} -type d -print | sed 's/^/d{Tab}-{Tab}/'";
        var script = Go + $$"""
            list() {
              {{list}}
              if [ -d .git ]; then
                for g in HEAD index packed-refs MERGE_HEAD MERGE_MSG CHERRY_PICK_HEAD REVERT_HEAD BISECT_LOG FETCH_HEAD ORIG_HEAD rebase-merge rebase-apply; do
                  [ -e ".git/$g" ] && printf 'g\t%s\t%s\n' "$(ls -ldi ".git/$g" | tr -s ' \t' '  ')" "$g"
                done
                printf 'g\t%s\trefs\n' "$(ls -lRi .git/refs | cksum)"
              fi
            }
            t=$(mktemp) || exit 92
            trap 'rm -f "$t"' EXIT
            printf 'n\t%s\n' "$(date +%s)"
            list 2>/dev/null > "$t"
            s=$(cksum < "$t")
            printf 's\t%s\n' "$s"
            [ "$s" = {{RemoteShell.Quote(_sum)}} ] || cat "$t"
            printf 'e\n'
            """;
        var text = await _shell.TextAsync(script, ct).ConfigureAwait(false);
        var lines = text.Split('\n');
        // A connection cut in the middle must not look like deleted files.
        if (lines.Length < 4 || lines[^2] != "e" || !lines[0].StartsWith("n\t", StringComparison.Ordinal) || !lines[1].StartsWith("s\t", StringComparison.Ordinal)) throw new RemoteException($"The answer from {Place.Target} was cut short.");
        var sum = lines[1][2..];
        if (sum == _sum) return;
        var now = long.Parse(lines[0].AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var folders = new HashSet<string>(StringComparer.Ordinal);
        var git = new Dictionary<string, string>(StringComparer.Ordinal);
        var left = 0;
        var fresh = false;
        foreach (var line in lines.AsSpan(2, lines.Length - 4))
        {
            var parts = line.Split('\t', 3);
            if (parts.Length < 3) continue;
            if (parts[0] == "g")
            {
                git[parts[2]] = parts[1];
                continue;
            }

            if (parts[0] is not ("f" or "d") || !parts[2].StartsWith("./", StringComparison.Ordinal)) continue;
            var path = parts[2][2..];
            var usable = SyncPlan.IsUsable(path);
            if (parts[0] == "d")
            {
                if (usable) folders.Add(path);
                continue;
            }

            var state = parts[1].Split(' ');
            if (!usable || state.Length < 3 || !long.TryParse(state[0], NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size > LargestFile)
            {
                left++;
                continue;
            }

            // Whole seconds cannot show a second change within the same one: look at such a file again next time.
            if (!_abilities.FindPrints && (long.Parse(state[1], CultureInfo.InvariantCulture) >= now - 1 || long.Parse(state[2], CultureInfo.InvariantCulture) >= now - 1)) fresh = true;
            files[path] = parts[1];
        }

        if (files.Count > MostFiles) throw new RemoteException($"The folder has {files.Count.ToString("N0", CultureInfo.CurrentCulture)} files, more than the {MostFiles.ToString("N0", CultureInfo.CurrentCulture)} that Wicked copies. Open a smaller folder inside it.");
        _there = files;
        _foldersThere = folders;
        _gitThere = git;
        _sum = fresh ? "" : sum;
        if (LeftOut != left)
        {
            LeftOut = left;
            Changed?.Invoke();
        }
    }

    /// <summary>The files and folders of the copy. An unreadable folder fails the comparison: it must not look deleted.</summary>
    private (Dictionary<string, Here> Files, HashSet<string> Folders) Look(Func<string, bool, bool> left)
    {
        var files = new Dictionary<string, Here>(StringComparer.Ordinal);
        var folders = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>([""]);
        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
        while (pending.TryPop(out var folder))
        {
            foreach (var entry in new DirectoryInfo(Full(folder)).EnumerateFileSystemInfos("*", options))
            {
                var path = folder.Length == 0 ? entry.Name : folder + "/" + entry.Name;
                var isFolder = entry is DirectoryInfo;
                if (!SyncPlan.IsUsable(path) || isFolder && LeftThere.Contains(entry.Name) || left(path, isFolder)) continue;
                if (entry is FileInfo file)
                {
                    // A save writes beside the file and moves it into place.
                    if (!(entry.Name.StartsWith('.') && entry.Name.EndsWith(".tmp", StringComparison.Ordinal) && entry.Name.Contains(".wicked-", StringComparison.Ordinal))) files[path] = new Here(file.Length, file.LastWriteTimeUtc.Ticks);
                }
                else
                {
                    folders.Add(path);
                    pending.Push(path);
                }
            }
        }

        return (files, folders);
    }

    private async Task<bool> PassAsync(Func<string, bool> wanted, IgnoreRules rules, CancellationToken ct)
    {
        var ignored = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool Ignored(string folder)
        {
            if (folder.Length == 0) return false;
            if (ignored.TryGetValue(folder, out var known)) return known;
            var slash = folder.LastIndexOf('/'); // not a path of this PC
            return ignored[folder] = Ignored(slash < 0 ? "" : folder[..slash]) || rules.IsIgnored(folder, true);
        }

        // Ignored folders stay on the other side; an ignored file by itself (.env) is part of the project.
        bool InIgnored(string path) => path.LastIndexOf('/') is var slash and > 0 && Ignored(path[..slash]); // not a path of this PC
        var (here, foldersHere) = await Task.Run(() => Look((path, isFolder) => isFolder && Ignored(path)), ct).ConfigureAwait(false);
        var paths = here.Keys.Union(_there.Keys).Union(_files.Keys).Where(p => wanted(p) && !InIgnored(p)).ToList();

        // What differs from the last agreement, by the cheap signs first and by content after that.
        var fetch = paths.Where(p => _there.TryGetValue(p, out var sig) && (!_files.TryGetValue(p, out var known) || known.Remote != sig || !here.ContainsKey(p) && !_seenHere.Contains(p))).ToList();
        var staged = Path.Combine(Folder, "incoming");
        if (Directory.Exists(staged)) Directory.Delete(staged, true);
        var came = fetch.Count > 0 ? await FetchAllAsync(fetch, staged, ct).ConfigureAwait(false) : [];
        var push = new List<(string Op, string Path)>();
        var conflicts = new List<string>();
        var deletes = new List<string>();
        var changed = false;
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            var known = _files.GetValueOrDefault(path);
            var have = here.GetValueOrDefault(path);
            string? there = null;
            if (_there.ContainsKey(path))
            {
                if (known is not null && known.Remote == _there[path]) there = known.Hash;
                else if (came.TryGetValue(path, out var arrived)) there = arrived.Hash;
                else continue; // it went away or could not be read while it was fetched: the next comparison shows which
            }

            var local = have is null ? null : known is not null && known.Size == have.Size && known.Ticks == have.Ticks ? known.Hash : await HashAsync(Full(path), ct).ConfigureAwait(false);
            if (have is not null) _seenHere.Add(path);
            var step = SyncPlan.Decide(known?.Hash, local, there, _seenHere.Contains(path));
            if (step == SyncStep.Conflict && _choices.Remove(path, out var mine)) step = mine ? SyncStep.Push : SyncStep.Pull;
            switch (step)
            {
                case SyncStep.Same:
                    var agreed = new SyncedFile(Trusted(_there[path]), have!.Size, have.Ticks, local!);
                    if (known != agreed)
                    {
                        _files[path] = agreed;
                        changed = true;
                    }

                    break;
                case SyncStep.Pull when came.TryGetValue(path, out var arrived):
                    if (Bring(path, arrived, have)) changed = true;
                    break;
                case SyncStep.Pull:
                    // Only the copy lost it: next time it is fetched.
                    _files.Remove(path);
                    _sum = "";
                    changed = true;
                    Nudge();
                    break;
                case SyncStep.Push when have!.Size > LargestFile:
                    if (_toldLarge.Add(path)) Told?.Invoke($"{path} is larger than {LargestFile / 1024 / 1024} MB, so it was not sent to {Place.Target}.");
                    break;
                case SyncStep.Push when _refused.TryGetValue(path, out var refused) && refused.Ticks == have!.Ticks && refused.Until > Environment.TickCount64:
                    break;
                case SyncStep.Push:
                    push.Add(("P", path));
                    break;
                case SyncStep.DeleteRemote:
                    deletes.Add(path);
                    break;
                case SyncStep.DeleteLocal:
                    if (Same(path, have!)) File.Delete(Full(path));
                    _files.Remove(path);
                    changed = true;
                    break;
                case SyncStep.Conflict:
                    conflicts.Add(path);
                    break;
                case SyncStep.Forget:
                    _files.Remove(path);
                    changed = true;
                    break;
            }
        }

        // Most of the project gone at once is more likely an accident with the copy than a wish: it comes back.
        if (deletes.Count > 25 && deletes.Count > _files.Count / 2)
        {
            foreach (var path in deletes)
            {
                _files.Remove(path);
                _seenHere.Remove(path);
            }

            _sum = "";
            changed = true;
            Nudge();
            Told?.Invoke($"{deletes.Count.ToString("N0", CultureInfo.CurrentCulture)} files disappeared from the local copy at once. They were not deleted on {Place.Target} and are being copied again. To delete that much, use the terminal.");
            deletes.Clear();
        }

        push.AddRange(deletes.Select(p => ("D", p)));
        if (wanted("any"))
        {
            push.InsertRange(0, foldersHere.Where(f => !_folders.Contains(f) && !_foldersThere.Contains(f)).Order(StringComparer.Ordinal).Select(f => ("M", f)));
            push.AddRange(_folders.Where(f => _seenHere.Contains(f + "/") && !foldersHere.Contains(f) && _foldersThere.Contains(f) && !Ignored(f)).OrderDescending(StringComparer.Ordinal).Select(f => ("X", f)));
            foreach (var folder in _foldersThere.Where(f => !foldersHere.Contains(f) && !(_folders.Contains(f) && _seenHere.Contains(f + "/")) && !Ignored(f))) Directory.CreateDirectory(Full(folder));
            foreach (var folder in _folders.Where(f => foldersHere.Contains(f) && !_foldersThere.Contains(f)).OrderDescending(StringComparer.Ordinal))
            {
                if (!Directory.EnumerateFileSystemEntries(Full(folder)).Any()) Directory.Delete(Full(folder));
            }

            var both = foldersHere.Union(_foldersThere.Where(f => !Ignored(f))).ToHashSet(StringComparer.Ordinal);
            foreach (var folder in both) _seenHere.Add(folder + "/");
            if (!both.SetEquals(_folders))
            {
                _folders.Clear();
                _folders.UnionWith(both);
                changed = true;
            }

            ImmutableArray<string> sorted = [.. conflicts.Order(StringComparer.Ordinal)];
            if (!sorted.SequenceEqual(Conflicts))
            {
                Conflicts = sorted;
                Changed?.Invoke();
            }
        }

        if (push.Count > 0)
        {
            await SendAsync(push, ct).ConfigureAwait(false);
            changed = true;
        }

        return changed;
    }

    private readonly HashSet<string> _toldLarge = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _choices = new(StringComparer.Ordinal);

    /// <summary>Settles a file changed on both sides: this PC's text goes over, or the other side's comes here.</summary>
    public async Task ResolveAsync(string path, bool keepMine, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        _choices[path] = keepMine;
        _gate.Release();
        await SyncAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The other side's text of a file, to compare with.</summary>
    public async Task<string> ReadThereAsync(string path, CancellationToken ct = default)
    {
        using var content = new MemoryStream();
        await _shell.RunAsync(Go + $"cat -- {RemoteShell.Quote("./" + path)}", null, output => output.CopyToAsync(content, ct), ct).ConfigureAwait(false);
        return TextFile.Decode(content.ToArray()).Text;
    }

    /// <summary>A state worth remembering: without fine times the next look must read the file once more.</summary>
    private string Trusted(string sig) => _abilities.FindPrints || _sum.Length > 0 ? sig : "";

    private bool Same(string path, Here seen)
    {
        var info = new FileInfo(Full(path));
        return info.Exists && info.Length == seen.Size && info.LastWriteTimeUtc.Ticks == seen.Ticks;
    }

    /// <summary>Puts a fetched file into the copy, unless the user saved it in the meantime.</summary>
    private bool Bring(string path, (string File, string Hash, bool Executable) arrived, Here? have)
    {
        var target = Full(path);
        if (have is null ? File.Exists(target) : !Same(path, have)) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (arrived.Executable && !OperatingSystem.IsWindows()) File.SetUnixFileMode(arrived.File, File.GetUnixFileMode(arrived.File) | UnixFileMode.UserExecute);
        File.Move(arrived.File, target, overwrite: true);
        var info = new FileInfo(target);
        _files[path] = new SyncedFile(Trusted(_there[path]), info.Length, info.LastWriteTimeUtc.Ticks, arrived.Hash);
        _seenHere.Add(path);
        return true;
    }

    private static async Task<string?> HashAsync(string file, CancellationToken ct)
    {
        try
        {
            await using var stream = File.OpenRead(file);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Brings files into a staging folder as one archive. Only names that were asked for are taken from it.</summary>
    private async Task<Dictionary<string, (string File, string Hash, bool Executable)>> FetchAllAsync(List<string> paths, string staged, CancellationToken ct)
    {
        Directory.CreateDirectory(staged);
        var asked = paths.ToHashSet(StringComparer.Ordinal);
        var came = new Dictionary<string, (string, string, bool)>(StringComparer.Ordinal);
        // A file that vanished or grew makes tar complain; what came is still good, and the rest is looked at again.
        var script = Go + "tar -cf - -T /dev/stdin 2>/dev/null; true";
        await _shell.RunAsync(script, async input =>
        {
            await using var writer = new StreamWriter(input, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\n" };
            foreach (var path in paths) await writer.WriteLineAsync($"./{path}").ConfigureAwait(false);
        }, async output =>
        {
            await using var tar = new TarReader(output);
            while (await tar.GetNextEntryAsync(false, ct).ConfigureAwait(false) is { } entry)
            {
                static string Clean(string name) => name.StartsWith("./", StringComparison.Ordinal) ? name[2..] : name;
                var path = Clean(entry.Name);
                if (!asked.Contains(path)) continue;
                var file = Path.Combine(staged, came.Count.ToString(CultureInfo.InvariantCulture));
                if (entry.EntryType is TarEntryType.HardLink && came.TryGetValue(Clean(entry.LinkName), out var first))
                {
                    File.Copy(first.Item1, file);
                    came[path] = (file, first.Item2, first.Item3);
                }
                else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile)
                {
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    await using (var target = File.Create(file))
                    {
                        var buffer = new byte[81920];
                        int n;
                        while (entry.DataStream is { } data && (n = await data.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                        {
                            hash.AppendData(buffer, 0, n);
                            await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                        }
                    }

                    came[path] = (file, Convert.ToHexStringLower(hash.GetHashAndReset()), (entry.Mode & UnixFileMode.UserExecute) != 0);
                }
            }

            await output.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        return came;
    }

    /// <summary>
    /// Sends files, new folders and deletions in one go. Each is only carried out when the file there is still the one that
    /// was compared, and an existing file is written into, so it keeps its owner, its mode and its links.
    /// </summary>
    private async Task SendAsync(List<(string Op, string Path)> steps, CancellationToken ct)
    {
        var sent = new Dictionary<string, (Here Here, string Hash)>(StringComparer.Ordinal);
        var script = Go + Sig + $$"""
            S=.wicked-sync-$$
            mkdir "$S" || exit 92
            trap 'rm -rf "$S"' EXIT
            tar -xf - -C "$S" || exit 93
            while IFS='{{Tab}}' read -r n want p; do
              case $n in
                M) mkdir -p "$p"; continue;;
                X) rmdir "$p" 2>/dev/null; continue;;
              esac
              have=$(sig "$p"); [ -n "$have" ] || have=-
              if [ "$have" != "$want" ] || { [ "$have" = - ] && { [ -e "$p" ] || [ -L "$p" ]; }; }; then
                if [ -L "$p" ] || { [ -e "$p" ] && [ ! -f "$p" ]; }; then printf 'failed\t%s\tthere is a link or a folder with that name\n' "$p"; else printf 'changed\t%s\t-\n' "$p"; fi
                continue
              fi
              if [ "$n" = D ]; then
                e=$(rm -f "$p" 2>&1) && printf 'gone\t%s\t-\n' "$p" || printf 'failed\t%s\t%s\n' "$p" "$e"
                continue
              fi
              if [ "$have" = - ]; then
                e=$({ mkdir -p "${p%/*}" && mv "$S/$n" "$p"; } 2>&1) && { [ "$(id -u)" != 0 ] || chown "$(ls -ldn "${p%/*}" | awk '{print $3 ":" $4}')" "$p" 2>/dev/null; true; }
              else
                e=$({ cat "$S/$n" > "$p"; } 2>&1)
              fi && printf 'ok\t%s\t%s\n' "$p" "$(sig "$p")" || printf 'failed\t%s\t%s\n' "$p" "$(printf %s "$e" | tr '\n\t' '  ')"
            done < "$S/steps"
            printf 'end\n'
            """;
        var text = "";
        await _shell.RunAsync(script, async input =>
        {
            await using var tar = new TarWriter(input, TarEntryFormat.Ustar, leaveOpen: true);
            var list = new StringBuilder();
            var number = 0;
            foreach (var (op, path) in steps)
            {
                var want = _there.GetValueOrDefault(path, "-");
                if (op != "P")
                {
                    list.Append(CultureInfo.InvariantCulture, $"{op}\t{want}\t./{path}\n");
                    continue;
                }

                var info = new FileInfo(Full(path));
                if (!info.Exists) continue;
                var here = new Here(info.Length, info.LastWriteTimeUtc.Ticks);
                byte[] bytes;
                try
                {
                    bytes = await File.ReadAllBytesAsync(info.FullName, ct).ConfigureAwait(false);
                }
                catch (FileNotFoundException)
                {
                    continue;
                }

                sent[path] = (here, Convert.ToHexStringLower(SHA256.HashData(bytes)));
                var runs = !OperatingSystem.IsWindows() && (info.UnixFileMode & UnixFileMode.UserExecute) != 0;
                var name = (number++).ToString(CultureInfo.InvariantCulture);
                await Entry(tar, name, bytes, runs, ct).ConfigureAwait(false);
                list.Append(CultureInfo.InvariantCulture, $"{name}\t{want}\t./{path}\n");
            }

            await Entry(tar, "steps", Encoding.UTF8.GetBytes(list.ToString()), false, ct).ConfigureAwait(false);
        }, async output =>
        {
            using var reader = new StreamReader(output, new UTF8Encoding(false));
            text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        // What was listed is out of date now.
        _sum = "";
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split('\t', 3);
            if (parts.Length < 3 || !parts[1].StartsWith("./", StringComparison.Ordinal)) continue;
            var path = parts[1][2..];
            switch (parts[0])
            {
                case "ok" when sent.TryGetValue(path, out var file):
                    _there[path] = parts[2];
                    _files[path] = new SyncedFile(_abilities.FindPrints ? parts[2] : "", file.Here.Size, file.Here.Ticks, file.Hash);
                    _refused.Remove(path);
                    break;
                case "gone":
                    _there.Remove(path);
                    _files.Remove(path);
                    break;
                case "changed" when sent.TryGetValue(path, out var kept) && !_there.ContainsKey(path):
                    // Something is there that the list leaves out (it grew too large): not sent again every few seconds.
                    _refused[path] = (kept.Here.Ticks, Environment.TickCount64 + 60_000);
                    break;
                case "failed":
                    // Not sent again until it is saved again or a minute has passed.
                    var again = _refused.ContainsKey(path);
                    _refused[path] = (sent.TryGetValue(path, out var tried) ? tried.Here.Ticks : 0, Environment.TickCount64 + 60_000);
                    if (!again) Told?.Invoke($"{path} could not be written on {Place.Target}: {parts[2]}");
                    break;
            }
        }

        if (!text.EndsWith("end\n", StringComparison.Ordinal)) throw new RemoteException($"The connection to {Place.Target} ended while files were being sent.");
    }

    private readonly Dictionary<string, (long Ticks, long Until)> _refused = new(StringComparer.Ordinal);

    private static async Task Entry(TarWriter tar, string name, byte[] bytes, bool runs, CancellationToken ct)
    {
        const UnixFileMode plain = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        await tar.WriteEntryAsync(new UstarTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(bytes),
            Mode = runs ? plain | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute : plain,
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The repository itself stays there, and git runs there. Here is only a folder with the names whose coming and going
    /// tells what git is in the middle of, so that Source Control looks again when they change.
    /// </summary>
    private void ShowGit()
    {
        var folder = Path.Combine(Local, ".git");
        if (_gitThere.Count == 0 && !Directory.Exists(folder)) return;
        Directory.CreateDirectory(Path.Combine(folder, "refs"));
        foreach (var (name, state) in _gitThere)
        {
            var file = name switch { "refs" => Path.Combine(folder, "refs", "state"), "rebase-merge" or "rebase-apply" => Path.Combine(folder, name, "state"), _ => Path.Combine(folder, name) };
            if (File.Exists(file) && File.ReadAllText(file) == state) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, state);
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(folder).Where(e => Path.GetFileName(e) != "refs" && !_gitThere.ContainsKey(Path.GetFileName(e))).ToList())
        {
            if (Directory.Exists(entry)) Directory.Delete(entry, true);
            else File.Delete(entry);
        }
    }

    // ── What both sides last agreed on, kept between runs ────────────────────────────────────────

    private string Notes => Path.Combine(Folder, "state.tsv");

    private void ReadNotes()
    {
        if (!File.Exists(Notes)) return;
        foreach (var line in File.ReadLines(Notes))
        {
            var parts = line.Split('\t');
            if (parts.Length == 2 && parts[0] == "d") _folders.Add(parts[1]);
            else if (parts.Length == 5 && long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var size) && long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)) _files[parts[0]] = new SyncedFile(parts[1], size, ticks, parts[4]);
        }
    }

    private void WriteNotes()
    {
        var temp = Notes + ".new";
        File.WriteAllLines(temp, _folders.Select(f => $"d\t{f}").Concat(_files.Select(f => string.Create(CultureInfo.InvariantCulture, $"{f.Key}\t{f.Value.Remote}\t{f.Value.Size}\t{f.Value.Ticks}\t{f.Value.Hash}"))));
        File.Move(temp, Notes, overwrite: true);
    }
}

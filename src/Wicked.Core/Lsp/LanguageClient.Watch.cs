using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wicked.Core.Lsp;

/// <summary>What happened to a file on disk, in the protocol's numbers.</summary>
public enum FileChangeType
{
    Created = 1,
    Changed = 2,
    Deleted = 3,
}

/// <summary>
/// Files that change on disk (<c>workspace/didChangeWatchedFiles</c>). A server registers the paths it wants to hear about;
/// the IDE, which watches the folder anyway, tells the client of every change, and the ones a server asked for are sent on,
/// a batch at a time. Servers that are offered this stop watching by themselves, so without it a file added by a checkout,
/// a package install or the agent would stay unknown to them.
/// </summary>
public sealed partial class LanguageClient
{
    private static readonly TimeSpan WatchBatch = TimeSpan.FromMilliseconds(150);

    /// <summary>One registered glob: its pattern over absolute paths ('/' separators) and the kinds asked for (1 created, 2 changed, 4 deleted).</summary>
    private sealed record FileWatch(Regex Pattern, int Kinds);

    private readonly ConcurrentDictionary<string, IReadOnlyList<FileWatch>> _watches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FileChangeType> _changed = new(StringComparer.Ordinal);
    private bool _flushing;

    /// <summary>Whether the server asked to be told about any file changes.</summary>
    public bool WatchesFiles => !_watches.IsEmpty;

    private void WireWatch()
    {
        _rpc.OnRequest("client/registerCapability", (p, _) =>
        {
            if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("registrations", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var registration in list.EnumerateArray())
                {
                    if (!registration.TryGetProperty("method", out var method) || method.GetString() != "workspace/didChangeWatchedFiles") continue;
                    if (!registration.TryGetProperty("id", out var id) || id.GetString() is not { } key) continue;
                    _watches[key] = ReadWatchers(registration);
                }
            }

            return Task.FromResult(default(JsonElement));
        });
        _rpc.OnRequest("client/unregisterCapability", (p, _) =>
        {
            // The protocol spells it "unregisterations".
            foreach (var name in new[] { "unregisterations", "unregistrations" })
            {
                if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array) continue;
                foreach (var entry in list.EnumerateArray())
                {
                    if (entry.TryGetProperty("id", out var id) && id.GetString() is { } key) _watches.TryRemove(key, out IReadOnlyList<FileWatch>? gone);
                }
            }

            return Task.FromResult(default(JsonElement));
        });
    }

    private static List<FileWatch> ReadWatchers(JsonElement registration)
    {
        var watches = new List<FileWatch>();
        if (!registration.TryGetProperty("registerOptions", out var options) || options.ValueKind != JsonValueKind.Object) return watches;
        if (!options.TryGetProperty("watchers", out var watchers) || watchers.ValueKind != JsonValueKind.Array) return watches;
        foreach (var watcher in watchers.EnumerateArray())
        {
            if (!watcher.TryGetProperty("globPattern", out var glob)) continue;
            string? pattern = null;
            if (glob.ValueKind == JsonValueKind.String) pattern = glob.GetString();
            else if (glob.ValueKind == JsonValueKind.Object && glob.TryGetProperty("pattern", out var relative) && relative.GetString() is { } rest && glob.TryGetProperty("baseUri", out var baseUri))
            {
                // A pattern relative to a folder: the folder is a URI, or a workspace folder that has one.
                var uri = baseUri.ValueKind == JsonValueKind.String ? baseUri.GetString() : baseUri.ValueKind == JsonValueKind.Object && baseUri.TryGetProperty("uri", out var u) ? u.GetString() : null;
                if (uri is not null && LspPaths.ToPath(uri) is { } folder) pattern = Slashes(folder).TrimEnd('/') + "/" + rest; // not a path: a glob, '/' on every system
            }

            if (pattern is null) continue;
            var kinds = watcher.TryGetProperty("kind", out var kind) && kind.TryGetInt32(out var k) ? k : 7;
            watches.Add(new FileWatch(GlobToRegex(Slashes(pattern)), kinds));
        }

        return watches;
    }

    private static string Slashes(string path) => path.Replace('\\', '/');

    /// <summary>
    /// The protocol's glob as a regex over a whole path: <c>*</c> and <c>?</c> stay inside one name, <c>**</c> crosses folders,
    /// <c>{a,b}</c> is either, <c>[a-z]</c> and <c>[!a-z]</c> are sets. A pattern that does not start at a root matches from any folder.
    /// </summary>
    internal static Regex GlobToRegex(string glob)
    {
        var b = new StringBuilder("^");
        var rooted = glob.StartsWith('/') || (glob.Length > 2 && glob[1] == ':' && glob[2] == '/'); // not a path: a glob, '/' on every system
        if (!rooted && !glob.StartsWith("**", StringComparison.Ordinal)) b.Append("(?:.*/)?");
        var braces = 0;
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            switch (c)
            {
                case '*' when i + 1 < glob.Length && glob[i + 1] == '*':
                    // "**/" is any number of folders (none too); a "**" that ends the pattern is everything below.
                    if (i + 2 < glob.Length && glob[i + 2] == '/')
                    {
                        b.Append("(?:.*/)?");
                        i += 2;
                    }
                    else
                    {
                        b.Append(".*");
                        i++;
                    }

                    break;
                case '*':
                    b.Append("[^/]*");
                    break;
                case '?':
                    b.Append("[^/]");
                    break;
                case '{':
                    braces++;
                    b.Append("(?:");
                    break;
                case '}' when braces > 0:
                    braces--;
                    b.Append(')');
                    break;
                case ',' when braces > 0:
                    b.Append('|');
                    break;
                case '[':
                    var close = glob.IndexOf(']', i + 1);
                    if (close < 0)
                    {
                        b.Append("\\[");
                        break;
                    }

                    var set = glob[(i + 1)..close].Replace("\\", "\\\\", StringComparison.Ordinal);
                    b.Append('[').Append(set.StartsWith('!') ? "^" + set[1..] : set).Append(']');
                    i = close;
                    break;
                default:
                    b.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }

        b.Append('$');
        return new Regex(b.ToString(), RegexOptions.CultureInvariant | (OperatingSystem.IsLinux() ? RegexOptions.None : RegexOptions.IgnoreCase));
    }

    /// <summary>
    /// A file or folder changed on disk (any thread). Sent on, with the other changes of the next moment, when the server
    /// registered a pattern that covers it.
    /// </summary>
    public void FileChanged(string path, FileChangeType type)
    {
        if (_watches.IsEmpty || Volatile.Read(ref _disposed) != 0) return;
        var slashed = Slashes(path);
        var bit = type switch { FileChangeType.Created => 1, FileChangeType.Changed => 2, _ => 4 };
        var wanted = false;
        foreach (var watches in _watches.Values)
        {
            foreach (var watch in watches)
            {
                if ((watch.Kinds & bit) == 0 || !watch.Pattern.IsMatch(slashed)) continue;
                wanted = true;
                break;
            }

            if (wanted) break;
        }

        if (!wanted) return;
        lock (_changed)
        {
            // Made and gone again inside one batch is nothing; made and then written is still made.
            if (type == FileChangeType.Deleted && _changed.TryGetValue(path, out var before) && before == FileChangeType.Created) _changed.Remove(path);
            else if (!(type == FileChangeType.Changed && _changed.TryGetValue(path, out var first) && first == FileChangeType.Created)) _changed[path] = type;
            if (_flushing) return;
            _flushing = true;
        }

        _ = FlushChangesAsync();
    }

    private async Task FlushChangesAsync()
    {
        try
        {
            await Task.Delay(WatchBatch).ConfigureAwait(false);
            KeyValuePair<string, FileChangeType>[] batch;
            lock (_changed)
            {
                batch = [.. _changed];
                _changed.Clear();
                _flushing = false;
            }

            if (batch.Length == 0 || Volatile.Read(ref _disposed) != 0 || _rpc.IsClosed) return;
            var changes = string.Join(',', batch.Select(c => $$"""{"uri":{{JsonSerializer.Serialize(LspPaths.ToUri(c.Key), LspJson.Default.String)}},"type":{{(int)c.Value}}}"""));
            _rpc.Notify("workspace/didChangeWatchedFiles", JsonDocument.Parse($$"""{"changes":[{{changes}}]}""").RootElement.Clone());
            // What changed on disk can change what is wrong in the open files; a server that is asked for its diagnostics is asked again.
            foreach (var uri in _pulled.Keys) SchedulePull(uri, PullOthersDelay);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }
}

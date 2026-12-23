namespace Wicked.Core.Files;

/// <summary>A text file that differs between two snapshots; a null side means the file was not there.</summary>
public sealed record SnapshotChange(string Path, string? Before, string? After);

/// <summary>
/// The text files of a folder as they were at one moment, so what a program changed in it can be shown and taken back.
/// Ignored files, large files and binary files are left out. Taking one after another reads only the files that changed.
/// </summary>
public sealed class FolderSnapshot
{
    private const long MaxFile = 1024 * 1024;
    private const long MaxTotal = 128L * 1024 * 1024;

    private readonly Dictionary<string, (long Modified, long Size, string? Text)> _files;

    private FolderSnapshot(string root, Dictionary<string, (long, long, string?)> files)
    {
        Root = root;
        _files = files;
    }

    public string Root { get; }

    public static FolderSnapshot Take(string root, FolderSnapshot? previous, CancellationToken ct = default)
    {
        var files = new Dictionary<string, (long, long, string?)>(StringComparer.Ordinal);
        long total = 0;
        foreach (var path in FileIndex.Build(root, ct).Files)
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
            if (!info.Exists) continue;
            var (modified, size) = (info.LastWriteTimeUtc.Ticks, info.Length);
            string? text = null;
            if (previous is not null && previous.Root == root && previous._files.TryGetValue(path, out var known) && known.Modified == modified && known.Size == size)
            {
                text = known.Text;
            }
            else if (size <= MaxFile && total + size <= MaxTotal)
            {
                try
                {
                    var (read, _, kind) = TextFile.Decode(File.ReadAllBytes(info.FullName));
                    if (kind == FileKind.Text) text = read.Replace("\r\n", "\n", StringComparison.Ordinal);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            if (text is not null) total += size;
            files[path] = (modified, size, text);
        }

        return new FolderSnapshot(root, files);
    }

    /// <summary>What changed from this snapshot to a later one. A file whose text is not known on a side it exists on is left out.</summary>
    public IReadOnlyList<SnapshotChange> To(FolderSnapshot later)
    {
        ArgumentNullException.ThrowIfNull(later);
        var changes = new List<SnapshotChange>();
        foreach (var (path, now) in later._files)
        {
            if (now.Text is null) continue;
            if (!_files.TryGetValue(path, out var before)) changes.Add(new SnapshotChange(path, null, now.Text));
            else if (before.Text is not null && before.Text != now.Text) changes.Add(new SnapshotChange(path, before.Text, now.Text));
        }

        foreach (var (path, before) in _files)
        {
            if (before.Text is not null && !later._files.ContainsKey(path)) changes.Add(new SnapshotChange(path, before.Text, null));
        }

        changes.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return changes;
    }
}

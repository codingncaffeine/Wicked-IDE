using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Wicked.Core.Files;

namespace Wicked.Core.ProjectIndex;

/// <summary>How far an index is: files done of the files there are.</summary>
public readonly record struct IndexProgress(int Done, int Total)
{
    public bool Complete => Done >= Total;
}

/// <summary>A piece of the project that answers a question, the closest first.</summary>
public sealed record CodeMatch(string Path, int StartLine, int EndLine, double Score);

/// <summary>
/// Keeps one project's index up to date and answers questions from it. Only files that changed are read again, and only
/// pieces whose text changed go back to the model. Two windows on one project share the index: one of them writes it.
/// </summary>
public sealed class ProjectIndexer(string root, string indexFolder, ITextEmbedder embedder)
{
    /// <summary>The length vectors are cut to: the model's own page calls 256 of its 768 numbers nearly lossless.</summary>
    internal const int Dimensions = 256;

    private const int BatchSize = 8;

    private readonly SemaphoreSlim _updating = new(1, 1);
    private readonly Lock _gate = new();
    private readonly string _file = System.IO.Path.Combine(indexFolder, FileName(root));
    private Dictionary<string, IReadOnlyList<IndexedPiece>> _pieces = new(StringComparer.Ordinal);
    private Dictionary<string, FileStamp> _stamps = new(StringComparer.Ordinal);
    private ProjectIndexStore? _store;
    private string? _storeModel;
    private IndexProgress _progress;

    /// <summary>Raised on a worker as files are done.</summary>
    public event Action<IndexProgress>? Progressed;

    public string Root => root;

    public IndexProgress Progress
    {
        get { lock (_gate) return _progress; }
    }

    private static string FileName(string root) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(System.IO.Path.GetFullPath(root))))[..32] + ".db";

    /// <summary>Brings the index up to date with <paramref name="files"/> (relative paths). Does nothing without a model.</summary>
    public async Task UpdateAsync(IReadOnlyList<string> files, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (embedder.Model is not { } model) return;
        await _updating.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() => UpdateCoreAsync(model, files, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            _updating.Release();
        }
    }

    private async Task UpdateCoreAsync(string model, IReadOnlyList<string> files, CancellationToken ct)
    {
        Directory.CreateDirectory(indexFolder);
        using var mine = TryLock(_file + ".lock");
        var store = Load(model, reload: mine is null);
        var wanted = files.Where(CodePieces.Wants).ToList();
        var known = store.Files();
        if (mine is null)
        {
            // Another window is writing this index: what it has so far is read, and it goes on.
            Report(wanted.Count(known.ContainsKey), wanted.Count);
            return;
        }

        // Another window has written since this one read the index.
        bool behind;
        lock (_gate) behind = known.Count != _stamps.Count || known.Any(k => !_stamps.TryGetValue(k.Key, out var s) || s != k.Value);
        if (behind) Load(model, reload: true);
        var gone = known.Keys.Except(wanted, StringComparer.Ordinal).ToList();
        if (gone.Count > 0)
        {
            store.Remove(gone);
            lock (_gate)
            {
                foreach (var path in gone)
                {
                    _pieces.Remove(path);
                    _stamps.Remove(path);
                }
            }
        }

        var changed = new List<(string Path, FileStamp Stamp)>();
        foreach (var path in wanted)
        {
            ct.ThrowIfCancellationRequested();
            if (StampOf(path) is { } stamp && (!known.TryGetValue(path, out var before) || before != stamp)) changed.Add((path, stamp));
        }

        // The files worked on last are the ones asked about first.
        changed.Sort((a, b) => b.Stamp.Modified.CompareTo(a.Stamp.Modified));
        var done = wanted.Count - changed.Count;
        Report(done, wanted.Count);
        foreach (var (path, stamp) in changed)
        {
            ct.ThrowIfCancellationRequested();
            var pieces = await PiecesOfAsync(path, stamp, ct).ConfigureAwait(false);
            store.Put(path, stamp, pieces);
            lock (_gate)
            {
                _pieces[path] = pieces;
                _stamps[path] = stamp;
            }

            Report(++done, wanted.Count);
        }
    }

    private async Task<IReadOnlyList<IndexedPiece>> PiecesOfAsync(string path, FileStamp stamp, CancellationToken ct)
    {
        if (stamp.Size > CodePieces.MaxFileBytes) return [];
        LoadedText loaded;
        try
        {
            loaded = await TextFile.ReadAsync(Full(path), false, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        if (loaded.Kind != FileKind.Text) return [];
        var pieces = CodePieces.Cut(path, loaded.Text);
        Dictionary<string, float[]> kept;
        lock (_gate) kept = _pieces.TryGetValue(path, out var old) ? old.DistinctBy(p => p.Hash).ToDictionary(p => p.Hash, p => p.Vector, StringComparer.Ordinal) : [];
        var missing = pieces.Where(p => !kept.ContainsKey(p.Hash)).DistinctBy(p => p.Hash).ToList();
        foreach (var batch in missing.Chunk(BatchSize))
        {
            var vectors = await embedder.EmbedAsync([.. batch.Select(p => $"title: {path} | text: {p.Text}")], ct).ConfigureAwait(false);
            for (var i = 0; i < batch.Length; i++) kept[batch[i].Hash] = Shorten(vectors[i]);
        }

        return [.. pieces.Select(p => new IndexedPiece(path, p.StartLine, p.EndLine, p.Hash, kept[p.Hash]))];
    }

    /// <summary>The pieces closest to a question, at most two from one file.</summary>
    public async Task<IReadOnlyList<CodeMatch>> SearchAsync(string query, int limit = 8, CancellationToken ct = default)
    {
        if (embedder.Model is not { } model) return [];
        await Task.Run(() => Load(model, reload: false), ct).ConfigureAwait(false);
        var vector = Shorten((await embedder.EmbedAsync([$"task: code retrieval | query: {query}"], ct).ConfigureAwait(false))[0]);
        List<IReadOnlyList<IndexedPiece>> files;
        lock (_gate) files = [.. _pieces.Values];
        return await Task.Run<IReadOnlyList<CodeMatch>>(() =>
            [.. files.SelectMany(f => f.Where(p => p.Vector.Length == vector.Length)
                    .Select(p => new CodeMatch(p.Path, p.StartLine, p.EndLine, Dot(p.Vector, vector)))
                    .OrderByDescending(m => m.Score).Take(2))
                .OrderByDescending(m => m.Score).ThenBy(m => m.Path, StringComparer.Ordinal).Take(limit)], ct).ConfigureAwait(false);
    }

    /// <summary>The first <see cref="Dimensions"/> numbers, scaled back to length one.</summary>
    internal static float[] Shorten(float[] vector)
    {
        var cut = vector.Length > Dimensions ? vector[..Dimensions] : [.. vector];
        var length = MathF.Sqrt(Dot(cut, cut));
        for (var i = 0; length > 0 && i < cut.Length; i++) cut[i] /= length;
        return cut;
    }

    private static float Dot(float[] a, float[] b)
    {
        var sum = 0f;
        var i = 0;
        for (; i <= a.Length - Vector<float>.Count; i += Vector<float>.Count) sum += Vector.Dot(new Vector<float>(a, i), new Vector<float>(b, i));
        for (; i < a.Length; i++) sum += a[i] * b[i];
        return sum;
    }

    private ProjectIndexStore Load(string model, bool reload)
    {
        lock (_gate)
        {
            if (_store is not null && _storeModel == model && !reload) return _store;
            var store = _storeModel == model && _store is not null ? _store : new ProjectIndexStore(_file, model);
            _pieces = store.Pieces().GroupBy(p => p.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => (IReadOnlyList<IndexedPiece>)[.. g], StringComparer.Ordinal);
            _stamps = store.Files();
            _storeModel = model;
            return _store = store;
        }
    }

    private void Report(int done, int total)
    {
        var progress = new IndexProgress(done, total);
        lock (_gate) _progress = progress;
        Progressed?.Invoke(progress);
    }

    private string Full(string path) => System.IO.Path.Combine(root, path.Replace('/', System.IO.Path.DirectorySeparatorChar));

    private FileStamp? StampOf(string path)
    {
        var info = new FileInfo(Full(path));
        return info.Exists ? new FileStamp(info.LastWriteTimeUtc.Ticks, info.Length) : null;
    }

    private static FileStream? TryLock(string path)
    {
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

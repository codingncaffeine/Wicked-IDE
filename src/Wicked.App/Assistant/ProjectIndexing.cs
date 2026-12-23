using CommunityToolkit.Mvvm.ComponentModel;
using Wicked.App.Chat;
using Wicked.Core;
using Wicked.Core.Chat;
using Wicked.Core.ProjectIndex;
using Wicked.Core.Settings;
using Bench = Wicked.App.Workbench.Workbench;

namespace Wicked.App.Assistant;

/// <summary>Keeps the open folder's index following its files, while an embedding model is installed and the setting is on.</summary>
public sealed partial class ProjectIndexing : ObservableObject, IDisposable
{
    private readonly Bench _bench;
    private readonly AssistantServices _services;
    private readonly string _folder;
    private readonly Func<WickedSettings> _settings;
    private readonly Action<Action> _post;
    private ProjectIndexer? _indexer;
    private CancellationTokenSource? _run;
    private string? _model;
    private bool _again;
    private bool _disposed;

    /// <summary>"Indexing 120 of 800 files" while it works.</summary>
    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private bool _isBusy;

    public ProjectIndexing(Bench bench, AssistantServices services, WickedPaths paths, Func<WickedSettings> settings, Action<Action> post)
    {
        _bench = bench;
        _services = services;
        _folder = Path.Combine(paths.Data, "project-index");
        _settings = settings;
        _post = post;
        bench.PropertyChanged += OnBenchChanged;
        services.Runtime.Changed += OnModelsChanged;
    }

    /// <summary>Whether a search by meaning can be answered now.</summary>
    public bool CanSearch => _settings().ProjectIndex && _services.Embedder?.Model is not null && _bench.Root is not null;

    /// <summary>The settings were read again: the index starts or stops with its own.</summary>
    public void SettingsChanged() => Update();

    public async Task<(IReadOnlyList<CodeMatch> Matches, IndexProgress Progress)> SearchAsync(string question, CancellationToken ct)
    {
        if (_indexer is not { } indexer) return ([], default);
        return (await indexer.SearchAsync(question, ct: ct).ConfigureAwait(false), indexer.Progress);
    }

    private void OnBenchChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Bench.Index) or nameof(Bench.Root)) _post(Update);
    }

    // Raised for every step of a load; only another model is a reason to look again.
    private void OnModelsChanged(object? sender, EventArgs e) => _post(() =>
    {
        if (_services.Embedder?.Model != _model) Update();
    });

    private void Update()
    {
        if (_disposed) return;
        _model = _services.Embedder?.Model;
        if (!CanSearch || _bench.Index is not { } files || files.Root != _bench.Root)
        {
            _run?.Cancel();
            if (_bench.Root != _indexer?.Root) _indexer = null;
            return;
        }

        if (_indexer?.Root != files.Root)
        {
            _run?.Cancel();
            _run = null;
            var made = _indexer = new ProjectIndexer(files.Root, _folder, _services.Embedder!);
            made.Progressed += p => _post(() =>
            {
                if (_indexer != made || _run is null) return;
                Status = $"Indexing {p.Done} of {p.Total} files";
                IsBusy = !p.Complete;
            });
        }

        // A pass under way finishes its work, and one more follows with the files as they are then.
        if (_run is { IsCancellationRequested: false })
        {
            _again = true;
            return;
        }

        _again = false;
        var run = _run = new CancellationTokenSource();
        _ = RunAsync(_indexer, files.Files, run);
    }

    private async Task RunAsync(ProjectIndexer indexer, IReadOnlyList<string> files, CancellationTokenSource run)
    {
        try
        {
            await indexer.UpdateAsync(files, run.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is ChatException or IOException or UnauthorizedAccessException or ObjectDisposedException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Warn($"The project index stopped: {ex.Message}");
        }

        _post(() =>
        {
            if (_run == run || _run is null)
            {
                _run = null;
                IsBusy = false;
                if (_again) Update();
            }

            run.Dispose();
        });
    }

    public void Dispose()
    {
        _disposed = true;
        _bench.PropertyChanged -= OnBenchChanged;
        _services.Runtime.Changed -= OnModelsChanged;
        _run?.Cancel();
    }
}

using System.Net.Http.Json;
using System.Text.Json;
using Wicked.Core.Chat;
using Wicked.Core.Engines;

namespace Wicked.Core.ProjectIndex;

/// <summary>Turns text into vectors that lie close together when the texts mean similar things.</summary>
public interface ITextEmbedder : IAsyncDisposable
{
    /// <summary>The installed model it would use; null while there is none, and nothing is indexed then.</summary>
    string? Model { get; }

    Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default);
}

/// <summary>
/// An embedding model in an engine process of its own, apart from the router: indexing a project then never takes the place
/// of the chat's model, and it runs on the processor alone, so the graphics card stays free. It starts on the first request
/// and ends when it has had nothing to do for a while.
/// </summary>
public sealed class EmbeddingServer(WickedPaths paths, HttpClient http, Func<(string Id, string Path)?> model, Func<string?> serverPath) : ITextEmbedder
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private RouterProcess? _process;
    private string? _running;
    private int _port;
    private CancellationTokenSource? _idle;
    private bool _disposed;

    /// <summary>How long the engine stays up with nothing to do.</summary>
    internal TimeSpan IdleLimit { get; set; } = TimeSpan.FromMinutes(5);

    internal bool IsRunning => _process is { IsRunning: true };

    public string? Model => model()?.Id;

    /// <summary>A quarter of the processor, two threads at the least: the user is working meanwhile.</summary>
    private static int Threads => Math.Max(2, Environment.ProcessorCount / 4);

    public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(texts);
        if (texts.Count == 0) return [];
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _idle?.Cancel();
            var process = await StartAsync(ct).ConfigureAwait(false);
            try
            {
                using var response = await http.PostAsJsonAsync(new Uri(process.BaseAddress, "v1/embeddings"), new { input = texts }, ct).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw new ChatException($"The search model answered {(int)response.StatusCode}.");
                return Parse(body, texts.Count);
            }
            catch (HttpRequestException ex)
            {
                throw new ChatException($"The search model did not answer: {ex.Message}", ex);
            }
        }
        finally
        {
            if (!_disposed) StopWhenIdle();
            _gate.Release();
        }
    }

    internal static IReadOnlyList<float[]> Parse(string json, int expected)
    {
        using var doc = JsonDocument.Parse(json);
        var vectors = doc.RootElement.GetProperty("data").EnumerateArray().OrderBy(d => d.GetProperty("index").GetInt32())
            .Select(d => d.GetProperty("embedding").EnumerateArray().Select(n => n.GetSingle()).ToArray()).ToList();
        return vectors.Count == expected ? vectors : throw new ChatException($"The search model answered {vectors.Count} of {expected} texts.");
    }

    private async Task<RouterProcess> StartAsync(CancellationToken ct)
    {
        var (id, file) = model() ?? throw new ChatException("No code search model is installed.");
        if (_process is { IsRunning: true } up && _running == id) return up;
        await StopLockedAsync().ConfigureAwait(false);
        var server = serverPath() ?? throw new ChatException("The model engine is not installed yet.");
        var key = RouterKeys.New();
        var process = new RouterProcess(new RouterOptions(server, "", Path.Combine(paths.Logs, "code-search.log"), Supervise: false,
            Arguments:
            [
                "--model", file, "--embeddings", "--device", "none", "--no-webui",
                "--ctx-size", "8192", "--parallel", "4", "--batch-size", "2048", "--ubatch-size", "2048",
                "--threads", Threads.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ],
            Environment: new Dictionary<string, string>(StringComparer.Ordinal) { [RouterKeys.Variable] = key }), http);
        _process = process;
        try
        {
            await process.StartAsync(ct).ConfigureAwait(false);
            _port = process.BaseAddress.Port;
            RouterKeys.Set(_port, key);
            await process.WaitHealthyAsync(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            _running = id;
            return process;
        }
        catch (Exception ex)
        {
            await StopLockedAsync().ConfigureAwait(false);
            if (ex is TimeoutException or RouterException or IOException or System.ComponentModel.Win32Exception) throw new ChatException($"The search model did not start. {ex.Message}", ex);
            throw;
        }
    }

    private void StopWhenIdle()
    {
        _idle?.Dispose();
        var idle = _idle = new CancellationTokenSource();
        var token = idle.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(IdleLimit, token).ConfigureAwait(false);
                await _gate.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                if (!token.IsCancellationRequested) await StopLockedAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }, CancellationToken.None);
    }

    private async Task StopLockedAsync()
    {
        if (_process is not { } process) return;
        _process = null;
        _running = null;
        await process.DisposeAsync().ConfigureAwait(false);
        RouterKeys.Set(_port, null);
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            _idle?.Cancel();
            _idle?.Dispose();
            await StopLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}

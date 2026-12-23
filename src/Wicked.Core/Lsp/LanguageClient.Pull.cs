using System.Collections.Concurrent;
using System.Text.Json;

namespace Wicked.Core.Lsp;

/// <summary>
/// Diagnostics the client asks for (<c>textDocument/diagnostic</c>, LSP 3.17). A server that announces
/// <c>diagnosticProvider</c> sends none by itself, so each open document is asked about when it opens, a moment after it
/// changes, a little later when another open document changes (one file's edit can make another wrong), and whenever the
/// server says its answers are stale. What comes back is raised as <see cref="PulledDiagnostics"/>.
/// </summary>
public sealed partial class LanguageClient
{
    private static readonly TimeSpan PullDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan PullOthersDelay = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan PullAgainDelay = TimeSpan.FromMilliseconds(500);
    private const int PullAttempts = 4;

    private sealed class Pulled
    {
        public int Version;
        public string? ResultId;
        public CancellationTokenSource? Pending;
    }

    private readonly ConcurrentDictionary<string, Pulled> _pulled = new(StringComparer.Ordinal);

    /// <summary>The server's <c>diagnosticProvider</c>: null when it pushes its diagnostics (or has none).</summary>
    private (string? Identifier, bool AcrossFiles)? PullOptions
    {
        get
        {
            if (!Initialized.Capabilities.TryGetProperty("diagnosticProvider", out var p) || p.ValueKind is JsonValueKind.Null or JsonValueKind.False or JsonValueKind.Undefined) return null;
            if (p.ValueKind != JsonValueKind.Object) return (null, false);
            return (p.TryGetProperty("identifier", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null,
                p.TryGetProperty("interFileDependencies", out var across) && across.ValueKind == JsonValueKind.True);
        }
    }

    /// <summary>Whether this server's diagnostics have to be asked for.</summary>
    public bool PullsDiagnostics => PullOptions is not null;

    private void WirePull() => _rpc.OnRequest("workspace/diagnostic/refresh", (_, _) =>
    {
        foreach (var uri in _pulled.Keys) SchedulePull(uri, PullDelay);
        return Task.FromResult(default(JsonElement));
    });

    private void PullOpened(string uri, int version)
    {
        if (PullOptions is null) return;
        _pulled[uri] = new Pulled { Version = version };
        SchedulePull(uri, TimeSpan.Zero);
    }

    /// <summary>A document changed or was saved: it is asked about again, and so are the others when the server says files depend on each other.</summary>
    private void PullChanged(string uri, int? version)
    {
        if (PullOptions is not { } options || !_pulled.TryGetValue(uri, out var doc)) return;
        if (version is { } v) Volatile.Write(ref doc.Version, v);
        SchedulePull(uri, PullDelay);
        if (!options.AcrossFiles) return;
        foreach (var other in _pulled.Keys)
        {
            if (other != uri) SchedulePull(other, PullOthersDelay);
        }
    }

    private void PullClosed(string uri)
    {
        if (!_pulled.TryRemove(uri, out var doc)) return;
        Interlocked.Exchange(ref doc.Pending, null)?.Cancel();
        // Nothing takes a closed file's problems back in this model, so the client does.
        PulledDiagnostics?.Invoke(this, new PublishDiagnosticsParams(uri, []));
    }

    private void StopPulling()
    {
        foreach (var doc in _pulled.Values) Interlocked.Exchange(ref doc.Pending, null)?.Cancel();
        _pulled.Clear();
    }

    private void SchedulePull(string uri, TimeSpan delay)
    {
        if (!_pulled.TryGetValue(uri, out var doc)) return;
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref doc.Pending, cts)?.Cancel();
        _ = PullAsync(uri, doc, delay, cts.Token);
    }

    private async Task PullAsync(string uri, Pulled doc, TimeSpan delay, CancellationToken ct)
    {
        try
        {
            for (var attempt = 0; attempt < PullAttempts; attempt++)
            {
                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
                var version = Volatile.Read(ref doc.Version);
                var identifier = PullOptions?.Identifier;
                var parameters = JsonDocument.Parse($$"""
                    {
                      "textDocument": { "uri": {{JsonSerializer.Serialize(uri, LspJson.Default.String)}} }
                      {{(identifier is null ? "" : $", \"identifier\": {JsonSerializer.Serialize(identifier, LspJson.Default.String)}")}}
                      {{(doc.ResultId is null ? "" : $", \"previousResultId\": {JsonSerializer.Serialize(doc.ResultId, LspJson.Default.String)}")}}
                    }
                    """).RootElement.Clone();
                JsonElement answer;
                try
                {
                    answer = await _rpc.RequestAsync("textDocument/diagnostic", parameters, ct).ConfigureAwait(false);
                }
                catch (JsonRpcException ex) when (ex.Code == JsonRpcErrors.ServerCancelled && !ct.IsCancellationRequested)
                {
                    // The server was not ready to answer (still loading the project); it says whether to ask again.
                    if (ex.ErrorData is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty("retriggerRequest", out var again) && again.ValueKind == JsonValueKind.False) return;
                    delay = PullAgainDelay;
                    continue;
                }
                catch (JsonRpcException ex) when (ex.Code is JsonRpcErrors.ContentModified or JsonRpcErrors.RequestCancelled)
                {
                    return; // the text moved on: the pull its change scheduled answers for it
                }

                if (ct.IsCancellationRequested || !_pulled.ContainsKey(uri) || answer.ValueKind != JsonValueKind.Object) return;
                if (answer.TryGetProperty("resultId", out var resultId) && resultId.ValueKind == JsonValueKind.String) doc.ResultId = resultId.GetString();
                // "unchanged": what was shown for the last result still stands.
                if (!answer.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return;
                var report = JsonDocument.Parse($$"""{"uri":{{JsonSerializer.Serialize(uri, LspJson.Default.String)}},"version":{{version.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"diagnostics":{{items.GetRawText()}}}""").RootElement;
                PulledDiagnostics?.Invoke(this, LspShapes.Read<PublishDiagnosticsParams>(report));
                return;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            if (Volatile.Read(ref _disposed) == 0) _log.Append($"[wicked] textDocument/diagnostic for {uri} failed: {ex.Message}");
        }
    }
}

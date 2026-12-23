using System.Text.Json;

namespace Wicked.Core.Lsp;

/// <summary>
/// Whether a language server is still reading the project after it started, from the <c>$/progress</c> it reports: until it is
/// done it answers completion and Go to Definition with nothing. Only the first stretch of work counts; what a server reports
/// later (a check on every save) does not stop it from answering.
/// </summary>
public sealed class LoadingWatch(TimeProvider? time = null)
{
    /// <summary>A server loads in steps, one report after the other: it is done when nothing new begins for this long.</summary>
    internal static readonly TimeSpan Quiet = TimeSpan.FromSeconds(1);

    private readonly Lock _gate = new();
    private readonly HashSet<string> _open = new(StringComparer.Ordinal);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private bool _over;
    private long _change;

    /// <summary>Raised on a worker when <see cref="IsLoading"/> changes.</summary>
    public event Action? Changed;

    public bool IsLoading { get; private set; }

    /// <summary>A <c>$/progress</c> notification's parameters.</summary>
    public void Report(JsonElement progress)
    {
        if (!progress.TryGetProperty("token", out var token) || !progress.TryGetProperty("value", out var value)
            || value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("kind", out var kind)) return;
        var began = false;
        lock (_gate)
        {
            if (_over) return;
            var id = token.GetRawText();
            switch (kind.ValueEquals("begin") ? 1 : kind.ValueEquals("end") ? 2 : 0)
            {
                case 1:
                    _change++;
                    _open.Add(id);
                    began = !IsLoading;
                    IsLoading = true;
                    break;
                case 2 when _open.Remove(id) && _open.Count == 0:
                    var at = ++_change;
                    _ = Task.Delay(Quiet, _time).ContinueWith(_ => EndIfQuiet(at), TaskScheduler.Default);
                    break;
            }
        }

        if (began) Changed?.Invoke();
    }

    private void EndIfQuiet(long at)
    {
        lock (_gate)
        {
            if (_over || at != _change) return;
            _over = true;
            IsLoading = false;
        }

        Changed?.Invoke();
    }
}

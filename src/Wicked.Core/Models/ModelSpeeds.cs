using System.Text.Json;

namespace Wicked.Core.Models;

/// <summary>How fast a model has answered on this machine: tokens per second, and how many replies that rests on.</summary>
public sealed record ModelSpeed(double TokensPerSecond, int Replies, DateTimeOffset Measured);

/// <summary>
/// The speed each installed model has really answered at on this machine, from the engine's own count at the end of a
/// reply. It is a number about this PC, this engine build and this quant, which no card or catalog can promise. A new
/// reply moves the figure a third of the way toward itself, so one slow reply (the first after a load, a busy machine)
/// does not own it. Kept in the state folder; safe from any thread.
/// </summary>
public sealed class ModelSpeeds
{
    /// <summary>Replies shorter than this say more about the start-up of a reply than about the model's speed.</summary>
    public const int FewestTokens = 24;

    private readonly string _path;
    private readonly Lock _gate = new();
    private Dictionary<string, ModelSpeed> _speeds = new(StringComparer.Ordinal);
    private bool _loaded;
    private Task _saving = Task.CompletedTask;

    public ModelSpeeds(string path) => _path = path;

    /// <summary>Raised on a worker after a model's figure changes, with the model's id.</summary>
    public event Action<string>? Changed;

    public ModelSpeed? Get(string modelId)
    {
        lock (_gate)
        {
            Load();
            return _speeds.GetValueOrDefault(modelId);
        }
    }

    /// <summary>Takes a reply's measured speed into the model's figure; short replies and nonsense figures are left out.</summary>
    public void Record(string modelId, double? tokensPerSecond, int replyTokens, DateTimeOffset? now = null)
    {
        if (tokensPerSecond is not { } speed || !double.IsFinite(speed) || speed <= 0 || replyTokens < FewestTokens) return;
        string json;
        lock (_gate)
        {
            Load();
            var next = _speeds.TryGetValue(modelId, out var known)
                ? new ModelSpeed(known.TokensPerSecond + (speed - known.TokensPerSecond) / 3, known.Replies + 1, now ?? DateTimeOffset.UtcNow)
                : new ModelSpeed(speed, 1, now ?? DateTimeOffset.UtcNow);
            _speeds = new Dictionary<string, ModelSpeed>(_speeds, StringComparer.Ordinal) { [modelId] = next };
            json = JsonSerializer.Serialize(_speeds, new JsonSerializerOptions { WriteIndented = true });
            // One write after another, each with the newest text at the time it was asked for.
            _saving = _saving.ContinueWith(_ => Save(json), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        Changed?.Invoke(modelId);
    }

    /// <summary>Waits for the figures recorded so far to be on disk (a test, a shutdown).</summary>
    public Task FlushAsync()
    {
        lock (_gate) return _saving;
    }

    /// <summary>The figure as a card shows it: "38 tok/s", one decimal under ten.</summary>
    public static string Text(double tokensPerSecond) =>
        (tokensPerSecond < 10 ? tokensPerSecond.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : Math.Round(tokensPerSecond).ToString("0", System.Globalization.CultureInfo.InvariantCulture)) + " tok/s";

    private void Load()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (File.Exists(_path) && JsonSerializer.Deserialize<Dictionary<string, ModelSpeed>>(File.ReadAllText(_path)) is { } read)
            {
                _speeds = new Dictionary<string, ModelSpeed>(read, StringComparer.Ordinal);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warn($"The measured model speeds could not be read ({ex.Message}); starting again.");
        }
    }

    private void Save(string json)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"The measured model speeds could not be saved: {ex.Message}");
        }
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Wicked.Core.Acp;

/// <summary>A coding agent that speaks the Agent Client Protocol: the program and how it is started.</summary>
public sealed record AcpAgent(string Id, string Name, string Command, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string>? Env = null);

/// <summary>The agent refused or failed a request, or ended. <see cref="NeedsSignIn"/>: its user has to sign in first.</summary>
public sealed class AcpException(string message, int code = 0, Exception? inner = null) : IOException(message, inner)
{
    public bool NeedsSignIn => code == -32000;
}

/// <summary>A way to sign in that the agent carries out itself (it opens a browser, say).</summary>
public sealed record AcpSignIn(string Id, string Name, string Description);

/// <summary>An answer the agent accepts to a permission question; the kind is allow_once, allow_always, reject_once or reject_always.</summary>
public sealed record AcpPermission(string Id, string Name, string Kind);

public sealed record AcpChoice(string Value, string Name);

/// <summary>Something the agent lets its user choose for a session: its model, its mode.</summary>
public sealed record AcpOption(string Id, string Name, string Current, IReadOnlyList<AcpChoice> Choices);

/// <summary>What an agent may ask of the editor it runs in. Calls come from workers; updates come one at a time, in order.</summary>
public interface IAcpHost
{
    /// <summary>Something happened in the session: a piece of the reply, a tool call, the plan.</summary>
    Task UpdateAsync(JsonElement update);

    /// <summary>The agent asks before it acts: the chosen permission's id, or null when the turn was stopped.</summary>
    Task<string?> AskAsync(JsonElement toolCall, IReadOnlyList<AcpPermission> options, CancellationToken ct);

    Task<string> ReadTextAsync(string path, CancellationToken ct);

    Task WriteTextAsync(string path, string content, CancellationToken ct);
}

/// <summary>
/// The editor's side of the Agent Client Protocol, version 1: newline-delimited JSON-RPC both ways with a program of the
/// user's on its standard input and output. The program ends with the client.
/// </summary>
public sealed class AcpClient : IAsyncDisposable
{
    public const int ProtocolVersion = 1;

    private readonly AcpAgent _agent;
    private readonly IAcpHost _host;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly CancellationTokenSource _ended = new();
    private readonly Queue<string> _errors = new();
    private Process? _process;
    private Task? _reader;
    private long _nextId;
    private CancellationTokenSource? _turn;

    private AcpClient(AcpAgent agent, IAcpHost host)
    {
        _agent = agent;
        _host = host;
    }

    public AcpAgent Agent => _agent;

    public IReadOnlyList<AcpSignIn> SignIns { get; private set; } = [];

    public bool IsRunning => _process is { } p && !_ended.IsCancellationRequested && !p.HasExited;

    /// <summary>Lines the agent wrote to its standard error.</summary>
    public event Action<string>? Log;

    /// <summary>The options changed on the agent's side.</summary>
    public event Action<IReadOnlyList<AcpOption>>? OptionsChanged;

    public static async Task<AcpClient> StartAsync(AcpAgent agent, string folder, IAcpHost host, Action<string>? log = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var client = new AcpClient(agent, host);
        client.Log += log;
        try
        {
            client.Launch(folder);
            var answer = await client.RequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["clientCapabilities"] = new JsonObject { ["fs"] = new JsonObject { ["readTextFile"] = true, ["writeTextFile"] = true }, ["terminal"] = false },
                ["clientInfo"] = new JsonObject { ["name"] = "wicked-ide", ["title"] = "Wicked IDE", ["version"] = BuildInfo.Version },
            }, ct).ConfigureAwait(false);
            if (Number(answer, "protocolVersion") is { } version && version != ProtocolVersion) throw new AcpException($"{agent.Name} speaks version {version} of the agent protocol, which Wicked does not know.");
            client.SignIns = [.. Items(answer, "authMethods").Where(m => Text(m, "type") is "" or "agent").Select(m => new AcpSignIn(Text(m, "id"), Text(m, "name"), Text(m, "description")))];
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void Launch(string folder)
    {
        var info = new ProcessStartInfo(_agent.Command)
        {
            WorkingDirectory = folder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
        };
        foreach (var a in _agent.Args) info.ArgumentList.Add(a);
        foreach (var (k, v) in _agent.Env ?? new Dictionary<string, string>()) info.Environment[k] = v;
        try
        {
            _process = Process.Start(info) ?? throw new AcpException($"{_agent.Name} did not start.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new AcpException($"{_agent.Name} did not start: {ex.Message}", inner: ex);
        }

        if (OperatingSystem.IsWindows()) Engines.WindowsJob.Hold(_process);
        _process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            lock (_errors)
            {
                _errors.Enqueue(e.Data);
                while (_errors.Count > 5) _errors.Dequeue();
            }

            Log?.Invoke(e.Data);
        };
        _process.BeginErrorReadLine();
        _reader = Task.Run(ReadLoopAsync);
    }

    /// <summary>A session in a folder, and what can be chosen for it.</summary>
    public async Task<(string Id, IReadOnlyList<AcpOption> Options)> NewSessionAsync(string folder, CancellationToken ct = default)
    {
        var answer = await RequestAsync("session/new", new JsonObject { ["cwd"] = folder, ["mcpServers"] = new JsonArray() }, ct).ConfigureAwait(false);
        return (Text(answer, "sessionId"), Options(answer));
    }

    public Task SignInAsync(string method, CancellationToken ct = default) => RequestAsync("authenticate", new JsonObject { ["methodId"] = method }, ct);

    public async Task<IReadOnlyList<AcpOption>> SetOptionAsync(string session, string option, string value, CancellationToken ct = default) =>
        Options(await RequestAsync("session/set_config_option", new JsonObject { ["sessionId"] = session, ["configId"] = option, ["value"] = value }, ct).ConfigureAwait(false));

    /// <summary>
    /// One turn; answers why it ended. On <paramref name="ct"/> the agent is told to stop and has a few seconds to do so
    /// before it is ended.
    /// </summary>
    public async Task<string> PromptAsync(string session, string text, CancellationToken ct = default)
    {
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(ct, _ended.Token);
        _turn = turn;
        try
        {
            var asked = RequestAsync("session/prompt", new JsonObject
            {
                ["sessionId"] = session,
                ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            }, CancellationToken.None);
            try
            {
                return Text(await asked.WaitAsync(ct).ConfigureAwait(false), "stopReason");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                try
                {
                    await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "session/cancel", ["params"] = new JsonObject { ["sessionId"] = session } }).ConfigureAwait(false);
                    await asked.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is TimeoutException or AcpException)
                {
                    await DisposeAsync().ConfigureAwait(false);
                }

                return "cancelled";
            }
        }
        finally
        {
            _turn = null;
        }
    }

    // ── The wire ─────────────────────────────────────────────────────────────────────────────────

    private async Task<JsonElement> RequestAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var waiting = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiting;
        try
        {
            if (_ended.IsCancellationRequested) throw Gone();
            await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }).ConfigureAwait(false);
            return await waiting.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task SendAsync(JsonObject message)
    {
        var line = message.ToJsonString() + "\n";
        try
        {
            await _write.WaitAsync(_ended.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw Gone();
        }

        try
        {
            await _process!.StandardInput.WriteAsync(line).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw Gone();
        }
        finally
        {
            _write.Release();
        }
    }

    private AcpException Gone()
    {
        string said;
        lock (_errors) said = string.Join('\n', _errors);
        return new AcpException($"{_agent.Name} is not running.{(said.Length > 0 ? "\n" + said : "")}");
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (await _process!.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0) continue;
                JsonElement message;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    message = doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    Log?.Invoke(line);
                    continue;
                }

                if (message.ValueKind == JsonValueKind.Object) await DispatchAsync(message).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }

        // Its last words to standard error may still be on their way.
        await Task.Delay(100).ConfigureAwait(false);
        await _ended.CancelAsync().ConfigureAwait(false);
        foreach (var waiting in _pending.Values) waiting.TrySetException(Gone());
    }

    private async Task DispatchAsync(JsonElement message)
    {
        var method = Text(message, "method");
        if (method.Length == 0)
        {
            if (Number(message, "id") is not { } id || !_pending.TryRemove(id, out var waiting)) return;
            if (message.TryGetProperty("error", out var error)) waiting.TrySetException(new AcpException($"{_agent.Name}: {Text(error, "message")}", (int)(Number(error, "code") ?? 0)));
            else waiting.TrySetResult(message.TryGetProperty("result", out var result) ? result : default);
            return;
        }

        var parameters = message.TryGetProperty("params", out var p) ? p : default;
        if (message.TryGetProperty("id", out var asked))
        {
            // A question waits on the user: what comes after it is still read meanwhile.
            _ = Task.Run(() => AnswerAsync(asked, method, parameters));
            return;
        }

        if (method != "session/update" || !parameters.TryGetProperty("update", out var update)) return;
        try
        {
            if (Text(update, "sessionUpdate") == "config_option_update") OptionsChanged?.Invoke(Options(update));
            else await _host.UpdateAsync(update).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An update that cannot be shown does not end the turn.
            Core.Log.Warn($"An update from {_agent.Name} could not be shown: {ex.Message}");
        }
    }

    private async Task AnswerAsync(JsonElement id, string method, JsonElement parameters)
    {
        var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(id.GetRawText()) };
        try
        {
            var ct = _turn?.Token ?? _ended.Token;
            switch (method)
            {
                case "session/request_permission":
                    var options = Items(parameters, "options").Select(o => new AcpPermission(Text(o, "optionId"), Text(o, "name"), Text(o, "kind"))).ToList();
                    var chosen = await _host.AskAsync(parameters.GetProperty("toolCall"), options, ct).ConfigureAwait(false);
                    reply["result"] = new JsonObject { ["outcome"] = chosen is null ? new JsonObject { ["outcome"] = "cancelled" } : new JsonObject { ["outcome"] = "selected", ["optionId"] = chosen } };
                    break;
                case "fs/read_text_file":
                    var text = await _host.ReadTextAsync(Text(parameters, "path"), ct).ConfigureAwait(false);
                    reply["result"] = new JsonObject { ["content"] = Part(text, Number(parameters, "line"), Number(parameters, "limit")) };
                    break;
                case "fs/write_text_file":
                    await _host.WriteTextAsync(Text(parameters, "path"), Text(parameters, "content"), ct).ConfigureAwait(false);
                    reply["result"] = new JsonObject();
                    break;
                default:
                    reply["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" };
                    break;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            reply.Remove("result");
            reply["error"] = new JsonObject { ["code"] = -32603, ["message"] = ex.Message };
        }

        try
        {
            await SendAsync(reply).ConfigureAwait(false);
        }
        catch (AcpException)
        {
        }
    }

    /// <summary>Lines from <paramref name="line"/> (1-based), at most <paramref name="limit"/> of them.</summary>
    internal static string Part(string text, long? line, long? limit)
    {
        if (line is null or <= 1 && limit is null) return text;
        return string.Join('\n', text.Split('\n').Skip((int)Math.Max(0, (line ?? 1) - 1)).Take((int)Math.Min(int.MaxValue, limit ?? int.MaxValue)));
    }

    internal static IReadOnlyList<AcpOption> Options(JsonElement answer) =>
        [.. Items(answer, "configOptions").Where(o => Text(o, "type") == "select").Select(o => new AcpOption(Text(o, "id"), Text(o, "name"), Text(o, "currentValue"),
            [.. Items(o, "options").SelectMany(c => c.TryGetProperty("options", out _) ? Items(c, "options") : [c]).Select(c => new AcpChoice(Text(c, "value"), Text(c, "name")))])).Where(o => o.Choices.Count > 1)];

    public static string Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    public static long? Number(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    public static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

    public async ValueTask DisposeAsync()
    {
        if (_process is not { } process) return;
        try
        {
            // Its input closing is how an agent is told to end.
            process.StandardInput.Close();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        }

        // The read loop may be the one waiting on this (an update that led here), so it is not waited for.
        await _ended.CancelAsync().ConfigureAwait(false);
        foreach (var waiting in _pending.Values) waiting.TrySetException(Gone());
    }
}

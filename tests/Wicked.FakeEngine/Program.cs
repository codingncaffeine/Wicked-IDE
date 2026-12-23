using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

// A stand-in for llama-server in router mode: just enough of its model-management and chat API for the tests.
// Behavior is scripted by fake.json in the engine folder (re-read on every request), and everything it is asked is
// appended to fake-log.jsonl beside it, so a test can assert on what the runtime sent.

var arguments = args.ToList();
string Take(string name)
{
    var i = arguments.IndexOf(name);
    if (i < 0 || i + 1 >= arguments.Count) throw new ArgumentException($"missing {name}");
    return arguments[i + 1];
}

var folder = Take("--fake-dir");
var port = int.Parse(Take("--port"), CultureInfo.InvariantCulture);
var single = arguments.Contains("--embeddings");
var presetPath = single ? "" : Take("--models-preset");
var logPath = Path.Combine(folder, "fake-log.jsonl");
var logLock = new object();
var models = new Dictionary<string, Model>(StringComparer.Ordinal);
var subscribers = new ConcurrentDictionary<Channel<string>, byte>();
var preset = "";

void Log(string kind, Action<JsonObject>? more = null)
{
    var entry = new JsonObject { ["t"] = kind };
    more?.Invoke(entry);
    lock (logLock) File.AppendAllText(logPath, entry.ToJsonString() + "\n");
}

JsonNode Script()
{
    try
    {
        return JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "fake.json"))) ?? new JsonObject();
    }
    catch (Exception ex) when (ex is IOException or JsonException)
    {
        return new JsonObject();
    }
}

Dictionary<string, Dictionary<string, string>> ReadPreset()
{
    if (single) return new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
    preset = File.ReadAllText(presetPath);
    var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
    Dictionary<string, string>? current = null;
    foreach (var raw in preset.Split('\n'))
    {
        var line = raw.Trim();
        if (line.Length == 0 || line[0] == ';' || line.StartsWith("version", StringComparison.Ordinal)) continue;
        if (line[0] == '[' && line[^1] == ']') sections[line[1..^1]] = current = [];
        else if (current is not null && line.IndexOf('=', StringComparison.Ordinal) is var eq and > 0) current[line[..eq].Trim()] = line[(eq + 1)..].Trim();
    }

    sections.Remove("*", out var shared);
    return sections.ToDictionary(s => s.Key, s => new Dictionary<string, string>(shared ?? [], StringComparer.Ordinal).Concat(s.Value).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value), StringComparer.Ordinal);
}

void Sync()
{
    var sections = ReadPreset();
    var dropped = new List<string>();
    lock (models)
    {
        foreach (var (name, values) in sections)
        {
            if (models.TryGetValue(name, out var m))
            {
                // As the real router does (b13656): a loaded model whose section changed is unloaded.
                if (m.Status != "unloaded" && (m.Preset.Count != values.Count || m.Preset.Any(p => values.GetValueOrDefault(p.Key) != p.Value)))
                {
                    m.Status = "unloaded";
                    dropped.Add(name);
                }

                m.Preset = values;
            }
            else models[name] = new Model { Preset = values };
        }

        foreach (var gone in models.Keys.Where(k => !sections.ContainsKey(k)).ToList()) models.Remove(gone);
    }

    foreach (var name in dropped)
    {
        Log("dropped", e => e["model"] = name);
        Publish(name, "model_status", new JsonObject { ["status"] = "unloaded" });
    }
}

void Publish(string model, string kind, JsonNode? data = null)
{
    var ev = new JsonObject { ["model"] = model, ["event"] = kind };
    if (data is not null) ev["data"] = data;
    var text = ev.ToJsonString();
    foreach (var channel in subscribers.Keys) channel.Writer.TryWrite(text);
}

JsonObject ModelJson(string name, Model m)
{
    var status = new JsonObject { ["value"] = m.Status };
    var argList = new JsonArray("llama-server");
    if (m.Preset.TryGetValue("c", out var c))
    {
        argList.Add("--ctx-size");
        argList.Add(c);
    }
    status["args"] = argList;
    if (m.Failed)
    {
        status["failed"] = true;
        status["exit_code"] = m.Exit;
    }

    return new JsonObject
    {
        ["id"] = name,
        ["path"] = m.Preset.GetValueOrDefault("model"),
        ["status"] = status,
        ["architecture"] = new JsonObject
        {
            ["input_modalities"] = m.Preset.ContainsKey("mmproj") ? new JsonArray("text", "image") : new JsonArray("text"),
            ["output_modalities"] = new JsonArray("text"),
        },
    };
}

async Task DoLoadAsync(string name)
{
    var script = Script();
    Model m;
    lock (models)
    {
        m = models[name];
        m.Status = "loading";
        m.Failed = false;
    }

    Publish(name, "model_status", new JsonObject { ["status"] = "loading" });
    var half = TimeSpan.FromMilliseconds((script["loadMs"]?.GetValue<double>() ?? 20) / 2);
    await Task.Delay(half);
    Publish(name, "model_status", new JsonObject
    {
        ["status"] = "loading",
        ["progress"] = new JsonObject { ["stages"] = new JsonArray("text_model"), ["current"] = "text_model", ["value"] = 0.5 },
    });
    await Task.Delay(half);
    if (Marker(name) == "FAILLOAD" || script["failLoad"] is JsonArray planted && planted.Any(f => f?.GetValue<string>() == name))
    {
        Console.Error.WriteLine($"[{Environment.ProcessId + 1}] 0.00.000.100 E llama_model_load: error loading model: fake failure for {name}");
        Console.Error.WriteLine($"0.00.000.200 I srv           run: instance name={name} exited with status 1");
        lock (models)
        {
            m.Status = "unloaded";
            m.Failed = true;
            m.Exit = 1;
        }

        Publish(name, "model_status", new JsonObject { ["status"] = "unloaded" });
        return;
    }

    lock (models) m.Status = "loaded";
    Publish(name, "model_status", new JsonObject { ["status"] = "loaded", ["info"] = new JsonObject() });
}

PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => Environment.Exit(0));
Sync();
Log("start", e =>
{
    var shown = new JsonArray();
    for (var i = 0; i < arguments.Count; i++)
    {
        if (arguments[i] == "--fake-dir") i++;
        else shown.Add(arguments[i]);
    }

    e["args"] = shown;
    e["preset"] = preset;
    e["pid"] = Environment.ProcessId;
});

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}");
var app = builder.Build();

IResult Json(int status, JsonNode body) => Results.Text(body.ToJsonString(), "application/json", Encoding.UTF8, status);

// As llama-server does with LLAMA_API_KEY set: everything but /health needs the key, so a request Wicked sends without it fails.
var apiKey = Environment.GetEnvironmentVariable("LLAMA_API_KEY");
if (apiKey is { Length: > 0 })
{
    app.Use(async (http, next) =>
    {
        if (http.Request.Path == "/health" || http.Request.Headers.Authorization.ToString() == "Bearer " + apiKey)
        {
            await next(http);
            return;
        }

        Log("unauthorized", e => e["path"] = http.Request.Path.ToString());
        http.Response.StatusCode = 401;
        http.Response.ContentType = "application/json";
        await http.Response.WriteAsync("""{"error":{"message":"Invalid API Key","type":"authentication_error","code":401}}""");
    });
}

app.MapGet("/health", () => Json(200, new JsonObject { ["status"] = "ok" }));

app.MapGet("/models", (HttpContext http) =>
{
    if (http.Request.Query.ContainsKey("reload"))
    {
        Log("reload");
        Sync();
    }

    lock (models) return Json(200, new JsonObject { ["data"] = new JsonArray(models.Select(m => (JsonNode?)ModelJson(m.Key, m.Value)).ToArray()) });
});

app.MapGet("/props", (HttpContext http) =>
{
    Model? m;
    lock (models) models.TryGetValue(http.Request.Query["model"].ToString(), out m);
    var n = m is not null && m.Preset.TryGetValue("c", out var c) ? int.Parse(c, CultureInfo.InvariantCulture) : 4096;
    return Json(200, new JsonObject { ["default_generation_settings"] = new JsonObject { ["n_ctx"] = n } });
});

app.MapGet("/models/sse", async (HttpContext http) =>
{
    var channel = Channel.CreateUnbounded<string>();
    subscribers[channel] = 0;
    http.Response.ContentType = "text/event-stream";
    try
    {
        await http.Response.WriteAsync(": connected\n\n");
        await http.Response.Body.FlushAsync();
        while (!http.RequestAborted.IsCancellationRequested)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            wait.CancelAfter(500);
            try
            {
                await http.Response.WriteAsync($"data: {await channel.Reader.ReadAsync(wait.Token)}\n\n");
            }
            catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
            {
                await http.Response.WriteAsync(": keep-alive\n\n");
            }

            await http.Response.Body.FlushAsync();
        }
    }
    catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
    {
        // The client went away.
    }
    finally
    {
        subscribers.TryRemove(channel, out _);
    }
});

async Task LoadOrUnload(HttpContext http, bool load)
{
    var name = (await JsonNode.ParseAsync(http.Request.Body))?["model"]?.GetValue<string>() ?? "";
    bool known;
    lock (models) known = models.ContainsKey(name);
    if (!known)
    {
        await Json(400, new JsonObject { ["error"] = new JsonObject { ["code"] = 400, ["message"] = "model not found", ["type"] = "invalid_request_error" } }).ExecuteAsync(http);
        return;
    }

    if (load)
    {
        Log("load", e => e["model"] = name);
        _ = Task.Run(() => DoLoadAsync(name));
    }
    else
    {
        Log("unload", e => e["model"] = name);
        lock (models) models[name].Status = "unloaded";
        Publish(name, "model_status", new JsonObject { ["status"] = "unloaded" });
    }

    await Json(200, new JsonObject { ["success"] = true }).ExecuteAsync(http);
}

app.MapPost("/models/load", (HttpContext http) => LoadOrUnload(http, load: true));
app.MapPost("/models/unload", (HttpContext http) => LoadOrUnload(http, load: false));

app.MapPost("/v1/chat/completions", async (HttpContext http) =>
{
    var body = await JsonNode.ParseAsync(http.Request.Body) ?? new JsonObject();
    Log("chat", e => e["body"] = body.DeepClone());
    var script = Script();
    var name = body["model"]?.GetValue<string>() ?? "";
    bool loaded;
    lock (models) loaded = models.TryGetValue(name, out var m) && m.Status == "loaded";
    if (!loaded)
    {
        http.Response.StatusCode = 400;
        await http.Response.WriteAsync(new JsonObject { ["error"] = new JsonObject { ["code"] = 400, ["message"] = $"model '{name}' is not loaded", ["type"] = "invalid_request_error" } }.ToJsonString());
        return;
    }

    if (Marker(name) == "FAILCHAT")
    {
        http.Response.StatusCode = 500;
        http.Response.ContentType = "application/json";
        await http.Response.WriteAsync(new JsonObject { ["error"] = new JsonObject { ["code"] = 500, ["message"] = "fake failure while answering", ["type"] = "server_error" } }.ToJsonString());
        return;
    }

    if (script["chat"] is null && script["reply"] is not null)
    {
        await Reply(http, "chat", body);
        return;
    }

    if (script["chatStatus"] is { } status)
    {
        http.Response.StatusCode = status.GetValue<int>();
        http.Response.ContentType = "application/json";
        await http.Response.WriteAsync((script["chatBody"] ?? new JsonObject()).ToJsonString());
        return;
    }

    http.Response.ContentType = "text/event-stream";
    var delay = TimeSpan.FromMilliseconds(script["chatDelayMs"]?.GetValue<double>() ?? 0);
    var items = script["chat"] as JsonArray ?? new JsonArray("[DONE]");
    try
    {
        foreach (var item in items)
        {
            if (item is JsonValue v && v.TryGetValue<string>(out var text))
            {
                if (text == "@crash") Environment.Exit(7);
                if (text == "@hangup")
                {
                    http.Abort();
                    return;
                }

                await http.Response.WriteAsync($"data: {text}\n\n", http.RequestAborted);
            }
            else
            {
                await http.Response.WriteAsync($"data: {item?.ToJsonString()}\n\n", http.RequestAborted);
            }

            await http.Response.Body.FlushAsync(http.RequestAborted);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, http.RequestAborted);
        }
    }
    catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
    {
        Log("chat-aborted");
    }
});


// A model file that starts with one of these words misbehaves, so a test can plant a bad upload: it fails to load, or loads and
// then errors on its first prompt. Restoring the old bytes restores the behavior.
string? Marker(string name)
{
    string? path;
    lock (models) path = models.TryGetValue(name, out var m) ? m.Preset.GetValueOrDefault("model") : null;
    if (path is null || !File.Exists(path)) return null;
    try
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var head = new byte[8];
        var read = stream.Read(head, 0, head.Length);
        var text = Encoding.ASCII.GetString(head, 0, read);
        return text is "FAILLOAD" or "FAILCHAT" ? text : null;
    }
    catch (IOException)
    {
        return null;
    }
}

bool IsLoaded(string name)
{
    lock (models) return models.TryGetValue(name, out var m) && m.Status == "loaded";
}

async Task NotLoaded(HttpContext http, string name)
{
    http.Response.StatusCode = 400;
    http.Response.ContentType = "application/json";
    await http.Response.WriteAsync(new JsonObject { ["error"] = new JsonObject { ["code"] = 400, ["message"] = $"model '{name}' is not loaded", ["type"] = "invalid_request_error" } }.ToJsonString());
}

// The other routes the gateway forwards: each answers with the script's "reply" (default "Hello from the fake engine."), streamed
// word by word when the request asks for a stream, with "streamGapMs" between the words. The request body is logged.
async Task Reply(HttpContext http, string kind, JsonNode? parsed = null)
{
    var body = parsed ?? await JsonNode.ParseAsync(http.Request.Body) ?? new JsonObject();
    if (parsed is null) Log(kind, e =>
    {
        e["body"] = body.DeepClone();
        e["auth"] = http.Request.Headers.Authorization.ToString();
        e["xkey"] = http.Request.Headers["x-api-key"].ToString();
    });
    var script = Script();
    var name = body["model"]?.GetValue<string>() ?? "";
    if (!single && !IsLoaded(name))
    {
        await NotLoaded(http, name);
        return;
    }

    if (Marker(name) == "FAILCHAT")
    {
        http.Response.StatusCode = 500;
        http.Response.ContentType = "application/json";
        await http.Response.WriteAsync(new JsonObject { ["error"] = new JsonObject { ["code"] = 500, ["message"] = "fake failure while answering", ["type"] = "server_error" } }.ToJsonString());
        return;
    }

    var reply = script["reply"]?.GetValue<string>() ?? "Hello from the fake engine.";
    var words = reply.Split(' ').Select((w, i) => i == 0 ? w : " " + w).ToList();
    var gap = TimeSpan.FromMilliseconds(script["streamGapMs"]?.GetValue<double>() ?? 0);
    var stream = body["stream"]?.GetValue<bool>() == true;
    var promptTokens = 7;
    var id = "fake-" + kind;

    if (!stream)
    {
        JsonNode result = kind switch
        {
            "chat" => new JsonObject
            {
                ["id"] = id, ["object"] = "chat.completion", ["model"] = name,
                ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = reply }, ["finish_reason"] = "stop" }),
                ["usage"] = new JsonObject { ["prompt_tokens"] = promptTokens, ["completion_tokens"] = words.Count, ["total_tokens"] = promptTokens + words.Count },
            },
            "completions" => new JsonObject
            {
                ["id"] = id, ["object"] = "text_completion", ["model"] = name,
                ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["text"] = reply, ["finish_reason"] = "stop" }),
                ["usage"] = new JsonObject { ["prompt_tokens"] = promptTokens, ["completion_tokens"] = words.Count, ["total_tokens"] = promptTokens + words.Count },
            },
            "embeddings" => new JsonObject
            {
                ["object"] = "list", ["model"] = name,
                ["data"] = new JsonArray([.. (body["input"] as JsonArray ?? [null]).Select((_, i) => (JsonNode)new JsonObject { ["object"] = "embedding", ["index"] = i, ["embedding"] = new JsonArray(0.1, 0.2, 0.3) })]),
                ["usage"] = new JsonObject { ["prompt_tokens"] = promptTokens, ["total_tokens"] = promptTokens },
            },
            "responses" => new JsonObject
            {
                ["id"] = id, ["object"] = "response", ["model"] = name, ["status"] = "completed",
                ["output"] = new JsonArray(new JsonObject { ["type"] = "message", ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = reply }) }),
                ["usage"] = new JsonObject { ["input_tokens"] = promptTokens, ["output_tokens"] = words.Count, ["total_tokens"] = promptTokens + words.Count },
            },
            _ => new JsonObject
            {
                ["id"] = id, ["type"] = "message", ["role"] = "assistant", ["model"] = name,
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = reply }),
                ["stop_reason"] = "end_turn",
                ["usage"] = new JsonObject { ["input_tokens"] = promptTokens, ["output_tokens"] = words.Count },
            },
        };
        http.Response.ContentType = "application/json";
        await http.Response.WriteAsync(result.ToJsonString());
        return;
    }

    http.Response.ContentType = "text/event-stream";
    async Task Send(string text, string? ev = null)
    {
        await http.Response.WriteAsync((ev is null ? "" : $"event: {ev}\n") + $"data: {text}\n\n", http.RequestAborted);
        await http.Response.Body.FlushAsync(http.RequestAborted);
        if (gap > TimeSpan.Zero) await Task.Delay(gap, http.RequestAborted);
    }

    try
    {
        if (kind == "messages")
        {
            await Send(new JsonObject { ["type"] = "message_start", ["message"] = new JsonObject { ["id"] = id, ["role"] = "assistant", ["model"] = name, ["usage"] = new JsonObject { ["input_tokens"] = promptTokens, ["output_tokens"] = 0 } } }.ToJsonString(), "message_start");
            await Send(new JsonObject { ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" } }.ToJsonString(), "content_block_start");
            foreach (var w in words) await Send(new JsonObject { ["type"] = "content_block_delta", ["index"] = 0, ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = w } }.ToJsonString(), "content_block_delta");
            await Send(new JsonObject { ["type"] = "content_block_stop", ["index"] = 0 }.ToJsonString(), "content_block_stop");
            await Send(new JsonObject { ["type"] = "message_delta", ["delta"] = new JsonObject { ["stop_reason"] = "end_turn" }, ["usage"] = new JsonObject { ["output_tokens"] = words.Count } }.ToJsonString(), "message_delta");
            await Send(new JsonObject { ["type"] = "message_stop" }.ToJsonString(), "message_stop");
        }
        else if (kind == "responses")
        {
            foreach (var w in words) await Send(new JsonObject { ["type"] = "response.output_text.delta", ["delta"] = w }.ToJsonString(), "response.output_text.delta");
            await Send(new JsonObject { ["type"] = "response.completed", ["response"] = new JsonObject { ["id"] = id, ["status"] = "completed", ["usage"] = new JsonObject { ["input_tokens"] = promptTokens, ["output_tokens"] = words.Count } } }.ToJsonString(), "response.completed");
        }
        else
        {
            foreach (var w in words)
            {
                var piece = kind == "chat"
                    ? new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = new JsonObject { ["content"] = w }, ["finish_reason"] = null }) }
                    : new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["text"] = w, ["finish_reason"] = null }) };
                await Send(piece.ToJsonString());
            }

            await Send(new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = new JsonObject(), ["finish_reason"] = "stop" }) }.ToJsonString());
            await Send(new JsonObject { ["choices"] = new JsonArray(), ["usage"] = new JsonObject { ["prompt_tokens"] = promptTokens, ["completion_tokens"] = words.Count, ["total_tokens"] = promptTokens + words.Count } }.ToJsonString());
            await Send("[DONE]");
        }
    }
    catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
    {
        Log(kind + "-aborted");
    }
}

app.MapPost("/v1/completions", (HttpContext http) => Reply(http, "completions"));
app.MapPost("/v1/embeddings", (HttpContext http) => Reply(http, "embeddings"));
app.MapPost("/v1/responses", (HttpContext http) => Reply(http, "responses"));
app.MapPost("/v1/messages", (HttpContext http) => Reply(http, "messages"));

Console.Error.WriteLine($"fake llama-server listening on {port.ToString(CultureInfo.InvariantCulture)}");
await app.RunAsync();

internal sealed class Model
{
    public string Status { get; set; } = "unloaded";

    public bool Failed { get; set; }

    public int? Exit { get; set; }

    public Dictionary<string, string> Preset { get; set; } = [];
}

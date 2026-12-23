using System.Text;
using System.Text.Json.Nodes;

namespace Wicked.FakeAdapter;

/// <summary>
/// A language server for the tests, over standard input and output, that works the way newer servers do: it sends no
/// diagnostics by itself (they are asked for with <c>textDocument/diagnostic</c>) and it relies on the editor to say which
/// files changed on disk (it registers <c>**/*.note</c> under the folder). What it reports about a document: a problem for
/// each line that holds the word ERROR, a problem naming each other open document that holds BROKEN (one file's text
/// changes what is wrong in another), and one for every file change it was told about. With <c>--push</c> it also sends,
/// by itself, a problem for each line that holds PUSHED, as servers do that report part of their problems that way.
/// It speaks to the user when a document tells it to: a new line <c>SHOW 1 words</c> is shown as a message of that kind
/// (1 error, 2 warning, 3 info), and a new line <c>ASK 3 words | Yes | No</c> is asked with those answers; the answer it
/// gets is reported as a problem ("answered Yes"). With <c>--early</c> it warns before it has finished starting.
/// </summary>
public static class ScriptedLanguageServer
{
    private static readonly Dictionary<string, string> Open = new(StringComparer.Ordinal);
    private static readonly List<string> FileEvents = [];
    private static readonly Stream Out = Console.OpenStandardOutput();
    private static readonly Lock Gate = new();
    private static int _next = 1000;
    private static int _notReady;

    private static bool _push;
    private static readonly HashSet<int> Asked = [];
    private static readonly List<string> Answers = [];

    /// <param name="busy">How many of the first diagnostic requests are turned away as "not ready yet, ask again".</param>
    /// <param name="push">Whether lines that hold PUSHED are reported by the server itself.</param>
    /// <param name="early">Whether it warns the user before it has answered <c>initialize</c>.</param>
    public static async Task RunAsync(int busy, bool push, bool early = false)
    {
        _notReady = busy;
        _push = push;
        var input = Console.OpenStandardInput();
        while (await ReadAsync(input) is { } message)
        {
            var id = message["id"]?.DeepClone();
            var method = message["method"]?.GetValue<string>();
            var p = message["params"] as JsonObject;
            switch (method)
            {
                case null:
                    // An answer to a request of ours: to a question, when it is one that was asked.
                    if (id is JsonValue number && number.TryGetValue<int>(out var asked) && Asked.Remove(asked))
                    {
                        var chosen = message["result"] as JsonObject;
                        lock (Gate) Answers.Add(chosen is null ? "nothing" : chosen["title"]!.GetValue<string>() + (chosen["kept"] is null ? "" : " (kept)"));
                        Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = _next++, ["method"] = "workspace/diagnostic/refresh" });
                    }

                    break;
                case "initialize":
                    var root = p?["rootUri"]?.GetValue<string>() ?? "";
                    if (early) Say(2, "scripted cannot read this folder's settings");
                    Answer(id, new JsonObject
                    {
                        ["serverInfo"] = new JsonObject { ["name"] = "scripted", ["version"] = "1" },
                        ["capabilities"] = new JsonObject
                        {
                            ["textDocumentSync"] = new JsonObject { ["openClose"] = true, ["change"] = 1 },
                            ["diagnosticProvider"] = new JsonObject { ["identifier"] = "scripted", ["interFileDependencies"] = true, ["workspaceDiagnostics"] = false },
                        },
                    });
                    Root = new Uri(root).LocalPath.Replace('\\', '/').TrimEnd('/'); // not a path: the start of a glob, '/' on every system
                    break;
                case "initialized":
                    Send(new JsonObject
                    {
                        ["jsonrpc"] = "2.0", ["id"] = _next++, ["method"] = "client/registerCapability",
                        ["params"] = new JsonObject
                        {
                            ["registrations"] = new JsonArray(new JsonObject
                            {
                                ["id"] = "notes", ["method"] = "workspace/didChangeWatchedFiles",
                                ["registerOptions"] = new JsonObject { ["watchers"] = new JsonArray(new JsonObject { ["globPattern"] = Root + "/**/*.note" }) },
                            }),
                        },
                    });
                    break;
                case "textDocument/didOpen":
                    Speak("", p!["textDocument"]!["text"]!.GetValue<string>());
                    lock (Gate) Open[p!["textDocument"]!["uri"]!.GetValue<string>()] = p["textDocument"]!["text"]!.GetValue<string>();
                    Push(p["textDocument"]!["uri"]!.GetValue<string>());
                    break;
                case "textDocument/didChange":
                    string before;
                    lock (Gate) before = Open.GetValueOrDefault(p!["textDocument"]!["uri"]!.GetValue<string>(), "");
                    Speak(before, p!["contentChanges"]![0]!["text"]!.GetValue<string>());
                    lock (Gate) Open[p!["textDocument"]!["uri"]!.GetValue<string>()] = p["contentChanges"]![0]!["text"]!.GetValue<string>();
                    Push(p["textDocument"]!["uri"]!.GetValue<string>());
                    break;
                case "textDocument/didClose":
                    lock (Gate) Open.Remove(p!["textDocument"]!["uri"]!.GetValue<string>());
                    break;
                case "workspace/didChangeWatchedFiles":
                    lock (Gate)
                    {
                        foreach (var change in p!["changes"]!.AsArray())
                            FileEvents.Add($"{change!["type"]!.GetValue<int>()}:{Path.GetFileName(new Uri(change["uri"]!.GetValue<string>()).LocalPath)}");
                    }

                    break;
                case "textDocument/diagnostic":
                    if (Interlocked.Decrement(ref _notReady) >= 0)
                    {
                        Send(new JsonObject
                        {
                            ["jsonrpc"] = "2.0", ["id"] = id,
                            ["error"] = new JsonObject { ["code"] = -32802, ["message"] = "not ready", ["data"] = new JsonObject { ["retriggerRequest"] = true } },
                        });
                        break;
                    }

                    Answer(id, Report(p!["textDocument"]!["uri"]!.GetValue<string>(), p["previousResultId"]?.GetValue<string>()));
                    break;
                case "shutdown":
                    Answer(id, null);
                    break;
                case "exit":
                    return;
                default:
                    if (id is not null) Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"no {method}" } });
                    break;
            }
        }
    }

    private static string Root { get; set; } = "";

    private static void Say(int type, string words) =>
        Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "window/showMessage", ["params"] = new JsonObject { ["type"] = type, ["message"] = words } });

    /// <summary>Says and asks what the lines new to a document tell it to ("\n" in the words is a line break).</summary>
    private static void Speak(string before, string now)
    {
        var known = before.Split('\n').Select(l => l.TrimEnd('\r')).ToHashSet(StringComparer.Ordinal);
        foreach (var line in now.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => !known.Contains(l)))
        {
            var parts = line.Split(' ', 3);
            if (parts.Length < 3 || parts[0] is not ("SHOW" or "ASK") || !int.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var type)) continue;
            var pieces = parts[2].Replace("\\n", "\n", StringComparison.Ordinal).Split('|').Select(x => x.Trim()).ToArray();
            if (parts[0] == "SHOW")
            {
                Say(type, pieces[0]);
                continue;
            }

            var id = _next++;
            Asked.Add(id);
            // The first answer carries something of the server's own, which must come back with it.
            var actions = new JsonArray([.. pieces.Skip(1).Select((title, i) => (JsonNode)(i == 0 ? new JsonObject { ["title"] = title, ["kept"] = true } : new JsonObject { ["title"] = title }))]);
            Send(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "window/showMessageRequest",
                ["params"] = new JsonObject { ["type"] = type, ["message"] = pieces[0], ["actions"] = actions },
            });
        }
    }

    private static void Push(string uri)
    {
        if (!_push) return;
        var items = new JsonArray();
        lock (Gate)
        {
            var lines = Open.GetValueOrDefault(uri, "").Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var at = lines[i].IndexOf("PUSHED", StringComparison.Ordinal);
                if (at >= 0) items.Add(Problem(i, at, at + 6, $"line {i + 1} was PUSHED"));
            }
        }

        Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "textDocument/publishDiagnostics", ["params"] = new JsonObject { ["uri"] = uri, ["diagnostics"] = items } });
    }

    private static JsonObject Report(string uri, string? previous)
    {
        var items = new JsonArray();
        string state;
        lock (Gate)
        {
            var text = Open.GetValueOrDefault(uri, "");
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var at = lines[i].IndexOf("ERROR", StringComparison.Ordinal);
                if (at >= 0) items.Add(Problem(i, at, at + 5, $"line {i + 1} says ERROR"));
            }

            foreach (var (other, content) in Open)
            {
                if (other != uri && content.Contains("BROKEN", StringComparison.Ordinal)) items.Add(Problem(0, 0, 1, $"{Path.GetFileName(new Uri(other).LocalPath)} is BROKEN"));
            }

            foreach (var change in FileEvents) items.Add(Problem(0, 0, 1, $"file {change}"));
            foreach (var answer in Answers) items.Add(Problem(0, 0, 1, $"answered {answer}"));
            state = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(items.ToJsonString())))[..16];
        }

        return previous == state
            ? new JsonObject { ["kind"] = "unchanged", ["resultId"] = state }
            : new JsonObject { ["kind"] = "full", ["resultId"] = state, ["items"] = items };
    }

    private static JsonObject Problem(int line, int from, int to, string message) => new()
    {
        ["range"] = new JsonObject
        {
            ["start"] = new JsonObject { ["line"] = line, ["character"] = from },
            ["end"] = new JsonObject { ["line"] = line, ["character"] = to },
        },
        ["severity"] = 1, ["source"] = "scripted", ["message"] = message,
    };

    private static void Answer(JsonNode? id, JsonNode? result) => Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });

    private static void Send(JsonObject message)
    {
        var body = Encoding.UTF8.GetBytes(message.ToJsonString());
        var head = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        lock (Out)
        {
            Out.Write(head);
            Out.Write(body);
            Out.Flush();
        }
    }

    private static async Task<JsonObject?> ReadAsync(Stream input)
    {
        var header = new StringBuilder();
        var one = new byte[1];
        while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await input.ReadAsync(one) == 0) return null;
            header.Append((char)one[0]);
        }

        var length = int.Parse(header.ToString().Split('\n').First(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Split(':')[1].Trim(), System.Globalization.CultureInfo.InvariantCulture);
        var body = new byte[length];
        await input.ReadExactlyAsync(body);
        return JsonNode.Parse(body)!.AsObject();
    }
}

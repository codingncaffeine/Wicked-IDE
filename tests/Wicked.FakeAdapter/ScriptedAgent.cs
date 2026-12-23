using System.Text.Json.Nodes;

namespace Wicked.FakeAdapter;

/// <summary>
/// A coding agent for the tests, over the Agent Client Protocol on standard input and output. What it does in a turn is in
/// the question: "ask edit" asks and writes the disk itself, "write" writes through the editor, "delete", "read", "run",
/// "wait" (until it is stopped) and "die". Anything else it says back.
/// </summary>
public static class ScriptedAgent
{
    private static readonly Dictionary<int, TaskCompletionSource<JsonObject>> Waiting = [];
    private static readonly Lock Gate = new();
    private static readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static int _next = 100;
    private static int _sessions;
    private static string _model = "small";
    private static string _folder = "";

    public static async Task RunAsync(bool signIn)
    {
        Console.Error.WriteLine("scripted agent up");
        while (await Console.In.ReadLineAsync() is { } line)
        {
            var message = JsonNode.Parse(line)!.AsObject();
            if (message["method"] is null)
            {
                TaskCompletionSource<JsonObject>? waiting;
                lock (Gate) Waiting.Remove(message["id"]!.GetValue<int>(), out waiting);
                waiting?.TrySetResult(message);
                continue;
            }

            var id = message["id"]?.DeepClone();
            var p = message["params"]!.AsObject();
            switch (message["method"]!.GetValue<string>())
            {
                case "initialize":
                    Answer(id, new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentCapabilities"] = new JsonObject(),
                        ["authMethods"] = new JsonArray(new JsonObject { ["id"] = "browser", ["name"] = "Sign in with a browser", ["description"] = "Opens the sign-in page" }),
                    });
                    break;
                case "authenticate":
                    signIn = false;
                    Answer(id, []);
                    break;
                case "session/new" when signIn:
                    Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "Authentication required" } });
                    break;
                case "session/new":
                    _folder = p["cwd"]!.GetValue<string>();
                    _model = "small";
                    Answer(id, new JsonObject { ["sessionId"] = $"s{++_sessions}", ["configOptions"] = Options() });
                    break;
                case "session/set_config_option":
                    _model = p["value"]!.GetValue<string>();
                    Answer(id, new JsonObject { ["configOptions"] = Options() });
                    break;
                case "session/cancel":
                    Stopped.TrySetResult();
                    break;
                case "session/prompt":
                    _ = Task.Run(() => TurnAsync(id, p["sessionId"]!.GetValue<string>(), p["prompt"]![0]!["text"]!.GetValue<string>()));
                    break;
            }
        }
    }

    private static JsonArray Options() => new(new JsonObject
    {
        ["id"] = "model", ["name"] = "Model", ["type"] = "select", ["currentValue"] = _model,
        ["options"] = new JsonArray(new JsonObject { ["value"] = "small", ["name"] = "Small" }, new JsonObject { ["value"] = "large", ["name"] = "Large" }),
    });

    private static async Task TurnAsync(JsonNode? id, string session, string question)
    {
        var notes = Path.Combine(_folder, "notes.txt");
        var last = question.Split('\n')[^1];
        var reason = "end_turn";
        void Update(JsonObject update) => Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "session/update", ["params"] = new JsonObject { ["sessionId"] = session, ["update"] = update } });
        void Say(string text) => Update(new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = text } });
        JsonObject Call(string call, string title, string kind) => new() { ["sessionUpdate"] = "tool_call", ["toolCallId"] = call, ["title"] = title, ["kind"] = kind, ["status"] = "pending" };
        async Task<string> Permission(JsonObject call)
        {
            var answer = await RequestAsync("session/request_permission", new JsonObject
            {
                ["sessionId"] = session, ["toolCall"] = call,
                ["options"] = new JsonArray(
                    new JsonObject { ["optionId"] = "yes", ["name"] = "Yes", ["kind"] = "allow_once" },
                    new JsonObject { ["optionId"] = "always", ["name"] = "Always", ["kind"] = "allow_always" },
                    new JsonObject { ["optionId"] = "no", ["name"] = "No", ["kind"] = "reject_once" }),
            });
            var outcome = answer["result"]!["outcome"]!;
            return outcome["optionId"]?.GetValue<string>() ?? "cancelled";
        }

        switch (last)
        {
            case "ask edit":
                Update(new JsonObject { ["sessionUpdate"] = "plan", ["entries"] = new JsonArray(new JsonObject { ["content"] = "Change the greeting", ["priority"] = "high", ["status"] = "in_progress" }) });
                Update(Call("c1", "Edit notes.txt", "edit"));
                var said = await Permission(new JsonObject
                {
                    ["toolCallId"] = "c1",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "diff", ["path"] = notes, ["oldText"] = "hello world\n", ["newText"] = "hello agent\n" }),
                });
                if (said is "yes" or "always")
                {
                    await File.WriteAllTextAsync(notes, "hello agent\n");
                    await File.WriteAllTextAsync(Path.Combine(_folder, "new.txt"), "new\n");
                }

                Update(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "c1", ["status"] = said is "yes" or "always" ? "completed" : "failed" });
                Say($"The answer was {said}.");
                break;
            case "bare edit":
                // As one widely used agent does it: the tool's name for a title, and the diff in the input.
                Update(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "b1", ["title"] = "edit", ["kind"] = "edit", ["status"] = "pending", ["locations"] = new JsonArray(), ["rawInput"] = new JsonObject() });
                await Permission(new JsonObject
                {
                    ["toolCallId"] = "b1", ["title"] = notes, ["kind"] = "edit", ["locations"] = new JsonArray(new JsonObject { ["path"] = notes }),
                    ["rawInput"] = new JsonObject { ["filepath"] = notes, ["diff"] = $"Index: {notes}\n--- {notes}\n+++ {notes}\n@@ -1,1 +1,1 @@\n-hello world\n+hello agent\n" },
                });
                await RequestAsync("fs/write_text_file", new JsonObject { ["sessionId"] = session, ["path"] = notes, ["content"] = "hello agent\n" });
                Update(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "b1", ["status"] = "completed", ["title"] = "project/notes.txt" });
                Say("Done.");
                break;
            case "write":
                var wrote = await RequestAsync("fs/write_text_file", new JsonObject { ["sessionId"] = session, ["path"] = notes, ["content"] = "written by the agent\n" });
                Say(wrote["error"] is { } error ? error["message"]!.GetValue<string>() : $"On disk: {(await File.ReadAllTextAsync(notes)).Trim()}");
                break;
            case "delete":
                File.Delete(notes);
                Say("Deleted.");
                break;
            case "read":
                var read = await RequestAsync("fs/read_text_file", new JsonObject { ["sessionId"] = session, ["path"] = notes });
                var outside = await RequestAsync("fs/read_text_file", new JsonObject { ["sessionId"] = session, ["path"] = Path.Combine(_folder, "..", "secret.txt") });
                Say($"{read["result"]!["content"]!.GetValue<string>().Trim()} / {outside["error"]!["message"]!.GetValue<string>()}");
                break;
            case "run":
                Update(Call("r1", "Run a command", "execute"));
                Say(await Permission(new JsonObject { ["toolCallId"] = "r1", ["rawInput"] = new JsonObject { ["command"] = "git push origin main" } }));
                break;
            case "wait":
                Say("Waiting.");
                await Stopped.Task;
                reason = "cancelled";
                break;
            case "die":
                Console.Error.WriteLine("out of luck");
                Environment.Exit(3);
                break;
            default:
                Update(new JsonObject { ["sessionUpdate"] = "agent_thought_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = "Hm." } });
                Say($"[{session} {_model}] {question}");
                break;
        }

        Answer(id, new JsonObject { ["stopReason"] = reason });
    }

    private static async Task<JsonObject> RequestAsync(string method, JsonObject parameters)
    {
        var waiting = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        int id;
        lock (Gate)
        {
            id = _next++;
            Waiting[id] = waiting;
        }

        Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });
        return await waiting.Task;
    }

    private static void Answer(JsonNode? id, JsonObject result) => Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });

    private static void Send(JsonObject message)
    {
        lock (Gate)
        {
            Console.Out.Write(message.ToJsonString() + "\n");
            Console.Out.Flush();
        }
    }
}

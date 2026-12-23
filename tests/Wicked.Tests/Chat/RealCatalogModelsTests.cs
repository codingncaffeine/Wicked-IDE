using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Wicked.Core;
using Wicked.Core.Chat;
using Wicked.Core.Models;

namespace Wicked.Tests.Chat;

/// <summary>
/// The check a model passes before it goes into the catalog: on this machine's own engine (the newest build for its GPU,
/// installed the way the app installs it), every model file placed in <c>scratch/real-models/profile/data/models</c> loads
/// through the router, keeps the context floor, calls a tool with whole JSON arguments, and answers a question.
/// Skipped unless <c>WICKED_REAL_MODELS=1</c>; the models are put there by hand (<c>publisher/repo/file.gguf</c>), since they
/// are tens of gigabytes. A line per model is written to <c>scratch/real-models/report.txt</c>.
/// </summary>
[Collection(RealEngineCollection.Name)]
public sealed class RealCatalogModelsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ChatTool ReadFile = new("read_file", "Read a file of the project (relative path).",
        JsonDocument.Parse("""{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""").RootElement.Clone());

    [Fact]
    public async Task EveryModelInTheStoreLoadsKeepsItsContextCallsAToolAndAnswers()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("WICKED_REAL_MODELS") == "1", "set WICKED_REAL_MODELS=1 to load the models in scratch/real-models on a real engine");
        var scratch = Path.Combine(ScratchFolder(), "real-models");
        var root = Path.Combine(scratch, "profile");
        Directory.CreateDirectory(root);
        var paths = WickedPaths.Resolve(v => v == WickedPaths.HomeVariable ? root : null);
        paths.EnsureCreated();
        await using var services = new ModelServices(paths);
        await services.InitializeAsync(allowNetwork: false, Ct);
        var engine = await services.EnsureEngineAsync(Ct);
        var only = Environment.GetEnvironmentVariable("WICKED_REAL_MODELS_ONLY");
        for (var i = 0; i < 100 && services.Runtime.Models.Count == 0; i++) await Task.Delay(50, Ct);
        var models = services.Runtime.Models.Where(m => m.Chats && (only is null || m.Id.Contains(only, StringComparison.OrdinalIgnoreCase))).ToList();
        Assert.NotEmpty(models);

        var report = new StringBuilder($"engine {engine.Id}\n");
        var failures = new List<string>();
        foreach (var model in models)
        {
            var line = new StringBuilder(model.Id);
            try
            {
                var clock = Stopwatch.StartNew();
                await services.Runtime.LoadAsync(model.Id, Ct);
                for (var i = 0; i < 200 && services.Runtime.Models.Single(m => m.Id == model.Id).ContextSize is null; i++) await Task.Delay(50, Ct);
                var context = services.Runtime.Models.Single(m => m.Id == model.Id).ContextSize;
                line.Append(CultureInfo.InvariantCulture, $" | loaded in {clock.Elapsed.TotalSeconds:0} s | context {context}");
                if (context is not >= 16384) failures.Add($"{model.Id}: context {context}, under the 16384 floor");

                var (_, calls, _, callReason) = await AskAsync(services, model.Id, "Use the read_file tool to read the file notes.txt.", [ReadFile]);
                var call = calls.FirstOrDefault();
                line.Append(CultureInfo.InvariantCulture, $" | tool call: {(call.Name is null ? "none" : $"{call.Name} {call.Arguments}")} ({callReason})");
                if (call.Name != "read_file" || !AgentContext.IsJsonObject(call.Arguments) || !call.Arguments.Contains("notes.txt", StringComparison.Ordinal))
                {
                    failures.Add($"{model.Id}: no whole read_file call (got {call.Name} {call.Arguments})");
                }

                var (content, _, usage, _) = await AskAsync(services, model.Id, "In one short sentence, what is a compiler?", null);
                line.Append(CultureInfo.InvariantCulture, $" | {usage?.TokensPerSecond:0.0} tok/s | answer: {content.ReplaceLineEndings(" ").Trim()}");
                if (string.IsNullOrWhiteSpace(content)) failures.Add($"{model.Id}: no answer");
                await services.Runtime.UnloadAsync(model.Id, Ct);
            }
            catch (ChatException ex)
            {
                failures.Add($"{model.Id}: {ex.Message}");
                line.Append(" | FAILED: ").Append(ex.Message.ReplaceLineEndings(" "));
            }

            report.Append(line).Append('\n');
            TestContext.Current.TestOutputHelper?.WriteLine(line.ToString());
        }

        await File.WriteAllTextAsync(Path.Combine(scratch, "report.txt"), report.ToString(), Ct);
        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }

    private static async Task<(string Content, List<(string? Name, string Arguments)> Calls, ChatUsage? Usage, string Reason)> AskAsync(
        ModelServices services, string id, string question, IReadOnlyList<ChatTool>? tools)
    {
        var content = new StringBuilder();
        var calls = new SortedDictionary<int, (string? Name, StringBuilder Arguments)>();
        ChatUsage? usage = null;
        var reason = "";
        var request = new ChatRequest(id, [new ChatMessage(ChatRole.User, question)], new ChatSampling(Temperature: 0.2, MaxTokens: 2048), tools);
        await foreach (var chunk in services.Chat.StreamAsync(request, Ct))
        {
            switch (chunk)
            {
                case ContentDelta c: content.Append(c.Text); break;
                case ToolCallDelta t:
                    if (!calls.TryGetValue(t.Index, out var entry)) calls[t.Index] = entry = (null, new StringBuilder());
                    calls[t.Index] = (t.Name ?? entry.Name, entry.Arguments.Append(t.Arguments));
                    break;
                case ChatUsage u: usage = u; break;
                case ChatFinished f: reason = f.Reason; break;
            }
        }

        return (content.ToString(), [.. calls.Values.Select(c => (c.Name, c.Arguments.ToString()))], usage, reason);
    }

    private static string ScratchFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Wicked.slnx"))) return Path.Combine(dir.FullName, "scratch");
        }

        throw new InvalidOperationException("Wicked.slnx not found above the test binaries");
    }
}

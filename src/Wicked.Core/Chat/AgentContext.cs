using System.Text.Json;
using System.Text.Json.Nodes;

namespace Wicked.Core.Chat;

/// <summary>
/// Keeps an agent's conversation inside the context its model was loaded with. A local model's context is small (16k tokens
/// is common), and an agent fills it quickly: every file it reads and every file it writes stays in the conversation. Before
/// the context is full, the oldest tool answers and the long values of the oldest tool calls are dropped, newest kept; the
/// model is told so in their place and can call the tool again. Sizes are estimates checked against what the engine counted.
/// </summary>
public static class AgentContext
{
    /// <summary>What an old tool answer becomes.</summary>
    public const string Dropped = "[Dropped to save context. Call the tool again if you need it.]";

    /// <summary>What a long value in an old tool call becomes.</summary>
    public const string DroppedValue = "[dropped to save context]";

    /// <summary>Text this short is not worth dropping.</summary>
    private const int Small = 300;

    /// <summary>The conversation is trimmed once it would fill this share of the context, leaving the rest for the reply.</summary>
    public const double Full = 0.75;

    /// <summary>What a trim aims for, so the next rounds have room before it is needed again.</summary>
    public const double Target = 0.5;

    /// <summary>Tokens in a text, roughly: code and JSON run about three characters to a token.</summary>
    public static int Estimate(string? text) => text is null ? 0 : (text.Length + 2) / 3;

    public static int Estimate(ChatMessage message)
    {
        var tokens = 8 + Estimate(message.Content);
        if (message.ToolCalls is { } calls)
        {
            foreach (var call in calls) tokens += 12 + Estimate(call.Name) + Estimate(call.Arguments);
        }

        return tokens;
    }

    public static int Estimate(IEnumerable<ChatMessage> messages) => messages.Sum(Estimate);

    /// <summary>True when the arguments of a call are one complete JSON object, as the engine requires of a call it is shown again.</summary>
    public static bool IsJsonObject(string arguments)
    {
        try
        {
            using var doc = JsonDocument.Parse(arguments);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>A tool's answer cut to at most a quarter of the context, so one answer never crowds out the rest.</summary>
    public static string Cap(string answer, int? contextSize)
    {
        if (contextSize is not > 0) return answer;
        var characters = Math.Max(2000, contextSize.Value / 4 * 3);
        return answer.Length <= characters ? answer : answer[..characters] + "\n… (cut to fit the model's context; ask for a smaller part)";
    }

    /// <summary>
    /// Drops old tool output until about <paramref name="excess"/> tokens are freed: tool answers first, oldest first, then the
    /// long values in tool calls (the text of a file the model wrote). The last <paramref name="keepLast"/> messages, the system
    /// prompt and what the user wrote are never touched. Returns the tokens freed, by the same estimate.
    /// </summary>
    public static int Trim(List<ChatMessage> messages, int excess, int keepLast)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var freed = 0;
        var end = messages.Count - Math.Max(0, keepLast);
        for (var i = 0; i < end && freed < excess; i++)
        {
            var m = messages[i];
            if (m.Role != ChatRole.Tool || m.Content.Length <= Small || m.Content == Dropped) continue;
            freed += Estimate(m.Content) - Estimate(Dropped);
            messages[i] = m with { Content = Dropped };
        }

        for (var i = 0; i < end && freed < excess; i++)
        {
            var m = messages[i];
            if (m.Role != ChatRole.Assistant || m.ToolCalls is not { Count: > 0 } calls) continue;
            var shorter = new List<ChatToolCall>(calls.Count);
            var changed = false;
            foreach (var call in calls)
            {
                var cut = WithoutLongValues(call.Arguments);
                if (cut.Length < call.Arguments.Length)
                {
                    freed += Estimate(call.Arguments) - Estimate(cut);
                    changed = true;
                }

                shorter.Add(call with { Arguments = cut });
            }

            if (changed) messages[i] = m with { ToolCalls = shorter };
        }

        return freed;
    }

    /// <summary>The arguments with every long string value replaced; unchanged when they are not a JSON object or have none.</summary>
    internal static string WithoutLongValues(string arguments)
    {
        if (arguments.Length <= Small) return arguments;
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(arguments);
        }
        catch (JsonException)
        {
            return arguments;
        }

        if (node is not JsonObject values) return arguments;
        var changed = false;
        foreach (var name in values.Select(p => p.Key).ToList())
        {
            if (values[name] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > Small)
            {
                values[name] = DroppedValue;
                changed = true;
            }
        }

        return changed ? values.ToJsonString() : arguments;
    }

    /// <summary>The sentence for a reply that stopped at a length limit, by what the engine counted.</summary>
    public static string CutOffReason(ChatUsage? usage, int? contextSize)
    {
        var context = usage?.ContextSize ?? contextSize;
        if (usage is not null && context is > 0 && usage.PromptTokens + usage.CompletionTokens >= context.Value - 32)
        {
            return OutOfContext(context.Value);
        }

        return "The reply reached the model's length limit before it was finished. Raise or clear Max tokens in the model's run settings, then ask it to go on.";
    }

    /// <summary>The sentence for a conversation that no longer fits the loaded context.</summary>
    public static string OutOfContext(int? contextSize) =>
        $"This conversation has filled the model's context{(contextSize is > 0 ? $" ({contextSize.Value:N0} tokens)" : "")}. "
        + "Start a new chat (/clear) to go on, or give the model a larger context in its run settings.";
}

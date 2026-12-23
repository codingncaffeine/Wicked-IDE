namespace Wicked.Core.Chat;

// The seam between running models (Wicked.Core) and the chat view (Wicked.App), Phase 4. Every member here may be called
// from any thread; nothing in an implementation blocks the caller's thread on I/O. Events are raised on a worker.

public enum ChatRole
{
    System,
    User,
    Assistant,

    /// <summary>A tool's answer to an assistant's call (<see cref="ChatMessage.ToolCallId"/> says which).</summary>
    Tool,
}

/// <summary>A tool the model may call (OpenAI's function tools): its name, what it does, its parameters as a JSON schema.</summary>
public sealed record ChatTool(string Name, string Description, System.Text.Json.JsonElement Parameters);

/// <summary>A call an assistant turn made: the id its answer refers to, the tool, the arguments as JSON text.</summary>
public sealed record ChatToolCall(string Id, string Name, string Arguments);

/// <summary>An image attached to a user message (vision models, through the model's mmproj). <c>MediaType</c> is e.g. <c>image/png</c>.</summary>
public sealed record ChatImage(string MediaType, byte[] Data);

/// <summary>A step of an agent turn as the chat showed it ("Read src/app.cs"), kept with a saved conversation. <c>State</c> is the view's step state;
/// <c>SaidTo</c> is how far into the reply's text the words shown above this step reach (0: it has none).</summary>
public sealed record ChatStepNote(string Icon, string Text, string? Detail, int State, int SaidTo = 0);

/// <summary>
/// One turn. <c>Reasoning</c> is the model's thinking for an assistant turn, kept apart from the answer and never sent back.
/// <c>Sent</c> and <c>Steps</c> are for a saved conversation only (the engine never sees them): what a user turn carried
/// to the model when that was more than what was typed (the open file, the mentions), and the steps an agent turn showed.
/// </summary>
public sealed record ChatMessage(ChatRole Role, string Content, IReadOnlyList<ChatImage>? Images = null, string? Reasoning = null,
    IReadOnlyList<ChatToolCall>? ToolCalls = null, string? ToolCallId = null, string? Sent = null, IReadOnlyList<ChatStepNote>? Steps = null);

/// <summary>Per-request sampling; null means the model's own default (its preset, then the engine's).</summary>
public sealed record ChatSampling(double? Temperature = null, double? TopP = null, int? MaxTokens = null);

/// <summary>A chat completion for the model with id <c>Model</c> (the id <see cref="IModelRuntime"/> lists).</summary>
// Think: false asks a model that thinks before it answers to answer right away; null leaves it to the model.
public sealed record ChatRequest(string Model, IReadOnlyList<ChatMessage> Messages, ChatSampling? Sampling = null, IReadOnlyList<ChatTool>? Tools = null, bool? Think = null);

/// <summary>What a streamed reply yields, in order: deltas as they arrive, at most one <see cref="ChatUsage"/>, then exactly one <see cref="ChatFinished"/>.</summary>
public abstract record ChatChunk;

public sealed record ContentDelta(string Text) : ChatChunk;

public sealed record ReasoningDelta(string Text) : ChatChunk;

/// <summary>A piece of a tool call as it streams: the call at <c>Index</c>, its id and name when they arrive, more of its arguments.</summary>
public sealed record ToolCallDelta(int Index, string? Id, string? Name, string Arguments) : ChatChunk;

/// <summary>Token counts and speed from the engine's final event. <c>ContextSize</c> is the loaded context, for the usage meter.</summary>
public sealed record ChatUsage(int PromptTokens, int CompletionTokens, double? TokensPerSecond, int? ContextSize) : ChatChunk;

/// <summary><c>Reason</c>: <c>stop</c>, <c>length</c>, or <c>canceled</c> (the caller's token fired; the partial reply stands).</summary>
public sealed record ChatFinished(string Reason) : ChatChunk;

/// <summary>Streams chat replies. Loads the model first when it is not loaded. Failures throw <see cref="ChatException"/> with a message fit to show.</summary>
public interface IChatEngine
{
    IAsyncEnumerable<ChatChunk> StreamAsync(ChatRequest request, CancellationToken ct = default);
}

public sealed class ChatException(string message, Exception? inner = null) : IOException(message, inner)
{
    /// <summary>How many more times a reply the engine could not read is asked for before the turn ends with the error.</summary>
    public const int UnreadableRetries = 2;

    /// <summary>
    /// The engine could not read what the model wrote (a tool call or an answer that broke the model's own format). Nothing
    /// is wrong with the request, and the model does not write the same words twice, so asking again usually works.
    /// </summary>
    public bool OutputUnreadable { get; init; }

    /// <summary>An error the engine sent, in words to show: its own, except where it only says that it could not read the model.</summary>
    public static ChatException FromEngine(string message)
    {
        if (!message.Contains("does not match the expected", StringComparison.OrdinalIgnoreCase)) return new ChatException(message);
        Log.Warn($"The engine could not read the model's output: {message}");
        return new ChatException("The model wrote a reply the engine could not read, because it did not follow the model's own format. Send the message again, or try another model.") { OutputUnreadable = true };
    }
}

public enum RunState
{
    Unloaded,
    Loading,
    Loaded,
    Sleeping,
    Failed,
}

/// <summary>An installed model as the runtime sees it. <c>Error</c> is set when <c>State</c> is <see cref="RunState.Failed"/>; <c>Chats</c> and <c>Completes</c> are its <see cref="Catalog.ModelUse"/>.</summary>
public sealed record RunningModel(string Id, string DisplayName, RunState State, double? LoadProgress, bool AcceptsImages, bool Reasons, int? ContextSize, string? Error, bool Chats = true, bool Completes = false, bool NextEdits = false, bool Embeds = false);

/// <summary>
/// The user's choices for running one model (the router preset, D3). Null = automatic: Wicked picks from the machine and the
/// model (context from what fits, GPU layers from VRAM, flash attention when the backend has it).
/// </summary>
public sealed record ModelRunSettings(
    int? ContextSize = null,
    string? GpuLayers = null,
    string? KvCacheType = null,
    bool? FlashAttention = null,
    string? DraftModelId = null,
    bool? Reasoning = null,
    ChatSampling? Sampling = null);

/// <summary>Installed models, their load state, and their run settings. The router starts on first need, not at launch.</summary>
public interface IModelRuntime
{
    /// <summary>A snapshot; replaced (never mutated) on every change.</summary>
    IReadOnlyList<RunningModel> Models { get; }

    /// <summary>Raised on a worker after <see cref="Models"/> changes.</summary>
    event EventHandler? Changed;

    Task LoadAsync(string id, CancellationToken ct = default);

    Task UnloadAsync(string id, CancellationToken ct = default);

    ModelRunSettings GetSettings(string id);

    /// <summary>Keeps the settings and rewrites the preset; a loaded model is reloaded for the change to take effect.</summary>
    Task SaveSettingsAsync(string id, ModelRunSettings settings, CancellationToken ct = default);
}

public sealed record ConversationSummary(Guid Id, string Title, string? Model, DateTimeOffset Updated);

public sealed record Conversation(Guid Id, string Title, string? Model, string? SystemPrompt, IReadOnlyList<ChatMessage> Messages, DateTimeOffset Created, DateTimeOffset Updated);

/// <summary>A saved conversation that has what was searched for: in its title, or in something said in it (then <c>Snippet</c> shows where).</summary>
public sealed record ConversationMatch(ConversationSummary Summary, string? Snippet);

/// <summary>Saved conversations (SQLite in the profile's data folder). Newest first.</summary>
public interface IConversationStore
{
    /// <summary>
    /// The conversations whose title, or whose questions and answers, hold <paramref name="query"/> (letter case aside),
    /// newest first. What tools answered is not searched: it is the agent's working, not the conversation.
    /// </summary>
    Task<IReadOnlyList<ConversationMatch>> SearchAsync(string query, int limit = 50, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ConversationMatch>>([]);

    Task<IReadOnlyList<ConversationSummary>> ListAsync(CancellationToken ct = default);

    Task<Conversation?> GetAsync(Guid id, CancellationToken ct = default);

    /// <summary>Inserts or replaces the whole conversation.</summary>
    Task SaveAsync(Conversation conversation, CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

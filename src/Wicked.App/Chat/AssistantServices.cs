using Wicked.Core;
using Wicked.Core.Chat;
using Wicked.Core.Models;
using Wicked.Core.Settings;

namespace Wicked.App.Chat;

/// <summary>What the assistant runs on: the models, the chat engine and the saved conversations (the contract in <c>Wicked.Core.Chat</c>).</summary>
public sealed record AssistantServices(IModelRuntime Runtime, IChatEngine Chat, IConversationStore Conversations, IInfillEngine? Infill = null, INextEditEngine? NextEdits = null, Wicked.Core.ProjectIndex.ITextEmbedder? Embedder = null)
{
    /// <summary>Lets a test supply fakes; the app leaves it null.</summary>
    public static Func<WickedPaths, AssistantServices>? Factory { get; set; }

    /// <summary>The spot where the window gets its services: tests answer through <see cref="Factory"/>, the app takes the model half's.</summary>
    public static AssistantServices Resolve(WickedPaths paths, ModelServices models)
    {
        if (Factory?.Invoke(paths) is { } supplied) return supplied;

        return new(models.Runtime, models.Chat, models.Conversations, new InfillEngine(models.Runtime, Wicked.Core.Http.WickedHttp.Shared),
            new NextEditEngine(models.Runtime, Wicked.Core.Http.WickedHttp.Shared), models.Embedder);
    }
}

/// <summary>What the chat needs from the window around it; the shell provides it and a test can stand in.</summary>
public interface IChatHost
{
    /// <summary>The settings in force (the system prompt presets live in them).</summary>
    WickedSettings Settings { get; }

    Task UpdateSettingsAsync(Func<WickedSettings, WickedSettings> change);

    /// <summary>Whether there is an open file a code block can be inserted into.</summary>
    bool CanInsert { get; }

    event Action? CanInsertChanged;

    /// <summary>Puts code in the active editor at the caret, replacing the selection.</summary>
    void InsertIntoEditor(string text);

    Task SetClipboardAsync(string text);

    Task<bool> ConfirmAsync(string message, string detail, string confirm);

    Task<string?> AskNameAsync(string prompt, string initial);

    void OpenLink(string url);

    /// <summary>Goes to the Models panel.</summary>
    void ShowModels();

    /// <summary>Proposes code to the active editor as a review to accept change by change.</summary>
    void ApplyToEditor(string text)
    {
    }

    /// <summary>The message as the model gets it: the @-mentions (@file:, @folder:, @problems, @git, @selection) and, when asked, the open file, filled in.</summary>
    // sent: the open files this conversation carried already (path to a mark of their text), kept by the chat.
    // agent: the turn runs as the agent, which can read a file itself.
    Task<string> WithContextAsync(string text, bool activeFile, IDictionary<string, int>? sent = null, bool agent = false) => Task.FromResult(text);

    /// <summary>The user's saved prompts (config folder and project), read on a worker; sent by typing /name.</summary>
    Task<IReadOnlyList<Wicked.App.Assistant.SavedPrompt>> PromptsAsync() => Task.FromResult<IReadOnlyList<Wicked.App.Assistant.SavedPrompt>>([]);

    /// <summary>The file in front of the user, for the composer's context chip (null when none).</summary>
    string? ActiveFileName => null;

    /// <summary>The coding agents of the user's own that can answer in the chat; null where there are none.</summary>
    Wicked.App.Assistant.OutsideAgents? Outside => null;

    /// <summary>The tools the agent may use in the open folder; null where there are none (agent mode is then off).</summary>
    Wicked.App.Assistant.IAgentTools? Agent => null;
}

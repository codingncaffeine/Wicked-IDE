using System.Text.Json;

namespace Wicked.Core.Lsp;

/// <summary>
/// What a server wants the user to see: its kind (1 error, 2 warning, 3 info, 4 log), its words, and, when it is a
/// question, the answers the server offers.
/// </summary>
public sealed record ServerMessage(int Type, string Text, IReadOnlyList<string> Actions)
{
    public bool IsQuestion => Actions.Count > 0;
}

/// <summary>
/// What a server says: lines for its log (<c>window/logMessage</c>), and words meant for the user
/// (<c>window/showMessage</c>, and <c>window/showMessageRequest</c> when the server wants an answer). The second kind is
/// how a server says what keeps it from working, such as a part of the toolchain that is not installed: written to a log
/// only, nobody reads it.
/// </summary>
public sealed partial class LanguageClient
{
    /// <summary><c>window/logMessage</c> and <c>window/showMessage</c> lines (type 1 error … 4 log).</summary>
    public event EventHandler<(int Type, string Message)>? Message;

    /// <summary>
    /// Shows the user a message the server asked to have shown and answers with the action chosen: null when the message
    /// offered none, or was closed without an answer. Unset, such a message is a line like any other.
    /// </summary>
    public Func<ServerMessage, CancellationToken, Task<string?>>? ShowMessage { get; set; }

    private void WireMessages()
    {
        _rpc.OnNotification("window/logMessage", p => OnMessage(p));
        _rpc.OnNotification("window/showMessage", p =>
        {
            var message = OnMessage(p);
            // Never on the reader's own time, and never its failure: an exception here would end the connection.
            if (ShowMessage is { } show) _ = Task.Run(() => show(message with { Actions = [] }, CancellationToken.None)).ContinueWith(t => _log.Append($"[wicked] a message could not be shown: {t.Exception?.GetBaseException().Message}"), TaskContinuationOptions.OnlyOnFaulted);
        });
        _rpc.OnRequest("window/showMessageRequest", async (p, ct) =>
        {
            var message = OnMessage(p);
            if (ShowMessage is not { } show) return default;
            var chosen = await show(message, ct).ConfigureAwait(false);
            if (chosen is null || !p.TryGetProperty("actions", out var actions) || actions.ValueKind != JsonValueKind.Array) return default;
            // The server's own item goes back, with whatever else the server put in it.
            foreach (var action in actions.EnumerateArray())
            {
                if (TitleOf(action) == chosen) return action.Clone();
            }

            return default;
        });
    }

    private static string? TitleOf(JsonElement action) =>
        action.ValueKind == JsonValueKind.Object && action.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String ? title.GetString() : null;

    private ServerMessage OnMessage(JsonElement p)
    {
        var type = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("type", out var t) && t.TryGetInt32(out var n) ? n : 4;
        var text = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
        var offered = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("actions", out var actions) && actions.ValueKind == JsonValueKind.Array
            ? actions.EnumerateArray().Select(TitleOf).Where(title => !string.IsNullOrWhiteSpace(title)).Select(title => title!).Distinct(StringComparer.Ordinal).ToList()
            : [];
        _log.Append($"[{type}] {text}");
        Message?.Invoke(this, (type, text));
        return new ServerMessage(type, text, offered);
    }
}

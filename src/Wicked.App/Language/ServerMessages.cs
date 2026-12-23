using System.Security.Cryptography;
using System.Text;
using Wicked.Core;
using Wicked.Core.Lsp;

namespace Wicked.App.Language;

/// <summary>
/// What a language server tells the user, and what it asks, as notices in the footer. An error or a warning stays until
/// it is cleared or its server starts again, and a click goes to the server's own messages in the Output panel; a word
/// in passing is gone after a few seconds. A question stays until it is answered, and its answers are buttons in the
/// Notifications list, where a click on it goes. The same words from the same server are one notice however often they
/// are sent. Any thread may call in: the board takes notices from any thread.
/// </summary>
public sealed class ServerMessages
{
    /// <summary>Every notice made here has a key that starts with this, then the server's id.</summary>
    public const string Prefix = "lsp-message:";

    /// <summary>The id of a notice's button starts with this, then which of the server's answers it is.</summary>
    private const string AnswerPrefix = "answer:";

    /// <summary>A server that keeps sending new messages keeps only its newest few on the board.</summary>
    internal const int MostPerServer = 5;

    private const int LineWidth = 200;
    private const int DetailWidth = 2000;

    private readonly NoticeBoard _notices;
    private readonly Func<string, string> _channel;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Shown> _shown = new(StringComparer.Ordinal);

    /// <summary>A message on the board: whose it is, and for a question the answers offered and who waits for one.</summary>
    private sealed class Shown(string serverId, IReadOnlyList<string> actions, long order)
    {
        public string ServerId { get; } = serverId;

        public IReadOnlyList<string> Actions { get; } = actions;

        public long Order { get; set; } = order;

        /// <summary>Set once the notice is on the board: until then its absence there means nothing.</summary>
        public bool Posted { get; set; }

        public List<TaskCompletionSource<string?>> Waiting { get; } = [];
    }

    private long _order;

    /// <param name="notices">The footer's board.</param>
    /// <param name="channel">The Output channel of a server, by its id.</param>
    public ServerMessages(NoticeBoard notices, Func<string, string> channel)
    {
        _notices = notices;
        _channel = channel;
        // A question cleared from the list by hand is answered with "nothing chosen": its server is not left waiting.
        notices.Changed += OnBoardChanged;
    }

    /// <summary>The notice for a message of a server: its key, and the notice itself.</summary>
    internal static Notice NoticeFor(string serverId, string serverName, ServerMessage message, string channel)
    {
        var text = message.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        var first = text.Split('\n')[0].TrimEnd();
        var line = first.Length > LineWidth ? first[..LineWidth].TrimEnd() + "…" : first;
        // A server that names itself is not named twice.
        if (!line.StartsWith(serverName, StringComparison.OrdinalIgnoreCase)) line = line.Length == 0 ? serverName : $"{serverName}: {line}";
        // Under the line: the lines after it, or all of it when the line had to be cut.
        var more = first.Length > LineWidth ? text : text[first.Length..].Trim();
        var detail = more.Length == 0 ? null : more.Length > DetailWidth ? more[..DetailWidth].TrimEnd() + "…" : more;
        var kind = message.Type switch
        {
            1 => NoticeKind.Error,
            2 => NoticeKind.Warning,
            // A question must not pass by itself after a few seconds, as a word in passing does.
            _ => message.IsQuestion ? NoticeKind.Action : NoticeKind.Info,
        };
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{message.Type}\n{text}\n{string.Join('\n', message.Actions)}")))[..16];
        var actions = message.IsQuestion ? message.Actions.Select((title, i) => new NoticeAction(AnswerPrefix + i.ToString(System.Globalization.CultureInfo.InvariantCulture), title)).ToList() : null;
        return new Notice($"{Prefix}{serverId}:{hash}", line, kind, $"output/{channel}", Actions: actions, Detail: detail);
    }

    /// <summary>Whether a notice is a server's question: the footer cannot show its answers, so a click there opens the list that does.</summary>
    public static bool IsQuestion(Notice notice) => notice.Actions is { Count: > 0 } && notice.Key.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>
    /// Shows a server's message; for a question, the task ends with the answer chosen, or with null once the notice is
    /// cleared, its server starts again, or it is pushed out by newer ones.
    /// </summary>
    public Task<string?> ShowAsync(string serverId, ServerMessage message, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(message.Text) && !message.IsQuestion) return Task.FromResult<string?>(null);
        var notice = NoticeFor(serverId, LanguageServerCatalog.ById(serverId)?.Name ?? serverId, message, _channel(serverId));
        var answer = message.IsQuestion ? new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        Shown shown;
        List<string> pushedOut = [];
        lock (_gate)
        {
            if (!_shown.TryGetValue(notice.Key, out shown!)) _shown[notice.Key] = shown = new Shown(serverId, message.Actions, 0);
            shown.Order = ++_order;
            if (answer is not null) shown.Waiting.Add(answer);
            var mine = _shown.Where(s => s.Value.ServerId == serverId).OrderByDescending(s => s.Value.Order).Skip(MostPerServer).Select(s => s.Key).ToList();
            pushedOut.AddRange(mine);
        }

        foreach (var key in pushedOut) Drop(key);
        _notices.Post(notice);
        lock (_gate) shown.Posted = true;
        if (answer is null) return Task.FromResult<string?>(null);
        // The server took its question back, or is gone.
        if (ct.CanBeCanceled) ct.Register(() => Withdraw(notice.Key, answer));
        return answer.Task;
    }

    /// <summary>A button of a question's notice was pressed.</summary>
    public void Answer(string key, string actionId)
    {
        string? chosen = null;
        lock (_gate)
        {
            if (_shown.TryGetValue(key, out var shown) && actionId.StartsWith(AnswerPrefix, StringComparison.Ordinal)
                && int.TryParse(actionId.AsSpan(AnswerPrefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var which) && which < shown.Actions.Count)
                chosen = shown.Actions[which];
        }

        Drop(key, chosen);
    }

    /// <summary>What a server said no longer holds: it stopped, or it is starting again and will say it again if it is still so.</summary>
    public void Forget(string serverId)
    {
        List<string> keys;
        lock (_gate) keys = [.. _shown.Where(s => s.Value.ServerId == serverId).Select(s => s.Key)];
        foreach (var key in keys) Drop(key);
    }

    /// <summary>Takes a message off the board; whoever waits for its answer gets <paramref name="chosen"/>.</summary>
    private void Drop(string key, string? chosen = null)
    {
        Shown? shown;
        lock (_gate) _shown.Remove(key, out shown);
        foreach (var waiting in shown?.Waiting ?? []) waiting.TrySetResult(chosen);
        // Also when nothing is known of it any more: a notice nobody stands behind must not stay with buttons that do nothing.
        _notices.Clear(key);
    }

    /// <summary>One asker gave up; the notice goes when nobody waits for its answer any more.</summary>
    private void Withdraw(string key, TaskCompletionSource<string?> answer)
    {
        answer.TrySetCanceled();
        bool last;
        lock (_gate)
        {
            if (!_shown.TryGetValue(key, out var shown) || !shown.Waiting.Remove(answer)) return;
            last = shown.Waiting.Count == 0;
        }

        if (last) Drop(key);
    }

    private void OnBoardChanged()
    {
        List<string> gone;
        lock (_gate)
        {
            if (_shown.Count == 0) return;
            var there = _notices.All.Select(n => n.Key).ToHashSet(StringComparer.Ordinal);
            gone = [.. _shown.Where(s => s.Value.Posted && !there.Contains(s.Key)).Select(s => s.Key)];
        }

        foreach (var key in gone) Drop(key);
    }
}

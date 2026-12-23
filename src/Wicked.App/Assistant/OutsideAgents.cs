using System.Text.Json;
using Avalonia.Threading;
using Wicked.App.ViewModels;
using Wicked.Core.Acp;
using Wicked.Core.Files;
using Wicked.Editor.Model;

namespace Wicked.App.Assistant;

/// <summary>
/// The coding agents already on this PC, run in the chat over the Agent Client Protocol. They keep their own sign-in and
/// model. They read through the editors, and what they change is found by comparing the folder before and after a turn, so
/// it can be taken back whichever way they wrote it.
/// </summary>
public sealed class OutsideAgents(ShellViewModel shell) : IAsyncDisposable
{
    /// <summary>Tests look for agents here in place of the PATH.</summary>
    internal static string? SearchPath { get; set; }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, Dictionary<string, string>> _chosen = new(StringComparer.Ordinal);
    private AcpClient? _client;
    private TurnHost? _host;
    private string? _folder;
    private string? _session;
    private Guid _conversation;
    private int _heard;
    private FolderSnapshot? _snapshot;

    /// <summary>What the agent in use lets its user choose (its model, its mode). Raised on any thread.</summary>
    public event Action<IReadOnlyList<AcpOption>>? OptionsChanged;

    public string? Folder => shell.Workbench.Root;

    public Task<IReadOnlyList<AcpAgent>> FindAsync()
    {
        // Such an agent runs its own commands, and it would run them on this PC, in the copy.
        if (Wicked.Core.Remote.RemoteFolders.For(Folder) is not null) return Task.FromResult<IReadOnlyList<AcpAgent>>([]);
        JsonElement? own = shell.Settings.Other?.TryGetValue(AgentFinder.Setting, out var value) == true ? value : null;
        return Task.Run(() => AgentFinder.Find(SearchPath ?? PathWithUsual(), own));
    }

    /// <summary>The PATH, and where agents' installers put them: a window started from the desktop often has a shorter PATH than a terminal.</summary>
    private static string PathWithUsual()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.Join(Path.PathSeparator, [Environment.GetEnvironmentVariable("PATH") ?? "", Path.Combine(home, ".local", "bin"), Path.Combine(home, ".opencode", "bin"), Path.Combine(home, ".npm-global", "bin"), Path.Combine(home, ".bun", "bin")]);
    }

    /// <summary>Files with edits an agent reading the disk would miss.</summary>
    public IReadOnlyList<string> UnsavedFiles() => [.. shell.Workbench.AllTabs.Where(t => t.IsDirty && t.Path is not null).Select(t => t.Title).Distinct()];

    /// <summary>Starts the agent ahead of the first question, so its choices can be shown.</summary>
    public async Task PrepareAsync(AcpAgent agent, Guid conversation, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ReadyAsync(agent, conversation, heard: 0, null, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ChooseAsync(string option, string value)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_client is not { } client || _session is not { } session) return;
            var options = await client.SetOptionAsync(session, option, value).ConfigureAwait(false);
            if (!_chosen.TryGetValue(client.Agent.Id, out var chosen)) _chosen[client.Agent.Id] = chosen = new(StringComparer.Ordinal);
            chosen[option] = value;
            OptionsChanged?.Invoke(options);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// One turn. <paramref name="heard"/> is how many messages came before this question: when the agent's session has not
    /// heard those (a reopened chat, an answer asked for again), a new one starts with <paramref name="earlier"/> in front.
    /// </summary>
    public async Task<string> AskAsync(AcpAgent agent, Guid conversation, int heard, string earlier, string question, IAgentSteps steps, Action<string> said, Action<string> thought, Action<long, long> context, CancellationToken ct)
    {
        if (Wicked.Core.Remote.RemoteFolders.For(Folder) is { } remote) throw new AcpException($"{agent.Name} runs on this PC and cannot work in a folder on {remote.Place.Target}. Pick a local model instead.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var turn = new Turn(steps, said, thought, context);
            var fresh = await ReadyAsync(agent, conversation, heard, turn, ct).ConfigureAwait(false);
            var folder = _folder!;
            var before = _snapshot = await Task.Run(() => FolderSnapshot.Take(folder, _snapshot, ct), ct).ConfigureAwait(false);
            var mine = new HashSet<string>(StringComparer.Ordinal);
            void Saved(Workbench.EditorTab tab)
            {
                if (tab.Path is { } path && !turn.Wrote.ContainsKey(path)) lock (mine) mine.Add(path);
            }

            await Dispatcher.UIThread.InvokeAsync(() => shell.Workbench.Saved += Saved);
            _host!.Turn = turn;
            try
            {
                var reason = await _client!.PromptAsync(_session!, fresh && earlier.Length > 0 ? earlier + question : question, ct).ConfigureAwait(false);
                _heard = heard + 2;
                return reason;
            }
            finally
            {
                _host.Turn = null;
                await Dispatcher.UIThread.InvokeAsync(() => shell.Workbench.Saved -= Saved);
                _snapshot = await Task.Run(() => FolderSnapshot.Take(folder, before, CancellationToken.None), CancellationToken.None).ConfigureAwait(false);
                foreach (var change in before.To(_snapshot))
                {
                    var full = Path.Combine(folder, change.Path.Replace('/', Path.DirectorySeparatorChar));
                    // What the user saved meanwhile is the user's.
                    lock (mine)
                    {
                        if (mine.Contains(full)) continue;
                    }

                    await steps.ChangedAsync(new AgentFileChange(full, change.Path, change.Before, change.After ?? "", OnDisk: true, Deleted: change.After is null)).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The agent running in the open folder with a session for this conversation; true when that session is new.</summary>
    private async Task<bool> ReadyAsync(AcpAgent agent, Guid conversation, int heard, Turn? turn, CancellationToken ct)
    {
        var folder = Folder ?? throw new AcpException($"Open a folder first: {agent.Name} works in one.");
        if (_client is not { IsRunning: true } || _client.Agent.Id != agent.Id || _folder != folder)
        {
            await StopLockedAsync().ConfigureAwait(false);
            var host = new TurnHost(shell, folder, agent.Name);
            var started = await AcpClient.StartAsync(agent, folder, host, line => shell.Output.Write(agent.Name, line), ct).ConfigureAwait(false);
            started.OptionsChanged += o => OptionsChanged?.Invoke(o);
            (_client, _host, _folder, _session) = (started, host, folder, null);
        }

        if (_session is not null && _conversation == conversation && _heard == heard) return false;
        var client = _client!;
        (string Id, IReadOnlyList<AcpOption> Options) session;
        try
        {
            session = await client.NewSessionAsync(folder, ct).ConfigureAwait(false);
        }
        catch (AcpException ex) when (ex.NeedsSignIn)
        {
            // Without a turn there is nowhere to ask: the first question does.
            if (turn is null) return true;
            await SignInAsync(client, turn, ct).ConfigureAwait(false);
            session = await client.NewSessionAsync(folder, ct).ConfigureAwait(false);
        }

        var options = session.Options;
        foreach (var (option, value) in _chosen.GetValueOrDefault(agent.Id) ?? [])
        {
            if (options.FirstOrDefault(o => o.Id == option) is { } offered && offered.Current != value && offered.Choices.Any(c => c.Value == value)) options = await client.SetOptionAsync(session.Id, option, value, ct).ConfigureAwait(false);
        }

        (_session, _conversation, _heard) = (session.Id, conversation, heard);
        OptionsChanged?.Invoke(options);
        return true;
    }

    private static async Task SignInAsync(AcpClient client, Turn turn, CancellationToken ct)
    {
        var name = client.Agent.Name;
        if (client.SignIns.Count == 0) throw new AcpException($"{name} needs you to sign in. Start {name} in a terminal, sign in there, and ask again.");
        var way = client.SignIns[0];
        var step = await turn.Steps.AddAsync("Icon.Globe", $"{name} needs you to sign in").ConfigureAwait(false);
        await turn.Steps.UpdateAsync(() => step.Detail = way.Description).ConfigureAwait(false);
        if (await Dispatcher.UIThread.InvokeAsync(() => step.AskAsync($"{way.Name}?", ct)) == Consent.Deny) throw new AcpException($"{name} cannot work until you sign in.");
        await client.SignInAsync(way.Id, ct).ConfigureAwait(false);
        await turn.Steps.UpdateAsync(() => step.State = StepState.Done).ConfigureAwait(false);
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopLockedAsync()
    {
        if (_client is not { } client) return;
        (_client, _host, _session, _snapshot) = (null, null, null, null);
        OptionsChanged?.Invoke([]);
        await client.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>The window closes: a turn under way is not waited for.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_client is { } client) await client.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>The turn under way: where it is shown, and what was allowed in it.</summary>
    private sealed class Turn(IAgentSteps steps, Action<string> said, Action<string> thought, Action<long, long> context)
    {
        public IAgentSteps Steps => steps;

        public Action<string> Said => said;

        public Action<string> Thought => thought;

        public Action<long, long> Context => context;

        public System.Collections.Concurrent.ConcurrentDictionary<string, AgentStep> Calls { get; } = new(StringComparer.Ordinal);

        /// <summary>What each call is about so far (its kind, its file, its command): an update names only what is new.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<string, (string Kind, string Path, string Command)> About { get; } = new(StringComparer.Ordinal);

        /// <summary>The files a permission was given for: it covers the write that follows.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<string, bool> Allowed { get; } = new(StringComparer.Ordinal);

        public System.Collections.Concurrent.ConcurrentDictionary<string, bool> Wrote { get; } = new(StringComparer.Ordinal);

        public AgentStep? Plan { get; set; }
    }

    private sealed class TurnHost(ShellViewModel shell, string folder, string name) : IAcpHost
    {
        private bool _writesAllowed;

        public Turn? Turn { get; set; }

        public async Task UpdateAsync(JsonElement update)
        {
            if (Turn is not { } turn) return;
            switch (AcpClient.Text(update, "sessionUpdate"))
            {
                case "agent_message_chunk":
                    turn.Said(ContentText(update));
                    break;
                case "agent_thought_chunk":
                    turn.Thought(ContentText(update));
                    break;
                case "tool_call" or "tool_call_update":
                    await StepAsync(turn, update);
                    break;
                case "usage_update" when AcpClient.Number(update, "used") is { } used && AcpClient.Number(update, "size") is { } size:
                    turn.Context(used, size);
                    break;
                case "plan":
                    var entries = AcpClient.Items(update, "entries").ToList();
                    turn.Plan ??= await turn.Steps.AddAsync("Icon.ListChecks", "Plan");
                    await turn.Steps.UpdateAsync(() =>
                    {
                        var done = entries.Count(e => AcpClient.Text(e, "status") == "completed");
                        turn.Plan.Text = $"Plan: {done} of {entries.Count} done";
                        turn.Plan.Detail = string.Join('\n', entries.Select(e => (AcpClient.Text(e, "status") switch { "completed" => "✓ ", "in_progress" => "→ ", _ => "· " }) + AcpClient.Text(e, "content")));
                        turn.Plan.State = StepState.Done;
                    });
                    break;
            }
        }

        private static string ContentText(JsonElement update) => update.TryGetProperty("content", out var content) ? AcpClient.Text(content, "text") : "";

        private async Task<AgentStep> StepAsync(Turn turn, JsonElement call)
        {
            var id = AcpClient.Text(call, "toolCallId");
            var known = turn.About.GetValueOrDefault(id, ("", "", ""));
            string Or(string text, string before) => text.Length > 0 ? text : before;
            var about = (Kind: Or(AcpClient.Text(call, "kind"), known.Item1), Path: Or(PathsOf(call).FirstOrDefault() ?? "", known.Item2), Command: Or(CommandOf(call), known.Item3));
            turn.About[id] = about;
            var title = TitleOf(AcpClient.Text(call, "title"), about.Kind, about.Path, about.Command);
            if (!turn.Calls.TryGetValue(id, out var step))
            {
                step = await turn.Steps.AddAsync(IconOf(about.Kind), title.Length > 0 ? Line(title) : "Working");
                turn.Calls[id] = step;
            }

            var detail = DetailOf(call);
            var status = AcpClient.Text(call, "status");
            await turn.Steps.UpdateAsync(() =>
            {
                if (title.Length > 0) step.Text = Line(title);
                if (detail.Length > 0) step.Detail = detail;
                // A question the user has not answered, or said no to, stays as it is.
                if (step.State is StepState.Asking or StepState.Denied) return;
                step.State = status switch { "completed" => StepState.Done, "failed" => StepState.Failed, _ => step.State };
            });
            return step;
        }

        private static string CommandOf(JsonElement call) => call.TryGetProperty("rawInput", out var raw) ? AcpClient.Text(raw, "command") : "";

        /// <summary>
        /// A title fit to read: some agents send only the tool's name, a whole path, or the command itself. An agent's own
        /// words are kept.
        /// </summary>
        private string TitleOf(string title, string kind, string path, string command)
        {
            if (command.Length > 0 && (title == command || !title.Contains(' ', StringComparison.Ordinal))) return $"Run {command}";
            var file = path.Length > 0 ? Path.GetRelativePath(folder, path) : "";
            var verb = kind switch { "read" => "Read", "edit" => "Edit", "delete" => "Delete", "move" => "Move", _ => "" };
            return verb.Length > 0 && file.Length > 0 && (title == kind || title.EndsWith(Path.GetFileName(path), StringComparison.Ordinal) && !title.StartsWith(verb, StringComparison.OrdinalIgnoreCase)) ? $"{verb} {file}" : title;
        }

        private static string Line(string title)
        {
            var line = title.Split('\n')[0].Trim();
            return line.Length > 160 ? line[..160] + "…" : line;
        }

        private static string IconOf(string kind) => kind switch
        {
            "read" => "Icon.FileText",
            "edit" or "delete" or "move" => "Icon.Pencil",
            "search" => "Icon.Search",
            "execute" => "Icon.Terminal",
            "fetch" => "Icon.Globe",
            _ => "Icon.Wrench",
        };

        /// <summary>The lines an edit takes out and puts in, or the end of what a tool printed.</summary>
        private string DetailOf(JsonElement call)
        {
            var parts = new List<string>();
            foreach (var item in AcpClient.Items(call, "content"))
            {
                if (AcpClient.Text(item, "type") == "diff")
                {
                    parts.Add(Path.GetRelativePath(folder, AcpClient.Text(item, "path")) + "\n" + Diff(AcpClient.Text(item, "oldText"), AcpClient.Text(item, "newText")));
                }
                else if (item.TryGetProperty("content", out var content) && AcpClient.Text(content, "text") is { Length: > 0 } text)
                {
                    parts.Add(text.Length > 2000 ? "…" + text[^2000..] : text);
                }
            }

            // Some put the diff of an edit they ask about in the call's input instead.
            if (parts.Count == 0 && call.TryGetProperty("rawInput", out var raw) && AcpClient.Text(raw, "diff") is { Length: > 0 } diff)
            {
                parts.Add(string.Join('\n', diff.Split('\n').SkipWhile(l => !l.StartsWith("@@", StringComparison.Ordinal)).Where(l => l.Length > 0 && l[0] is '-' or '+').Take(40)
                    .Select(l => l[..1] + " " + l[1..].TrimEnd('\r'))));
            }

            return string.Join("\n\n", parts);
        }

        private static string Diff(string before, string after)
        {
            var a = before.Length == 0 ? [] : before.TrimEnd('\n').Split('\n');
            var b = after.Length == 0 ? [] : after.TrimEnd('\n').Split('\n');
            var start = 0;
            while (start < a.Length && start < b.Length && a[start] == b[start]) start++;
            var end = 0;
            while (end < a.Length - start && end < b.Length - start && a[^(end + 1)] == b[^(end + 1)]) end++;
            return string.Join('\n', a[start..^end].Take(20).Select(l => "- " + l).Concat(b[start..^end].Take(20).Select(l => "+ " + l)));
        }

        private static IEnumerable<string> PathsOf(JsonElement call) =>
            AcpClient.Items(call, "locations").Concat(AcpClient.Items(call, "content").Where(c => AcpClient.Text(c, "type") == "diff")).Select(l => AcpClient.Text(l, "path")).Where(p => p.Length > 0);

        public async Task<string?> AskAsync(JsonElement toolCall, IReadOnlyList<AcpPermission> options, CancellationToken ct)
        {
            if (Turn is not { } turn) return null;
            string? Pick(params string[] kinds) => kinds.Select(k => options.FirstOrDefault(o => o.Kind == k)?.Id).FirstOrDefault(id => id is not null);
            var step = await StepAsync(turn, toolCall);
            var command = CommandOf(toolCall);
            if (command.Length > 0)
            {
                // What the user's settings never allow is not even asked about.
                var (verdict, rule) = CommandRules.Decide(command, [], CommandRules.FromSettings(shell.Settings, "wicked.agent.deniedCommands"));
                if (verdict == CommandVerdict.Deny)
                {
                    await turn.Steps.UpdateAsync(() =>
                    {
                        step.Detail = $"Your settings never let an agent run commands that begin with \"{rule}\" (wicked.agent.deniedCommands).";
                        step.State = StepState.Denied;
                    });
                    return Pick("reject_once", "reject_always");
                }
            }

            var answer = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (command.Length > 0) step.Detail = command;
                return step.AskAsync($"Let {name} do this?", ct);
            });
            if (ct.IsCancellationRequested) return null;
            if (answer == Consent.Deny) return Pick("reject_once", "reject_always");
            foreach (var path in PathsOf(toolCall)) turn.Allowed[Path.GetFullPath(path)] = true;
            return answer == Consent.AlwaysAllow ? Pick("allow_always", "allow_once") : Pick("allow_once", "allow_always");
        }

        public async Task<string> ReadTextAsync(string path, CancellationToken ct)
        {
            var full = Inside(path);
            var open = await Dispatcher.UIThread.InvokeAsync(() => shell.Workbench.AllTabs.FirstOrDefault(t => t.Path == full)?.Document.Text);
            if (open is not null) return open.ToString();
            var loaded = await TextFile.ReadAsync(full, false, ct);
            return loaded.Kind == FileKind.Text ? loaded.Text : throw new IOException($"{path} is not a text file.");
        }

        /// <summary>Written through the editor when the file is open, and saved: the agent goes on to build what is on the disk.</summary>
        public async Task WriteTextAsync(string path, string content, CancellationToken ct)
        {
            if (Turn is not { } turn) throw new IOException("No turn is under way.");
            var full = Inside(path);
            var exists = File.Exists(full);
            var relative = Path.GetRelativePath(folder, full);
            if (!_writesAllowed && !turn.Allowed.ContainsKey(full))
            {
                var before = exists ? await ReadTextAsync(full, ct) : "";
                var step = await turn.Steps.AddAsync(exists ? "Icon.Pencil" : "Icon.FilePlus", exists ? $"Edit {relative}" : $"Create {relative}");
                await turn.Steps.UpdateAsync(() => step.Detail = Diff(before, content));
                var answer = await Dispatcher.UIThread.InvokeAsync(() => step.AskAsync($"Let {name} {(exists ? "change" : "create")} {relative}?", ct));
                if (answer == Consent.Deny) throw new IOException("The user did not allow this.");
                if (answer == Consent.AlwaysAllow) _writesAllowed = true;
                await turn.Steps.UpdateAsync(() => step.State = StepState.Done);
            }

            turn.Wrote[full] = true;
            var saved = await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (shell.Workbench.AllTabs.FirstOrDefault(t => t.Path == full) is not { } tab) return false;
                var doc = tab.Document;
                doc.Apply([new TextChange(0, doc.Text.Length, content.Replace("\r\n", "\n", StringComparison.Ordinal))], [Selection.Caret(0)]);
                return await shell.Workbench.SaveAsync(tab, auto: true);
            });
            if (saved) return;
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var encoding = exists ? (await TextFile.ReadAsync(full, true, ct)).Encoding : FileEncoding.Utf8;
            await TextFile.WriteAsync(full, content, encoding, ct);
        }

        private string Inside(string path)
        {
            var full = Path.GetFullPath(path, folder);
            return full.StartsWith(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : throw new IOException($"{path} is outside the project folder.");
        }
    }
}

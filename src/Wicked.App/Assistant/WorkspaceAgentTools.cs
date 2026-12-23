using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using Wicked.App.ViewModels;
using Wicked.Core.Chat;
using Wicked.Core.Search;
using Wicked.Editor.Model;

namespace Wicked.App.Assistant;

/// <summary>
/// The agent's tools in the open folder (D18): read, list, search and problems freely; edit, create and run only with the
/// user's consent (Always remembers it for the session: edits as a kind, commands one by one). Paths are relative to the
/// folder and may not leave it. Edits go through the editors, so each is one undo step the user can take back; every tool
/// runs on a worker and touches the editors on the UI thread.
/// </summary>
public sealed partial class WorkspaceAgentTools(ShellViewModel shell) : IAgentTools
{
    private const int ReadLineCap = 400;
    private const int OutputCap = 8000;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(2);

    private readonly HashSet<string> _allowedCommands = new(StringComparer.Ordinal);
    private bool _editsAllowed;

    private static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public IReadOnlyList<ChatTool> Definitions => [.. BuiltIn, .. _skills.Count > 0 ? [ReadSkill] : Array.Empty<ChatTool>(), .. shell.ProjectIndex.CanSearch ? [SearchCode] : Array.Empty<ChatTool>(), .. WebDefinitions, .. McpDefinitions];

    /// <summary>The skills found when the turn began (the config folder's and the project's); the tool for them is offered while there are any.</summary>
    private IReadOnlyList<Skill> _skills = [];

    private static readonly ChatTool ReadSkill = new("read_skill", "Read a skill: the instructions for one kind of work, by the name the workspace description lists. Read it before doing work of that kind.",
        Schema("""{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}"""));

    private static readonly IReadOnlyList<ChatTool> BuiltIn =
    [
        new("read_file", "Read a file of the project (relative path). Lines come numbered; ask for a range for long files.",
            Schema("""{"type":"object","properties":{"path":{"type":"string"},"start_line":{"type":"integer","description":"1-based, optional"},"end_line":{"type":"integer","description":"1-based, inclusive, optional"}},"required":["path"]}""")),
        new("list_files", "List the project's files (ignored folders left out), under a folder or matching a glob such as **/*.cs.",
            Schema("""{"type":"object","properties":{"path":{"type":"string","description":"a folder, optional"},"glob":{"type":"string","description":"optional"}}}""")),
        new("search_text", "Search the project's files for text or a regular expression; answers path:line: the line, once for each line that matches (… marks where a very long line was cut).",
            Schema("""{"type":"object","properties":{"query":{"type":"string"},"regex":{"type":"boolean"},"include":{"type":"string","description":"globs, optional"}},"required":["query"]}""")),
        new("get_problems", "The compiler and linter problems the language servers report, for one file or all.",
            Schema("""{"type":"object","properties":{"path":{"type":"string","description":"optional"}}}""")),
        new("edit_file", "Replace text in a file: old_text must appear exactly once (include enough lines to make it unique); new_text takes its place.",
            Schema("""{"type":"object","properties":{"path":{"type":"string"},"old_text":{"type":"string"},"new_text":{"type":"string"}},"required":["path","old_text","new_text"]}""")),
        new("create_file", "Create a new file with the given content. To rewrite a file that exists from top to bottom, set overwrite to true.",
            Schema("""{"type":"object","properties":{"path":{"type":"string"},"content":{"type":"string"},"overwrite":{"type":"boolean","description":"replace the whole of an existing file, optional"}},"required":["path","content"]}""")),
        new("run_command", "Run a shell command and get its output and exit code (no input; two minutes at most). Every command starts in the project folder: a cd does not carry over to the next one.",
            Schema("""{"type":"object","properties":{"command":{"type":"string"}},"required":["command"]}""")),
    ];

    private string Root => shell.Workbench.Root ?? throw new AgentToolException("No folder is open.");

    /// <summary>A relative path inside the folder, as a full path; refused when it would leave the folder.</summary>
    private string Resolve(string relative)
    {
        var root = Path.GetFullPath(Root);
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (full != root && !full.StartsWith(prefix, StringComparison.Ordinal)) throw new AgentToolException($"{relative} is outside the project folder.{MeantFor(relative)}");
        return full;
    }

    private string Relative(string full) => Path.GetRelativePath(Root, full).Replace(Path.DirectorySeparatorChar, '/');

    public async Task<string> DescribeAsync(CancellationToken ct)
    {
        if (shell.Workbench.Root is not { } root) return "No project folder is open; the tools that read files will refuse.";
        await StartMcpAsync(ct);
        var config = shell.Paths.Config;
        _skills = await Task.Run(() => PromptLibrary.LoadSkills(config, root), ct);
        var open = await Dispatcher.UIThread.InvokeAsync(() => shell.Workbench.AllTabs.Where(t => t.Path is not null).Select(t => t.Path!).Distinct().ToList());
        var active = await Dispatcher.UIThread.InvokeAsync(() => shell.Workbench.ActiveTab?.Path);
        var sb = new StringBuilder();
        sb.Append("The project folder is ").Append(Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar))).Append(" (paths are relative to it).\n");
        if (!shell.IsRemote)
        {
            // A model goes by the versions it was trained on: a new project for a .NET that is not here does not run.
            sb.Append("Commands run on ").Append(OperatingSystem.IsWindows() ? "Windows (cmd)" : OperatingSystem.IsMacOS() ? "macOS (sh)" : "Linux (sh)").Append(".\n");
            if (await Task.Run(() => Wicked.Core.Run.InstalledSdks.Dotnet(Environment.GetEnvironmentVariable("PATH")), ct) is { } sdk)
                sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"The .NET SDK here is {sdk}: a new project targets net{sdk.Major}.{sdk.Minor}.\n");
        }

        if (!shell.IsRemote && await Task.Run(() => Wicked.Core.Run.FileRunner.ProjectOf(root), ct) is { } project)
        {
            // Said outright: a program in a folder below makes a plain "dotnet run" fail, and a small model repeats it.
            var where = Relative(project).Contains(' ', StringComparison.Ordinal) ? $"\"{Relative(project)}\"" : Relative(project);
            sb.Append(Path.GetFileName(project) == "Cargo.toml" ? "The program runs with: cargo run\n" : $"The program runs with: dotnet run --project {where}\nIt builds with: dotnet build {where}\n");
        }

        if (shell.Workbench.Index is { } index) sb.Append(await Task.Run(() => FileList(index.Files), ct));
        if (active is not null) sb.Append("The file in front of the user: ").Append(Relative(active)).Append(" (the request may be about another file: search for the words it uses)\n");
        if (open.Count > 0) sb.Append("Open files: ").Append(string.Join(", ", open.Select(Relative))).Append('\n');
        foreach (var name in new[] { "AGENTS.md", ".wicked/rules.md", "CLAUDE.md", ".github/copilot-instructions.md" })
        {
            var path = Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) continue;
            var text = await File.ReadAllTextAsync(path, ct);
            sb.Append("\nThe project's rules (").Append(name).Append("):\n").Append(text.Length > 6000 ? text[..6000] : text).Append('\n');
            break;
        }

        if (_skills.Count > 0)
        {
            sb.Append("\nSkills, each the instructions for one kind of work. Before doing work of a kind listed here, read its skill with read_skill:\n");
            foreach (var skill in _skills.Take(40)) sb.Append("- ").Append(skill.Name).Append(": ").Append(skill.Description).Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>
    /// The project's files for the model, so it knows what there is to look in: all of them in a small project, in a larger one
    /// the folders at the top with how many files each holds.
    /// </summary>
    internal static string FileList(IReadOnlyList<string> files)
    {
        const int most = 80;
        if (files.Count == 0) return "The project has no files yet.\n";
        if (files.Count <= most) return "The project's files: " + string.Join(", ", files.Order(StringComparer.Ordinal)) + "\n";
        var top = files.GroupBy(f => f.IndexOfAny(['/', '\\']) is > 0 and var at ? f[..(at + 1)] : "").OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Key.Length == 0 ? string.Join(", ", g.Order(StringComparer.Ordinal).Take(20)) : $"{g.Key} ({g.Count()} file{(g.Count() == 1 ? "" : "s")})");
        return $"The project has {files.Count} files: {string.Join(", ", top.Take(most))}\n";
    }

    public async Task<string> RunAsync(ChatToolCall call, IAgentSteps steps, CancellationToken ct)
    {
        JsonElement args;
        try
        {
            args = JsonDocument.Parse(call.Arguments.Length == 0 ? "{}" : call.Arguments).RootElement.Clone();
        }
        catch (JsonException)
        {
            return $"The arguments were not valid JSON: {call.Arguments}";
        }

        string Str(string name) => args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        int? Int(string name) => args.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : null;
        bool Bool(string name) => args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        AgentStep? step = null;
        try
        {
            switch (call.Name)
            {
                case "read_file":
                    step = await steps.AddAsync("Icon.FileText", $"Read {Str("path")}");
                    return await Done(steps, step, await ReadAsync(Str("path"), Int("start_line"), Int("end_line"), ct));
                case "list_files":
                    step = await steps.AddAsync("Icon.Files", $"Listed {(Str("glob") is { Length: > 0 } g ? g : Str("path") is { Length: > 0 } p ? p : "the files")}");
                    return await Done(steps, step, await ListAsync(Str("path"), Str("glob")));
                case "search_text":
                    step = await steps.AddAsync("Icon.Search", $"Searched for {Str("query")}");
                    return await Done(steps, step, await SearchAsync(Str("query"), Bool("regex"), Str("include"), ct));
                case "search_code" when shell.ProjectIndex.CanSearch:
                    step = await steps.AddAsync("Icon.Search", $"Looked for {Str("question")}");
                    return await Done(steps, step, await SearchCodeAsync(Str("question"), ct));
                case "get_problems":
                    step = await steps.AddAsync("Icon.CircleAlert", "Looked at the problems");
                    return await Done(steps, step, await ProblemsAsync(Str("path")));
                case "read_skill":
                    step = await steps.AddAsync("Icon.FileText", $"Read the skill {Str("name")}");
                    return await Done(steps, step, await SkillAsync(Str("name"), ct));
                case "read_web_page" when shell.Settings.AgentWebAccess:
                    step = await steps.AddAsync("Icon.Globe", $"Read {Str("url")}");
                    return await ReadPageAsync(steps, step, Str("url"), Int("start") ?? 0, ct);
                case "search_web" when CanSearchWeb:
                    step = await steps.AddAsync("Icon.Globe", $"Search the web for {Str("query")}");
                    return await SearchWebAsync(steps, step, Str("query"), ct);
                case "edit_file":
                    step = await steps.AddAsync("Icon.Pencil", $"Edit {Str("path")}");
                    return await EditAsync(steps, step, Str("path"), Str("old_text"), Str("new_text"), ct);
                case "create_file":
                    step = await steps.AddAsync("Icon.FilePlus", $"Create {Str("path")}");
                    if (File.Exists(Resolve(Str("path"))) && (Bool("overwrite") || string.IsNullOrWhiteSpace(await TextOfAsync(Resolve(Str("path")), ct)))) return await EditAsync(steps, step, Str("path"), null, Str("content"), ct);
                    return await CreateAsync(steps, step, Str("path"), Str("content"), ct);
                case "run_command":
                    step = await steps.AddAsync("Icon.Terminal", $"Run {Str("command")}");
                    return await CommandAsync(steps, step, Str("command"), ct);
                default:
                    if (McpToolFor(call.Name) is { } mcp) return await CallMcpAsync(steps, mcp, args, ct);
                    return $"There is no tool called {call.Name}.";
            }
        }
        catch (AgentToolException ex)
        {
            if (step is not null) await Failed(steps, step, ex.Message);
            return ex.ForModel is { } more ? ex.Message + "\n" + more : ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ChatException or Wicked.Core.Web.WebReadException)
        {
            if (step is not null) await Failed(steps, step, ex.Message);
            return $"{call.Name} failed: {ex.Message}";
        }
    }

    private static async Task<string> Done(IAgentSteps steps, AgentStep step, string result, string? detail = null)
    {
        await steps.UpdateAsync(() =>
        {
            step.State = StepState.Done;
            if (detail is not null) step.Detail = detail;
        });
        return result;
    }

    private static Task Failed(IAgentSteps steps, AgentStep step, string why) => steps.UpdateAsync(() =>
    {
        step.State = StepState.Failed;
        step.Detail = why;
    });

    /// <summary>The text of a file: its editor's when it is open (unsaved edits included), else the disk's.</summary>
    private async Task<string?> TextOfAsync(string full, CancellationToken ct)
    {
        var open = await Dispatcher.UIThread.InvokeAsync(() => shell.Workbench.AllTabs.FirstOrDefault(t => t.Path == full)?.Document.Text);
        if (open is not null) return open.ToString();
        if (!File.Exists(full)) return null;
        var loaded = await Wicked.Core.Files.TextFile.ReadAsync(full, false, ct);
        return loaded.Kind == Wicked.Core.Files.FileKind.Text ? loaded.Text.Replace("\r\n", "\n", StringComparison.Ordinal) : throw new AgentToolException($"{Relative(full)} is not a text file.");
    }

    private async Task<string> ReadAsync(string path, int? from, int? to, CancellationToken ct)
    {
        var full = Resolve(path);
        var text = await TextOfAsync(full, ct) ?? throw new AgentToolException($"{path} does not exist.{MeantFor(path)}");
        var lines = text.Split('\n');
        var start = Math.Clamp((from ?? 1) - 1, 0, Math.Max(0, lines.Length - 1));
        var end = Math.Clamp(to ?? start + ReadLineCap, start + 1, lines.Length);
        if (end - start > ReadLineCap) end = start + ReadLineCap;
        var sb = new StringBuilder();
        for (var i = start; i < end; i++) sb.Append(i + 1).Append(": ").Append(lines[i]).Append('\n');
        if (end < lines.Length) sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"… {lines.Length - end} more lines (ask with start_line={end + 1}).\n");
        return sb.ToString();
    }

    private async Task<string> SkillAsync(string name, CancellationToken ct)
    {
        var skill = _skills.FirstOrDefault(s => string.Equals(s.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new AgentToolException($"There is no skill called {name}. The skills are: {string.Join(", ", _skills.Select(s => s.Name))}.");
        var text = await File.ReadAllTextAsync(skill.Path, ct);
        var (_, body) = PromptLibrary.FrontMatter(text);
        // A skill may point at files beside it: the model is told where they are, when they are inside the project.
        var folder = Path.GetDirectoryName(skill.Path)!;
        var inProject = Path.GetFullPath(folder).StartsWith(Path.GetFullPath(Root) + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        var where = inProject ? $"\n(The skill's own files are in {Relative(folder)}.)" : "";
        return (body.Length > 20_000 ? body[..20_000] + "\n… (cut)" : body.Trim()) + where;
    }

    private Task<string> ListAsync(string path, string glob) => Task.Run(() =>
    {
        if (shell.Workbench.Index is not { } index) throw new AgentToolException("The project's files have not been listed yet.");
        var under = path.Trim('/', '.');
        var globs = GlobSet.Parse(glob);
        var files = index.Files.Where(f => (under.Length == 0 || f.StartsWith(under + "/", StringComparison.Ordinal)) && (globs.IsEmpty || globs.Matches(f))).ToList();
        var shown = files.Take(400).ToList();
        return string.Join('\n', shown) + (files.Count > shown.Count ? $"\n… and {files.Count - shown.Count} more" : "") + (files.Count == 0 ? "No files match." : "");
    });

    private async Task<string> SearchAsync(string query, bool regex, string include, CancellationToken ct)
    {
        if (shell.Workbench.Index is not { } index) throw new AgentToolException("The project's files have not been listed yet.");
        var root = Root;
        var open = await Dispatcher.UIThread.InvokeAsync(() => shell.Workbench.AllTabs.Where(t => t.Path is not null).DistinctBy(t => t.Path).ToDictionary(t => t.Path!, t =>
        {
            var text = t.Document.Text;
            return (Func<string>)text.ToString;
        }));
        var files = new List<SearchedFile>();
        var seen = 0;
        var summary = await ProjectSearch.RunAsync(root, index.Files, new ProjectQuery(query, Regex: regex, Include: include), open, (f, text) =>
        {
            // A file that turns out to be the only one with matches is listed further down than one among many.
            var file = SearchedFile.Of(Relative(f.Path), text, f.Matches, Interlocked.Increment(ref seen) == 1 ? SearchLinesInAll : SearchLinesPerFile);
            lock (files) files.Add(file);
        }, ct);
        if (summary.Error is { } error) throw new AgentToolException(error);
        return SearchReport(files, summary.Capped);
    }

    private const int SearchLinesPerFile = 20;
    private const int SearchLinesInAll = 80;
    private const int SearchLineWidth = 300;

    /// <summary>A file's part of a search: the first lines of it that hold a match (numbered from 1, as they are shown), and how many of its lines do.</summary>
    internal sealed record SearchedFile(string Path, IReadOnlyList<(int Number, string Text)> Lines, int Total)
    {
        public static SearchedFile Of(string path, string text, IReadOnlyList<TextMatch> matches, int most)
        {
            var (lines, total) = ProjectSearch.Lines(text, matches, most);
            return new SearchedFile(path, lines.ConvertAll(l => (l.Line + 1, Shown(l.Text, l.Column))), total);
        }
    }

    /// <summary>
    /// What a search answers the model: every line once however many matches it holds, whole, the files in the order of
    /// their paths and each file's lines in the order they stand. A model copies these lines into its edits, so a piece
    /// cut out of a line, or one line listed twice, sends the edit wrong. Whatever is left out is said, with where it is.
    /// </summary>
    internal static string SearchReport(IEnumerable<SearchedFile> found, bool stoppedEarly = false)
    {
        var files = found.OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
        if (files.Count == 0) return "No matches.";
        static string More(int n) => n == 1 ? "1 more line matches" : $"{n} more lines match";
        var perFile = files.Count == 1 ? SearchLinesInAll : SearchLinesPerFile;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        var (listed, shown) = (0, 0);
        for (; listed < files.Count && shown < SearchLinesInAll; listed++)
        {
            var file = files[listed];
            var lines = file.Lines.Take(perFile).ToList();
            foreach (var (number, text) in lines) sb.Append(inv, $"{file.Path}:{number}: {text}\n");
            shown += lines.Count;
            if (file.Total > lines.Count) sb.Append(inv, $"{file.Path}: … {More(file.Total - lines.Count)} in this file (read the file for the rest).\n");
        }

        if (listed < files.Count)
        {
            var left = files.Skip(listed).ToList();
            var names = string.Join(", ", left.Take(8).Select(f => f.Path)) + (left.Count > 8 ? $" and {left.Count - 8} more" : "");
            sb.Append(inv, $"… {More(left.Sum(f => f.Total))} in {left.Count} more file{(left.Count == 1 ? "" : "s")} ({names}). Search again with include set to a folder or a file for the rest.\n");
        }

        if (stoppedEarly) sb.Append("The search stopped early: there are too many matches. Search for something longer.\n");
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>A line as a search shows it: all of it, or of a very long one the part around its first match, with … where it was cut.</summary>
    internal static string Shown(string line, int column)
    {
        line = line.TrimEnd();
        if (line.Length <= SearchLineWidth) return line;
        var from = Math.Clamp(column - SearchLineWidth / 3, 0, line.Length - SearchLineWidth);
        var to = from + SearchLineWidth;
        // Never half of a character that takes two.
        if (from > 0 && char.IsLowSurrogate(line[from])) from++;
        if (to < line.Length && char.IsLowSurrogate(line[to])) to--;
        return (from > 0 ? "…" : "") + line[from..to] + (to < line.Length ? "…" : "");
    }

    private Task<string> ProblemsAsync(string path) => Dispatcher.UIThread.InvokeAsync(() =>
    {
        var items = shell.Language.Problems.Files.SelectMany(f => f.Items).Where(p => path.Length == 0 || Relative(p.Path) == path.TrimStart('/')).Take(100).ToList(); // not a path (a relative path as the model writes it)
        return items.Count == 0 ? "No problems reported." : string.Join('\n', items.Select(p => $"{Relative(p.Path)}:{p.Line + 1}:{p.Column + 1}: {p.Severity.ToString().ToLowerInvariant()}: {p.Message}"));
    }).GetTask();

    private async Task<bool> ConsentAsync(IAgentSteps steps, AgentStep step, string question, bool always, Action remember, CancellationToken ct)
    {
        if (always) return true;
        var answer = await Dispatcher.UIThread.InvokeAsync(() => step.AskAsync(question, ct));
        if (answer == Consent.AlwaysAllow) remember();
        if (answer == Consent.Deny) await steps.UpdateAsync(() => step.State = StepState.Denied);
        return answer != Consent.Deny;
    }

    /// <summary>Changes a file in its editor; a null <paramref name="oldText"/> replaces all of it.</summary>
    private async Task<string> EditAsync(IAgentSteps steps, AgentStep step, string path, string? oldText, string newText, CancellationToken ct)
    {
        var full = Resolve(path);
        var text = await TextOfAsync(full, ct) ?? throw new AgentToolException($"{path} does not exist; use create_file to make it.{MeantFor(path)}");
        // An empty file has no old text to name: whatever is sent for it becomes its text.
        var blank = string.IsNullOrWhiteSpace(text);
        var whole = oldText is null || blank && string.IsNullOrWhiteSpace(oldText);
        oldText = whole ? text : oldText!.Replace("\r\n", "\n", StringComparison.Ordinal);
        newText = newText.Replace("\r\n", "\n", StringComparison.Ordinal);
        // read_file numbers its lines, and a model copies the numbers along: without them the text is there.
        if (!whole && !text.Contains(oldText, StringComparison.Ordinal) && IndentMatch.WithoutLineNumbers(oldText, newText) is { } plain) (oldText, newText) = plain;
        if (!whole && oldText.Length > 0 && !text.Contains(oldText, StringComparison.Ordinal) && IndentMatch.Find(text, oldText, newText) is { } near) (oldText, newText) = near;
        var at = text.IndexOf(oldText, StringComparison.Ordinal);
        // Meant as "add this", with no word on where: "not found" would only get the same call again.
        if (!whole && string.IsNullOrWhiteSpace(oldText)) throw new AgentToolException($"old_text was empty, so nothing says where in {path} the new text goes. To add lines, send the existing line they go after as old_text, and that same line followed by the new lines as new_text.", NowReads(text));
        // The text as it stands goes back with the refusal: a small model otherwise sends the same wrong guess again and again.
        if (!whole && at < 0) throw new AgentToolException($"old_text was not found in {path}. Copy the lines to replace exactly from the file, or use create_file with overwrite set to true to replace all of it.", NowReads(text));
        if (!whole && text.IndexOf(oldText, at + 1, StringComparison.Ordinal) >= 0) throw new AgentToolException($"old_text appears more than once in {path}. Send it again with the line above or below the one you mean, in both old_text and new_text.", Places(text, oldText));
        // A model sends the lines around a change too: only the ones that differ are counted and shown.
        var (removed, added, preview) = blank ? (0, newText.Count(c => c == '\n') + 1, Preview("", newText).Text) : Preview(oldText, newText);
        await steps.UpdateAsync(() => step.Detail = preview);
        var (before, after) = ("", "");
        if (!await ConsentAsync(steps, step, blank ? $"Fill the empty file {path}?" : whole ? $"Replace everything in {path}?" : (removed, added) switch
        {
            (0, _) => $"Add {added} line{(added == 1 ? "" : "s")} to {path}?",
            (_, 0) => $"Remove {removed} line{(removed == 1 ? "" : "s")} from {path}?",
            _ => $"Change {removed} line{(removed == 1 ? "" : "s")} in {path}?",
        }, _editsAllowed, () => _editsAllowed = true, ct)) return "The user did not allow this edit.";
        var applied = await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var tab = await shell.Workbench.OpenBesideAsync(full);
            if (tab is null) return false;
            var doc = tab.Document;
            var current = doc.Text.ToString();
            var where = current.IndexOf(oldText, StringComparison.Ordinal);
            if (where < 0 || whole && current != oldText) return false;
            if (!doc.Apply([new TextChange(where, oldText.Length, newText)], [Selection.Caret(where + newText.Length)])) return false;
            before = current;
            after = doc.Text.ToString();
            return true;
        });
        if (!applied) throw new AgentToolException($"{path} changed while the edit waited; read it again.");
        await steps.ChangedAsync(new AgentFileChange(full, Relative(full), before, after));
        _unsaved[full] = (steps, after);
        await steps.UpdateAsync(() =>
        {
            step.Text = $"Edited {path} (−{removed} +{added})";
            step.State = StepState.Done;
        });
        // The lines themselves, not only how many: a model that took out a line it meant to keep sees it here, not in a failed build.
        return $"Edited {path}. The change is in the editor and is saved when you run a command. Lines taken out (-) and put in (+):\n{preview}";
    }

    /// <summary>The files the agent edited in the editor since they were last saved, with the turn that did it and the text it left.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (IAgentSteps Turn, string After)> _unsaved = new(StringComparer.Ordinal);

    /// <summary>The project's files with the name of one that is not there: a model often has the name right and the folder wrong.</summary>
    private string MeantFor(string path) => shell.Workbench.Index is { } index ? SameName(index.Files, path) : "";

    internal static string SameName(IReadOnlyList<string> files, string path)
    {
        var name = path[(path.LastIndexOfAny(['/', '\\']) + 1)..]; // not a path of this machine: a model writes either slash
        var same = files.Where(f => f.EndsWith(name, StringComparison.OrdinalIgnoreCase) && (f.Length == name.Length || f[^(name.Length + 1)] == '/')).Take(5).ToList();
        return name.Length == 0 || same.Count == 0 ? "" : $" The project has {string.Join(", ", same)}.";
    }

    /// <summary>Each place (the first few) that holds the text, with the lines around it: what a model needs to say which one it means.</summary>
    internal static string Places(string text, string wanted)
    {
        var lines = text.Split('\n');
        var sb = new StringBuilder("It is in these places:");
        var shown = 0;
        for (var at = text.IndexOf(wanted, StringComparison.Ordinal); at >= 0 && shown < 4; at = text.IndexOf(wanted, at + wanted.Length, StringComparison.Ordinal), shown++)
        {
            var first = text.AsSpan(0, at).Count('\n');
            var last = first + wanted.TrimEnd('\n').Count(c => c == '\n');
            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"\n\nLine {first + 1}:\n");
            sb.AppendJoin('\n', lines[Math.Max(0, first - 2)..Math.Min(lines.Length, Math.Min(last, first + 6) + 3)]);
        }

        return sb.ToString();
    }

    private static string NowReads(string text) =>
        string.IsNullOrWhiteSpace(text) ? "The file is empty: leave old_text empty to fill it."
        : text.Length > RefusalCap ? $"It begins like this (use read_file for the rest):\n{text[..RefusalCap]}" : $"The whole file now reads:\n{text}";

    private const int RefusalCap = 6000;

    /// <summary>The agent's edits that are still only in the editor (UI thread).</summary>
    private List<Wicked.App.Workbench.EditorTab> EditedTabs() =>
        [.. shell.Workbench.AllTabs.Where(t => t.IsDirty && t.Path is { } p && _unsaved.ContainsKey(p)).DistinctBy(t => t.Path)];

    /// <summary>
    /// Saves the agent's edits before a command runs: a build or a test reads the files on disk, and would otherwise judge
    /// them as they were before the edit. The turn that made an edit learns that it is on disk, so "Undo all" saves too.
    /// </summary>
    private async Task SaveEditsAsync()
    {
        foreach (var tab in await Dispatcher.UIThread.InvokeAsync(EditedTabs))
        {
            var path = tab.Path!;
            var (saved, before, after) = await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                var was = tab.Document.Text.ToString();
                var ok = await shell.Workbench.SaveAsync(tab, auto: true);
                return (ok, was, tab.Document.Text.ToString());
            });
            if (!saved) throw new AgentToolException($"{Relative(path)} could not be saved, so the command was not run.");
            // Text the user typed after the agent's edit is theirs: then the turn's record stays as it was.
            if (_unsaved.TryRemove(path, out var edit) && edit.After == before) await edit.Turn.ChangedAsync(new AgentFileChange(path, Relative(path), before, after, OnDisk: true));
        }
    }

    public Task<string> UndoAsync(IReadOnlyList<AgentFileChange> changes) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        var undone = 0;
        var kept = new List<string>();
        foreach (var change in changes.Reverse())
        {
            var tab = shell.Workbench.AllTabs.FirstOrDefault(t => t.Path == change.Path);
            if (change.Deleted)
            {
                // A file the turn deleted comes back, unless there is one of that name again.
                if (File.Exists(change.Path))
                {
                    kept.Add(change.Name);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(change.Path)!);
                await Wicked.Core.Files.TextFile.WriteAsync(change.Path, change.Before!, Wicked.Core.Files.FileEncoding.Utf8, CancellationToken.None);
                undone++;
                continue;
            }

            // The editor may not have caught up yet with what was written under it.
            if (change.OnDisk && tab is { IsDirty: false }) await shell.Workbench.ReloadIfChangedAsync(tab);
            if (change.Before is null)
            {
                // A file the turn created goes, unless something was written in it since.
                if (!File.Exists(change.Path)) continue;
                var now = tab?.Document.Text.ToString() ?? (await File.ReadAllTextAsync(change.Path)).Replace("\r\n", "\n", StringComparison.Ordinal);
                if (now != change.After)
                {
                    kept.Add(change.Name);
                    continue;
                }

                if (tab is not null && shell.Workbench.Groups.FirstOrDefault(g => g.Tabs.Contains(tab)) is { } group) await shell.Workbench.CloseAsync(tab, group);
                File.Delete(change.Path);
                undone++;
                continue;
            }

            tab ??= await shell.Workbench.OpenBesideAsync(change.Path);
            if (tab is null || tab.Document.Text.ToString() is not { } current || current != change.After)
            {
                kept.Add(change.Name);
                continue;
            }

            // One edit in the editor, so the editor's own Undo brings the agent's work back.
            if (tab.Document.Apply([new TextChange(0, current.Length, change.Before)], [Selection.Caret(0)]))
            {
                undone++;
                if (change.OnDisk) await shell.Workbench.SaveAsync(tab, auto: true);
            }
            else
            {
                kept.Add(change.Name);
            }
        }

        var said = undone == 0 ? "" : undone == 1 ? "Put 1 file back as it was." : $"Put {undone} files back as they were.";
        if (kept.Count > 0) said += (said.Length > 0 ? " " : "") + $"{string.Join(", ", kept)} {(kept.Count == 1 ? "was" : "were")} changed afterwards and left alone.";
        return said;
    });

    /// <summary>How many lines an edit takes out and puts in, and those lines with the one before each change for its place.</summary>
    internal static (int Removed, int Added, string Text) Preview(string oldText, string newText)
    {
        const int cap = 24;
        string[] before = oldText.Split('\n'), after = newText.Split('\n');
        var changes = Wicked.Core.Git.DiffEngine.Diff(before, after, TimeSpan.FromMilliseconds(200)).Blocks;
        var lines = new List<string>();
        foreach (var change in changes)
        {
            if (change.OrigStart > 0) lines.Add("  " + before[change.OrigStart - 1]);
            lines.AddRange(before.Skip(change.OrigStart).Take(change.OrigCount).Select(l => "- " + l));
            lines.AddRange(after.Skip(change.ModStart).Take(change.ModCount).Select(l => "+ " + l));
        }

        var text = string.Join('\n', lines.Take(cap)) + (lines.Count > cap ? $"\n… {lines.Count - cap} more lines" : "");
        return (changes.Sum(c => c.OrigCount), changes.Sum(c => c.ModCount), text);
    }

    private async Task<string> CreateAsync(IAgentSteps steps, AgentStep step, string path, string content, CancellationToken ct)
    {
        var full = Resolve(path);
        if (File.Exists(full)) throw new AgentToolException($"{path} exists already. Use edit_file to change part of it, or create_file with overwrite set to true to replace all of it.");
        await steps.UpdateAsync(() => step.Detail = string.Join('\n', content.Split('\n').Take(12)));
        if (!await ConsentAsync(steps, step, $"Create {path}?", _editsAllowed, () => _editsAllowed = true, ct)) return "The user did not allow creating this file.";
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var written = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        await Wicked.Core.Files.TextFile.WriteAsync(full, written, Wicked.Core.Files.FileEncoding.Utf8, ct);
        await steps.ChangedAsync(new AgentFileChange(full, Relative(full), null, written));
        await Dispatcher.UIThread.InvokeAsync(() => shell.Workbench.OpenBesideAsync(full));
        await steps.UpdateAsync(() =>
        {
            step.Text = $"Created {path}";
            step.State = StepState.Done;
        });
        return $"Created {path}.";
    }

    private async Task<string> CommandAsync(IAgentSteps steps, AgentStep step, string command, CancellationToken ct)
    {
        if (command.Trim().Length == 0) throw new AgentToolException("The command was empty.");
        var (verdict, rule) = CommandRules.Decide(command, CommandRules.FromSettings(shell.Settings, "wicked.agent.allowedCommands"), CommandRules.FromSettings(shell.Settings, "wicked.agent.deniedCommands"));
        if (verdict == CommandVerdict.Deny)
        {
            await steps.UpdateAsync(() =>
            {
                step.Text = $"Not run: {command}";
                step.Detail = $"Your settings never let the agent run commands that begin with \"{rule}\" (wicked.agent.deniedCommands).";
                step.State = StepState.Denied;
            });
            return $"The user's settings never allow commands that begin with \"{rule}\". It was not run. Do not try to do the same thing another way; tell the user what you needed it for.";
        }

        var allowed = _allowedCommands.Contains(command) || verdict == CommandVerdict.Allow;
        var edited = await Dispatcher.UIThread.InvokeAsync(() => EditedTabs().ConvertAll(t => Path.GetFileName(t.Path!)));
        var saves = edited.Count == 0 ? "" : edited.Count <= 3 ? $" It saves {string.Join(", ", edited)} first." : $" It saves the {edited.Count} files the agent edited first.";
        if (!await ConsentAsync(steps, step, $"Run this command in {Path.GetFileName(Root)}?{saves}", allowed, () => _allowedCommands.Add(command), ct)) return "The user did not allow running this command.";
        await SaveEditsAsync();
        var (exit, output, timedOut) = await RunProcessAsync(command, Root, ct);
        var tail = output.Length > OutputCap ? "…" + output[^OutputCap..] : output;
        await steps.UpdateAsync(() =>
        {
            step.Text = $"Ran {command} — {(timedOut ? "stopped after 2 minutes" : $"exit {exit}")}";
            step.State = exit == 0 && !timedOut ? StepState.Done : StepState.Failed;
            step.Detail = tail.Length > 2000 ? "…" + tail[^2000..] : tail;
        });
        return $"Exit code {(timedOut ? "none (stopped after two minutes)" : exit.ToString(System.Globalization.CultureInfo.InvariantCulture))}.\n{tail}";
    }

    /// <summary>A shell command with no input, its output (both streams, in order), killed with its children on timeout or cancel.</summary>
    internal static async Task<(int Exit, string Output, bool TimedOut)> RunProcessAsync(string command, string cwd, CancellationToken ct)
    {
        var remote = Wicked.Core.Remote.RemoteFolders.For(cwd);
        await Wicked.Core.Remote.RemoteFolders.SettleAsync(cwd, ct);
        var info = OperatingSystem.IsWindows() && remote is null ? new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", command } } : new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", command } };
        info.WorkingDirectory = cwd;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.RedirectStandardInput = true;
        info.UseShellExecute = false;
        info.Environment["TERM"] = "dumb";
        info.Environment["NO_COLOR"] = "1";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        // Python keeps a compiled copy of each file and trusts it while the file's size and its time, to the second, are
        // the same. An agent that edits a file to the same length and runs it again within that second would be shown
        // the old code's result. Without the copies there is nothing stale to read, and no cache folders are left behind.
        info.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        remote?.Redirect(info, stoppable: true);
        using var process = Process.Start(info) ?? throw new AgentToolException("The command did not start.");
        // A command on the other side is ended by closing its input, so that one stays open.
        if (remote is null) process.StandardInput.Close();
        var output = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (output) output.Append(e.Data).Append('\n');
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (output) output.Append(e.Data).Append('\n');
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(CommandTimeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            process.Kill(entireProcessTree: true);
            Wicked.Core.Remote.RemoteFolders.Ended(info);
            await process.WaitForExitAsync(CancellationToken.None);
            if (ct.IsCancellationRequested) throw;
        }

        await Wicked.Core.Remote.RemoteFolders.SettleAsync(cwd, CancellationToken.None);
        lock (output) return (timedOut ? -1 : process.ExitCode, remote?.TextHere(output.ToString()) ?? output.ToString(), timedOut);
    }
}

/// <summary>A tool refused its call; the message goes back to the model so it can try otherwise.</summary>
public sealed class AgentToolException(string message, string? forModel = null) : Exception(message)
{
    /// <summary>More for the model than the step shows the user (the text of the file it got wrong).</summary>
    public string? ForModel { get; } = forModel;
}

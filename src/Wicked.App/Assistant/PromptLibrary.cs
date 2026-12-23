using System.Text.RegularExpressions;

namespace Wicked.App.Assistant;

/// <summary>A prompt kept in a file and sent by typing <c>/name</c> in the chat.</summary>
/// <param name="Name">What is typed after the slash: the file's name, lower case.</param>
/// <param name="Description">One line for the list (the file's "description", or its first line).</param>
/// <param name="Body">The prompt, without its front matter.</param>
/// <param name="Path">The file it came from.</param>
public sealed record SavedPrompt(string Name, string Description, string Body, string Path);

/// <summary>Instructions for one kind of work, kept in a folder with a SKILL.md; the agent reads it when the work is of that kind.</summary>
/// <param name="Name">The skill's name (its front matter's, or its folder's).</param>
/// <param name="Description">When to use it, one line: this is what the agent is told up front.</param>
/// <param name="Path">Its SKILL.md.</param>
public sealed record Skill(string Name, string Description, string Path);

/// <summary>
/// The user's saved prompts and skills, read from plain files so they can be kept with a project and shared.
/// Prompts: <c>prompts/*.md</c> in Wicked's config folder, and in the project <c>.wicked/prompts/*.md</c>, plus the
/// places other tools keep theirs (<c>.github/prompts/*.prompt.md</c>, <c>.claude/commands/*.md</c>), so a project
/// set up for one of them works as it is. Skills: <c>skills/NAME/SKILL.md</c> in the config folder, and in the project
/// under <c>.wicked/</c>, <c>.claude/</c> or <c>.agents/</c>. A file in the project wins over one of the same name in
/// the config folder. Reading files: call from a worker.
/// </summary>
public static partial class PromptLibrary
{
    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    /// <summary>The commands the chat has of its own; a saved prompt cannot take their names.</summary>
    public static readonly IReadOnlySet<string> BuiltIn = new HashSet<string>(StringComparer.Ordinal) { "clear", "new" };

    private const int BodyCap = 20_000;

    public static IReadOnlyList<SavedPrompt> LoadPrompts(string configFolder, string? projectRoot)
    {
        var found = new Dictionary<string, SavedPrompt>(StringComparer.Ordinal);
        void Take(string folder, string suffix)
        {
            if (!Directory.Exists(folder)) return;
            foreach (var file in Directory.EnumerateFiles(folder, "*" + suffix).Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(file)[..^suffix.Length].ToLowerInvariant();
                if (!NamePattern().IsMatch(name) || BuiltIn.Contains(name)) continue;
                try
                {
                    found[name] = ParsePrompt(name, File.ReadAllText(file), file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Wicked.Core.Log.Warn($"The saved prompt {file} could not be read: {ex.Message}");
                }
            }
        }

        Take(Path.Combine(configFolder, "prompts"), ".md");
        if (projectRoot is not null)
        {
            Take(Path.Combine(projectRoot, ".github", "prompts"), ".prompt.md");
            Take(Path.Combine(projectRoot, ".claude", "commands"), ".md");
            Take(Path.Combine(projectRoot, ".wicked", "prompts"), ".md");
        }

        return [.. found.Values.OrderBy(p => p.Name, StringComparer.Ordinal)];
    }

    public static IReadOnlyList<Skill> LoadSkills(string configFolder, string? projectRoot)
    {
        var found = new Dictionary<string, Skill>(StringComparer.OrdinalIgnoreCase);
        void Take(string folder)
        {
            if (!Directory.Exists(folder)) return;
            foreach (var directory in Directory.EnumerateDirectories(folder).Order(StringComparer.Ordinal))
            {
                var file = Path.Combine(directory, "SKILL.md");
                if (!File.Exists(file)) continue;
                try
                {
                    var (meta, body) = FrontMatter(File.ReadAllText(file));
                    var name = meta.GetValueOrDefault("name") is { Length: > 0 } named ? named : Path.GetFileName(directory);
                    var description = meta.GetValueOrDefault("description") is { Length: > 0 } said ? said : FirstLine(body);
                    found[name] = new Skill(name, description, file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Wicked.Core.Log.Warn($"The skill {file} could not be read: {ex.Message}");
                }
            }
        }

        Take(Path.Combine(configFolder, "skills"));
        if (projectRoot is not null)
        {
            foreach (var home in new[] { ".agents", ".claude", ".wicked" }) Take(Path.Combine(projectRoot, home, "skills"));
        }

        return [.. found.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)];
    }

    public static SavedPrompt ParsePrompt(string name, string text, string path)
    {
        var (meta, body) = FrontMatter(text);
        body = body.Trim();
        if (body.Length > BodyCap) body = body[..BodyCap];
        return new SavedPrompt(name, meta.GetValueOrDefault("description") is { Length: > 0 } said ? said : FirstLine(body), body, path);
    }

    /// <summary>"/name the rest" as the name and the rest; null for text that is not a command (no slash, or a path such as /usr/bin).</summary>
    public static (string Name, string Arguments)? Split(string draft)
    {
        var text = draft.TrimStart();
        if (text.Length < 2 || text[0] != '/') return null;
        var end = text.IndexOfAny([' ', '\n', '\t'], 1);
        var name = (end < 0 ? text[1..] : text[1..end]).ToLowerInvariant();
        return NamePattern().IsMatch(name) ? (name, end < 0 ? "" : text[(end + 1)..].Trim()) : null;
    }

    /// <summary>
    /// The prompt with what was typed after its name put in: at <c>$ARGUMENTS</c> or <c>${input}</c> where the prompt has
    /// one, else after it. A prompt with no placeholder and nothing typed is sent as it is.
    /// </summary>
    public static string Expand(SavedPrompt prompt, string arguments)
    {
        var body = prompt.Body;
        var placed = false;
        foreach (var slot in new[] { "$ARGUMENTS", "${input}" })
        {
            if (!body.Contains(slot, StringComparison.Ordinal)) continue;
            body = body.Replace(slot, arguments, StringComparison.Ordinal);
            placed = true;
        }

        return placed || arguments.Length == 0 ? body : body + "\n\n" + arguments;
    }

    /// <summary>The "key: value" lines between a file's opening <c>---</c> lines, and the text after them.</summary>
    internal static (Dictionary<string, string> Meta, string Body) FrontMatter(string text)
    {
        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!text.StartsWith("---\n", StringComparison.Ordinal)) return (meta, text);
        var end = text.IndexOf("\n---", 3, StringComparison.Ordinal);
        if (end < 0) return (meta, text);
        foreach (var line in text[4..end].Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || char.IsWhiteSpace(line[0])) continue;
            meta[line[..colon].Trim()] = line[(colon + 1)..].Trim().Trim('"', '\'');
        }

        var after = text.IndexOf('\n', end + 1);
        return (meta, after < 0 ? "" : text[(after + 1)..]);
    }

    private static string FirstLine(string body)
    {
        var line = body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        line = line.TrimStart('#', ' ');
        return line.Length <= 90 ? line : line[..89].TrimEnd() + "…";
    }
}

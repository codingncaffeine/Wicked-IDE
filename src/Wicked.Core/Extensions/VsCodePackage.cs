using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wicked.Core.Extensions;

/// <summary>
/// A VS Code extension's <c>package.json</c> as a Wicked manifest: the parts that are not code. Themes, TextMate
/// grammars (with the file names their language claims), snippets, key bindings and setting defaults are files and
/// data in formats Wicked reads already. The extension's own code is never run: that would take VS Code's whole
/// programming interface. What is left out is named, so the install question can say it.
/// </summary>
public static partial class VsCodePackage
{
    /// <summary>The manifest made from a package, and what the package offers that Wicked does not take.</summary>
    public sealed record Converted(ExtensionManifest Manifest, IReadOnlyList<string> LeftOut);

    /// <summary>The contribution points Wicked takes; every other one a package names is listed as left out.</summary>
    private static readonly HashSet<string> Taken = new(StringComparer.Ordinal) { "themes", "grammars", "languages", "snippets", "keybindings", "configurationDefaults" };

    [GeneratedRegex("[^a-z0-9_-]+", RegexOptions.CultureInvariant)]
    private static partial Regex NotNameCharacters();

    [GeneratedRegex(@"^\d+\.\d+\.\d+", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingVersion();

    /// <summary>
    /// Reads <paramref name="packageJson"/>; <paramref name="strings"/> is the package's <c>package.nls.json</c>, when it has
    /// one, for names written as <c>%key%</c>. A package with nothing Wicked can take gives a problem that says what it offers.
    /// </summary>
    public static (Converted? Result, string? Problem) Convert(string packageJson, IReadOnlyDictionary<string, string>? strings = null)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(packageJson, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException ex)
        {
            return (null, $"package.json could not be read: {ex.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, "package.json is not an object");
            string? Text(JsonElement from, string name) =>
                from.ValueKind == JsonValueKind.Object && from.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? Localized(v.GetString(), strings) : null;

            var id = Slug(Text(root, "name"));
            var publisher = Slug(Text(root, "publisher"));
            if (id.Length == 0 || publisher.Length == 0) return (null, "package.json names no \"name\" or no \"publisher\"");
            var version = LeadingVersion().Match(Text(root, "version") ?? "") is { Success: true } m ? m.Value : null;
            if (version is null) return (null, "package.json has no version such as 1.2.3");

            var contributes = root.TryGetProperty("contributes", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
            IEnumerable<JsonElement> List(string name) =>
                contributes.ValueKind == JsonValueKind.Object && contributes.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
                    : [];

            var themes = List("themes").Select(t => new ThemeContribution { Label = Text(t, "label") ?? "", Path = Inside(Text(t, "path")) ?? "" }).Where(t => t.Path.Length > 0).ToList();

            // A grammar is tied to file names through its language's entry.
            var languages = List("languages").Where(l => Text(l, "id") is { Length: > 0 }).GroupBy(l => Text(l, "id")!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var grammars = new List<GrammarContribution>();
            var injections = 0;
            foreach (var grammar in List("grammars"))
            {
                var language = Text(grammar, "language");
                if (language is not { Length: > 0 } || Text(grammar, "scopeName") is not { Length: > 0 } scope || Inside(Text(grammar, "path")) is not { } path)
                {
                    injections++;
                    continue;
                }

                languages.TryGetValue(language, out var entry);
                grammars.Add(new GrammarContribution
                {
                    Language = language,
                    ScopeName = scope,
                    Path = path,
                    Extensions = Strings(entry, "extensions"),
                    FileNames = Strings(entry, "filenames"),
                    Configuration = Inside(Text(entry, "configuration")),
                });
            }

            var snippets = List("snippets").Select(s => new SnippetContribution { Language = Text(s, "language"), Path = Inside(Text(s, "path")) ?? "" }).Where(s => s.Path.Length > 0).ToList();

            var system = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "mac" : "linux";
            var keys = List("keybindings")
                .Select(k => new KeybindingContribution { Command = Text(k, "command") ?? "", Key = Text(k, system) ?? Text(k, "key") ?? "", When = Text(k, "when") })
                .Where(k => k.Command.Length > 0 && k.Key.Length > 0).ToList();

            // Defaults for whole settings; "[language]" blocks are per-language overrides Wicked does not have.
            var settings = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (contributes.ValueKind == JsonValueKind.Object && contributes.TryGetProperty("configurationDefaults", out var defaults) && defaults.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in defaults.EnumerateObject().Where(p => !p.Name.StartsWith('['))) settings[p.Name] = p.Value.Clone();
            }

            var leftOut = new List<string>();
            if (root.TryGetProperty("main", out _) || root.TryGetProperty("browser", out _)) leftOut.Add("its code");
            if (contributes.ValueKind == JsonValueKind.Object) leftOut.AddRange(contributes.EnumerateObject().Select(p => p.Name).Where(n => !Taken.Contains(n)).Select(Words));
            if (injections > 0) leftOut.Add(injections == 1 ? "1 grammar that is not for a language of its own" : $"{injections} grammars that are not for a language of their own");

            var given = new ExtensionContributions { Themes = themes, Grammars = grammars, Snippets = snippets, Keybindings = keys, Settings = settings };
            if (given.IsEmpty)
            {
                return (null, leftOut.Count == 0
                    ? "This extension has nothing in it that Wicked can use."
                    : $"This extension has nothing Wicked can use without running its code (it offers {string.Join(", ", leftOut)}).");
            }

            var manifest = new ExtensionManifest
            {
                Id = id,
                Publisher = publisher,
                Name = Text(root, "displayName") is { Length: > 0 } shown ? shown : id,
                Version = version,
                Description = Text(root, "description") ?? "",
                Homepage = Text(root, "homepage") ?? (root.TryGetProperty("repository", out var repo) ? repo.ValueKind == JsonValueKind.String ? repo.GetString() : Text(repo, "url") : null),
                Engines = new Dictionary<string, string>(StringComparer.Ordinal) { ["wicked"] = "^" + WickedApiVersion.Text },
                Contributes = given,
                ImportedFrom = "vscode",
                LeftOut = leftOut.Count > 0 ? leftOut : null,
            };
            return (new Converted(manifest, leftOut), null);
        }
    }

    /// <summary>A VS Code name as Wicked's manifest allows one: lower case, with anything else turned into a dash.</summary>
    internal static string Slug(string? name)
    {
        var slug = NotNameCharacters().Replace((name ?? "").Trim().ToLowerInvariant(), "-").Trim('-', '_');
        return slug.Length > 64 ? slug[..64].TrimEnd('-', '_') : slug;
    }

    /// <summary>A path a package gives ("./themes/a.json") as one inside the extension's folder; null for one that leaves it.</summary>
    private static string? Inside(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var clean = path.Replace('\\', '/').Trim();
        while (clean.StartsWith("./", StringComparison.Ordinal)) clean = clean[2..];
        return clean.Length == 0 || clean.StartsWith('/') || clean.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(clean) ? null : clean; // archive path
    }

    private static List<string>? Strings(JsonElement from, string name) =>
        from.ValueKind == JsonValueKind.Object && from.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)]
            : null;

    /// <summary>"%themeLabel%" from the package's strings file; the text itself when it is not a key or the key is unknown.</summary>
    private static string? Localized(string? text, IReadOnlyDictionary<string, string>? strings) =>
        text is { Length: > 2 } && text[0] == '%' && text[^1] == '%' && strings is not null && strings.TryGetValue(text[1..^1], out var found) ? found : text;

    /// <summary>A contribution point's name as words: "viewsContainers" reads "views containers".</summary>
    private static string Words(string point) => Regex.Replace(point, "(?<=[a-z])(?=[A-Z])", " ").ToLowerInvariant();

    /// <summary>The strings of a <c>package.nls.json</c>: plain strings, or objects with a "message".</summary>
    public static IReadOnlyDictionary<string, string> ReadStrings(string json)
    {
        var strings = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return strings;
            foreach (var p in document.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String) strings[p.Name] = p.Value.GetString()!;
                else if (p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String) strings[p.Name] = message.GetString()!;
            }
        }
        catch (JsonException)
        {
            // A strings file that does not read leaves the keys as they are written.
        }

        return strings;
    }
}

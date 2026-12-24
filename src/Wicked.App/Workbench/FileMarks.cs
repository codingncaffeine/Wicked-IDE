using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Wicked.Core.Files;
using Wicked.Core.Git;

namespace Wicked.App.Workbench;

/// <summary>What stands beside a file's name: a short badge ("M", "2", "2, M", a dot for a folder) and the tone its name is drawn in.</summary>
public readonly record struct FileMark(string Badge, string Tone)
{
    public static readonly FileMark None = new("", "");
}

/// <summary>
/// What the Explorer and the tabs say about a file beyond its name, as every IDE's do: its state in Git (a letter and a
/// color: modified, untracked, in conflict), how many problems are in it, and whether Git ignores it (drawn faded). A
/// folder takes the most pressing state of what is below it and shows a dot. The sources set what they know (the
/// repository's status, the Problems list, the ignore rules); <see cref="Of"/> answers for one path from that.
/// </summary>
public sealed class FileMarks
{
    private Dictionary<string, (string Letter, string Tone)> _git = new(StringComparer.Ordinal);
    private Dictionary<string, string> _gitFolders = new(StringComparer.Ordinal);
    private Dictionary<string, (int Errors, int Warnings)> _problems = new(StringComparer.Ordinal);
    private Dictionary<string, (int Errors, int Warnings)> _problemFolders = new(StringComparer.Ordinal);
    private IgnoreRules? _ignore;
    private string? _ignoreRoot;

    /// <summary>Something changed: every name on screen is looked up again.</summary>
    public event Action? Changed;

    /// <summary>The letter and the tone of one side of a change, as the Source Control panel names them.</summary>
    public static (string Letter, string Tone) LetterOf(GitChangeKind kind) => kind switch
    {
        GitChangeKind.Modified => ("M", "modified"),
        GitChangeKind.Added => ("A", "added"),
        GitChangeKind.Deleted => ("D", "deleted"),
        GitChangeKind.Renamed => ("R", "renamed"),
        GitChangeKind.Copied => ("C", "renamed"),
        GitChangeKind.TypeChanged => ("T", "modified"),
        GitChangeKind.Untracked => ("U", "untracked"),
        GitChangeKind.Conflicted => ("!", "conflict"),
        _ => ("?", "modified"),
    };

    /// <summary>How pressing a tone is, for a folder that holds several: a conflict before a change before a new file.</summary>
    private static int Weight(string tone) => tone switch
    {
        "conflict" => 5,
        "deleted" => 4,
        "modified" or "renamed" => 3,
        "added" => 2,
        "untracked" => 1,
        _ => 0,
    };

    /// <summary>The repository's changes (none clears them). Any thread; <see cref="Changed"/> is raised on it.</summary>
    public void SetGit(string? repositoryRoot, IEnumerable<GitChange> changes)
    {
        var git = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        var folders = new Dictionary<string, string>(StringComparer.Ordinal);
        if (repositoryRoot is not null)
        {
            foreach (var change in changes)
            {
                var kind = change.IsConflicted ? GitChangeKind.Conflicted : change.IsUntracked ? GitChangeKind.Untracked
                    : change.WorkTree is not (GitChangeKind.None or GitChangeKind.Ignored) ? change.WorkTree : change.Index;
                if (kind is GitChangeKind.None or GitChangeKind.Ignored) continue;
                var mark = LetterOf(kind);
                var full = Path.Combine(repositoryRoot, change.Path.Replace('/', Path.DirectorySeparatorChar));
                git[full] = mark;
                for (var folder = Path.GetDirectoryName(full); folder is not null && folder.Length >= repositoryRoot.Length; folder = Path.GetDirectoryName(folder))
                {
                    if (!folders.TryGetValue(folder, out var known) || Weight(mark.Tone) > Weight(known)) folders[folder] = mark.Tone;
                }
            }
        }

        (_git, _gitFolders) = (git, folders);
        Changed?.Invoke();
    }

    /// <summary>The files that have problems, with how many errors and warnings each.</summary>
    public void SetProblems(IEnumerable<(string Path, int Errors, int Warnings)> files)
    {
        var problems = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        var folders = new Dictionary<string, (int Errors, int Warnings)>(StringComparer.Ordinal);
        foreach (var (path, errors, warnings) in files)
        {
            if (errors + warnings == 0) continue;
            problems[path] = (errors, warnings);
            for (var folder = Path.GetDirectoryName(path); !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
            {
                var known = folders.GetValueOrDefault(folder);
                folders[folder] = (known.Errors + errors, known.Warnings + warnings);
            }
        }

        if (problems.Count == 0 && _problems.Count == 0) return;
        (_problems, _problemFolders) = (problems, folders);
        Changed?.Invoke();
    }

    /// <summary>The folder's ignore rules, as the file index read them from its .gitignore files.</summary>
    public void SetIgnored(string? root, IgnoreRules? rules)
    {
        if (ReferenceEquals(rules, _ignore) && root == _ignoreRoot) return;
        (_ignoreRoot, _ignore) = (root, rules);
        Changed?.Invoke();
    }

    /// <summary>What stands beside <paramref name="fullPath"/>'s name.</summary>
    public FileMark Of(string fullPath, bool isDirectory)
    {
        if (isDirectory)
        {
            if (_problemFolders.TryGetValue(fullPath, out var below) && below.Errors > 0) return new FileMark("•", "error");
            if (_gitFolders.TryGetValue(fullPath, out var tone)) return new FileMark("•", tone);
            if (below.Warnings > 0) return new FileMark("•", "warning");
            return Ignored(fullPath, true) ? new FileMark("", "ignored") : FileMark.None;
        }

        var hasGit = _git.TryGetValue(fullPath, out var git);
        if (_problems.TryGetValue(fullPath, out var found))
        {
            // The count of what is worst, then Git's letter: "2, M".
            var count = (found.Errors > 0 ? found.Errors : found.Warnings).ToString(CultureInfo.InvariantCulture);
            return new FileMark(hasGit ? $"{count}, {git.Letter}" : count, found.Errors > 0 ? "error" : "warning");
        }

        if (hasGit) return new FileMark(git.Letter, git.Tone);
        return Ignored(fullPath, false) ? new FileMark("", "ignored") : FileMark.None;
    }

    private bool Ignored(string fullPath, bool isDirectory)
    {
        if (_ignore is not { } rules || _ignoreRoot is not { } root || !fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return false;
        var relative = fullPath[(root.Length + 1)..].Replace(Path.DirectorySeparatorChar, '/');
        if (rules.IsIgnored(relative, isDirectory)) return true;
        // Everything inside an ignored folder is ignored with it.
        for (var cut = relative.LastIndexOf('/'); cut > 0; cut = relative.LastIndexOf('/', cut - 1)) // not a path: the rules' own separator
        {
            if (rules.IsIgnored(relative[..cut], true)) return true;
        }

        return false;
    }
}

/// <summary>
/// A mark's tone on the text that shows it: the name and its badge are drawn in the theme's brush for the tone, and follow
/// the theme when it changes. A text with no tone keeps the color its place in the window gives it. That second half is
/// why this is not a binding of Foreground through a converter: a binding with nothing to give does not leave the
/// property alone, it sets the property's own default, which is black.
/// </summary>
public sealed class MarkTone : AvaloniaObject
{
    /// <summary>The tone of the mark this text shows ("modified", "error", "ignored", ...); null or "" for none.</summary>
    public static readonly AttachedProperty<string?> ToneProperty = AvaloniaProperty.RegisterAttached<MarkTone, TextBlock, string?>("Tone");

    private static readonly AttachedProperty<IDisposable?> BrushProperty = AvaloniaProperty.RegisterAttached<MarkTone, TextBlock, IDisposable?>("Brush");

    static MarkTone() => ToneProperty.Changed.AddClassHandler<TextBlock>((text, change) =>
    {
        text.GetValue(BrushProperty)?.Dispose();
        text.SetValue(BrushProperty, BrushKey(change.NewValue as string) is { } key ? text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable(key)) : null);
    });

    public static string? GetTone(TextBlock text) => text.GetValue(ToneProperty);

    public static void SetTone(TextBlock text, string? value) => text.SetValue(ToneProperty, value);

    /// <summary>The theme's brush for a tone, by its key; null for no tone.</summary>
    public static string? BrushKey(string? tone) => tone switch
    {
        // Problems speak in the theme's red and yellow; a file's state in Git in the colors the theme has for that.
        "error" => "Brush.Danger",
        "warning" => "Brush.Warning",
        "conflict" => "Brush.Mark.Conflict",
        "deleted" => "Brush.Mark.Deleted",
        "modified" => "Brush.Mark.Modified",
        "added" => "Brush.Mark.Added",
        "untracked" => "Brush.Mark.Untracked",
        "renamed" => "Brush.Mark.Renamed",
        "ignored" => "Brush.Text.Muted",
        _ => null,
    };
}

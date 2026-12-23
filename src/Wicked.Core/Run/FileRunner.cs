using System.Collections.Immutable;
using Wicked.Core.Terminal;

namespace Wicked.Core.Run;

/// <summary>
/// The command line that runs one file with no launch.json or tasks.json ("Run Current File", as VS Code's Python and
/// Code Runner extensions and JetBrains' context run do): one or more steps, each a program and its arguments, run in
/// order while the last succeeded. Every path is absolute, so the steps work from any directory.
/// </summary>
/// <param name="Steps">The programs and their arguments; a later step runs only when the one before succeeded.</param>
/// <param name="Tool">The program a user must have installed, named in the message when it is missing.</param>
public sealed record FileRunPlan(ImmutableArray<ImmutableArray<string>> Steps, string Tool);

public static class FileRunner
{
    /// <summary>What runs each kind of file: the language id (or extension) and the interpreter for it.</summary>
    private static readonly Dictionary<string, (string Linux, string Windows)> Interpreters = new(StringComparer.Ordinal)
    {
        ["python"] = ("python3", "python"),
        ["javascript"] = ("node", "node"),
        // Node strips TypeScript's types itself since 22.18 / 23.6.
        ["typescript"] = ("node", "node"),
        ["shellscript"] = ("bash", "bash"),
        ["powershell"] = ("pwsh", "pwsh"),
        ["ruby"] = ("ruby", "ruby"),
        ["perl"] = ("perl", "perl"),
        ["php"] = ("php", "php"),
        ["lua"] = ("lua", "lua"),
        ["r"] = ("Rscript", "Rscript"),
        ["julia"] = ("julia", "julia"),
        ["dart"] = ("dart", "dart"),
        ["swift"] = ("swift", "swift"),
        ["java"] = ("java", "java"),
    };

    private static readonly Dictionary<string, string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".py"] = "python", [".pyw"] = "python",
        [".js"] = "javascript", [".mjs"] = "javascript", [".cjs"] = "javascript",
        [".ts"] = "typescript", [".mts"] = "typescript", [".cts"] = "typescript",
        [".sh"] = "shellscript", [".bash"] = "shellscript",
        [".ps1"] = "powershell",
        [".rb"] = "ruby", [".pl"] = "perl", [".php"] = "php", [".lua"] = "lua", [".r"] = "r", [".jl"] = "julia",
        [".dart"] = "dart", [".swift"] = "swift", [".java"] = "java",
        [".cs"] = "csharp", [".csproj"] = "csharp", [".rs"] = "rust", [".go"] = "go", [".c"] = "c",
        [".cpp"] = "cpp", [".cc"] = "cpp", [".cxx"] = "cpp",
    };

    /// <summary>The language a file runs as: its editor language when Wicked knows how to run that, else its extension's.</summary>
    public static string? LanguageOf(string file, string? languageId)
    {
        var id = languageId switch
        {
            "javascriptreact" => "javascript",
            "typescriptreact" => null,
            _ => languageId,
        };
        if (id is not null && (Interpreters.ContainsKey(id) || id is "csharp" or "rust" or "go" or "c" or "cpp")) return id;
        return Extensions.GetValueOrDefault(Path.GetExtension(file));
    }

    /// <summary>
    /// How to run <paramref name="file"/>, or null when Wicked has no way (a language it does not know, a Rust file outside
    /// a Cargo project). It looks for the project file above the file, so call it from a worker.
    /// </summary>
    public static FileRunPlan? Plan(string file, string? languageId, string? workspace, bool windows)
    {
        if (LanguageOf(file, languageId) is not { } language) return null;
        if (Interpreters.TryGetValue(language, out var interpreter))
        {
            var program = windows ? interpreter.Windows : interpreter.Linux;
            ImmutableArray<string> step = language switch
            {
                "powershell" => [program, "-NoProfile", "-File", file],
                "dart" => [program, "run", file],
                _ => [program, file],
            };
            return new FileRunPlan([step], program);
        }

        switch (language)
        {
            case "go":
                return new FileRunPlan([["go", "run", file]], "go");
            case "csharp":
                // The nearest project above the file runs it; with none, .NET 10 runs the file on its own (dotnet run app.cs).
                return FindUp(file, workspace, "*.csproj") is { } project
                    ? new FileRunPlan([["dotnet", "run", "--project", project]], "dotnet")
                    : new FileRunPlan([["dotnet", "run", file]], "dotnet");
            case "rust":
                return FindUp(file, workspace, "Cargo.toml") is { } manifest ? new FileRunPlan([["cargo", "run", "--manifest-path", manifest]], "cargo") : null;
            case "c" or "cpp":
                {
                    var compiler = language == "c" ? "cc" : "c++";
                    if (windows) compiler = language == "c" ? "gcc" : "g++";
                    var (program, sources) = NativeProgram(file, language);
                    var output = Path.ChangeExtension(program, windows ? ".exe" : null);
                    return new FileRunPlan([[compiler, "-g", .. sources, "-o", output], [output]], compiler);
                }

            default:
                return null;
        }
    }

    private static readonly System.Text.RegularExpressions.Regex MainFunction = new(
        // After its type on the same line, or alone at the very start of one (the type on the line above); an indented
        // "main(" with nothing before it is a call.
        @"^(?:[ \t]*(?:(?:int|void|auto|signed|static|extern)[ \t]+)+)?(?:main|wmain|_tmain|WinMain|wWinMain)\s*\(",
        System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Whether a C or C++ source is a program of its own: it has a <c>main</c> at the start of a line.</summary>
    internal static bool DefinesMain(string source) => MainFunction.IsMatch(source);

    /// <summary>
    /// A C or C++ program is seldom one file. The file that holds <c>main</c> is compiled together with the other sources
    /// of its folder that are not programs of their own, so a program in main.c and cart.c builds as one. Run from a file
    /// without a <c>main</c>, the program is the one file of the folder that has it. A folder of separate little programs
    /// (each file with a <c>main</c>) still builds each one alone. Returns the file the program is named after and what
    /// to compile; reads the folder's sources, so call it from a worker.
    /// </summary>
    internal static (string Program, ImmutableArray<string> Sources) NativeProgram(string file, string language)
    {
        string[] extensions = language == "c" ? [".c"] : [".cpp", ".cc", ".cxx", ".c++"];
        var alone = (file, ImmutableArray.Create(file));
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(file))!;
            var others = Directory.EnumerateFiles(folder).Where(f => extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase) && !string.Equals(f, file, StringComparison.Ordinal))
                .Order(StringComparer.Ordinal).Take(200).ToList();
            if (others.Count == 0) return alone;
            var programs = others.Where(f => DefinesMain(File.ReadAllText(f))).ToList();
            var parts = others.Except(programs);
            if (DefinesMain(File.ReadAllText(file))) return (file, [file, .. parts]);
            // Not a program itself: a part of the one program beside it, when there is exactly one.
            return programs.Count == 1 ? (programs[0], [programs[0], file, .. parts]) : alone;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return alone;
        }
    }

    /// <summary>
    /// The program a folder is about, for Run and Debug when the open file is not one to run (a README, a settings file): the
    /// project file of its first .NET program or its Cargo.toml; null when the folder has neither. Call it from a worker.
    /// </summary>
    public static string? ProjectOf(string workspace)
    {
        if (Projects(workspace, 2).FirstOrDefault(IsProgram) is { } project) return project;
        var cargo = Path.Combine(workspace, "Cargo.toml");
        return File.Exists(cargo) ? cargo : null;

        static bool IsProgram(string project)
        {
            try
            {
                var text = File.ReadAllText(project);
                return text.Contains("<OutputType>Exe<", StringComparison.OrdinalIgnoreCase) || text.Contains("<OutputType>WinExe<", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("Microsoft.NET.Sdk.Web\"", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        // The nearest first: a folder's own project comes before the ones below it.
        static IEnumerable<string> Projects(string folder, int depth)
        {
            string[] here, below;
            try
            {
                here = Directory.GetFiles(folder, "*.csproj");
                below = depth == 0 ? [] : Directory.GetDirectories(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [];
            }

            return here.Order(StringComparer.Ordinal).Concat(below.Order(StringComparer.Ordinal)
                .Where(d => !Path.GetFileName(d).StartsWith('.') && Path.GetFileName(d) is not ("bin" or "obj" or "node_modules" or "target" or "packages"))
                .SelectMany(d => Projects(d, depth - 1)));
        }
    }

    /// <summary>The first file matching <paramref name="pattern"/> in the file's folder or above it, stopping at the workspace.</summary>
    internal static string? FindUp(string file, string? workspace, string pattern)
    {
        var stop = workspace is null ? null : Path.GetFullPath(workspace).TrimEnd(Path.DirectorySeparatorChar);
        for (var dir = Path.GetDirectoryName(Path.GetFullPath(file)); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            try
            {
                if (Directory.EnumerateFiles(dir, pattern).Order(StringComparer.Ordinal).FirstOrDefault() is { } found) return found;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            if (stop is not null && string.Equals(dir.TrimEnd(Path.DirectorySeparatorChar), stop, StringComparison.Ordinal)) break;
        }

        return null;
    }

    /// <summary>The plan as one line typed into a terminal running <paramref name="shell"/>, quoted the way that shell reads it.</summary>
    public static string Format(FileRunPlan plan, ShellKind shell)
    {
        var steps = plan.Steps.Select(step => FormatStep(step, shell)).ToList();
        if (shell == ShellKind.PowerShell)
        {
            // Windows PowerShell 5 has no &&: each later step runs only when the one before succeeded.
            var line = steps[0];
            foreach (var next in steps.Skip(1)) line += $"; if ($?) {{ {next} }}";
            return line;
        }

        return string.Join(" && ", steps);
    }

    private static string FormatStep(ImmutableArray<string> step, ShellKind shell)
    {
        var words = step.Select(w => Quote(w, shell)).ToList();
        // PowerShell runs a quoted program only through the call operator.
        if (shell == ShellKind.PowerShell && words[0] != step[0]) words[0] = "& " + words[0];
        return string.Join(' ', words);
    }

    /// <summary>A word quoted only when it needs it: single quotes in POSIX shells, fish and PowerShell, double quotes in cmd.</summary>
    public static string Quote(string word, ShellKind shell)
    {
        if (word.Length > 0 && word.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or ':' or '+' or '=' or ',' or '@' || c == '\\' && shell is ShellKind.Cmd or ShellKind.PowerShell)) return word;
        return shell switch
        {
            ShellKind.Cmd => "\"" + word.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"",
            ShellKind.PowerShell => "'" + word.Replace("'", "''", StringComparison.Ordinal) + "'",
            ShellKind.Fish => "'" + word.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'",
            _ => "'" + word.Replace("'", "'\\''", StringComparison.Ordinal) + "'",
        };
    }
}

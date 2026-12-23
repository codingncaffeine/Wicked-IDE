using Wicked.Core.Run;
using Wicked.Core.Terminal;

namespace Wicked.Core.Debug;

/// <summary>
/// A debug adapter's <c>runInTerminal</c> request as the line typed into a terminal: go to the folder, set and unset what
/// the adapter asked for in the environment, start the program. A program started this way has a real terminal: what it
/// prints is seen the moment it is printed, and it can ask the user for input.
/// </summary>
public static class DebugTerminal
{
    /// <summary>The line for a terminal running <paramref name="shell"/>, quoted the way that shell reads it.</summary>
    public static string CommandLine(RunInTerminalArguments request, ShellKind shell)
    {
        if (request.Args.Count == 0) throw new DapException("There is no program to run", "runInTerminal");
        string Word(string word) => FileRunner.Quote(word, shell);
        // An adapter that says so has written its arguments for the shell to read (a redirection, a variable).
        var program = request.ArgsCanBeInterpretedByShell ? string.Join(' ', request.Args) : string.Join(' ', request.Args.Select(Word));
        var set = (request.Env ?? new Dictionary<string, string?>()).Where(e => e.Value is not null).Select(e => (e.Key, Value: e.Value!)).ToList();
        var unset = (request.Env ?? new Dictionary<string, string?>()).Where(e => e.Value is null).Select(e => e.Key).ToList();
        var hasFolder = request.Cwd.Length > 0;
        switch (shell)
        {
            case ShellKind.PowerShell:
                {
                    var line = new List<string>();
                    if (hasFolder) line.Add($"cd {Word(request.Cwd)}");
                    line.AddRange(set.Select(e => $"$env:{e.Key}={PowerShellText(e.Value)}"));
                    line.AddRange(unset.Select(name => $"Remove-Item Env:\\{name} -ErrorAction SilentlyContinue"));
                    // A quoted program runs only through the call operator; an unquoted one runs with it just the same.
                    line.Add(request.ArgsCanBeInterpretedByShell ? program : "& " + program);
                    return string.Join("; ", line);
                }

            case ShellKind.Cmd:
                {
                    var line = new List<string>();
                    if (hasFolder) line.Add($"cd /d {Word(request.Cwd)}");
                    line.AddRange(set.Select(e => $"set \"{e.Key}={e.Value}\""));
                    line.AddRange(unset.Select(name => $"set \"{name}=\""));
                    line.Add(program);
                    return string.Join(" && ", line);
                }

            default:
                {
                    // env does both the setting and the unsetting, and only for this one program.
                    var words = new List<string>();
                    if (set.Count + unset.Count > 0)
                    {
                        words.Add("env");
                        foreach (var name in unset) words.AddRange(["-u", Word(name)]);
                        words.AddRange(set.Select(e => Word($"{e.Key}={e.Value}")));
                    }

                    words.Add(program);
                    var start = string.Join(' ', words);
                    return hasFolder ? $"cd {Word(request.Cwd)} && {start}" : start;
                }
        }
    }

    private static string PowerShellText(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}

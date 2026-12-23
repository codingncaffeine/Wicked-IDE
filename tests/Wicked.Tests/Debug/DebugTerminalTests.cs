using Wicked.Core.Debug;
using Wicked.Core.Terminal;

namespace Wicked.Tests.Debug;

/// <summary>The line a debugged program is started with in a terminal: the folder, the environment, the program, each quoted for the shell that reads it.</summary>
public sealed class DebugTerminalTests
{
    private static readonly Dictionary<string, string?> Env = new() { ["PYTHONIOENCODING"] = "utf-8", ["MODE"] = "it's on", ["OLD"] = null };

    [Fact]
    public void ThePosixLineGoesToTheFolderAndSetsTheEnvironmentForThatOneProgram()
    {
        var request = new RunInTerminalArguments("integrated", "Python Debug Console", "/home/me/my project",
            ["/usr/bin/python3", "/opt/debugger/launcher", "4242", "--", "/home/me/my project/main.py"], Env);
        const string expected = "cd '/home/me/my project' && env -u OLD PYTHONIOENCODING=utf-8 'MODE=it'\\''s on' /usr/bin/python3 /opt/debugger/launcher 4242 -- '/home/me/my project/main.py'";
        Assert.Equal(expected, DebugTerminal.CommandLine(request, ShellKind.Bash));
        Assert.Equal(expected, DebugTerminal.CommandLine(request, ShellKind.Zsh));
        Assert.Equal(expected, DebugTerminal.CommandLine(request, ShellKind.Other));
        // fish reads a quote inside quotes its own way.
        Assert.Equal("cd '/home/me/my project' && env -u OLD PYTHONIOENCODING=utf-8 'MODE=it\\'s on' /usr/bin/python3 /opt/debugger/launcher 4242 -- '/home/me/my project/main.py'",
            DebugTerminal.CommandLine(request, ShellKind.Fish));

        // Nothing to set and nowhere to go: the program alone.
        Assert.Equal("/bin/app --flag", DebugTerminal.CommandLine(new RunInTerminalArguments("integrated", null, "", ["/bin/app", "--flag"], null), ShellKind.Bash));
    }

    [Fact]
    public void ArgumentsWrittenForTheShellAreLeftAsTheyAre()
    {
        var request = new RunInTerminalArguments("integrated", null, "/work", ["./app", ">", "out.txt", "$HOME"], null, ArgsCanBeInterpretedByShell: true);
        Assert.Equal("cd /work && ./app > out.txt $HOME", DebugTerminal.CommandLine(request, ShellKind.Bash));
        Assert.Equal("cd /work && ./app '>' out.txt '$HOME'", DebugTerminal.CommandLine(request with { ArgsCanBeInterpretedByShell = false }, ShellKind.Bash));
    }

    [Fact]
    public void TheWindowsShellsGetTheirOwnWaysOfSayingTheSame()
    {
        var request = new RunInTerminalArguments("integrated", null, @"C:\Users\me\my project", [@"C:\Program Files\Python\python.exe", "main.py"], Env);
        Assert.Equal(@"cd 'C:\Users\me\my project'; $env:PYTHONIOENCODING='utf-8'; $env:MODE='it''s on'; Remove-Item Env:\OLD -ErrorAction SilentlyContinue; & 'C:\Program Files\Python\python.exe' main.py",
            DebugTerminal.CommandLine(request, ShellKind.PowerShell));
        Assert.Equal("""cd /d "C:\Users\me\my project" && set "PYTHONIOENCODING=utf-8" && set "MODE=it's on" && set "OLD=" && "C:\Program Files\Python\python.exe" main.py""",
            DebugTerminal.CommandLine(request, ShellKind.Cmd));
    }

    [Fact]
    public void ARequestWithNoProgramIsRefused() =>
        Assert.Throws<DapException>(() => DebugTerminal.CommandLine(new RunInTerminalArguments("integrated", null, "/work", [], null), ShellKind.Bash));
}

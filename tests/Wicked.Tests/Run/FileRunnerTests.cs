using Wicked.App.Tasks;
using Wicked.Core.Debug;
using Wicked.Core.Run;
using Wicked.Core.Tasks;
using Wicked.Core.Terminal;
using Wicked.Tests.Tasks;

namespace Wicked.Tests.Run;

/// <summary>"Run Current File": the command line for each kind of file, and how each shell is given it.</summary>
public sealed class FileRunnerTests
{
    private static string[][] Steps(FileRunPlan plan) => [.. plan.Steps.Select(s => s.ToArray())];

    [Theory]
    [InlineData("hello.py", "python", false, "python3")]
    [InlineData("hello.py", "python", true, "python")]
    [InlineData("hello.js", "javascript", false, "node")]
    [InlineData("hello.ts", "typescript", false, "node")]
    [InlineData("hello.sh", "shellscript", false, "bash")]
    [InlineData("hello.rb", null, false, "ruby")]
    [InlineData("Hello.java", null, false, "java")]
    public void AScriptRunsWithItsInterpreter(string name, string? language, bool windows, string program)
    {
        using var box = new Sandbox();
        var file = box.Write(name, "");
        var plan = FileRunner.Plan(file, language, box.Root, windows)!;
        Assert.Equal([[program, file]], Steps(plan));
    }

    [Fact]
    public void TheNewestSdkBesideTheDotnetOnThePathIsFound()
    {
        using var box = new Sandbox();
        var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        box.Write(Path.Combine("net", name), "");
        foreach (var version in new[] { "9.0.300", "10.0.112", "11.0.100-rc.1", "notes" }) Directory.CreateDirectory(box.Path_(Path.Combine("net", "sdk", version)));
        Directory.CreateDirectory(box.Path_("empty"));
        Assert.Equal(new Version(11, 0, 100), InstalledSdks.Dotnet(string.Join(Path.PathSeparator, box.Path_("empty"), box.Path_("net"))));
        Assert.Null(InstalledSdks.Dotnet(box.Path_("empty")));
        Assert.Null(InstalledSdks.Dotnet(null));
    }

    [Fact]
    public void ACSharpFileRunsItsProjectOrOnItsOwn()
    {
        using var box = new Sandbox();
        var project = box.Write(Path.Combine("app", "App.csproj"), "<Project />");
        var inProject = box.Write(Path.Combine("app", "src", "Program.cs"), "");
        var alone = box.Write(Path.Combine("scripts", "tool.cs"), "");
        Assert.Equal([["dotnet", "run", "--project", project]], Steps(FileRunner.Plan(inProject, "csharp", box.Root, false)!));
        // .NET 10 runs a lone .cs file (dotnet run app.cs).
        Assert.Equal([["dotnet", "run", alone]], Steps(FileRunner.Plan(alone, "csharp", box.Root, false)!));
    }

    [Fact]
    public void ARustFileRunsItsCargoProjectAndAloneHasNoWay()
    {
        using var box = new Sandbox();
        var manifest = box.Write(Path.Combine("crate", "Cargo.toml"), "[package]\nname = \"c\"\n");
        var main = box.Write(Path.Combine("crate", "src", "main.rs"), "");
        var alone = box.Write("loose.rs", "");
        Assert.Equal([["cargo", "run", "--manifest-path", manifest]], Steps(FileRunner.Plan(main, "rust", box.Root, false)!));
        Assert.Null(FileRunner.Plan(alone, "rust", box.Root, false));
    }

    [Fact]
    public void ACFileIsCompiledThenRun()
    {
        using var box = new Sandbox();
        var file = box.Write("main.c", "");
        var output = Path.Combine(box.Root, "main");
        Assert.Equal([["cc", "-g", file, "-o", output], [output]], Steps(FileRunner.Plan(file, "c", box.Root, false)!));
    }

    /// <summary>A C program is seldom one file: compiled alone, the file with main does not link.</summary>
    [Fact]
    public void ACProgramInSeveralFilesIsCompiledAsOne()
    {
        using var box = new Sandbox();
        var main = box.Write("main.c", "#include \"cart.h\"\n\nint main(void) {\n    return total();\n}\n");
        var cart = box.Write("cart.c", "#include \"cart.h\"\n\nint total(void) { return extra(); }\n");
        var extra = box.Write("extra.c", "int extra(void) { return 0; }\n");
        box.Write("cart.h", "int total(void);\nint extra(void);\n");
        box.Write("notes.cpp", "int another() { return 1; }\n"); // another language's file is not a part of a C program
        var output = Path.Combine(box.Root, "main");

        // From the file with main: the other sources of the folder with it.
        Assert.Equal([["cc", "-g", main, cart, extra, "-o", output], [output]], Steps(FileRunner.Plan(main, "c", box.Root, false)!));
        // From one of its parts: the same program, named after the file with main.
        Assert.Equal([["cc", "-g", main, cart, extra, "-o", output], [output]], Steps(FileRunner.Plan(cart, "c", box.Root, false)!));

        // A second program in the folder (main on a line of its own, its type on the line above) stays out of the first,
        // and builds alone with the folder's parts.
        var tool = box.Write("tool.c", "#include \"cart.h\"\n\nint\nmain (int argc, char **argv)\n{\n  return total();\n}\n");
        Assert.Equal([["cc", "-g", main, cart, extra, "-o", output], [output]], Steps(FileRunner.Plan(main, "c", box.Root, false)!));
        Assert.Equal([["cc", "-g", tool, cart, extra, "-o", Path.Combine(box.Root, "tool")], [Path.Combine(box.Root, "tool")]], Steps(FileRunner.Plan(tool, "c", box.Root, false)!));
        // With two programs beside it, a part does not say which one is meant: it is compiled by itself, as before.
        Assert.Equal([["cc", "-g", cart, "-o", Path.Combine(box.Root, "cart")], [Path.Combine(box.Root, "cart")]], Steps(FileRunner.Plan(cart, "c", box.Root, false)!));
    }

    [Theory]
    [InlineData("int main(void) {\n}\n", true)]
    [InlineData("int main (int argc, char *argv[])\n{\n}\n", true)]
    [InlineData("static void helper(void);\n\nint\nmain (void)\n{\n}\n", true)] // the type on the line above
    [InlineData("auto main() -> int { return 0; }\n", true)]
    [InlineData("    signed main()\n", true)]
    [InlineData("int total(void) { return 0; }\n", false)]
    [InlineData("int main_loop(void);\nint domain(void);\n", false)]
    [InlineData("// int main(void)\n", false)]
    [InlineData("void run(void) {\n    main();\n}\n", false)] // a call, not the function
    public void AFileWithAMainIsAProgramOfItsOwn(string source, bool isProgram) => Assert.Equal(isProgram, FileRunner.DefinesMain(source));

    [Fact]
    public void AFileWickedCannotRunHasNoPlan()
    {
        using var box = new Sandbox();
        Assert.Null(FileRunner.Plan(box.Write("notes.txt", ""), "plaintext", box.Root, false));
        Assert.Null(FileRunner.Plan(box.Write("data.json", ""), "json", box.Root, false));
    }

    private static readonly FileRunPlan Spaced = new([["python3", "/home/a b/it's.py"]], "python3");

    [Theory]
    [InlineData(ShellKind.Bash, "python3 '/home/a b/it'\\''s.py'")]
    [InlineData(ShellKind.Zsh, "python3 '/home/a b/it'\\''s.py'")]
    [InlineData(ShellKind.Fish, "python3 '/home/a b/it\\'s.py'")]
    [InlineData(ShellKind.PowerShell, "python3 '/home/a b/it''s.py'")]
    [InlineData(ShellKind.Cmd, "python3 \"/home/a b/it's.py\"")]
    public void EachShellGetsTheLineQuotedItsOwnWay(ShellKind shell, string expected) =>
        Assert.Equal(expected, FileRunner.Format(Spaced, shell));

    [Fact]
    public void ALaterStepRunsOnlyWhenTheOneBeforeSucceeded()
    {
        var plan = new FileRunPlan([["cc", "/src/my app.c", "-o", "/src/my app"], ["/src/my app"]], "cc");
        Assert.Equal("cc '/src/my app.c' -o '/src/my app' && '/src/my app'", FileRunner.Format(plan, ShellKind.Bash));
        // Windows PowerShell 5 has no &&; a quoted program needs the call operator.
        Assert.Equal("cc '/src/my app.c' -o '/src/my app'; if ($?) { & '/src/my app' }", FileRunner.Format(plan, ShellKind.PowerShell));
    }

    [Theory]
    [InlineData("python", "debugpy")]
    [InlineData("javascript", "pwa-node")]
    [InlineData("typescript", "pwa-node")]
    public void PythonAndJavaScriptDebugTheCurrentFileWithNoLaunchJson(string language, string type)
    {
        var file = LaunchFile.Parse(LaunchStarter.CurrentFile(language)!);
        var configuration = Assert.Single(file.Configurations);
        Assert.Equal(("Current File", type, "launch"), (configuration.Name, configuration.Type, configuration.Request));
        Assert.Equal("${file}", configuration.Properties["program"]!.GetValue<string>());
        Assert.Null(LaunchStarter.CurrentFile("rust"));
    }

    [Fact]
    public void TheLastResultSaysHowATaskEnded()
    {
        TaskProblem Error() => new("a.c", 1, 1, 1, 1, ProblemSeverity.Error, null, "bad", "cc");
        Assert.Equal("✓ build · 4.2 s", TasksHost.ResultText("build", new TaskRunResult(0, false, null, []), TimeSpan.FromSeconds(4.2)));
        Assert.Equal("✓ build · 12 s", TasksHost.ResultText("build", new TaskRunResult(0, false, null, []), TimeSpan.FromSeconds(12.7)));
        Assert.Equal("✗ build · 2 errors", TasksHost.ResultText("build", new TaskRunResult(1, false, null, [Error(), Error()]), TimeSpan.FromSeconds(1)));
        Assert.Equal("✗ build · exit code 3", TasksHost.ResultText("build", new TaskRunResult(3, false, null, []), TimeSpan.FromSeconds(1)));
        Assert.Equal("✗ build · could not run", TasksHost.ResultText("build", new TaskRunResult(null, false, "not found", []), TimeSpan.Zero));
        Assert.Null(TasksHost.ResultText("build", new TaskRunResult(null, true, null, []), TimeSpan.Zero));
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wicked.Core.Run;

namespace Wicked.Core.Debug;

/// <summary>A program that was built to be debugged, and the folder it starts in.</summary>
public sealed record BuiltProgram(string Program, string WorkingDirectory);

/// <summary>
/// "Debug Current File" for the languages that are compiled: the project the file belongs to (or the file on its own) is
/// built with debug information, and the program that came out starts under the debugger. Nothing is written into the
/// folder. <see cref="LaunchStarter.CurrentFile"/> has the languages that start straight from their source.
/// </summary>
public static class FileDebugger
{
    /// <summary>The debugger a compiled language uses, or null when the language is not one this class builds.</summary>
    public static DebugAdapterSpec? AdapterFor(string language) => language switch
    {
        "csharp" => DebugAdapterCatalog.ById("netcoredbg"),
        "rust" or "c" or "cpp" => DebugAdapterCatalog.ById("codelldb"),
        _ => null,
    };

    /// <summary>
    /// Builds the program <paramref name="file"/> belongs to. The build's own output goes to <paramref name="say"/>, a line
    /// at a time and from any thread. Throws a <see cref="LaunchException"/> with a sentence for the user when it does not work out.
    /// </summary>
    public static Task<BuiltProgram> BuildAsync(string file, string language, string? workspace, bool windows, Action<string> say, CancellationToken ct = default) => language switch
    {
        "csharp" => BuildDotnetAsync(file, workspace, say, ct),
        "rust" => BuildCargoAsync(file, workspace, say, ct),
        "c" or "cpp" => BuildNativeAsync(file, language, workspace, windows, say, ct),
        _ => throw new LaunchException($"Wicked cannot build {Path.GetFileName(file)}"),
    };

    /// <summary>
    /// The debuggers a compiled language can use in a folder on another machine or in a container, in order of preference:
    /// the ones that talk over their standard streams, which come back over the connection.
    /// </summary>
    public static IReadOnlyList<DebugAdapterSpec> AdaptersThere(string language) => language switch
    {
        "csharp" => [DebugAdapterCatalog.ById("netcoredbg")!],
        "rust" or "c" or "cpp" => [DebugAdapterCatalog.ById("gdb")!, DebugAdapterCatalog.ById("lldb-dap")!],
        _ => [],
    };

    /// <summary>The launch that debugs a built program; <paramref name="type"/> names the debugger when it is not the usual one.</summary>
    public static LaunchFile Launch(string name, string language, BuiltProgram built, string? type = null)
    {
        var configuration = new JsonObject
        {
            ["name"] = name,
            ["type"] = type ?? (language == "csharp" ? "coreclr" : "lldb"),
            ["request"] = "launch",
            ["program"] = Literal(built.Program),
            ["cwd"] = Literal(built.WorkingDirectory),
            ["args"] = new JsonArray(),
        };
        if (language == "csharp") configuration["console"] = "internalConsole";
        return LaunchFile.Parse(new JsonObject { ["version"] = "0.2.0", ["configurations"] = new JsonArray(configuration) }.ToJsonString());

        // A folder may be called "${file}": nothing in a path that is already whole is a variable.
        static string Literal(string path) => path.Contains("${", StringComparison.Ordinal) ? throw new LaunchException($"The debugger cannot start a program in a folder with \"${{\" in its name: {path}") : path;
    }

    private static async Task<BuiltProgram> BuildDotnetAsync(string file, string? workspace, Action<string> say, CancellationToken ct)
    {
        var project = Path.GetExtension(file).Equals(".csproj", StringComparison.OrdinalIgnoreCase) ? file : FileRunner.FindUp(file, workspace, "*.csproj");
        var target = project ?? file;
        var name = Path.GetFileNameWithoutExtension(target);
        var folder = Path.GetDirectoryName(target)!;
        await MustAsync("dotnet", ["build", target, "-c", "Debug", "--nologo", "-v", "minimal"], folder, say, say, $"{name} did not build. The errors are in the Debug Console.", ct).ConfigureAwait(false);
        var (path, type) = await EvaluateAsync(target, folder, null, ct).ConfigureAwait(false);
        if (path.Length == 0)
        {
            // A project for several frameworks has an output for each: the first one it names is debugged.
            var first = (await PropertyAsync(target, folder, "TargetFrameworks", null, ct).ConfigureAwait(false)).Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            (path, type) = await EvaluateAsync(target, folder, first, ct).ConfigureAwait(false);
        }

        if (!type.Equals("Exe", StringComparison.OrdinalIgnoreCase) && !type.Equals("WinExe", StringComparison.OrdinalIgnoreCase))
            throw new LaunchException($"{name} is a library, so there is no program to start. Open a file of the program that uses it.");
        // What a build makes in a folder somewhere else stays there: it is not looked for in the copy.
        if (Remote.RemoteFolders.For(folder) is null && !File.Exists(path)) throw new LaunchException($"{name} was built, but the program is not at {path}");
        return new BuiltProgram(path, folder);
    }

    private static async Task<(string Path, string OutputType)> EvaluateAsync(string target, string folder, string? framework, CancellationToken ct) =>
        (await PropertyAsync(target, folder, "TargetPath", framework, ct).ConfigureAwait(false), await PropertyAsync(target, folder, "OutputType", framework, ct).ConfigureAwait(false));

    /// <summary>One property of a project as MSBuild works it out, which honors Directory.Build.props and the rest.</summary>
    private static async Task<string> PropertyAsync(string target, string folder, string property, string? framework, CancellationToken ct)
    {
        var lines = new List<string>();
        List<string> args = ["build", target, "-c", "Debug", $"-getProperty:{property}"];
        if (framework is not null) args.Add($"-p:TargetFramework={framework}");
        await MustAsync("dotnet", args, folder, lines.Add, _ => { }, $"The project {Path.GetFileName(target)} could not be read", ct).ConfigureAwait(false);
        return string.Concat(lines).Trim();
    }

    private static async Task<BuiltProgram> BuildCargoAsync(string file, string? workspace, Action<string> say, CancellationToken ct)
    {
        var manifest = Path.GetFileName(file) == "Cargo.toml" ? file : FileRunner.FindUp(file, workspace, "Cargo.toml")
            ?? throw new LaunchException($"{Path.GetFileName(file)} is not part of a Cargo project, so it cannot be built");
        var folder = Path.GetDirectoryName(manifest)!;
        string? program = null;
        // Messages for programs come on standard output, one JSON object a line; the ones for people come on standard error.
        await MustAsync("cargo", ["build", "--manifest-path", manifest, "--message-format=json-render-diagnostics"], folder, line => program = ExecutableIn(line) ?? program, say,
            "The program did not build. The errors are in the Debug Console.", ct).ConfigureAwait(false);
        return program is null ? throw new LaunchException("This Cargo project is a library, so there is no program to start") : new BuiltProgram(program, folder);
    }

    /// <summary>The program a line of cargo's output says it built, or null.</summary>
    internal static string? ExecutableIn(string line)
    {
        if (!line.StartsWith('{')) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.TryGetProperty("executable", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<BuiltProgram> BuildNativeAsync(string file, string language, string? workspace, bool windows, Action<string> say, CancellationToken ct)
    {
        var plan = FileRunner.Plan(file, language, workspace, windows)!;
        var folder = Path.GetDirectoryName(file)!;
        var compile = plan.Steps[0];
        await MustAsync(compile[0], [.. compile.Skip(1)], folder, say, say, $"{Path.GetFileName(file)} did not compile. The errors are in the Debug Console.", ct).ConfigureAwait(false);
        return new BuiltProgram(plan.Steps[1][0], folder);
    }

    private static async Task MustAsync(string program, IReadOnlyList<string> args, string folder, Action<string> output, Action<string> errors, string failure, CancellationToken ct)
    {
        var info = new ProcessStartInfo(program) { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        // A build server left behind would hold the pipes open, and the wait below with them.
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        // In a folder that is somewhere else the build runs there, on the files as they are here now; what it prints names
        // the folder as it is called here.
        await Remote.RemoteFolders.SettleAsync(folder, ct).ConfigureAwait(false);
        var remote = Remote.RemoteFolders.Redirect(info);
        using var process = new Process { StartInfo = info };
        var gate = new Lock();
        void Hear(Action<string> to, string? line)
        {
            if (line is null) return;
            lock (gate) to(remote?.TextHere(line) ?? line);
        }

        process.OutputDataReceived += (_, e) => Hear(output, e.Data);
        process.ErrorDataReceived += (_, e) => Hear(errors, e.Data);
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new LaunchException(program == "dotnet" ? "Building a C# program needs the .NET SDK, which was not found" : $"Building this program needs {program}, which was not found", ex);
        }

        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            Remote.RemoteFolders.Ended(info);
            throw;
        }

        // The other side's shell answers 127 for a program it does not have.
        if (remote is not null && process.ExitCode == 127) throw new LaunchException($"Building this program needs {program}, which was not found on {remote.Place.Target}");
        if (process.ExitCode != 0) throw new LaunchException(failure);
    }
}

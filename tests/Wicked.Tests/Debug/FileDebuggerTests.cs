using Wicked.Core.Debug;
using Wicked.Core.Run;
using Wicked.Tests.Tasks;

namespace Wicked.Tests.Debug;

/// <summary>"Debug Current File" for compiled languages: the real tools build a small program, and what comes out is what the debugger is given.</summary>
public sealed class FileDebuggerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Project(string type, string more = "") =>
        $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>{type}</OutputType><TargetFramework>net10.0</TargetFramework>{more}</PropertyGroup></Project>";

    /// <summary>A folder of its own: the repository's build settings stop at its edge.</summary>
    internal static void Isolate(Sandbox box)
    {
        box.Write("Directory.Build.props", "<Project />");
        box.Write("Directory.Build.targets", "<Project />");
        box.Write("Directory.Packages.props", "<Project />");
    }

    [Fact]
    public async Task ACSharpFileIsBuiltAsItsProjectAndTheProjectsOwnOutputIsStarted()
    {
        using var box = new Sandbox();
        Isolate(box);
        box.Write(Path.Combine("app", "App.csproj"), Project("Exe", "<AssemblyName>renamed</AssemblyName>"));
        var file = box.Write(Path.Combine("app", "src", "Program.cs"), "System.Console.WriteLine(1);\n");
        var said = new List<string>();
        var built = await FileDebugger.BuildAsync(file, "csharp", box.Root, OperatingSystem.IsWindows(), said.Add, Ct);
        Assert.Equal("renamed.dll", Path.GetFileName(built.Program));
        Assert.True(File.Exists(built.Program));
        Assert.Equal(box.Path_("app"), built.WorkingDirectory);

        var launch = FileDebugger.Launch("renamed", "csharp", built).Configurations.Single();
        Assert.Equal(("renamed", "coreclr", "launch"), (launch.Name, launch.Type, launch.Request));
        Assert.Equal(built.Program, (string?)launch.Properties["program"]);
    }

    [Fact]
    public async Task AProgramThatDoesNotCompileSaysSoAndItsErrorsAreInTheOutput()
    {
        using var box = new Sandbox();
        Isolate(box);
        box.Write("App.csproj", Project("Exe"));
        var file = box.Write("Program.cs", "int x = \"text\";\n");
        var said = new List<string>();
        var ex = await Assert.ThrowsAsync<LaunchException>(() => FileDebugger.BuildAsync(file, "csharp", box.Root, OperatingSystem.IsWindows(), said.Add, Ct));
        Assert.Equal("App did not build. The errors are in the Debug Console.", ex.Message);
        Assert.Contains(said, l => l.Contains("CS0029", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALibraryHasNoProgramToStart()
    {
        using var box = new Sandbox();
        Isolate(box);
        box.Write("Lib.csproj", Project("Library"));
        var file = box.Write("Thing.cs", "public class Thing;\n");
        var ex = await Assert.ThrowsAsync<LaunchException>(() => FileDebugger.BuildAsync(file, "csharp", box.Root, OperatingSystem.IsWindows(), _ => { }, Ct));
        Assert.StartsWith("Lib is a library", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACFileIsCompiledWithDebugInformation()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || !File.Exists("/usr/bin/cc"), "a C compiler");
        using var box = new Sandbox();
        var file = box.Write("hello.c", "int main(void) { return 0; }\n");
        var built = await FileDebugger.BuildAsync(file, "c", box.Root, false, _ => { }, Ct);
        Assert.Equal(box.Path_("hello"), built.Program);
        Assert.True(File.Exists(built.Program));
        Assert.Equal("lldb", FileDebugger.Launch("hello", "c", built).Configurations.Single().Type);
    }

    [Theory]
    [InlineData("""{"reason":"compiler-artifact","executable":"/x/target/debug/app"}""", "/x/target/debug/app")]
    [InlineData("""{"reason":"compiler-artifact","executable":null}""", null)]
    [InlineData("   Compiling app v0.1.0", null)]
    [InlineData("{ not json", null)]
    public void TheProgramIsReadFromCargosMessages(string line, string? program) => Assert.Equal(program, FileDebugger.ExecutableIn(line));

    [Fact]
    public void AFoldersProgramIsTheNearestProjectThatIsOne()
    {
        using var box = new Sandbox();
        Assert.Null(FileRunner.ProjectOf(box.Root));
        var cargo = box.Write("Cargo.toml", "[package]\nname = \"a\"\n");
        Assert.Equal(cargo, FileRunner.ProjectOf(box.Root));
        box.Write(Path.Combine("a", "Lib.csproj"), Project("Library"));
        box.Write(Path.Combine("bin", "Old.csproj"), Project("Exe"));
        var app = box.Write(Path.Combine("src", "app", "App.csproj"), Project("Exe"));
        Assert.Equal(app, FileRunner.ProjectOf(box.Root));
    }

    [Fact]
    public async Task WithoutPipThePythonDebuggerComesFromThePackageIndexAndAWrongDownloadIsRefused()
    {
        using var box = new Sandbox();
        using var made = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(made, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        await using (var entry = zip.CreateEntry("debugpy/__init__.py").Open())
        {
            await entry.WriteAsync("x = 1\n"u8.ToArray(), Ct);
        }

        var wheel = made.ToArray();
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(wheel));
        HttpResponseMessage Answer(Uri uri) => uri.AbsolutePath == "/pypi/debugpy/json"
            ? new HttpResponseMessage { Content = new StringContent($$$"""
                {"urls":[{"filename":"debugpy-1-cp314-cp314-linux.whl","url":"http://index/other","digests":{"sha256":"0"}},
                         {"filename":"debugpy-1-py2.py3-none-any.whl","url":"http://index/any.whl","digests":{"sha256":"{{{hash}}}"}}]}
                """) }
            : new HttpResponseMessage { Content = new ByteArrayContent(wheel) };
        using var http = new HttpClient(new Web.WebReaderTests.FakeWeb(Answer));
        var installer = new DebugAdapterInstaller(http, box.Root, packageIndex: new Uri("http://index/"));
        var spec = DebugAdapterCatalog.ById("debugpy")!;
        var folder = box.Path_("debugpy");
        Directory.CreateDirectory(folder);
        await installer.FromPackageIndexAsync(spec, folder, null, Ct);
        Assert.True(File.Exists(Path.Combine(folder, "lib", "debugpy", "__init__.py")));
        Assert.Equal(["lib"], Directory.GetFileSystemEntries(folder).Select(Path.GetFileName));

        Directory.Delete(Path.Combine(folder, "lib"), recursive: true);
        wheel[^1] ^= 1;
        await Assert.ThrowsAsync<Wicked.Core.Lsp.ServerInstallException>(() => installer.FromPackageIndexAsync(spec, folder, null, Ct));
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }
}

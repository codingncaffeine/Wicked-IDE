using Wicked.Core.Lsp;

namespace Wicked.Tests.Lsp;

/// <summary>
/// A JavaScript or TypeScript project gets the server that fits its own TypeScript: from version 7 the package is its own
/// language server, earlier versions are served through their tsserver, and a program of the wrong generation that happens
/// to be on the PATH is not mistaken for one.
/// </summary>
public sealed class ProjectServerTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "wk-ts-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly string _servers;
    private readonly string _path;

    public ProjectServerTests()
    {
        _servers = Path.Combine(_base, "servers");
        _path = Path.Combine(_base, "path");
        Directory.CreateDirectory(_servers);
        Directory.CreateDirectory(_path);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_base, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>The name a program file has on this system (npm writes .cmd launchers on Windows).</summary>
    private static string Exe(string path) => OperatingSystem.IsWindows() ? path + ".cmd" : path;

    private static string Touch(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        return path;
    }

    /// <summary>A copy of the typescript package in <paramref name="folder"/>'s node_modules, with its program in .bin.</summary>
    private static string TypeScript(string folder, string version)
    {
        var package = Path.Combine(folder, "node_modules", "typescript");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "package.json"), $$"""{ "name": "typescript", "version": "{{version}}" }""");
        Touch(Path.Combine(package, "bin", "tsc"));
        return Touch(Exe(Path.Combine(folder, "node_modules", ".bin", "tsc")));
    }

    /// <summary>A server as Wicked installs it: a launcher in its own folder's bin.</summary>
    private string Installed(string id, string program) => Touch(Exe(Path.Combine(_servers, id, "bin", program)));

    private string Project(string name = "project")
    {
        var root = Path.Combine(_base, name);
        Directory.CreateDirectory(root);
        return root;
    }

    private LanguageServerHost Host(string root) =>
        new(root, new ServerLocator(_servers, name => name == "PATH" ? _path : null), Path.Combine(_base, "logs"));

    [Fact]
    public async Task AProjectOnTypeScript7UsesItsOwnCompilerAsTheServer()
    {
        var root = Project();
        var own = TypeScript(root, "7.1.2");
        Installed("typescript", "tsc");
        Installed("typescript-language-server", "typescript-language-server");
        await using var host = Host(root);
        foreach (var language in new[] { "typescript", "typescriptreact", "javascript", "javascriptreact" })
        {
            var pick = host.Pick(language)!.Value;
            Assert.Equal("typescript", pick.Spec.Id);
            Assert.Equal(own, pick.Command!.Executable);
            Assert.Equal(["--lsp", "--stdio"], pick.Command.Arguments);
        }
    }

    [Fact]
    public async Task AProjectOnAnEarlierTypeScriptKeepsTheServerThatSpeaksToItsTsserver()
    {
        var root = Project();
        TypeScript(root, "5.9.3");
        Installed("typescript", "tsc");
        await using (var missing = Host(root))
        {
            // Not installed yet: it is this server that is asked for, not the one a newer project would get.
            var pick = missing.Pick("typescript")!.Value;
            Assert.Equal("typescript-language-server", pick.Spec.Id);
            Assert.Null(pick.Command);
            Assert.Contains("typescript@6", pick.Spec.Package, StringComparison.Ordinal);
        }

        var server = Installed("typescript-language-server", "typescript-language-server");
        await using var host = Host(root);
        var found = host.Pick("typescript")!.Value;
        Assert.Equal("typescript-language-server", found.Spec.Id);
        Assert.Equal(server, found.Command!.Executable);
        Assert.Equal(["--stdio"], found.Command.Arguments);
    }

    [Fact]
    public async Task AProjectWithoutTypeScriptGetsTheOneWickedInstalls()
    {
        var root = Project();
        Installed("typescript-language-server", "typescript-language-server");
        await using (var missing = Host(root))
        {
            // The older server alone is no answer here: it has no TypeScript of the project's to speak to.
            var pick = missing.Pick("javascript")!.Value;
            Assert.Equal("typescript", pick.Spec.Id);
            Assert.Null(pick.Command);
            Assert.Equal("typescript", pick.Spec.Package);
        }

        var wicked = Installed("typescript", "tsc");
        await using var host = Host(root);
        var found = host.Pick("javascript")!.Value;
        Assert.Equal("typescript", found.Spec.Id);
        Assert.Equal(wicked, found.Command!.Executable);
    }

    [Fact]
    public async Task ACompilerOnThePathCountsOnlyWhenItIsItsOwnServer()
    {
        var root = Project();

        // A system-wide TypeScript 5: its tsc goes by the right name and cannot be the server.
        var global = Path.Combine(_base, "global");
        string OnPath(string version)
        {
            if (OperatingSystem.IsWindows())
            {
                // npm's layout on Windows: the launcher beside node_modules.
                TypeScript(_path, version);
                File.Copy(Exe(Path.Combine(_path, "node_modules", ".bin", "tsc")), Exe(Path.Combine(_path, "tsc")), overwrite: true);
                return Exe(Path.Combine(_path, "tsc"));
            }

            // Elsewhere: a link in a bin folder to the program inside lib/node_modules.
            TypeScript(Path.Combine(global, "lib"), version);
            var link = Path.Combine(_path, "tsc");
            File.Delete(link);
            File.CreateSymbolicLink(link, Path.Combine(global, "lib", "node_modules", "typescript", "bin", "tsc"));
            return link;
        }

        OnPath("5.9.3");
        await using (var old = Host(root))
        {
            var pick = old.Pick("typescript")!.Value;
            Assert.Equal("typescript", pick.Spec.Id);
            Assert.Null(pick.Command);
        }

        var seven = OnPath("7.1.2");
        await using var host = Host(root);
        var found = host.Pick("typescript")!.Value;
        Assert.Equal("typescript", found.Spec.Id);
        Assert.Equal(seven, found.Command!.Executable);
        Assert.Equal(["--lsp", "--stdio"], found.Command.Arguments);
    }

    [Fact]
    public async Task AFolderInsideALargerProjectFindsThePackageWhereNodeWould()
    {
        // packages/app is opened; TypeScript is installed once, at the top.
        var top = Project("repo");
        var own = TypeScript(top, "7.0.2");
        var app = Path.Combine(top, "packages", "app");
        Directory.CreateDirectory(app);
        await using var host = Host(app);
        var pick = host.Pick("typescript")!.Value;
        Assert.Equal("typescript", pick.Spec.Id);
        Assert.Equal(own, pick.Command!.Executable);
    }

    [Fact]
    public void AVersionIsReadFromThePackageItBelongsTo()
    {
        var root = Project();
        TypeScript(root, "6.0.3");
        Assert.Equal(6, NpmPackages.Nearest(root, "typescript")!.Value.Major);
        Assert.Null(NpmPackages.Nearest(root, "not-there"));

        // Another package's folder that only looks like it, and a package.json that is not JSON, answer nothing.
        var other = Path.Combine(root, "node_modules", "other");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "package.json"), """{ "name": "something-else", "version": "9.0.0" }""");
        Assert.Null(NpmPackages.Nearest(root, "other"));
        File.WriteAllText(Path.Combine(other, "package.json"), "{ not json");
        Assert.Null(NpmPackages.Nearest(root, "other"));
    }
}

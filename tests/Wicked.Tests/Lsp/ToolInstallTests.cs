using Wicked.Core.Lsp;

namespace Wicked.Tests.Lsp;

/// <summary>
/// A language server that is a .NET tool: when its newest version needs a newer .NET than the SDK on the PC, the newest
/// one that this SDK can install is taken, and the user gets code help instead of an error about a settings file.
/// </summary>
public sealed class ToolInstallTests
{
    private static readonly string[] Released = ["0.26.0", "0.27.0", "0.28.0", "0.29.0", "0.30.0-beta.1", "0.30.0"];

    private static (Func<string?, Task> Install, List<string> Tried) Installs(Func<string?, bool> works)
    {
        var tried = new List<string>();
        return (version =>
        {
            tried.Add(version ?? "newest");
            return works(version) ? Task.CompletedTask : Task.FromException(new ServerInstallException("dotnet failed (exit 1); the Output panel has its messages"));
        }, tried);
    }

    [Fact]
    public async Task TheNewestVersionIsTakenWhenItInstalls()
    {
        var (install, tried) = Installs(_ => true);
        var listed = false;
        var version = await LanguageServerInstaller.InstallToolAsync("csharp-ls", install, () =>
        {
            listed = true;
            return Task.FromResult<IReadOnlyList<string>>(Released);
        }, null);
        Assert.Null(version);
        Assert.Equal(["newest"], tried);
        Assert.False(listed, "the versions were asked for although the newest installed");
    }

    [Fact]
    public async Task WhenTheNewestDoesNotInstallTheNewestEarlierOneThatDoesIsTakenAndSaid()
    {
        // 0.29 and 0.30 are made for a .NET this PC does not have.
        var (install, tried) = Installs(v => v is "0.28.0" or "0.27.0" or "0.26.0");
        var said = new List<string>();
        var version = await LanguageServerInstaller.InstallToolAsync("csharp-ls", install, () => Task.FromResult<IReadOnlyList<string>>(Released), new Collect(said));
        Assert.Equal("0.28.0", version);
        // Newest first; the newest itself is not tried twice, and a test version is never tried.
        Assert.Equal(["newest", "0.29.0", "0.28.0"], tried);
        Assert.Equal("Installed csharp-ls 0.28.0, the newest version that the .NET SDK on this PC can install.", said[^1]);
        Assert.Contains(said, line => line == "The newest csharp-ls did not install on the .NET SDK on this PC. Trying 0.29.0.");
    }

    [Fact]
    public async Task WhenNoVersionInstallsTheErrorSaysWhatMayBeNeeded()
    {
        var (install, tried) = Installs(_ => false);
        var many = Enumerable.Range(1, 30).Select(i => $"0.{i}.0").ToList();
        var ex = await Assert.ThrowsAsync<ServerInstallException>(() => LanguageServerInstaller.InstallToolAsync("csharp-ls", install, () => Task.FromResult<IReadOnlyList<string>>(many), null));
        Assert.Contains("newer .NET SDK", ex.Message, StringComparison.Ordinal);
        // Not every version ever released: the newest, then a few before it.
        Assert.Equal(1 + LanguageServerInstaller.EarlierVersionsTried, tried.Count);
        Assert.Equal(["newest", "0.29.0", "0.28.0"], tried.Take(3));
    }

    [Fact]
    public async Task WhenTheVersionsCannotBeListedTheFirstErrorStands()
    {
        var (install, tried) = Installs(_ => false);
        var ex = await Assert.ThrowsAsync<ServerInstallException>(() => LanguageServerInstaller.InstallToolAsync("csharp-ls", install, () => Task.FromException<IReadOnlyList<string>>(new HttpRequestException("no network")), null));
        Assert.Equal("dotnet failed (exit 1); the Output panel has its messages", ex.Message);
        Assert.Equal(["newest"], tried);
    }

    private sealed class Collect(List<string> lines) : IProgress<string>
    {
        public void Report(string value) => lines.Add(value);
    }
}

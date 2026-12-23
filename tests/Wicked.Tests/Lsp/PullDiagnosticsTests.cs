using System.Collections.Concurrent;
using Wicked.Core.Lsp;

namespace Wicked.Tests.Lsp;

/// <summary>
/// A server of the newer kind: it sends no problems by itself, so the client asks (when a document opens, after it or
/// another open one changes, again when the server was not ready), and it leaves watching the disk to the editor, so the
/// client passes on the file changes the server registered for. The server is the scripted one of the test adapter.
/// </summary>
public sealed class PullDiagnosticsTests : IDisposable
{
    private readonly TempProfile _profile = new();
    private readonly string _root;

    public PullDiagnosticsTests()
    {
        _root = Path.Combine(_profile.Root, "project");
        Directory.CreateDirectory(_root);
    }

    public void Dispose() => _profile.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static string Dotnet
    {
        get
        {
            var root = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
            var dotnet = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            return File.Exists(dotnet) ? dotnet : "dotnet";
        }
    }

    internal static string Fake => Path.Combine(AppContext.BaseDirectory, "Wicked.FakeAdapter.dll");

    /// <summary>The client on the scripted server, and every diagnostics report it raises, in order, by document.</summary>
    private async Task<(LanguageClient Client, Func<string, Func<PublishDiagnosticsParams, bool>, Task<PublishDiagnosticsParams>> Next)> StartAsync(params string[] flags)
    {
        var client = await LanguageClient.StartAsync(new LanguageServerCommand(Dotnet, ["exec", Fake, "--lsp", .. flags]), _root, Path.Combine(_profile.Root, "scripted.log"), Ct);
        var seen = new ConcurrentQueue<PublishDiagnosticsParams>();
        var arrived = new SemaphoreSlim(0);
        client.PulledDiagnostics += (_, d) =>
        {
            seen.Enqueue(d);
            arrived.Release();
        };

        // The next report for a document that fits: reports that do not fit (an older state, another document) are passed over.
        async Task<PublishDiagnosticsParams> Next(string uri, Func<PublishDiagnosticsParams, bool> fits)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            var passed = new List<string>();
            try
            {
                while (true)
                {
                    await arrived.WaitAsync(limit.Token);
                    if (!seen.TryDequeue(out var report)) continue;
                    if (report.Uri == uri && fits(report)) return report;
                    passed.Add($"{Path.GetFileName(report.Uri)} v{report.Version}: [{string.Join("; ", report.Diagnostics.Select(d => d.Message))}]");
                }
            }
            catch (OperationCanceledException)
            {
                throw new Xunit.Sdk.XunitException($"No fitting report for {Path.GetFileName(uri)} in 20 s. Reports seen: {string.Join(" | ", passed)}");
            }
        }

        return (client, Next);
    }

    private string Uri(string name) => LspPaths.ToUri(Path.Combine(_root, name));

    private static string Messages(PublishDiagnosticsParams report) => string.Join("; ", report.Diagnostics.Select(d => d.Message));

    [Fact]
    public async Task ProblemsAreAskedForWhenADocumentOpensAndAfterItChanges()
    {
        var (client, next) = await StartAsync();
        await using var _ = client;
        Assert.True(client.PullsDiagnostics);
        Assert.Equal("scripted", client.ServerName);

        var a = Uri("a.txt");
        client.Open(a, "plaintext", 1, "fine\nthis is an ERROR\n");
        var first = await next(a, r => r.Diagnostics.Count > 0);
        Assert.Equal("line 2 says ERROR", Messages(first));
        Assert.Equal(1, first.Version);
        Assert.Equal((1, 11), (first.Diagnostics[0].Range.Start.Line, first.Diagnostics[0].Range.Start.Character));

        // Fixed: the client asks again by itself, and the answer is for the new version.
        client.Change(a, 2, [], () => "fine\nfine\n");
        var fixedNow = await next(a, r => r.Version == 2);
        Assert.Empty(fixedNow.Diagnostics);

        client.Change(a, 3, [], () => "ERROR\nERROR\n");
        Assert.Equal("line 1 says ERROR; line 2 says ERROR", Messages(await next(a, r => r.Version == 3)));
    }

    [Fact]
    public async Task AChangeInOneDocumentAsksAboutTheOthersToo()
    {
        var (client, next) = await StartAsync();
        await using var _ = client;
        var (a, b) = (Uri("a.txt"), Uri("b.txt"));
        client.Open(a, "plaintext", 1, "fine\n");
        client.Open(b, "plaintext", 1, "fine\n");
        Assert.Empty((await next(a, _ => true)).Diagnostics);

        // b breaks; nothing in a changed, but what is wrong in a did.
        client.Change(b, 2, [], () => "BROKEN\n");
        Assert.Equal("b.txt is BROKEN", Messages(await next(a, r => r.Diagnostics.Count > 0)));

        // b is closed: its own problems go at once, and a is asked about again.
        client.Change(b, 3, [], () => "ERROR and BROKEN\n");
        Assert.Equal("line 1 says ERROR", Messages(await next(b, r => r.Version == 3)));
        client.Close(b);
        Assert.Empty((await next(b, _ => true)).Diagnostics);
    }

    [Fact]
    public async Task AServerThatIsNotReadyYetIsAskedAgain()
    {
        var (client, next) = await StartAsync("--busy", "2");
        await using var _ = client;
        var a = Uri("a.txt");
        client.Open(a, "plaintext", 1, "ERROR\n");
        Assert.Equal("line 1 says ERROR", Messages(await next(a, r => r.Diagnostics.Count > 0)));
    }

    [Fact]
    public async Task FileChangesTheServerRegisteredForReachIt()
    {
        var (client, next) = await StartAsync();
        await using var _ = client;
        var a = Uri("a.txt");
        client.Open(a, "plaintext", 1, "fine\n");
        Assert.Empty((await next(a, _ => true)).Diagnostics);

        // The registration comes after the server is up.
        for (var i = 0; i < 200 && !client.WatchesFiles; i++) await Task.Delay(25, Ct);
        Assert.True(client.WatchesFiles, "the server's file watch was not registered");

        // A file of the kind it asked for is made, written and another one deleted; a file of another kind is none of its business.
        client.FileChanged(Path.Combine(_root, "sub", "made.note"), FileChangeType.Created);
        client.FileChanged(Path.Combine(_root, "sub", "made.note"), FileChangeType.Changed);
        client.FileChanged(Path.Combine(_root, "gone.note"), FileChangeType.Deleted);
        client.FileChanged(Path.Combine(_root, "other.txt"), FileChangeType.Created);
        client.FileChanged(Path.Combine(_profile.Root, "outside.note"), FileChangeType.Created);
        var told = await next(a, r => r.Diagnostics.Count >= 2);
        Assert.Equal(["file 1:made.note", "file 3:gone.note"], told.Diagnostics.Select(d => d.Message).Order());
    }

    [Fact]
    public async Task ProblemsSentAndProblemsAskedForStandSideBySide()
    {
        // A server that does both, for different problems: neither set may take the other's place.
        using var registered = LanguageServerCatalog.Register("test", new LanguageServerSpec("scripted-both", "Scripted", ["scripted-both-language"], ["wicked-no-such-program"], [], InstallKind.System));
        var commands = new Dictionary<string, IReadOnlyList<string>> { ["scripted-both"] = [Dotnet, "exec", Fake, "--lsp", "--push"] };
        await using var host = new LanguageServerHost(_root, new ServerLocator(Path.Combine(_profile.Root, "servers"), userCommands: commands), Path.Combine(_profile.Root, "logs"));
        var client = await host.ClientForAsync("scripted-both-language", Ct);
        Assert.NotNull(client);
        var a = Uri("a.txt");
        string Listed() => string.Join("; ", (host.DiagnosticsFor(a)?.Items ?? []).Select(d => d.Message).Order());
        async Task UntilAsync(string expected)
        {
            for (var i = 0; i < 400 && Listed() != expected; i++) await Task.Delay(25, Ct);
            Assert.Equal(expected, Listed());
        }

        client.Open(a, "plaintext", 1, "PUSHED\nERROR\n");
        await UntilAsync("line 1 was PUSHED; line 2 says ERROR");

        // The asked-for one is fixed: the sent one stays. Then the other way round.
        client.Change(a, 2, [], () => "PUSHED\nfine\n");
        await UntilAsync("line 1 was PUSHED");
        client.Change(a, 3, [], () => "fine\nERROR\n");
        await UntilAsync("line 2 says ERROR");

        // A file made on disk reaches the server through the host, and the problems asked for again show it.
        for (var i = 0; i < 200 && !client.WatchesFiles; i++) await Task.Delay(25, Ct);
        host.FileChanged(Path.Combine(_root, "new.note"), FileChangeType.Created);
        await UntilAsync("file 1:new.note; line 2 says ERROR");

        client.Change(a, 4, [], () => "fine\n");
        await UntilAsync("file 1:new.note");
    }

    [Theory]
    [InlineData("/work/app/**/*", "/work/app/src/main.ts", true)]
    [InlineData("/work/app/**/*", "/work/app/main.ts", true)]
    [InlineData("/work/app/**/*", "/work/other/main.ts", false)]
    [InlineData("**/*.{ts,tsx}", "/work/app/src/view.tsx", true)]
    [InlineData("**/*.{ts,tsx}", "/work/app/src/view.js", false)]
    [InlineData("**/package.json", "/work/app/package.json", true)]
    [InlineData("**/package.json", "/work/app/package.json.bak", false)]
    [InlineData("*.py", "/work/app/tools/run.py", true)]
    [InlineData("*.py", "/work/app/tools/run.pyc", false)]
    [InlineData("/work/app/*.toml", "/work/app/sub/Cargo.toml", false)]
    [InlineData("/work/app/src/**", "/work/app/src/a/b/c.rs", true)]
    [InlineData("**/[!.]*.rs", "/work/app/src/.hidden.rs", false)]
    [InlineData("**/te?t.c", "/work/app/test.c", true)]
    [InlineData("**/(a+b).txt", "/work/app/(a+b).txt", true)]
    public void AWatchPatternMatchesWholePaths(string glob, string path, bool matches) =>
        Assert.Equal(matches, LanguageClient.GlobToRegex(glob).IsMatch(path));
}

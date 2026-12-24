using System.Diagnostics;
using System.Text.Json;
using Wicked.Core.Git;
using Wicked.Core.Remote;
using Wicked.Core.Tasks;
using Wicked.Core.Terminal;

namespace Wicked.Tests.Remote;

/// <summary>A folder somewhere else: what is copied, what goes back, what is never overwritten, and where programs run.</summary>
public sealed class RemoteFolderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("me@box", "ssh://me@box", "box", 0, "")]
    [InlineData("ssh://me@box:2222/srv/app", "ssh://me@box:2222/srv/app", "app", 2222, "/srv/app")]
    [InlineData("podman://web/", "podman://web/", "web", 0, "/")]
    [InlineData("fe80::1", "ssh://fe80::1", "fe80::1", 0, "")]
    public void APlaceIsReadAndWritten(string text, string written, string name, int port, string root)
    {
        var place = RemotePlace.Parse(text)!;
        Assert.Equal((written, port, root), (place.ToString(), place.Port, place.Root));
        if (root.Length > 0) Assert.Equal(name, place.Name);
        Assert.Equal(place, RemotePlace.Parse(place.ToString()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-oProxyCommand=evil")]
    [InlineData("me@-oProxyCommand=evil")]
    [InlineData("ftp://box/x")]
    [InlineData("a b")]
    [InlineData("box:99999")]
    [InlineData("box;rm")]
    public void WhatIsNotAPlaceIsRefused(string text) => Assert.Null(RemotePlace.Parse(text));

    [Theory]
    [InlineData("a", "a", "b", true, SyncStep.Pull)]
    [InlineData("a", "b", "a", true, SyncStep.Push)]
    [InlineData("a", "b", "c", true, SyncStep.Conflict)]
    [InlineData("a", "b", "b", true, SyncStep.Same)]
    [InlineData(null, "a", "b", true, SyncStep.Conflict)]
    [InlineData(null, "a", null, true, SyncStep.Push)]
    [InlineData(null, null, "a", false, SyncStep.Pull)]
    [InlineData("a", null, "a", true, SyncStep.DeleteRemote)]
    [InlineData("a", null, "a", false, SyncStep.Pull)] // the copy is incomplete: nothing was deleted
    [InlineData("a", null, "b", true, SyncStep.Pull)] // changed there after it was deleted here
    [InlineData("a", "a", null, true, SyncStep.DeleteLocal)]
    [InlineData("a", "b", null, true, SyncStep.Push)]
    [InlineData("a", null, null, true, SyncStep.Forget)]
    public void ContentDecides(string? agreed, string? local, string? remote, bool sawItHere, SyncStep step) => Assert.Equal(step, SyncPlan.Decide(agreed, local, remote, sawItHere));

    [Theory]
    [InlineData("src/a b.txt", true)]
    [InlineData("../x", false)]
    [InlineData("a/../../x", false)]
    [InlineData("/etc/passwd", false)]
    [InlineData("a//b", false)]
    [InlineData("sub/.GIT/config", false)]
    [InlineData("a\\b", false)]
    [InlineData("a\tb", false)]
    public void PathsFromTheOtherSideAreChecked(string path, bool usable) => Assert.Equal(usable, SyncPlan.IsUsable(path));

    [Fact]
    public async Task BothSidesStayTheSame()
    {
        using var rig = new RemoteRig();
        rig.Sh("""
            printf 'one\n' > a.txt; mkdir -p 'sub dir/deep' empty node_modules/x logs
            printf 'two\n' > 'sub dir/deep/b c.txt'; printf 'x' > node_modules/x/i.js; printf 'x' > logs/l.txt
            printf 'logs/\n*.key\n' > .gitignore; printf 'secret' > my.key; printf '#!/bin/sh\n' > run.sh; chmod 750 run.sh
            ln -s a.txt link; ln a.txt hard
            """);
        await using var folder = await rig.OpenAsync();
        string Here(string path) => Path.Combine(folder.Local, path);
        Assert.Equal(("one\n", "two\n", "secret", "one\n"), (File.ReadAllText(Here("a.txt")), File.ReadAllText(Here("sub dir/deep/b c.txt")), File.ReadAllText(Here("my.key")), File.ReadAllText(Here("hard"))));
        Assert.True(Directory.Exists(Here("empty")));
        Assert.False(Directory.Exists(Here("node_modules")) || Directory.Exists(Here("logs")) || File.Exists(Here("link")));
        if (!OperatingSystem.IsWindows()) Assert.True((File.GetUnixFileMode(Here("run.sh")) & UnixFileMode.UserExecute) != 0);

        // From here: a change, a new file in a new folder, a deletion, an empty folder. The mode and the hard link stay.
        File.WriteAllText(Here("a.txt"), "one more\n");
        File.WriteAllText(Here("run.sh"), "#!/bin/sh\necho hi\n");
        Directory.CreateDirectory(Here("new/er"));
        File.WriteAllText(Here("new/er/$(touch x) 'q'.txt"), "n");
        File.Delete(Here("sub dir/deep/b c.txt"));
        Directory.Delete(Here("empty"));
        Directory.CreateDirectory(Here("bare"));
        await folder.SyncAsync(Ct);
        Assert.Equal("one more\none more\n-rwxr-x---\nn\nbare\n.gitignore\na.txt\nbare\nhard\nlink\nlogs\nmy.key\nnew\nnode_modules\nrun.sh\nsub dir\n",
            rig.Sh("cat a.txt hard; ls -l run.sh | cut -c1-10; cat new/er/*; echo; ls -d bare; ls -A | LC_ALL=C sort"));

        // From there.
        rig.Sh("printf 'theirs\\n' > a.txt; rm my.key; mkdir more; printf m > more/m.txt; rmdir bare; ls 'sub dir/deep' | wc -l");
        await folder.SyncAsync(Ct);
        Assert.Equal(("theirs\n", "m"), (File.ReadAllText(Here("a.txt")), File.ReadAllText(Here("more/m.txt"))));
        Assert.False(File.Exists(Here("my.key")) || Directory.Exists(Here("bare")));
        // The same length twice within one second is still a change.
        rig.Sh("printf 'THEIRS\\n' > a.txt");
        await folder.SyncAsync(Ct);
        await folder.SyncAsync(Ct);
        Assert.Equal("THEIRS\n", File.ReadAllText(Here("a.txt")));
        Assert.Empty(folder.Conflicts);
        Assert.Empty(rig.Sh("ls -d .wicked-* 2>/dev/null"));
    }

    [Fact]
    public async Task NothingChangedOnBothSidesIsOverwritten()
    {
        using var rig = new RemoteRig();
        rig.Sh("printf 'base\\n' > a.txt; printf 'base\\n' > b.txt");
        await using var folder = await rig.OpenAsync();
        var a = Path.Combine(folder.Local, "a.txt");
        var b = Path.Combine(folder.Local, "b.txt");
        File.WriteAllText(a, "mine\n");
        File.WriteAllText(b, "mine\n");
        rig.Sh("printf 'theirs\\n' > a.txt; printf 'theirs\\n' > b.txt");
        await folder.SyncAsync(Ct);
        await folder.SyncAsync(Ct);
        Assert.Equal(["a.txt", "b.txt"], folder.Conflicts);
        Assert.Equal(("mine\n", "theirs\n", "theirs\n"), (File.ReadAllText(a), rig.Sh("cat a.txt"), await folder.ReadThereAsync("a.txt", Ct)));
        await folder.ResolveAsync("a.txt", keepMine: true, Ct);
        await folder.ResolveAsync("b.txt", keepMine: false, Ct);
        Assert.Equal(("mine\n", "theirs\n"), (rig.Sh("cat a.txt"), File.ReadAllText(b)));
        await folder.SyncAsync(Ct);
        Assert.Empty(folder.Conflicts);
    }

    [Fact]
    public async Task ALostCopyNeverDeletesTheRealFiles()
    {
        using var rig = new RemoteRig();
        rig.Sh("i=0; while [ $i -lt 40 ]; do echo $i > f$i; i=$((i+1)); done");
        string local;
        var told = new List<string>();
        await using (var folder = await rig.OpenAsync())
        {
            local = folder.Local;
            folder.Told += told.Add;
            // Everything at once, while it is open: brought back.
            foreach (var file in Directory.GetFiles(local)) File.Delete(file);
            await folder.SyncAsync(Ct);
            await folder.SyncAsync(Ct);
            Assert.Equal((40, "40"), (Directory.GetFiles(local).Length, rig.Sh("ls | wc -l").Trim()));
            Assert.Contains("40 files disappeared", Assert.Single(told), StringComparison.Ordinal);
            // A file saved while the connection is down is sent the next time.
        }

        File.Delete(Path.Combine(local, "f1"));
        File.WriteAllText(Path.Combine(local, "f2"), "offline\n");
        await using (var again = await rig.OpenAsync())
        {
            Assert.Equal(("1\n", "offline\n", "40"), (File.ReadAllText(Path.Combine(local, "f1")), rig.Sh("cat f2"), rig.Sh("ls | wc -l").Trim()));
            // The copy itself gone is an error, not a deletion.
            Directory.Delete(local, true);
            await Assert.ThrowsAsync<RemoteException>(() => again.SyncAsync(Ct));
        }

        Assert.Equal("40", rig.Sh("ls | wc -l").Trim());
    }

    [Fact]
    public async Task WhatIsSavedWhileTheConnectionIsGoneIsSentWhenItIsBack()
    {
        Assert.SkipWhen(Environment.GetEnvironmentVariable("WICKED_REMOTE") is { Length: > 0 }, "only the stand-in can be taken away");
        using var rig = new RemoteRig();
        rig.Sh("printf 'one\\n' > a.txt; printf 'two\\n' > b.txt");
        await using var folder = await rig.OpenAsync();
        async Task Until(RemoteState state)
        {
            var waited = Stopwatch.StartNew();
            while (folder.State != state && waited.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(50, Ct);
            Assert.Equal(state, folder.State);
        }

        rig.Down(true);
        await Until(RemoteState.Lost);
        Assert.Contains("Connection refused", folder.Problem, StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(folder.Local, "a.txt"), "saved offline\n");
        rig.Sh("printf 'meanwhile\\n' > b.txt");
        folder.Nudge();
        await Task.Delay(500, Ct);
        Assert.Equal("one\n", rig.Sh("cat a.txt"));
        rig.Down(false);
        await Until(RemoteState.Connected);
        Assert.Equal(("saved offline\n", "meanwhile\n"), (rig.Sh("cat a.txt"), File.ReadAllText(Path.Combine(folder.Local, "b.txt"))));
    }

    [Fact]
    public async Task ALinkThereIsNotWrittenThrough()
    {
        using var rig = new RemoteRig();
        rig.Sh("printf 'outside\\n' > ../target.txt; ln -s ../target.txt link.txt; printf x > a.txt");
        await using var folder = await rig.OpenAsync();
        var told = new List<string>();
        folder.Told += told.Add;
        File.WriteAllText(Path.Combine(folder.Local, "link.txt"), "mine");
        await folder.SyncAsync(Ct);
        await folder.SyncAsync(Ct);
        Assert.Equal("outside\n", rig.Sh("cat ../target.txt"));
        Assert.Contains("link", Assert.Single(told), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileTooLargeToCopyIsLeftAlone()
    {
        using var rig = new RemoteRig();
        rig.Sh("printf 'x' > big.bin; printf 'x' > a.txt");
        await using var folder = await rig.OpenAsync();
        var big = Path.Combine(folder.Local, "big.bin");
        rig.Sh("head -c 17000000 /dev/zero > big.bin");
        await folder.SyncAsync(Ct);
        Assert.Equal((false, 1), (File.Exists(big), folder.LeftOut));
        File.WriteAllText(big, "mine");
        await folder.SyncAsync(Ct);
        await folder.SyncAsync(Ct);
        Assert.Equal(("17000000", "mine"), (rig.Sh("wc -c < big.bin").Trim(), File.ReadAllText(big)));
    }

    [Fact]
    public async Task ProgramsRunThereAndEndWhenTheyAreStopped()
    {
        using var rig = new RemoteRig();
        rig.Sh("printf 'x\\n' > a.txt");
        await using var folder = await rig.OpenAsync();
        Assert.Same(folder, RemoteFolders.For(Path.Combine(folder.Local, "a.txt")));
        Assert.Null(RemoteFolders.For(rig.Paths.Data));
        var a = Path.Combine(folder.Local, "a.txt");
        async Task<(int, string)> Run(string command, IReadOnlyDictionary<string, string>? env = null)
        {
            using var process = TaskProcess.Start(new ProcessSpec("/bin/sh", ["-c", command, "sh", a], folder.Local, env ?? new Dictionary<string, string>()));
            var lines = new List<string>();
            await foreach (var (text, _) in process.Lines.ReadAllAsync(Ct)) lines.Add(text);
            return (await process.WaitForExitAsync(), string.Join('\n', lines));
        }

        Assert.Equal((7, $"{rig.Place.Root}\n{rig.Place.Root}/a.txt\nit's on"), await Run("pwd; echo \"$1\"; echo \"$FEATURE\"; exit 7", new Dictionary<string, string> { ["FEATURE"] = "it's on" }));

        // Ending the program here ends what it started there.
        using var long_ = TaskProcess.Start(new ProcessSpec("/bin/sh", ["-c", "echo $$ > pid; sleep 300 & echo $! > pid2; echo up; wait"], folder.Local, new Dictionary<string, string>()));
        Assert.Equal("up", (await long_.Lines.ReadAsync(Ct)).Text);
        Assert.Equal("alive\n", rig.Sh("kill -0 $(cat pid) && kill -0 $(cat pid2) && echo alive"));
        long_.Terminate();
        var waited = Stopwatch.StartNew();
        while (rig.Sh("kill -0 $(cat pid) 2>/dev/null || kill -0 $(cat pid2) 2>/dev/null && echo alive").Length > 0 && waited.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(100, Ct);
        Assert.Equal("", rig.Sh("kill -0 $(cat pid) 2>/dev/null || kill -0 $(cat pid2) 2>/dev/null && echo alive"));
    }

    /// <summary>
    /// The Testing panel's service in a folder that is somewhere else: the project's own pytest, which is not copied here, is
    /// found and run there; its result file is written there, read here and removed; and a failure names the file as it is
    /// called here.
    /// </summary>
    [Fact]
    public async Task TestsAreFoundAndRunThere()
    {
        using var rig = new RemoteRig("shop");
        rig.Sh("""
            printf 'def test_total():\n    assert 1 + 1 == 2\n\ndef test_tax():\n    assert 6 == 7\n' > test_shop.py
            mkdir -p .venv/bin
            cat > .venv/bin/pytest <<'PYTEST'
            #!/bin/sh
            # pytest's stand-in: lists two tests, or "runs" them and writes the result file it was asked for.
            for a in "$@"; do case $a in --junitxml=*) xml=${a#--junitxml=};; esac; done
            case " $* " in *" --collect-only "*) printf 'test_shop.py::test_total\ntest_shop.py::test_tax\n\n2 tests collected in 0.01s\n'; exit 0;; esac
            printf '%s\n' "$xml" > .wicked-junit-path
            cat > "$xml" <<XML
            <testsuites><testsuite name="pytest" tests="2">
            <testcase classname="test_shop" name="test_total" time="0.001" />
            <testcase classname="test_shop" name="test_tax" time="0.002"><failure message="assert 6 == 7">    def test_tax():
            &gt;       assert 6 == 7
            E       assert 6 == 7

            $PWD/test_shop.py:5: AssertionError</failure></testcase>
            </testsuite></testsuites>
            XML
            echo "$PWD/test_shop.py:5: AssertionError"
            exit 1
            PYTEST
            chmod +x .venv/bin/pytest
            """);
        await using var folder = await rig.OpenAsync();
        var file = Path.Combine(folder.Local, "test_shop.py");
        Assert.True(File.Exists(file));
        Assert.False(Directory.Exists(Path.Combine(folder.Local, ".venv")));

        using var service = new Wicked.Core.Testing.TestService(null, [new Wicked.Core.Testing.PytestAdapter()], null, Path.Combine(rig.Paths.Cache, "tests")) { WorkspaceFolder = folder.Local };
        await service.DiscoverAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        Assert.Equal(["shop", "test_shop.py", "test_tax", "test_total"], service.Flatten().Select(r => r.Name));

        await service.RunAllAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var rows = service.Flatten();
        Assert.Equal(Wicked.Core.Testing.TestState.Passed, rows[3].State);
        Assert.Equal(Wicked.Core.Testing.TestState.Failed, rows[2].State);
        Assert.Equal("assert 6 == 7", rows[2].Message);
        var place = Wicked.Core.Testing.TestLocations.Find(rows[2].Stack!.Split('\n')[^1], [folder.Local]);
        Assert.Equal((file, 5), (place?.File, place?.Line));
        // What a tool prints there names the folder as it is called here too.
        var said = await Wicked.Core.Testing.ToolRunner.RunAsync(new Wicked.Core.Testing.ToolEnv(), "sh", ["-c", "echo \"$PWD/test_shop.py:5: AssertionError\""], folder.Local, null, Ct);
        Assert.Equal([$"{file}:5: AssertionError"], said.Lines);

        // The result file was written in the other side's temporary folder and is gone from there.
        var written = rig.Sh("cat .wicked-junit-path").Trim();
        Assert.StartsWith("/tmp/wicked-junit-", written, StringComparison.Ordinal); // not a path of this PC
        Assert.Equal("", rig.Sh($"[ -e {RemoteShell.Quote(written)} ] && echo there"));
    }

    /// <summary>
    /// A program in a folder that is somewhere else is debugged there, by a debugger that is installed there: a breakpoint set
    /// in the copy's file stops the program, and the place it stopped at is that file again, as it is called here.
    /// </summary>
    [Fact]
    public async Task AProgramIsDebuggedThere()
    {
        using var rig = new RemoteRig("prog");
        rig.Sh("printf 'int main(void)\\n{\\n    int total = 0;\\n    for (int i = 1; i <= 3; i++)\\n    {\\n        total += i * 10;\\n    }\\n\\n    return total == 60 ? 0 : 1;\\n}\\n' > main.c");
        var able = rig.Sh("command -v cc >/dev/null 2>&1 && gdb --interpreter=dap --version >/dev/null 2>&1 && cc -g -O0 main.c -o main && echo yes").Trim();
        Assert.SkipUnless(able == "yes", "needs cc and a gdb that speaks the Debug Adapter Protocol where the folder is");
        await using var folder = await rig.OpenAsync();
        var source = Path.Combine(folder.Local, "main.c");
        Assert.True(File.Exists(source));

        var store = new Wicked.Core.Debug.BreakpointStore();
        var breakpoint = store.Add(source, 6);
        var adapters = new Wicked.Core.Debug.DebugAdapterProvider(new Wicked.Core.Debug.DebugAdapterLocator(Path.Combine(rig.Paths.Data, "adapters")), () => folder.Local);
        await using var manager = new Wicked.Core.Debug.DebugManager(store, adapters);
        var arguments = new System.Text.Json.Nodes.JsonObject { ["name"] = "There", ["type"] = "gdb", ["request"] = "launch", ["program"] = Path.Combine(folder.Local, "main"), ["cwd"] = folder.Local };
        var session = await manager.StartAsync(new Wicked.Core.Debug.DebugStartRequest("There", "gdb", "launch", JsonSerializer.SerializeToElement(arguments)), null, Ct);
        await Wicked.Tests.Debug.DebugKit.WaitAsync(() => session.State is Wicked.Core.Debug.DebugSessionState.Stopped or Wicked.Core.Debug.DebugSessionState.Ended, "the stop", 60);
        Assert.Equal(Wicked.Core.Debug.DebugSessionState.Stopped, session.State);

        var thread = session.StoppedThreadId ?? (await session.RefreshThreadsAsync(Ct))[0].Id;
        var (frames, _) = await session.StackTraceAsync(thread, 0, 20, Ct);
        Assert.Equal((source, 6), (frames[0].Source?.Path, frames[0].Line));
        Assert.True(session.ResultFor(breakpoint.Id)?.Verified, "the breakpoint was not taken where the program runs");
        var scopes = await session.ScopesAsync(frames[0].Id, Ct);
        var locals = new Dictionary<string, string>();
        foreach (var scope in scopes.Where(s => !s.Expensive && s.Name != "Registers"))
        {
            foreach (var v in await session.VariablesAsync(scope.VariablesReference, ct: Ct)) locals[v.Name] = v.Value;
        }

        Assert.Equal(("1", "0"), (locals["i"], locals["total"]));
        // The debugger is a program of the other side: it was started through the connection, which marks what it starts there.
        var marked = rig.Sh("for e in /proc/[0-9]*/environ; do tr '\\0' '\\n' < \"$e\" 2>/dev/null | grep -q '^WICKED_RUN=' && cat \"${e%/environ}/comm\"; done 2>/dev/null");
        Assert.Contains("gdb", marked.Split('\n'));
        await session.StopAsync(Ct);
        Assert.Equal(Wicked.Core.Debug.DebugSessionState.Ended, session.State);
    }

    /// <summary>
    /// What is sent to a debugger there names the copy's files as they are called there, in whatever a configuration holds;
    /// what it answers names its sources and the folder in the program's output as they are called here, and its request
    /// to start the program in a terminal is passed on untouched, for the terminal there.
    /// </summary>
    [Fact]
    public async Task ADebuggersMessagesNameTheFilesOfEachSide()
    {
        using var rig = new RemoteRig("app");
        rig.Sh("printf 'x\\n' > a.py");
        await using var folder = await rig.OpenAsync();
        var here = Path.Combine(folder.Local, "a.py");
        var there = rig.Place.Root + "/a.py";

        var sent = RemoteDap.There(folder, JsonSerializer.SerializeToElement(new { program = here, cwd = folder.Local, args = new[] { "--config=" + here, "plain" }, env = new { NAME = "kept" } }));
        Assert.Equal((there, rig.Place.Root, "--config=" + there, "plain", "kept"),
            (sent.GetProperty("program").GetString(), sent.GetProperty("cwd").GetString(), sent.GetProperty("args")[0].GetString(), sent.GetProperty("args")[1].GetString(), sent.GetProperty("env").GetProperty("NAME").GetString()));

        var answered = RemoteDap.Here(folder, JsonSerializer.SerializeToElement(new
        {
            type = "response",
            body = new { stackFrames = new[] { new { name = "main", line = 3, source = new { name = "a.py", path = there } }, new { name = "run", line = 9, source = new { name = "runpy.py", path = "/usr/lib/python3/runpy.py" } } } },
        }));
        var frames = answered.GetProperty("body").GetProperty("stackFrames");
        Assert.Equal(here, frames[0].GetProperty("source").GetProperty("path").GetString());
        // A file outside the folder gets a place of its own here, where it is brought to be read.
        var outside = frames[1].GetProperty("source").GetProperty("path").GetString()!;
        Assert.True(folder.Contains(outside) && outside.EndsWith(Path.Combine("usr", "lib", "python3", "runpy.py"), StringComparison.Ordinal), outside);

        var printed = RemoteDap.Here(folder, JsonSerializer.SerializeToElement(new { type = "event", @event = "output", body = new { category = "stderr", output = $"  File \"{there}\", line 3\n" } }));
        Assert.Equal($"  File \"{here}\", line 3\n", printed.GetProperty("body").GetProperty("output").GetString());

        var asked = RemoteDap.Here(folder, JsonSerializer.SerializeToElement(new { type = "request", command = "runInTerminal", arguments = new { cwd = rig.Place.Root, args = new[] { "python3", there }, path = there } }));
        Assert.Equal((rig.Place.Root, there, there), (asked.GetProperty("arguments").GetProperty("cwd").GetString(), asked.GetProperty("arguments").GetProperty("args")[1].GetString(), asked.GetProperty("arguments").GetProperty("path").GetString()));
    }

    [Fact]
    public async Task ATerminalIsAShellThere()
    {
        using var rig = new RemoteRig();
        await using var folder = await rig.OpenAsync();
        using var pty = Pty.Start(new PtyOptions("/bin/none", [], folder.Local, Pty.BuildEnvironment()), (rented, _) => System.Buffers.ArrayPool<byte>.Shared.Return(rented));
        async Task<string> Written(string file)
        {
            var waited = Stopwatch.StartNew();
            string text;
            while ((text = rig.Sh($"cat {file} 2>/dev/null")).Length == 0 && waited.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(100, Ct);
            return text;
        }

        pty.Write("pwd > w; mv w where; echo \"$TERM\" > t; mv t term; echo $$ > p; mv p pid\r"u8);
        Assert.Equal(rig.Place.Root + "\n", await Written("where"));
        Assert.Equal("xterm-256color\n", await Written("term"));
        Assert.NotEmpty(await Written("pid"));
        pty.Resize(101, 31);
        await Task.Delay(500, Ct);
        pty.Write("stty size > s; mv s size\r"u8);
        Assert.Equal("31 101\n", await Written("size"));
        pty.Kill();
        var ending = Stopwatch.StartNew();
        while (rig.Sh("kill -0 $(cat pid) 2>/dev/null && echo alive").Length > 0 && ending.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(100, Ct);
        Assert.Equal("", rig.Sh("kill -0 $(cat pid) 2>/dev/null && echo alive"));
    }

    [Fact]
    public async Task HostsAreReadFromTheConfiguration()
    {
        using var profile = new TempProfile();
        var file = Path.Combine(profile.Root, "config");
        Assert.Empty(RemotePlaces.Hosts(file));
        await File.WriteAllTextAsync(file, "Host box other\n  HostName 10.0.0.1\nhost=third\nHost *.lan !no web?\n# Host gone\nMatch host x\n", Ct);
        Assert.Equal(["box", "other", "third"], RemotePlaces.Hosts(file));
    }

    [Fact]
    public async Task GitRunsThere()
    {
        using var rig = new RemoteRig();
        Assert.SkipWhen(rig.Sh("command -v git").Length == 0, "no git there");
        rig.Sh("git init -q -b main . && git config user.name T && git config user.email t@example.com && printf 'a\\n' > a.txt && git add . && git commit -q -m first");
        await using var folder = await rig.OpenAsync();
        var repository = Assert.Single(await GitDiscovery.FindAsync(folder.Local, new GitEnvironment { Variables = new Dictionary<string, string?> { ["GIT_CONFIG_GLOBAL"] = "/dev/null" } }, Ct));
        Assert.Equal((folder.Local, Path.Combine(folder.Local, ".git")), (repository.Root, repository.GitDir));
        Assert.False(File.Exists(Path.Combine(folder.Local, ".git", "config")));
        File.WriteAllText(Path.Combine(folder.Local, "a.txt"), "b\n");
        Assert.Contains("+b", await repository.ReadAsync(["diff"], null, Ct), StringComparison.Ordinal);
        var head = Path.Combine(folder.Local, ".git", "index");
        var before = File.ReadAllText(head);
        rig.Sh("git commit -q -a -m second");
        await folder.SyncAsync(Ct);
        Assert.NotEqual(before, File.ReadAllText(head));
    }

    [Fact]
    public async Task FilesOutsideTheFolderAreFetchedToRead()
    {
        using var rig = new RemoteRig();
        rig.Sh("mkdir -p ../lib node_modules/m; printf 'lib\\n' > '../lib/a b.h'; printf 'js\\n' > node_modules/m/i.js; printf x > a.txt");
        await using var folder = await rig.OpenAsync();
        var up = rig.Place.Root[..rig.Place.Root.LastIndexOf('/')]; // not a path of this PC
        foreach (var (remote, text) in new[] { ($"{up}/lib/a b.h", "lib\n"), ($"{rig.Place.Root}/node_modules/m/i.js", "js\n") })
        {
            var local = folder.ToLocal(remote);
            Assert.False(File.Exists(local));
            await folder.FetchAsync(local, Ct);
            Assert.Equal((text, remote), (File.ReadAllText(local), folder.ToRemote(local)));
            Assert.Equal(local, new Uri(RemoteFolders.AddressHere(folder, RemoteFolders.AddressThere(folder, new Uri(local).AbsoluteUri))).LocalPath);
        }

        // A language server's message, both ways, with addresses as values and as names.
        var here = new Uri(Path.Combine(folder.Local, "a.txt")).AbsoluteUri;
        var message = JsonSerializer.SerializeToElement(new { changes = new Dictionary<string, int[]> { [here] = [1] }, uri = here + "#L3", text = "see " + here });
        var there = RemoteFolders.Map(message, a => RemoteFolders.AddressThere(folder, a));
        Assert.Equal(rig.Place.Root + "/a.txt", new Uri(there.GetProperty("changes").EnumerateObject().Single().Name).LocalPath);
        Assert.EndsWith("a.txt#L3", there.GetProperty("uri").GetString(), StringComparison.Ordinal);
        Assert.Equal("see " + here, there.GetProperty("text").GetString());
        Assert.Equal(message.GetRawText(), RemoteFolders.Map(there, a => RemoteFolders.AddressHere(folder, a)).GetRawText());
    }

    [Fact]
    public async Task APlaceThatCannotBeReachedSaysWhy()
    {
        using var rig = new RemoteRig();
        Assert.Contains("Could not resolve", (await Assert.ThrowsAsync<RemoteException>(() => RemoteFolder.OpenAsync(new RemotePlace("ssh", "nowhere", 0, "/x"), rig.Paths, null, null, Ct))).Message, StringComparison.OrdinalIgnoreCase);
        var missing = await Assert.ThrowsAsync<RemoteException>(() => RemoteFolder.OpenAsync(rig.Place with { Root = rig.Place.Root + "/none" }, rig.Paths, null, null, Ct));
        Assert.Contains("does not exist there", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FoldersThereAreListed()
    {
        using var rig = new RemoteRig();
        rig.Sh("mkdir -p b 'a a' .hidden .git; touch file");
        using var shell = new RemoteShell(rig.Place, null, rig.Paths.Runtime);
        var (path, folders) = await RemoteFolder.ListAsync(shell, rig.Place.Root, Ct);
        Assert.Equal(rig.Place.Root, path);
        Assert.Equal(["a a", "b", ".hidden"], folders);
        await Assert.ThrowsAsync<RemoteException>(() => RemoteFolder.ListAsync(shell, "/none/such", Ct));
    }
}

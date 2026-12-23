using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Wicked.App.Assistant;
using Wicked.App.Shell;
using Wicked.App.ViewModels;
using Wicked.Core;
using Wicked.Core.Lsp;
using Wicked.Core.Remote;
using Wicked.Editor.Model;

namespace Wicked.Tests.Remote;

/// <summary>A folder on another machine in the window: opened, edited, run, disagreed about, closed and opened again.</summary>
public sealed class RemoteWindowTests
{
    private static void Wait(Func<bool> done, string what) => Assert.True(Ui.PumpUntil(done, 20), what);

    private static void Wait(Task task, string what)
    {
        Wait(() => task.IsCompleted, what);
        task.GetAwaiter().GetResult();
    }

    private static T Find<T>(Window window, string name) where T : Control => window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static void Choose(ShellViewModel shell, string label)
    {
        Wait(() => shell.QuickInput.IsOpen && shell.QuickInput.Items.Any(i => i.Label == label), $"\"{label}\" is not offered: {string.Join(" | ", shell.QuickInput.Items.Select(i => i.Label))}");
        _ = shell.QuickInput.ChooseAsync(shell.QuickInput.Items.ToList().FindIndex(i => i.Label == label));
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task AFolderElsewhereIsOpenedEditedAndClosed()
    {
        using var rig = new RemoteRig("app");
        rig.Sh("mkdir src; printf 'one\\n' > src/a.txt; printf 'two\\n' > b.txt");
        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(rig.Paths);
            var bench = shell.Workbench;
            Assert.False(Find<Button>(window, "RemoteStatus").IsVisible);

            // Picked by host, then folder by folder.
            _ = shell.RunCommandAsync("wicked.remote.openSsh");
            Choose(shell, "Another host...");
            Wait(() => shell.QuickInput.IsOpen, "no question for the host");
            shell.QuickInput.Query = rig.Place.ToString()[..^"/app".Length];
            _ = shell.QuickInput.ChooseAsync();
            Wait(() => bench.Root is not null || shell.Notices.All.Any(n => n.Kind == NoticeKind.Error), "nothing opened");
            Assert.EndsWith("/there", shell.Remote!.Place.Root, StringComparison.Ordinal); // not a path of this PC
            Wait(shell.OpenPlaceAsync(rig.Place), "the folder did not open");
            var local = bench.Root!;
            Assert.Equal("app", Path.GetFileName(local));
            Assert.Equal("SSH: tester@box", Find<TextBlock>(window, "RemoteStatusText").Text);
            Assert.True(Find<Button>(window, "RemoteStatus").IsVisible);

            // An edit goes there with the save; a change there comes into the open editor.
            var open = bench.OpenAsync(Path.Combine(local, "src", "a.txt"));
            Wait(open, "the file did not open");
            var tab = open.Result!;
            tab.Document.Apply([new TextChange(0, 3, "ONE")], [Selection.Caret(0)]);
            Wait(shell.RunCommandAsync("workbench.action.files.save"), "no save");
            Wait(() => rig.Sh("cat src/a.txt") == "ONE\n", "the save did not go over");
            rig.Sh("printf 'from there\\n' > src/a.txt; printf 'new\\n' > src/new.txt");
            Wait(() => tab.Document.Text.ToString() == "from there\n", "the change there did not come");
            Wait(() => bench.Index!.Files.Contains("src/new.txt"), "the new file is not listed");

            // The agent's commands and the terminal run there.
            var command = WorkspaceAgentTools.RunProcessAsync("pwd; echo made > made.txt", local, CancellationToken.None);
            Wait(command, "the command did not end");
            Assert.Equal((0, rig.Place.Root + "\n"), (command.Result.Exit, command.Result.Output));
            Assert.Equal("made\n", File.ReadAllText(Path.Combine(local, "made.txt")));
            shell.BottomPanel.Show(PanelIds.Terminal);
            Wait(shell.RunCommandAsync("workbench.action.terminal.new"), "no terminal opened");
            Wait(() => shell.Terminal.ActiveTerminal?.Session is not null, "no terminal");
            Ui.Pump(0.5);
            shell.Terminal.SendText("pwd > where.txt\r");
            Wait(() => rig.Sh("cat where.txt 2>/dev/null") == rig.Place.Root + "\n", "the terminal is not there");

            // Changed on both sides: the user decides.
            tab.Document.Apply([new TextChange(0, 4, "mine")], [Selection.Caret(0)]);
            var text = tab.Document.Text.ToString();
            rig.Sh("printf 'theirs\\n' > src/a.txt");
            File.WriteAllText(tab.Path!, text);
            Wait(() => shell.Remote.Conflicts.Length == 1, "no conflict");
            Wait(() => shell.Notices.All.Any(n => n.Text.StartsWith("src/a.txt was changed both here and on tester@box", StringComparison.Ordinal)), "nothing said about it");
            Shot(window, "remote");
            Assert.Equal("theirs\n", rig.Sh("cat src/a.txt"));
            Assert.True(shell.Navigate("remote/conflict/src/a.txt"));
            Choose(shell, "Keep my version");
            Wait(() => rig.Sh("cat src/a.txt") == text, "my version did not go over");
            Wait(() => !shell.Notices.All.Any(n => n.Text.Contains("both here", StringComparison.Ordinal)), "the notice stayed");

            // Closed, its files close too; Open Recent connects again.
            Wait(shell.RunCommandAsync("workbench.action.files.save"), "no save");
            Wait(shell.RunCommandAsync("workbench.action.closeFolder"), "the folder did not close");
            Assert.Null(shell.Remote);
            Assert.Null(RemoteFolders.For(local));
            Assert.Empty(bench.AllTabs);
            rig.Sh("printf 'while away\\n' > b.txt");
            Wait(shell.OpenFolderAndRememberAsync(local), "it did not open again");
            Assert.Equal("while away\n", File.ReadAllText(Path.Combine(local, "b.txt")));
            Assert.NotNull(shell.Remote);

            // An ordinary folder ends the connection.
            var plain = Path.Combine(rig.Paths.Data, "plain");
            Directory.CreateDirectory(plain);
            Wait(shell.OpenFolderAndRememberAsync(plain), "the ordinary folder did not open");
            Assert.Equal((plain, null), (bench.Root, shell.Remote));
            window.Close();
            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task ACopyWhoseMachineIsGoneIsNotOpened()
    {
        using var rig = new RemoteRig("app");
        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(rig.Paths);
            Wait(shell.OpenPlaceAsync(new RemotePlace("ssh", "nowhere", 0, "/srv/app")), "it did not answer");
            Assert.Null(shell.Workbench.Root);
            Assert.Contains(shell.Notices.All, n => n.Kind == NoticeKind.Error && n.Text.StartsWith("Could not open /srv/app on nowhere: ssh: Could not resolve", StringComparison.Ordinal));
            window.Close();
            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task APasswordIsAskedForInTheWindow()
    {
        using var rig = new RemoteRig("app");
        rig.Sh("printf 'one\\n' > a.txt");
        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(rig.Paths);
            void Open(string? password)
            {
                var opening = shell.OpenPlaceAsync(rig.Place with { Target = "locked@box" });
                Wait(() => shell.SourceControl.Prompt is not null, "no question: " + string.Join(" | ", shell.Notices.All.Select(n => n.Text)));
                Assert.Equal(("A password is needed", "locked@box's password", true), (shell.SourceControl.Prompt!.Title, shell.SourceControl.Prompt.Prompt, shell.SourceControl.Prompt.IsSecret));
                Ui.Pump(0.2);
                Assert.True(Find<Border>(window, "GitPromptLayer").IsVisible);
                shell.SourceControl.Prompt.Answer = password ?? "";
                if (password is null) shell.SourceControl.Prompt.CancelCommand.Execute(null);
                else shell.SourceControl.Prompt.AcceptCommand.Execute(null);
                Wait(opening, "it did not go on");
            }

            Open(null);
            Assert.Null(shell.Workbench.Root);
            Assert.Contains(shell.Notices.All, n => n.Text.Contains("Permission denied", StringComparison.Ordinal));
            Open("open sesame");
            Assert.Equal("one\n", File.ReadAllText(Path.Combine(shell.Workbench.Root!, "a.txt")));
            window.Close();
            return 0;
        });
    }

    private static void Shot(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("WICKED_SHOTS") is not { Length: > 0 } folder) return;
        Ui.Pump(0.3);
        using var frame = window.CaptureRenderedFrame();
        frame?.Save(Path.Combine(folder, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    [Fact]
    public async Task ALanguageServerRunsThereAndSpeaksOfTheFilesHere()
    {
        var ct = TestContext.Current.CancellationToken;
        using var rig = new RemoteRig();
        Assert.SkipWhen(rig.Sh("command -v clangd").Length == 0, "clangd is not there");
        rig.Sh("mkdir -p ../lib; printf 'int far(void);\\n' > ../lib/far.h; printf '#include \"../lib/far.h\"\\nint main(void) { far(); return nope; }\\n' > main.c");
        await using var folder = await rig.OpenAsync();
        var spec = LanguageServerCatalog.For("c").First();
        await using var host = new LanguageServerHost(folder.Local, new ServerLocator(Path.Combine(rig.Paths.Data, "servers")), rig.Paths.Logs);
        Assert.Equal("clangd", host.Pick("c")!.Value.Command!.Executable);
        var client = await host.ClientForAsync("c", ct);
        Assert.NotNull(client);
        var file = Path.Combine(folder.Local, "main.c");
        var uri = LspPaths.ToUri(file);
        var came = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.DiagnosticsChanged += u =>
        {
            if (u == uri) came.TrySetResult();
        };
        client.Open(uri, "c", 1, await File.ReadAllTextAsync(file, ct));
        await came.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.Contains(host.DiagnosticsFor(uri)!.Items, d => d.Message.Contains("nope", StringComparison.Ordinal));
        var target = LspPaths.ToPath((await client.GoToAsync("declaration", uri, new Position(1, 18), ct)).Single().Uri)!;
        Assert.Same(folder, RemoteFolders.For(target));
        await folder.FetchAsync(target, ct);
        Assert.Equal("int far(void);\n", await File.ReadAllTextAsync(target, ct));
        Assert.Equal(spec.Id, host.Statuses.Single().ServerId);
    }
}

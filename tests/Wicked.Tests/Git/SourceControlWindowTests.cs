using System.Net;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Wicked.App.Git;
using Wicked.App.ViewModels;
using Wicked.App.Views;

namespace Wicked.Tests.Git;

/// <summary>The Source Control panel walked the way a user walks it, in the headless window.</summary>
public sealed class SourceControlWindowTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (MainWindow Window, ShellViewModel Shell) Open(TempProfile profile, GitSandbox box)
    {
        var (window, shell) = Ui.Start(profile.Paths);
        shell.SourceControl.Environment = box.Env;
        var opened = shell.OpenFolderAndRememberAsync(box.RepoPath);
        Assert.True(Ui.PumpUntil(() => opened.IsCompleted, 10), "the folder did not open");
        Input.Click(window, window.FindControl<Button>("RailSourceControl")!);
        Assert.True(shell.IsSourceControl);
        return (window, shell);
    }

    private static T Find<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    private static ListBoxItem? FileRow(Window window, string name, ScmGroup group) =>
        window.GetVisualDescendants().OfType<ListBoxItem>().FirstOrDefault(i => i.DataContext is ScmFileRow r && r.Name == name && r.Group == group && i.IsEffectivelyVisible);

    private static void Hover(Window window, Control control)
    {
        var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window) ?? throw new InvalidOperationException("the row is not in the window");
        window.MouseMove(center, RawInputModifiers.None);
        Ui.Pump(0.1);
    }

    /// <summary>Moves the pointer onto the row (the row's buttons appear on hover) and clicks the button with this name.</summary>
    private static void ClickRowButton(Window window, ListBoxItem row, string automationName)
    {
        Hover(window, row);
        var button = row.GetVisualDescendants().OfType<Button>().First(b => AutomationProperties.GetName(b) == automationName);
        Assert.True(button.IsEffectivelyVisible, $"{automationName} is not shown on hover");
        Input.Click(window, button);
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task AConflictMessageGoesWhenTheMergeIsAbortedInATerminal()
    {
        using var profile = new TempProfile();
        var (box, _) = await GitSandbox.CreateAsync();
        using var cleanup = box;
        await box.CommitAsync("base", ("a.txt", "one\n"));
        await box.GitAsync("switch", "-c", "other");
        await box.CommitAsync("theirs", ("a.txt", "theirs\n"));
        await box.GitAsync("switch", "main");
        await box.CommitAsync("ours", ("a.txt", "ours\n"));
        var notices = new Wicked.Core.NoticeBoard();
        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(profile.Paths, notices);
            shell.SourceControl.Environment = box.Env;
            var opened = shell.OpenFolderAndRememberAsync(box.RepoPath);
            Assert.True(Ui.PumpUntil(() => opened.IsCompleted, 10), "the folder did not open");
            Input.Click(window, window.FindControl<Button>("RailSourceControl")!);
            var scm = shell.SourceControl;
            Assert.True(Ui.PumpUntil(() => scm.Status.Branch.Head == "main", 10), "the repository did not load");

            // Merging the other branch stops on a conflict: the panel says so, and so does the status bar.
            _ = shell.RunCommandAsync("git.merge");
            Assert.True(Ui.PumpUntil(() => shell.QuickInput.IsOpen && shell.QuickInput.Items.Any(i => i.Label == "other"), 10), "the branches were not offered");
            window.KeyTextInput("other");
            Input.Chord(window, Key.Enter, RawInputModifiers.None);
            Assert.True(Ui.PumpUntil(() => scm.ErrorText.Contains("CONFLICT", StringComparison.Ordinal) && scm.HasOperation, 10), $"no conflict was reported: {scm.ErrorText}");
            Assert.Contains(notices.All, n => n.Key == "git");

            // The merge is aborted in a terminal. The panel hears of it and takes the message down, here and in the status bar.
            var abort = box.GitAsync("merge", "--abort");
            Assert.True(Ui.PumpUntil(() => abort.IsCompleted && !scm.HasOperation, 15), "the abort was not noticed");
            Assert.True(Ui.PumpUntil(() => scm.ErrorText.Length == 0, 5), $"the conflict message stayed: {scm.ErrorText}");
            Assert.DoesNotContain(notices.All, n => n.Key == "git");

            // An error that is not about a merge stays until it is dealt with, whatever else changes in the folder.
            _ = scm.CheckoutAsync("no-such-branch", remote: false, detach: false);
            Assert.True(Ui.PumpUntil(() => scm.ErrorText.Length > 0 && !scm.IsBusy, 10), "the failed switch was not reported");
            File.WriteAllText(box.PathOf("b.txt"), "new\n");
            Assert.True(Ui.PumpUntil(() => scm.Status.Untracked.Any(), 10), "the new file was not seen");
            Assert.NotEqual("", scm.ErrorText);
            window.Close();
            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task TheBranchInTheStatusBarOpensTheBranchListAtOnce()
    {
        using var profile = new TempProfile();
        var (box, _) = await GitSandbox.CreateAsync();
        using var cleanup = box;
        await box.CommitAsync("base", ("a.txt", "one\n"));
        await box.GitAsync("branch", "feature/login");
        await Ui.Run(() =>
        {
            var (window, shell) = Open(profile, box);
            Assert.True(Ui.PumpUntil(() => shell.SourceControl.Status.Branch.Head == "main", 10), "the repository did not load");
            var branch = Find<Button>(window, "BranchStatus");
            Assert.True(Ui.PumpUntil(() => branch.IsEffectivelyVisible && Find<TextBlock>(window, "BranchText").Text == "main", 5), "the status bar does not show the branch");
            // Nothing to pull or push: no counts beside the branch, and no empty item to click.
            Assert.False(Find<Button>(window, "SyncStatusButton").IsEffectivelyVisible);

            Input.Click(window, branch);
            Assert.True(Ui.PumpUntil(() => shell.QuickInput.IsOpen && shell.QuickInput.Items.Any(i => i.Label == "feature/login"), 10),
                $"one click did not open the branch list: {string.Join(", ", shell.QuickInput.Items.Select(i => i.Label))}");
            Assert.Equal(["Create new branch...", "Create new branch from...", "feature/login", "main"], shell.QuickInput.Items.Select(i => i.Label));

            // Picking a branch switches to it, and the status bar follows.
            window.KeyTextInput("login");
            Assert.True(Ui.PumpUntil(() => shell.QuickInput.Items.Count == 1 && shell.QuickInput.Items[0].Label == "feature/login", 5), "typing did not narrow the list");
            Input.Chord(window, Key.Enter, RawInputModifiers.None);
            Assert.True(Ui.PumpUntil(() => Find<TextBlock>(window, "BranchText").Text == "feature/login", 10), "the branch was not switched");
            window.Close();
            return 0;
        });
        Assert.Equal("feature/login", (await box.GitAsync("branch", "--show-current")).Trim());
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task StashLeavesNewFilesUnlessAskedForThemAndAStashShowsWhatItHolds()
    {
        using var profile = new TempProfile();
        var (box, _) = await GitSandbox.CreateAsync();
        using var cleanup = box;
        await box.CommitAsync("base", ("a.txt", "one\n"));
        File.WriteAllText(box.PathOf("fresh.txt"), "brand new\n");
        var notices = new Wicked.Core.NoticeBoard();
        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(profile.Paths, notices);
            shell.SourceControl.Environment = box.Env;
            var opened = shell.OpenFolderAndRememberAsync(box.RepoPath);
            Assert.True(Ui.PumpUntil(() => opened.IsCompleted, 10), "the folder did not open");
            Input.Click(window, window.FindControl<Button>("RailSourceControl")!);
            var scm = shell.SourceControl;
            Assert.True(Ui.PumpUntil(() => scm.Status.Untracked.Any(), 10), "the new file was not seen");

            // Stash with only a new file: nothing is stashed, and the notice names the command that would take it.
            _ = shell.RunCommandAsync("git.stash");
            Assert.True(Ui.PumpUntil(() => notices.All.Any(n => n.Text.Contains("Stash (Include Untracked)", StringComparison.Ordinal)), 5), string.Join(" | ", notices.All.Select(n => n.Text)));
            Assert.False(shell.QuickInput.IsOpen);
            Assert.Empty(scm.Stashes);

            // Stash (Include Untracked) asks for a message and takes the file.
            _ = shell.RunCommandAsync("git.stashIncludeUntracked");
            Assert.True(Ui.PumpUntil(() => shell.QuickInput.IsOpen, 5), "no message was asked for");
            window.KeyTextInput("parked");
            Input.Chord(window, Key.Enter, RawInputModifiers.None);
            Assert.True(Ui.PumpUntil(() => scm.Stashes.Length == 1 && !File.Exists(box.PathOf("fresh.txt")), 10), "the stash was not made");

            // A changed file joins it in a second stash: Stash alone takes that one.
            File.WriteAllText(box.PathOf("a.txt"), "one\ntwo\n");
            Assert.True(Ui.PumpUntil(() => scm.Status.Unstaged.Any(), 10), "the change was not seen");
            _ = shell.RunCommandAsync("git.stash");
            Assert.True(Ui.PumpUntil(() => shell.QuickInput.IsOpen, 5), "no message was asked for the second stash");
            Input.Chord(window, Key.Enter, RawInputModifiers.None);
            Assert.True(Ui.PumpUntil(() => scm.Stashes.Length == 2 && File.ReadAllText(box.PathOf("a.txt")) == "one\n", 10), "the second stash was not made");

            // View Stash on the older one, from its row: its new file is listed, and opens as a comparison with nothing.
            if (!scm.StashesExpanded) Input.Click(window, Find<Button>(window, "StashHead"));
            ListBoxItem? Row() => window.GetVisualDescendants().OfType<ListBoxItem>().FirstOrDefault(i => i.DataContext is Wicked.Core.Git.GitStash { Message: "parked" } && i.IsEffectivelyVisible);
            Assert.True(Ui.PumpUntil(() => Row() is not null, 5), "the stash is not listed");
            ClickRowButton(window, Row()!, "View Stash");
            Assert.True(Ui.PumpUntil(() => shell.QuickInput.IsOpen && shell.QuickInput.Items.Count == 1, 10), "the stash's files were not listed");
            Assert.Equal(("fresh.txt", "new file"), (shell.QuickInput.Items[0].Label, shell.QuickInput.Items[0].Detail));
            Input.Chord(window, Key.Enter, RawInputModifiers.None);
            Assert.True(Ui.PumpUntil(() => shell.Workbench.ActiveTab?.Title == "fresh.txt (stash@{1})", 10), $"no comparison opened: {shell.Workbench.ActiveTab?.Title}");
            var diff = window.GetVisualDescendants().OfType<DiffEditorView>().First(v => v.IsEffectivelyVisible);
            Assert.True(Ui.PumpUntil(() => diff.GetVisualDescendants().OfType<Wicked.App.Editor.CodeEditor>().Any(e => e.Document.Text.ToString().Contains("brand new", StringComparison.Ordinal)), 10), "the comparison does not show the stashed file");

            // And the palette's View Stash... asks which one, then lists the newer stash's changed file.
            _ = shell.RunCommandAsync("git.stashView");
            Assert.True(Ui.PumpUntil(() => shell.QuickInput.IsOpen && shell.QuickInput.Items.Select(i => i.Label).SequenceEqual(["stash@{0}", "stash@{1}"]), 10), "the stashes were not offered");
            Input.Chord(window, Key.Enter, RawInputModifiers.None);
            Assert.True(Ui.PumpUntil(() => shell.QuickInput.IsOpen && shell.QuickInput.Items.Count == 1 && shell.QuickInput.Items[0].Label == "a.txt", 10), "the newer stash's file was not listed");
            Assert.Equal("modified", shell.QuickInput.Items[0].Detail);
            window.Close();
            return 0;
        });
    }

    [Trait("Tier", "Smoke")]
    [Fact]
    public async Task ChangeAFileSeeItInChangesStageTypeAMessageCtrlEnterAndTheTreeIsClean()
    {
        using var profile = new TempProfile();
        var (box, _) = await GitSandbox.CreateAsync();
        using var cleanup = box;
        await box.CommitAsync("base", ("src/a.txt", "one\n"), ("b.txt", "bee\n"));

        await Ui.Run(() =>
        {
            var (window, shell) = Open(profile, box);
            var scm = shell.SourceControl;
            Assert.True(Ui.PumpUntil(() => scm.Status.Branch.Head == "main", 10), "the repository did not load");
            Assert.True(Ui.PumpUntil(() => scm.IsClean && Find<TextBlock>(window, "CleanText").IsEffectivelyVisible, 5));

            // The file changes on disk; the panel hears of it through the watcher, with no refresh asked for.
            File.WriteAllText(box.PathOf("src/a.txt"), "one\ntwo\n");
            Assert.True(Ui.PumpUntil(() => FileRow(window, "a.txt", ScmGroup.Changes) is not null, 10), "the changed file never appeared under Changes");
            Assert.Equal("M", ((ScmFileRow)FileRow(window, "a.txt", ScmGroup.Changes)!.DataContext!).Letter);

            ClickRowButton(window, FileRow(window, "a.txt", ScmGroup.Changes)!, "Stage Changes");
            Assert.True(Ui.PumpUntil(() => FileRow(window, "a.txt", ScmGroup.Staged) is not null && FileRow(window, "a.txt", ScmGroup.Changes) is null, 10), "the file did not move to Staged");

            // Type the message in the box and commit with Ctrl+Enter.
            var commitBox = Find<TextBox>(window, "CommitBox");
            Input.Click(window, commitBox);
            Assert.True(Ui.PumpUntil(() => commitBox.IsFocused, 5));
            window.KeyTextInput("Add a second line");
            Ui.Pump(0.1);
            Assert.Equal("Add a second line", scm.CommitMessage);
            Assert.True(Find<Button>(window, "CommitButton").IsEnabled);
            Input.Chord(window, Key.Enter, RawInputModifiers.Control);

            Assert.True(Ui.PumpUntil(() => scm.Rows.Length == 0 && scm.CommitMessage.Length == 0 && !scm.IsBusy, 10), "the commit did not finish");
            Assert.True(Ui.PumpUntil(() => Find<TextBlock>(window, "CleanText").IsEffectivelyVisible, 5));
            Assert.Equal("", scm.ErrorText);
            window.Close();
            return 0;
        });

        Assert.Equal("Add a second line", (await box.GitAsync("log", "-1", "--format=%s")).Trim());
        Assert.Equal("one\ntwo\n", await box.GitAsync("show", "HEAD:src/a.txt"));
        Assert.Equal("", (await box.GitAsync("status", "--porcelain")).Trim());
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task AFolderWithNoRepositoryOffersInitializeAndMakesOne()
    {
        using var profile = new TempProfile();
        using var box = GitSandbox.CreateEmpty();
        File.WriteAllText(box.PathOf("readme.txt"), "hello\n");
        await Ui.Run(() =>
        {
            var (window, shell) = Open(profile, box);
            var scm = shell.SourceControl;
            Assert.True(Ui.PumpUntil(() => scm.ShowsInit, 10), "the empty state did not appear");
            Assert.True(Find<Button>(window, "InitButton").IsEffectivelyVisible);
            Assert.False(Find<TextBox>(window, "CommitBox").IsEffectivelyVisible);

            Input.Click(window, Find<Button>(window, "InitButton"));
            Assert.True(Ui.PumpUntil(() => scm.HasRepository && scm.Status.Branch.Head == "main", 10), "git init did not give a repository");
            Assert.True(Ui.PumpUntil(() => FileRow(window, "readme.txt", ScmGroup.Untracked) is not null, 10));
            window.Close();
            return 0;
        });

        Assert.True(Directory.Exists(box.PathOf(".git")));
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task DiscardAsksFirstAndCancelLeavesTheFileAlone()
    {
        using var profile = new TempProfile();
        var (box, _) = await GitSandbox.CreateAsync();
        using var cleanup = box;
        await box.CommitAsync("base", ("a.txt", "original\n"));
        await Ui.Run(() =>
        {
            var (window, shell) = Open(profile, box);
            var scm = shell.SourceControl;
            Assert.True(Ui.PumpUntil(() => scm.Status.Branch.Head == "main", 10));
            File.WriteAllText(box.PathOf("a.txt"), "changed\n");
            Assert.True(Ui.PumpUntil(() => FileRow(window, "a.txt", ScmGroup.Changes) is not null, 10));

            var dialog = window.FindControl<Border>("DialogLayer")!;
            ClickRowButton(window, FileRow(window, "a.txt", ScmGroup.Changes)!, "Discard Changes");
            Assert.True(Ui.PumpUntil(() => dialog.IsVisible, 5), "discarding did not ask first");
            Input.Click(window, window.FindControl<Button>("DialogCancel")!);
            Ui.Pump(0.3);
            Assert.Equal("changed\n", File.ReadAllText(box.PathOf("a.txt")));
            Assert.NotNull(FileRow(window, "a.txt", ScmGroup.Changes));

            ClickRowButton(window, FileRow(window, "a.txt", ScmGroup.Changes)!, "Discard Changes");
            Assert.True(Ui.PumpUntil(() => dialog.IsVisible, 5));
            Input.Click(window, window.FindControl<Button>("DialogSave")!);
            Assert.True(Ui.PumpUntil(() => scm.IsClean, 10), "the discard did not clear the list");
            Assert.Equal("original\n", File.ReadAllText(box.PathOf("a.txt")));
            window.Close();
            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task APushThatNeedsACredentialAsksInADialogAndSendsTheAnswerToGit()
    {
        Assert.SkipUnless(Wicked.Core.Git.AskpassRelay.IsSupported, "Windows git asks through the Git Credential Manager it ships with");
        using var profile = new TempProfile();
        var (box, repo) = await GitSandbox.CreateAsync();
        using var cleanup = box;
        await box.CommitAsync("base", ("a.txt", "one\n"));

        // A stand-in server on loopback that wants Basic credentials.
        using var listener = new HttpListener();
        var port = FreePort();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var seen = new List<string>();
        var serving = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }

                var auth = context.Request.Headers["Authorization"];
                if (auth is null)
                {
                    context.Response.StatusCode = 401;
                    context.Response.AddHeader("WWW-Authenticate", "Basic realm=\"test\"");
                }
                else
                {
                    lock (seen) seen.Add(auth);
                    context.Response.StatusCode = 403;
                }

                context.Response.Close();
            }
        }, Ct);
        await box.GitAsync("remote", "add", "origin", $"http://127.0.0.1:{port}/repo.git");

        await Ui.Run(() =>
        {
            var (window, shell) = Open(profile, box);
            var scm = shell.SourceControl;
            Assert.True(Ui.PumpUntil(() => scm.Status.Branch.Head == "main" && scm.CanSync, 10), "no Publish button");
            Assert.Equal("Publish Branch", scm.SyncLabel);

            Input.Click(window, Find<Button>(window, "SyncButton"));
            var layer = window.FindControl<Border>("GitPromptLayer")!;
            Assert.True(Ui.PumpUntil(() => layer.IsVisible, 20), "git never asked for the username");
            Assert.StartsWith("Username for", Find<TextBlock>(window, "GitPromptText").Text, StringComparison.Ordinal);
            Assert.Equal('\0', Find<TextBox>(window, "GitPromptAnswer").PasswordChar); // a username is shown as typed

            Ui.PumpUntil(() => Find<TextBox>(window, "GitPromptAnswer").IsFocused, 3);
            window.KeyTextInput("alice");
            Input.Click(window, Find<Button>(window, "GitPromptOk"));

            Assert.True(Ui.PumpUntil(() => layer.IsVisible && Find<TextBlock>(window, "GitPromptText").Text!.StartsWith("Password for", StringComparison.Ordinal), 20), "git never asked for the password");
            Assert.NotEqual('\0', Find<TextBox>(window, "GitPromptAnswer").PasswordChar);
            Ui.PumpUntil(() => Find<TextBox>(window, "GitPromptAnswer").IsFocused, 3);
            window.KeyTextInput("s3cret");
            Input.Chord(window, Key.Enter, RawInputModifiers.None);

            Assert.True(Ui.PumpUntil(() => !layer.IsVisible && !scm.IsBusy, 20), "the push did not end");
            // The stand-in refuses the push (403), and the panel says so.
            Assert.True(scm.HasError);
            window.Close();
            return 0;
        });

        listener.Stop();
        await serving;
        lock (seen) Assert.Contains("Basic " + Convert.ToBase64String("alice:s3cret"u8.ToArray()), seen);
        _ = repo;
    }

    private static int FreePort()
    {
        var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        return port;
    }
}

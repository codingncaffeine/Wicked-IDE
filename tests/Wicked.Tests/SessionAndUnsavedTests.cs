using Avalonia.Controls;
using Avalonia.VisualTree;
using Wicked.App.Shell;
using Wicked.App.ViewModels;
using Wicked.App.Views;
using Wicked.Editor.Model;
using static Wicked.Tests.WorkbenchWindowTests;
using Bench = Wicked.App.Workbench.Workbench;

namespace Wicked.Tests;

/// <summary>
/// What a window brings back and what it never does unasked: a folder's tabs and unsaved text come back however the folder
/// was opened, a file that has changed on disk is not written over without a question, and what is open is remembered as it
/// changes, not only when the window closes.
/// </summary>
public sealed class SessionAndUnsavedTests
{
    private static string Folder(TempProfile profile, string name, params (string File, string Text)[] files)
    {
        var root = Path.Combine(profile.Root, name);
        Directory.CreateDirectory(root);
        foreach (var (file, text) in files) File.WriteAllText(Path.Combine(root, file), text);
        return root;
    }

    private static T Wait<T>(Task<T> task, string what, double seconds = 30)
    {
        Assert.True(Ui.PumpUntil(() => task.IsCompleted, seconds), what);
        return task.GetAwaiter().GetResult();
    }

    private static void Wait(Task task, string what, double seconds = 30)
    {
        Assert.True(Ui.PumpUntil(() => task.IsCompleted, seconds), what);
        task.GetAwaiter().GetResult();
    }

    private static Border Dialog(MainWindow window) => window.FindControl<Border>("DialogLayer")!;

    private static void Answer(MainWindow window, string button)
    {
        Assert.True(Ui.PumpUntil(() => Dialog(window).IsVisible, 5), "no question was asked");
        Input.Click(window, window.FindControl<Button>(button)!);
        Assert.True(Ui.PumpUntil(() => !Dialog(window).IsVisible, 5), "the question stayed open");
    }

    private static string Titles(ShellViewModel shell) => string.Join(",", shell.Workbench.AllTabs.Select(t => t.Title + (t.IsDirty ? "*" : "")));

    /// <summary>Another program saves the file: other text, and a time no earlier write can share.</summary>
    private static void WriteFromOutside(string file, string text, int secondsAhead)
    {
        File.WriteAllText(file, text);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(secondsAhead));
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task OldUnsavedTextComesBackButNeverReplacesNewerSavedWorkUnasked()
    {
        using var profile = new TempProfile();
        var root = Folder(profile, "project", ("a.txt", "first version\n"));
        var file = Path.Combine(root, "a.txt");
        var backups = Path.Combine(profile.Paths.State, "backups");
        await Ui.Run(() =>
        {
            var (window, shell) = OpenWorkbench(profile, root);
            Wait(shell.StartAsync(), "Wicked did not finish starting");
            var a = OpenByClicks(window, shell, "a.txt");
            Edits.Type(a.Document, "unsaved ", EditOptions.Default);
            window.Close();
            Assert.True(Ui.PumpUntil(() => !window.IsVisible && Directory.Exists(backups) && Directory.GetFiles(backups, "*.json").Length == 1, 10), "the unsaved file was not kept");
            return 0;
        });

        // While Wicked is closed, newer work is saved to the same file.
        WriteFromOutside(file, "second version, saved later\n", 30);

        await Ui.Run(() =>
        {
            // The folder is named by the launch (wicked project): its unsaved text comes back all the same.
            var (window, shell) = Ui.Start(profile.Paths);
            Wait(shell.StartAsync(new LaunchRequest([root], [], false, false)), "Wicked did not finish starting");
            Assert.True(Ui.PumpUntil(() => shell.Workbench.AllTabs.Any(t => t.Title == "a.txt" && t.IsDirty), 10), $"the unsaved text did not come back: {Titles(shell)}");
            var a = shell.Workbench.AllTabs.Single(t => t.Title == "a.txt");
            Assert.Equal("unsaved first version\n", a.Document.Text.ToString());
            Assert.Contains(shell.Notices.All, n => n.Key == Bench.ChangedOnDiskKey(file) && n.Route == Bench.CompareRoute + file);

            // A save made by itself writes nothing and asks nothing.
            Assert.False(Wait(shell.Workbench.SaveAsync(a, auto: true), "the automatic save did not end"));
            Assert.False(Dialog(window).IsVisible);
            Assert.Equal("second version, saved later\n", File.ReadAllText(file));

            // Ctrl+S asks. Cancel leaves the newer file alone.
            var save = shell.Workbench.SaveAsync(a);
            Assert.True(Ui.PumpUntil(() => Dialog(window).IsVisible, 5), "saving over the newer file asked nothing");
            Assert.Equal("Compare", window.FindControl<Button>("DialogSave")!.Content);
            Assert.Equal("Overwrite", window.FindControl<Button>("DialogDontSave")!.Content);
            Answer(window, "DialogCancel");
            Assert.False(Wait(save, "the save did not end"));
            Assert.Equal("second version, saved later\n", File.ReadAllText(file));
            Assert.Equal("Save", window.FindControl<Button>("DialogSave")!.Content);

            // Compare shows the two versions side by side and still writes nothing.
            save = shell.Workbench.SaveAsync(a);
            Answer(window, "DialogSave");
            Assert.False(Wait(save, "the save did not end"));
            Assert.True(Ui.PumpUntil(() => shell.Workbench.ActiveTab?.Title == "a.txt (on disk) ↔ a.txt", 5), $"no comparison opened: {Titles(shell)}");
            Assert.Equal("second version, saved later\n", File.ReadAllText(file));
            Assert.True(a.IsDirty);

            // Overwrite is the user's own choice: now the file is written, and the warning goes.
            save = shell.Workbench.SaveAsync(a);
            Answer(window, "DialogDontSave");
            Assert.True(Wait(save, "the save did not end"));
            Assert.Equal("unsaved first version\n", File.ReadAllText(file));
            Assert.False(a.IsDirty);
            Assert.DoesNotContain(shell.Notices.All, n => n.Key == Bench.ChangedOnDiskKey(file));
            window.Close();
            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task AFileChangedOnDiskIsNotSavedOverUnaskedAndATouchedOneIs()
    {
        using var profile = new TempProfile();
        var root = Folder(profile, "project", ("a.txt", "on disk\n"), ("b.txt", "b on disk\n"));
        var file = Path.Combine(root, "a.txt");
        await Ui.Run(() =>
        {
            var (window, shell) = OpenWorkbench(profile, root);
            Wait(shell.StartAsync(), "Wicked did not finish starting");
            var a = OpenByClicks(window, shell, "a.txt");

            // Only its time changed (touch, a checkout and back): the text on disk is the text the tab read, so a save just saves.
            Edits.Type(a.Document, "mine ", EditOptions.Default);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(30));
            Assert.True(Wait(shell.Workbench.SaveAsync(a), "the save did not end"));
            Assert.False(Dialog(window).IsVisible);
            Assert.Equal("mine on disk\n", File.ReadAllText(file));

            // Another program writes other text while the tab has unsaved changes: the tab says so, and a save asks.
            a.Document.SetSelections([Selection.Caret(0)]);
            Edits.Type(a.Document, "more ", EditOptions.Default);
            WriteFromOutside(file, "theirs\n", 60);
            Assert.True(Ui.PumpUntil(() => shell.Notices.All.Any(n => n.Key == Bench.ChangedOnDiskKey(file)), 10), "nothing said the file had changed on disk");
            var save = shell.Workbench.SaveAsync(a);
            Answer(window, "DialogCancel");
            Assert.False(Wait(save, "the save did not end"));
            Assert.Equal("theirs\n", File.ReadAllText(file));
            Assert.Equal("more mine on disk\n", a.Document.Text.ToString());

            // Revert File takes the text on disk; after it a save has nothing to ask.
            Wait(shell.RunCommandAsync("workbench.action.files.revert"), "Revert File did not end");
            Assert.Equal("theirs\n", a.Document.Text.ToString());
            Assert.DoesNotContain(shell.Notices.All, n => n.Key == Bench.ChangedOnDiskKey(file));
            a.Document.SetSelections([Selection.Caret(0)]);
            Edits.Type(a.Document, "mine and ", EditOptions.Default);
            Assert.True(Wait(shell.Workbench.SaveAsync(a), "the save did not end"));
            Assert.Equal("mine and theirs\n", File.ReadAllText(file));

            // A tab with nothing unsaved follows the file, also when the save comes before the watcher has told it.
            var b = Wait(shell.Workbench.OpenAsync(Path.Combine(root, "b.txt")), "b.txt did not open")!;
            WriteFromOutside(b.Path!, "b from outside\n", 90);
            Assert.True(Wait(shell.Workbench.SaveAsync(b), "the save did not end"));
            Assert.False(Dialog(window).IsVisible);
            Assert.Equal("b from outside\n", b.Document.Text.ToString());
            Assert.Equal("b from outside\n", File.ReadAllText(b.Path!));
            window.Close();
            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task OpenTabsAreRememberedWhileTheWindowIsStillOpen()
    {
        using var profile = new TempProfile();
        var root = Folder(profile, "project", ("a.txt", "a\n"), ("b.txt", "b\n"), ("c.txt", "c\n"));
        await Ui.Run(() =>
        {
            var (window, shell) = OpenWorkbench(profile, root);
            Wait(shell.StartAsync(), "Wicked did not finish starting");
            Wait(shell.Workbench.OpenAsync(Path.Combine(root, "a.txt")), "a.txt did not open");
            Wait(shell.Workbench.OpenAsync(Path.Combine(root, "b.txt")), "b.txt did not open");
            Wait(shell.Workbench.OpenAsync(Path.Combine(root, "c.txt")), "c.txt did not open");

            // The window is not closed: a crash or a kill from here must find all three in the session, c in front (the last).
            string Session() => File.Exists(profile.Paths.SessionFile) ? File.ReadAllText(profile.Paths.SessionFile) : "";
            Assert.True(Ui.PumpUntil(() => Session() is var s && s.Contains("a.txt", StringComparison.Ordinal) && s.Contains("b.txt", StringComparison.Ordinal) && s.Contains("c.txt", StringComparison.Ordinal), 6), Session());

            // And a closed one is forgotten the same way.
            var b = shell.Workbench.AllTabs.Single(t => t.Title == "b.txt");
            Wait(shell.Workbench.CloseAsync(b, shell.Workbench.ActiveGroup), "b.txt did not close");
            Assert.True(Ui.PumpUntil(() => Wicked.Core.Settings.SessionState.ReadAsync(profile.Paths.SessionFile, CancellationToken.None).GetAwaiter().GetResult().OpenFiles.GetValueOrDefault(root) is { Count: 2 } files && files[^1].EndsWith("c.txt", StringComparison.Ordinal), 6), Session());
            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task AnotherFolderTakesTheWindowOverAndEachFolderKeepsItsTabs()
    {
        using var profile = new TempProfile();
        var first = Folder(profile, "first", ("a.txt", "a\n"));
        var second = Folder(profile, "second", ("b.txt", "b\n"));
        await Ui.Run(() =>
        {
            var (window, shell) = OpenWorkbench(profile, first);
            Wait(shell.StartAsync(), "Wicked did not finish starting");
            Wait(shell.Workbench.OpenAsync(Path.Combine(first, "a.txt")), "a.txt did not open");

            // Open Folder on another folder: the first one's tab leaves with it.
            Wait(shell.OpenFolderAndRememberAsync(second), "the second folder did not open");
            Assert.Equal(second, shell.Workbench.Root);
            Assert.Equal("", Titles(shell));
            Wait(shell.Workbench.OpenAsync(Path.Combine(second, "b.txt")), "b.txt did not open");

            // Back to the first: its tab is there again, the second's is not; and the other way round.
            Wait(shell.OpenFolderAndRememberAsync(first), "the first folder did not open again");
            Assert.Equal("a.txt", Titles(shell));
            Wait(shell.OpenFolderAndRememberAsync(second + Path.DirectorySeparatorChar), "the second folder did not open again");
            Assert.Equal(second, shell.Workbench.Root);
            Assert.Equal("b.txt", Titles(shell));

            // An unsaved file is asked about before the folder is left; Cancel stays, with everything as it was.
            var b = shell.Workbench.AllTabs.Single();
            Edits.Type(b.Document, "edited ", EditOptions.Default);
            var leaving = shell.OpenFolderAndRememberAsync(first);
            Answer(window, "DialogCancel");
            Wait(leaving, "the canceled switch did not end");
            Assert.Equal(second, shell.Workbench.Root);
            Assert.Equal("b.txt*", Titles(shell));

            // Don't Save: the folder changes, and the file on disk was never touched.
            leaving = shell.OpenFolderAndRememberAsync(first);
            Answer(window, "DialogDontSave");
            Wait(leaving, "the switch did not end");
            Assert.Equal(first, shell.Workbench.Root);
            Assert.Equal("a.txt", Titles(shell));
            Assert.Equal("b\n", File.ReadAllText(Path.Combine(second, "b.txt")));
            window.Close();
            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task AFileOpensWhereItWasLeftAndThePanelsStayAsTheyWere()
    {
        using var profile = new TempProfile();
        var root = Folder(profile, "project", ("long.txt", string.Concat(Enumerable.Range(1, 400).Select(i => $"line {i}\n"))), ("other.txt", "other\n"));
        var file = Path.Combine(root, "long.txt");
        var caret = 0;
        await Ui.Run(() =>
        {
            var (window, shell) = OpenWorkbench(profile, root);
            Wait(shell.StartAsync(), "Wicked did not finish starting");
            var tab = OpenByClicks(window, shell, "long.txt");
            caret = tab.Document.Text.Offset(249, 3);
            tab.Document.SetSelections([Selection.Caret(caret)]);
            tab.Editor!.ShowAtTop(240);
            Ui.Pump(0.2);
            Assert.Equal(240, tab.Editor.TopLine);

            // Closed and opened again in the same window: the caret and the view are where they were.
            Wait(shell.Workbench.CloseAsync(tab, shell.Workbench.ActiveGroup), "the file did not close");
            var again = Wait(shell.Workbench.OpenAsync(file), "the file did not open again")!;
            Assert.NotSame(tab, again);
            Assert.Equal(caret, again.Document.Primary.Active);
            Assert.True(Ui.PumpUntil(() => again.Editor?.TopLine == 240, 5), $"top line {again.Editor?.TopLine}");

            // The assistant is closed and the side bar shows Search when the window closes.
            shell.AssistantVisible = false;
            shell.Navigate(ShellRoutes.Search);
            window.Close();
            Assert.True(Ui.PumpUntil(() => !window.IsVisible, 5));
            return 0;
        });

        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(profile.Paths);
            Wait(shell.StartAsync(), "Wicked did not finish starting");
            Assert.True(Ui.PumpUntil(() => shell.Workbench.ActiveTab?.Title == "long.txt", 10), Titles(shell));
            var tab = shell.Workbench.ActiveTab!;
            Assert.Equal(caret, tab.Document.Primary.Active);
            Assert.True(Ui.PumpUntil(() => tab.Editor?.TopLine == 240, 5), $"top line {tab.Editor?.TopLine}");
            Assert.False(shell.AssistantVisible);
            Assert.True(shell.IsSearch);
            window.Close();
            return 0;
        });
    }

    /// <summary>
    /// A restart brings the tabs back as they stood: in their order, with the one in front in front, and with the views that
    /// belong to a file (its Markdown preview, a picture) and the Keyboard Shortcuts editor among them.
    /// </summary>
    [Trait("Tier", "Window")]
    [Fact]
    public async Task ARestartBringsBackTheTabsInTheirOrderWithThePreviewThePictureAndTheShortcutsEditor()
    {
        using var profile = new TempProfile();
        var root = Folder(profile, "project", ("a.txt", "a\n"), ("README.md", "# Shop\n\nSells things.\n"), ("b.txt", "b\n"));
        using (var bitmap = new SkiaSharp.SKBitmap(40, 30))
        {
            bitmap.Erase(SkiaSharp.SKColors.SteelBlue);
            using var data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(Path.Combine(root, "logo.png"), data.ToArray());
        }

        string[] order = ["a.txt", "README.md", "Preview README.md", "b.txt", "logo.png", "Keyboard Shortcuts"];
        await Ui.Run(() =>
        {
            var (first, shell) = OpenWorkbench(profile, root);
            var bench = shell.Workbench;
            Wait(bench.OpenAsync(Path.Combine(root, "a.txt")), "a.txt did not open");
            Wait(bench.OpenAsync(Path.Combine(root, "README.md")), "README.md did not open");
            Wait(shell.RunCommandAsync("markdown.showPreview"), "the preview did not open");
            Wait(bench.OpenAsync(Path.Combine(root, "b.txt")), "b.txt did not open");
            Wait(bench.OpenAsync(Path.Combine(root, "logo.png")), "the picture did not open");
            Wait(shell.RunCommandAsync("workbench.action.openGlobalKeybindings"), "Keyboard Shortcuts did not open");
            Assert.Equal(order, bench.ActiveGroup.Tabs.Select(t => t.Title));
            // The preview is the one left in front.
            bench.ActiveGroup.Activate(bench.ActiveGroup.Tabs[2]);
            Ui.Pump(0.2);
            first.Close();
            Assert.True(Ui.PumpUntil(() => File.Exists(profile.Paths.SessionFile) && File.ReadAllText(profile.Paths.SessionFile).Contains("\"shortcuts\"", StringComparison.Ordinal), 10), "the tabs were not remembered");

            var (window, again) = Ui.Start(profile.Paths);
            Wait(again.StartAsync(), "the second start did not finish");
            Assert.True(Ui.PumpUntil(() => again.Workbench.ActiveGroup.Tabs.Count == order.Length, 10), string.Join(", ", again.Workbench.ActiveGroup.Tabs.Select(t => t.Title)));
            Assert.Equal(order, again.Workbench.ActiveGroup.Tabs.Select(t => t.Title));
            Assert.Equal("Preview README.md", again.Workbench.ActiveTab!.Title);
            // Each is what it was: the preview shows the file's text, the picture is a picture, the shortcuts list its commands.
            var preview = window.GetVisualDescendants().OfType<Wicked.App.Previews.MarkdownPreviewView>().FirstOrDefault(v => v.IsEffectivelyVisible);
            Assert.NotNull(preview);
            Assert.True(Ui.PumpUntil(() => Wicked.Tests.Chat.ChatUi.TextOf(preview).Contains("Sells things.", StringComparison.Ordinal), 5), "the preview does not show the file");
            again.Workbench.ActiveGroup.Activate(again.Workbench.ActiveGroup.Tabs[4]);
            Assert.True(Ui.PumpUntil(() => window.GetVisualDescendants().OfType<Wicked.App.Previews.ImagePreviewView>().Any(v => v.IsEffectivelyVisible && v.Bitmap is not null), 5), "the picture is not shown");
            again.Workbench.ActiveGroup.Activate(again.Workbench.ActiveGroup.Tabs[5]);
            Assert.True(Ui.PumpUntil(() => window.GetVisualDescendants().OfType<ShortcutsView>().Any(v => v.IsEffectivelyVisible), 5), "the Keyboard Shortcuts editor is not shown");
            window.Close();
            return 0;
        });
    }

    /// <summary>A session written by a Wicked that kept only the files' names still opens them, the last one in front.</summary>
    [Trait("Tier", "Window")]
    [Fact]
    public async Task ASessionFromBeforeTabsWereKeptInOrderStillBringsItsFilesBack()
    {
        using var profile = new TempProfile();
        var root = Folder(profile, "project", ("a.txt", "a\n"), ("b.txt", "b\n"), ("c.txt", "c\n"));
        var session = new Wicked.Core.Settings.SessionState
        {
            LastFolder = root, RecentFolders = [root],
            OpenFiles = new() { [root] = [Path.Combine(root, "c.txt"), Path.Combine(root, "gone.txt"), Path.Combine(root, "a.txt")] },
        };
        await session.WriteAsync(profile.Paths.SessionFile, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("\"Kind\"", File.ReadAllText(profile.Paths.SessionFile), StringComparison.OrdinalIgnoreCase);
        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(profile.Paths);
            Wait(shell.StartAsync(), "the start did not finish");
            Assert.True(Ui.PumpUntil(() => shell.Workbench.ActiveGroup.Tabs.Count == 2, 10), string.Join(", ", shell.Workbench.ActiveGroup.Tabs.Select(t => t.Title)));
            Assert.Equal(["c.txt", "a.txt"], shell.Workbench.ActiveGroup.Tabs.Select(t => t.Title));
            Assert.Equal("a.txt", shell.Workbench.ActiveTab!.Title);
            window.Close();
            return 0;
        });
    }

    /// <summary>
    /// A file opened in a second group is the same text there: what is typed in one shows in the other, and after one of
    /// them is saved the other saves later edits without asking whether the file changed on disk.
    /// </summary>
    [Trait("Tier", "Window")]
    [Fact]
    public async Task AFileOpenedInASecondGroupIsTheSameText()
    {
        using var profile = new TempProfile();
        var root = Folder(profile, "project", ("a.txt", "a\n"));
        var path = Path.Combine(root, "a.txt");
        await Ui.Run(() =>
        {
            var (window, shell) = OpenWorkbench(profile, root);
            var bench = shell.Workbench;
            var one = Wait(bench.OpenAsync(path), "a.txt did not open")!;
            Wait(bench.OpenToSideAsync(path), "a.txt did not open to the side");
            Assert.Equal(2, bench.Groups.Count);
            var other = bench.Groups[1].Tabs.Single();
            Assert.NotSame(one, other);
            Assert.Same(one.Document, other.Document);

            one.Document.Apply([new TextChange(one.Document.Text.Length, 0, "one\n")], one.Document.Selections);
            Assert.True(other.IsDirty);
            Assert.True(Wait(bench.SaveAsync(one), "the first save did not finish"));
            Assert.False(other.IsDirty);
            // The time on disk moves on between the saves, as it does for anyone not typing within one clock tick.
            File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(3));
            Wait(bench.ReloadIfChangedAsync(one), "the tab did not look at the file");
            other.Document.Apply([new TextChange(other.Document.Text.Length, 0, "two\n")], other.Document.Selections);
            Assert.True(Wait(bench.SaveAsync(other), "the second save did not finish"));
            Assert.False(Dialog(window).IsVisible);
            Assert.Equal("a\none\ntwo\n", File.ReadAllText(path));
            window.Close();
            return 0;
        });
    }
}

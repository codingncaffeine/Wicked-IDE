using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.VisualTree;
using Wicked.App.Language;
using Wicked.App.Workbench;
using Wicked.Core.Files;
using Wicked.Core.Git;
using Wicked.Core.Lsp;
using static Wicked.Tests.WorkbenchWindowTests;

namespace Wicked.Tests.Git;

/// <summary>What the Explorer and the tabs say beside a file's name: its state in Git, its problems, and that Git ignores it.</summary>
public sealed class FileMarksTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "wk-marks", "project");

    private static string At(params string[] parts) => Path.Combine([Root, .. parts]);

    [Fact]
    public void AFileShowsGitsLetterAndAFolderTheMostPressingStateBelowIt()
    {
        var marks = new FileMarks();
        var raised = 0;
        marks.Changed += () => raised++;
        marks.SetGit(Root,
        [
            new GitChange("src/app.cs", null, GitChangeKind.None, GitChangeKind.Modified, ".M"),
            new GitChange("src/new.cs", null, GitChangeKind.None, GitChangeKind.Untracked, "??"),
            new GitChange("src/staged.cs", null, GitChangeKind.Added, GitChangeKind.None, "A."),
            new GitChange("docs/both.md", null, GitChangeKind.Conflicted, GitChangeKind.Conflicted, "UU"),
            new GitChange("docs/extra/note.md", null, GitChangeKind.None, GitChangeKind.Untracked, "??"),
        ]);
        Assert.Equal(1, raised);
        Assert.Equal(new FileMark("M", "modified"), marks.Of(At("src", "app.cs"), false));
        Assert.Equal(new FileMark("U", "untracked"), marks.Of(At("src", "new.cs"), false));
        Assert.Equal(new FileMark("A", "added"), marks.Of(At("src", "staged.cs"), false));
        Assert.Equal(new FileMark("!", "conflict"), marks.Of(At("docs", "both.md"), false));
        Assert.Equal(FileMark.None, marks.Of(At("src", "clean.cs"), false));

        // A folder: a dot, in the tone of the most pressing thing below it, however deep.
        Assert.Equal(new FileMark("•", "modified"), marks.Of(At("src"), true));
        Assert.Equal(new FileMark("•", "conflict"), marks.Of(At("docs"), true));
        Assert.Equal(new FileMark("•", "untracked"), marks.Of(At("docs", "extra"), true));
        Assert.Equal(new FileMark("•", "conflict"), marks.Of(Root, true));
        Assert.Equal(FileMark.None, marks.Of(At("tests"), true));

        marks.SetGit(null, []);
        Assert.Equal(FileMark.None, marks.Of(At("src", "app.cs"), false));
    }

    [Fact]
    public void ProblemsCountBesideGitsLetterAndTakeTheColor()
    {
        var marks = new FileMarks();
        marks.SetGit(Root, [new GitChange("src/app.cs", null, GitChangeKind.None, GitChangeKind.Modified, ".M")]);
        marks.SetProblems([(At("src", "app.cs"), 2, 5), (At("src", "lint.cs"), 0, 3), (At("lib", "deep", "x.cs"), 1, 0)]);
        Assert.Equal(new FileMark("2, M", "error"), marks.Of(At("src", "app.cs"), false));
        Assert.Equal(new FileMark("3", "warning"), marks.Of(At("src", "lint.cs"), false));
        Assert.Equal(new FileMark("•", "error"), marks.Of(At("src"), true));
        Assert.Equal(new FileMark("•", "error"), marks.Of(At("lib"), true));

        // Fixed: Git's letter is what is left.
        marks.SetProblems([(At("src", "lint.cs"), 0, 3)]);
        Assert.Equal(new FileMark("M", "modified"), marks.Of(At("src", "app.cs"), false));
        Assert.Equal(new FileMark("•", "modified"), marks.Of(At("src"), true));
        Assert.Equal(FileMark.None, marks.Of(At("lib"), true));
    }

    [Fact]
    public void WhatGitIgnoresIsFadedWithEverythingInsideIt()
    {
        var marks = new FileMarks();
        var rules = new IgnoreRules();
        rules.AddGitignore("", ["out/", "*.log"]);
        marks.SetIgnored(Root, rules);
        Assert.Equal(new FileMark("", "ignored"), marks.Of(At("out"), true));
        Assert.Equal(new FileMark("", "ignored"), marks.Of(At("out", "bin", "app.dll"), false));
        Assert.Equal(new FileMark("", "ignored"), marks.Of(At("run.log"), false));
        Assert.Equal(FileMark.None, marks.Of(At("src", "app.cs"), false));
        // Outside the folder the rules are for, nothing is said.
        Assert.Equal(FileMark.None, marks.Of(Path.Combine(Path.GetTempPath(), "elsewhere", "run.log"), false));
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task TheExplorerAndTheTabsShowTheMarks()
    {
        using var profile = new TempProfile();
        var (box, _) = await GitSandbox.CreateAsync();
        using var cleanup = box;
        await box.CommitAsync("base", ("a.txt", "a\n"), ("sub/b.txt", "b\n"), (".gitignore", "out/\n"));
        File.WriteAllText(box.PathOf("a.txt"), "a changed\n");
        File.WriteAllText(box.PathOf("new.txt"), "new\n");
        Directory.CreateDirectory(box.PathOf("out"));
        File.WriteAllText(Path.Combine(box.PathOf("out"), "built.bin"), "x");
        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(profile.Paths);
            shell.SourceControl.Environment = box.Env;
            var opened = shell.OpenFolderAndRememberAsync(box.RepoPath);
            Assert.True(Ui.PumpUntil(() => opened.IsCompleted && Rows(window).Any(), 10), "the folder did not open");
            ExplorerNode Node(string name) => shell.Workbench.ExplorerRoot!.Children.Single(c => c.Name == name);
            string Shown(string name) => $"{Node(name).Badge}|{Node(name).Tone}";
            Assert.True(Ui.PumpUntil(() => Shown("a.txt") == "M|modified" && Shown("out") == "|ignored", 15), $"a.txt {Shown("a.txt")}, out {Shown("out")}");
            Assert.Equal("U|untracked", Shown("new.txt"));
            Assert.Equal("|", Shown("sub"));

            // On screen: the letter stands beside the name, in the name's color, which is not the color of an unmarked name.
            Ui.Pump(0.3);
            var row = Row(window, "a.txt");
            var texts = row.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).ToList();
            Assert.Equal(["a.txt", "M"], texts.Select(t => t.Text));
            Assert.Equal(texts[0].Foreground, texts[1].Foreground);
            var plain = Row(window, "sub").GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "sub");
            Assert.NotEqual(plain.Foreground, texts[0].Foreground);
            // An unmarked name has no color of its own: it is drawn like the text around it, whatever the theme makes that.
            Assert.Equal(TextElement.GetForeground(Row(window, "sub")), plain.Foreground);
            Assert.NotEqual(Brushes.Black, plain.Foreground);

            // The colors are the theme's own for a file's state, not its green and yellow for success and warning: in Tokyo
            // Night a new file is a quiet teal and a changed one a quiet blue.
            var services = Wicked.App.Editor.EditorServices.Ready.Result;
            shell.Themes.Apply(shell.Themes.Find("Tokyo Night"), services);
            Ui.Pump(0.3);
            Color Ink(string name) => ((ISolidColorBrush)Row(window, name).GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == name).Foreground!).Color;
            Assert.Equal((Color.Parse("#449DAB"), Color.Parse("#6183BB")), (Ink("new.txt"), Ink("a.txt")));
            shell.Themes.Apply(shell.Themes.Find("Nordic"), services);
            Ui.Pump(0.3);

            // The file's tab carries the same letter.
            var tab = OpenByClicks(window, shell, "a.txt");
            Assert.Equal(("M", "modified"), (tab.Badge, tab.Tone));
            Assert.True(Ui.PumpUntil(() => window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Name == "TabBadge" && t.IsEffectivelyVisible && t.Text == "M"), 5), "the tab shows no letter");
            TextBlock Title() => window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "TabTitle" && t.IsEffectivelyVisible && t.Text == "a.txt");
            IBrush? AroundTheTitle() => TextElement.GetForeground(Title().GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("tab")));
            Assert.Equal(texts[0].Foreground, Title().Foreground);
            Assert.NotEqual(AroundTheTitle(), Title().Foreground);

            // A problem in a file inside a folder: the folder gets a dot, the file its count, and both the color of an error.
            shell.Language.Problems.SetOwner("build", [new ProblemItem(box.PathOf(Path.Combine("sub", "b.txt")), DiagnosticSeverity.Error, "wrong", "build", null, 0, 0)]);
            Assert.True(Ui.PumpUntil(() => Shown("sub") == "•|error", 5), Shown("sub"));
            Input.Click(window, Row(window, "sub").GetVisualDescendants().OfType<TextBlock>().First());
            Assert.True(Ui.PumpUntil(() => Node("sub").Children.Any(c => c.Name == "b.txt" && c.Badge == "1" && c.Tone == "error"), 5), "b.txt is not marked");
            Shot(window, "marks");

            // Fixed and committed: nothing is marked any more.
            shell.Language.Problems.SetOwner("build", []);
            File.WriteAllText(box.PathOf("a.txt"), "a\n");
            File.Delete(box.PathOf("new.txt"));
            Assert.True(Ui.PumpUntil(() => Shown("a.txt") == "|" && Shown("sub") == "|" && tab.Badge == "", 15), $"a.txt {Shown("a.txt")}, sub {Shown("sub")}, tab {tab.Badge}");

            // The names give their colors back: in the Explorer and on the tab they are drawn like the text around them again.
            Ui.Pump(0.3);
            var name = Row(window, "a.txt").GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "a.txt");
            Assert.Equal(TextElement.GetForeground(Row(window, "a.txt")), name.Foreground);
            Assert.Equal(AroundTheTitle(), Title().Foreground);
            Assert.NotEqual(Brushes.Black, Title().Foreground);
            window.Close();
            return 0;
        });
    }

    /// <summary>A picture of the window for a look, when WICKED_SHOTS names a folder.</summary>
    private static void Shot(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("WICKED_SHOTS") is not { Length: > 0 } folder) return;
        Directory.CreateDirectory(folder);
        Ui.Pump(0.3);
        using var frame = Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(window);
        frame?.Save(Path.Combine(folder, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }
}

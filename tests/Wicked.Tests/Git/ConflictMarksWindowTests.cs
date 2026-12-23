using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Wicked.App.Git;
using Wicked.App.ViewModels;
using Wicked.App.Views;
using Wicked.App.Workbench;
using Wicked.Editor.Features;
using Wicked.Editor.Model;
using static Wicked.Tests.WorkbenchWindowTests;

namespace Wicked.Tests.Git;

/// <summary>A merge conflict in the editor: its sides are marked, each conflict can be settled where it stands, and the same choices are commands.</summary>
public sealed class ConflictMarksWindowTests
{
    private const string Conflicted = "top\n<<<<<<< HEAD\nours 1\nours 2\n=======\ntheirs 1\n>>>>>>> feature/x\nmiddle\n<<<<<<< HEAD\nA\n=======\nB\nC\n>>>>>>> feature/x\nbottom\n";

    private static (MainWindow Window, ShellViewModel Shell, EditorTab Tab, ConflictMarks Marks) Open(TempProfile profile, string text = Conflicted)
    {
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "merged.txt"), text);
        var (window, shell) = OpenWorkbench(profile, root);
        var tab = OpenByClicks(window, shell, "merged.txt");
        Assert.True(Ui.PumpUntil(() => shell.ConflictsOf(tab.Editor!)?.Regions.Length == 2, 5), "the conflicts were not found");
        return (window, shell, tab, shell.ConflictsOf(tab.Editor!)!);
    }

    /// <summary>A picture of the window for a look, when WICKED_SHOTS names a folder.</summary>
    private static void Shot(MainWindow window, string name)
    {
        if (Environment.GetEnvironmentVariable("WICKED_SHOTS") is not { Length: > 0 } folder) return;
        Directory.CreateDirectory(folder);
        Ui.Pump(0.3);
        using var frame = window.CaptureRenderedFrame();
        frame?.Save(Path.Combine(folder, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    private static void Run(ShellViewModel shell, string id)
    {
        var run = shell.RunCommandAsync(id);
        Assert.True(Ui.PumpUntil(() => run.IsCompleted, 10), $"{id} did not finish");
        Ui.Pump(0.1);
    }

    /// <summary>A click on one of the words drawn at the end of a conflict's first line, where the pointer would be.</summary>
    private static void ClickLabel(MainWindow window, EditorTab tab, int line, string label)
    {
        var editor = tab.Editor!;
        Point? at = null;
        Assert.True(Ui.PumpUntil(() => (at = editor.InlayCenter(line, label)) is not null, 5), $"\"{label}\" is not drawn on line {line + 1}");
        var point = editor.TranslatePoint(at!.Value, window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Ui.Pump(0.2);
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task EachConflictIsMarkedAndSettledWithAClick()
    {
        using var profile = new TempProfile();
        await Ui.Run(() =>
        {
            var (window, shell, tab, _) = Open(profile);
            var doc = tab.Document;
            var editor = tab.Editor!;

            // Each side has its own background: lines 2 to 4 are the current side with its marker, 6 and 7 the incoming one.
            var lines = editor.Decorations[ConflictMarks.Layer].Lines.Select(l => (Line: doc.Text.LineOf(l.LineStart), l.Style)).ToList();
            Assert.Equal([1, 2, 3, 8, 9], lines.Where(l => l.Style == LineStyle.ConflictCurrent).Select(l => l.Line));
            Assert.Equal([5, 6, 11, 12, 13], lines.Where(l => l.Style == LineStyle.ConflictIncoming).Select(l => l.Line));

            Shot(window, "conflicts");

            // Accept Incoming on the first conflict: its lines are what is left of it, the second is untouched.
            ClickLabel(window, tab, 1, ConflictMarks.AcceptIncoming);
            Assert.Equal("top\ntheirs 1\nmiddle\n<<<<<<< HEAD\nA\n=======\nB\nC\n>>>>>>> feature/x\nbottom\n", doc.Text.ToString());
            Assert.True(tab.IsDirty);

            // Accept Both on the one that is left; nothing is marked any more.
            Assert.True(Ui.PumpUntil(() => shell.ConflictsOf(editor)!.Regions is [{ StartLine: 3 }], 5));
            ClickLabel(window, tab, 3, ConflictMarks.AcceptBoth);
            Assert.Equal("top\ntheirs 1\nmiddle\nA\nB\nC\nbottom\n", doc.Text.ToString());
            Assert.True(Ui.PumpUntil(() => shell.ConflictsOf(editor)!.Regions.IsEmpty && editor.Decorations[ConflictMarks.Layer].Lines.IsEmpty, 5), "marks were left behind");

            // One Undo for each choice brings its conflict back, markers and all.
            Input.Chord(window, Key.Z, RawInputModifiers.Control);
            Input.Chord(window, Key.Z, RawInputModifiers.Control);
            Assert.Equal(Conflicted, doc.Text.ToString());
            Assert.True(Ui.PumpUntil(() => shell.ConflictsOf(editor)!.Regions.Length == 2, 5));
            window.Close();
            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task TheSameChoicesAreCommandsForTheConflictAtTheCaretAndForTheWholeFile()
    {
        using var profile = new TempProfile();
        await Ui.Run(() =>
        {
            var (_, shell, tab, _) = Open(profile);
            var doc = tab.Document;

            // Next and Previous go around the conflicts.
            doc.SetSelections([Selection.Caret(0)]);
            Run(shell, "merge-conflict.next");
            Assert.Equal(1, doc.Text.LineOf(doc.Primary.Active));
            Run(shell, "merge-conflict.next");
            Assert.Equal(8, doc.Text.LineOf(doc.Primary.Active));
            Run(shell, "merge-conflict.next");
            Assert.Equal(1, doc.Text.LineOf(doc.Primary.Active));
            Run(shell, "merge-conflict.previous");
            Assert.Equal(8, doc.Text.LineOf(doc.Primary.Active));

            // The caret is in the second conflict: Accept Current keeps "A" there and leaves the first conflict alone.
            doc.SetSelections([Selection.Caret(doc.Text.LineStart(11))]);
            Run(shell, "merge-conflict.accept.current");
            Assert.Equal("top\n<<<<<<< HEAD\nours 1\nours 2\n=======\ntheirs 1\n>>>>>>> feature/x\nmiddle\nA\nbottom\n", doc.Text.ToString());

            // Outside any conflict the command changes nothing and says why.
            doc.SetSelections([Selection.Caret(0)]);
            Run(shell, "merge-conflict.accept.incoming");
            Assert.Contains("ours 1", doc.Text.ToString(), StringComparison.Ordinal);
            Assert.Contains(shell.Notices.All, n => n.Text == "The cursor is not in a merge conflict");

            // Compare shows the two sides of the conflict at the caret.
            doc.SetSelections([Selection.Caret(doc.Text.LineStart(2))]);
            Run(shell, "merge-conflict.compare");
            Assert.True(Ui.PumpUntil(() => shell.Workbench.ActiveTab?.CustomView is DiffEditorView { Right: not null }, 10), "no comparison opened");
            var diff = (DiffEditorView)shell.Workbench.ActiveTab!.CustomView!;
            Assert.Equal("merged.txt: Current Change ↔ Incoming Change", shell.Workbench.ActiveTab.Title);
            Assert.Contains("ours 1", diff.Left!.Document.Text.ToString(), StringComparison.Ordinal);
            Assert.Contains("theirs 1", diff.Right!.Document.Text.ToString(), StringComparison.Ordinal);

            // Accept All Incoming settles what is left in one edit.
            shell.Workbench.ActiveGroup.Activate(tab);
            Ui.Pump(0.2);
            Run(shell, "merge-conflict.accept.all-incoming");
            Assert.Equal("top\ntheirs 1\nmiddle\nA\nbottom\n", doc.Text.ToString());
            Run(shell, "merge-conflict.accept.all-both");
            Assert.Contains(shell.Notices.All, n => n.Text == "This file has no merge conflicts");
            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task AConflictAtTheVeryEndOfAFileLeavesNoStrayLine()
    {
        using var profile = new TempProfile();
        await Ui.Run(() =>
        {
            // No line break after the closing marker, and a common ancestor in between (diff3 markers).
            var (_, shell, tab, marks) = OpenOne(profile, "keep\n<<<<<<< HEAD\ncur\n||||||| base\nold\n=======\ninc\n>>>>>>> other");
            var lines = tab.Editor!.Decorations[ConflictMarks.Layer].Lines.Select(l => (Line: tab.Document.Text.LineOf(l.LineStart), l.Style)).ToList();
            Assert.Equal([3, 4], lines.Where(l => l.Style == LineStyle.ConflictBase).Select(l => l.Line));
            Assert.True(marks.Accept(2, Wicked.Core.Git.ConflictChoice.Current));
            Assert.Equal("keep\ncur", tab.Document.Text.ToString());
            return 0;
        });
    }

    private static (MainWindow Window, ShellViewModel Shell, EditorTab Tab, ConflictMarks Marks) OpenOne(TempProfile profile, string text)
    {
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "merged.txt"), text);
        var (window, shell) = OpenWorkbench(profile, root);
        var tab = OpenByClicks(window, shell, "merged.txt");
        Assert.True(Ui.PumpUntil(() => shell.ConflictsOf(tab.Editor!)?.Regions.Length == 1, 5), "the conflict was not found");
        return (window, shell, tab, shell.ConflictsOf(tab.Editor!)!);
    }
}

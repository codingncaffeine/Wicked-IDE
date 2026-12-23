using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Wicked.App.ViewModels;
using Wicked.Editor.Model;
using Wicked.Editor.View;
using Wicked.Tests.Git;
using static Wicked.Tests.WorkbenchWindowTests;

namespace Wicked.Tests;

/// <summary>The View toggles (minimap, whitespace, line numbers, breadcrumbs) and Go to Next / Previous Change.</summary>
public sealed class ViewTogglesTests
{
    private static Task Run(ShellViewModel shell, string id)
    {
        var run = shell.RunCommandAsync(id);
        Assert.True(Ui.PumpUntil(() => run.IsCompleted, 5), $"{id} did not finish");
        Ui.Pump(0.2);
        return run;
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task EachToggleChangesItsSettingAndTheOpenEditor()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "a.txt"), string.Join('\n', Enumerable.Range(0, 30).Select(i => $"line {i}")));
        await Ui.Run(() =>
        {
            var (window, shell) = OpenWorkbench(profile, root);
            var start = shell.StartAsync();
            Assert.True(Ui.PumpUntil(() => start.IsCompleted, 10));
            var tab = OpenByClicks(window, shell, "a.txt");
            var view = tab.Editor!.View;
            var crumbs = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "Crumbs");
            Assert.True(view.ShowMinimap && crumbs.IsVisible);
            var gutter = view.GutterWidth;

            Run(shell, "editor.action.toggleMinimap");
            Assert.False(view.ShowMinimap);
            Assert.False(shell.Settings.Minimap);
            Assert.Contains("\"editor.minimap.enabled\": false", File.ReadAllText(profile.Paths.SettingsFile), StringComparison.Ordinal);

            Run(shell, "editor.action.toggleRenderWhitespace");
            Assert.Equal("none", shell.Settings.RenderWhitespace);
            Run(shell, "editor.action.toggleRenderWhitespace");
            Assert.Equal("all", shell.Settings.RenderWhitespace);

            // Line numbers off: the gutter narrows to the fold arrows' room and the frame draws no numbers.
            Run(shell, "wicked.toggleLineNumbers");
            Assert.Equal(LineNumbersMode.Off, view.LineNumbers);
            Assert.True(view.GutterWidth < gutter, $"the gutter is {view.GutterWidth}, was {gutter}");
            Assert.True(view.BuildFrame().HideLineNumbers);
            Run(shell, "wicked.toggleLineNumbers");
            Assert.Equal(LineNumbersMode.On, view.LineNumbers);

            // Relative: the caret's line shows its own number, the others their distance from it.
            var relative = shell.UpdateSettingsAsync(s => s with { LineNumbers = "relative" });
            Assert.True(Ui.PumpUntil(() => relative.IsCompleted && view.LineNumbers == LineNumbersMode.Relative, 5));
            tab.Document.SetSelections([Selection.Caret(tab.Document.Text.LineStart(2))]);
            var number = view.BuildFrame().LineNumber!;
            Assert.Equal([2, 1, 3, 1, 2], Enumerable.Range(0, 5).Select(l => number(l)!.Value));

            Run(shell, "breadcrumbs.toggle");
            Assert.False(crumbs.IsVisible);
            Run(shell, "breadcrumbs.toggle");
            Assert.True(crumbs.IsVisible);
            window.Close();
            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task ProblemsModelsAndFormatHaveTheKeysPeopleKnow()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "a.txt"), "a\n");
        await Ui.Run(() =>
        {
            var (window, shell) = OpenWorkbench(profile, root);
            OpenByClicks(window, shell, "a.txt");

            // Ctrl+Shift+M is Problems, as everywhere; Models has a key of its own.
            Assert.False(shell.BottomPanel.IsVisible);
            Input.Chord(window, Avalonia.Input.Key.M, Avalonia.Input.RawInputModifiers.Control | Avalonia.Input.RawInputModifiers.Shift);
            Assert.True(Ui.PumpUntil(() => shell.BottomPanel.IsVisible && shell.BottomPanel.Active?.Id == Wicked.App.Shell.PanelIds.Problems, 5), "Ctrl+Shift+M did not open Problems");
            Assert.False(shell.IsModels);
            Input.Chord(window, Avalonia.Input.Key.M, Avalonia.Input.RawInputModifiers.Control | Avalonia.Input.RawInputModifiers.Alt);
            Assert.True(Ui.PumpUntil(() => shell.IsModels, 5), "Ctrl+Alt+M did not open Models");
            Assert.Equal("Ctrl+Shift+M", shell.Keys.DisplayKeysFor("workbench.actions.view.problems"));
            Assert.Equal("Ctrl+Alt+M", shell.Keys.DisplayKeysFor("wicked.showModels"));

            // Format Document shows Shift+Alt+F, and on Linux the key it has there as well.
            Assert.Equal("Shift+Alt+F", shell.Keys.DisplayKeysFor("editor.action.formatDocument"));
            var format = shell.Keys.Bindings.Where(b => b.Command.Id == "editor.action.formatDocument").Select(b => Wicked.App.Shell.KeyNames.Readable(b.Keys)).ToList();
            Assert.Equal(OperatingSystem.IsLinux() ? ["Shift+Alt+F", "Ctrl+Shift+I"] : ["Shift+Alt+F"], format);
            window.Close();
            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task NextAndPreviousChangeGoToEachBlockOfChangedLinesAndWrap()
    {
        using var profile = new TempProfile();
        var (box, _) = await GitSandbox.CreateAsync();
        using var sandbox = box;
        await box.CommitAsync("first", ("notes.txt", string.Join('\n', Enumerable.Range(0, 40).Select(i => $"line {i}")) + "\n"));
        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(profile.Paths);
            shell.SourceControl.Environment = box.Env;
            var opened = shell.OpenFolderAndRememberAsync(box.RepoPath);
            Assert.True(Ui.PumpUntil(() => opened.IsCompleted && Rows(window).Any(), 10), "the folder did not open");
            var tab = OpenByClicks(window, shell, "notes.txt");
            var doc = tab.Document;
            int Line() => doc.Text.LineOf(doc.Primary.Active);

            // Two blocks: lines 5-6 changed, line 30 changed.
            foreach (var line in new[] { 30, 6, 5 })
            {
                doc.SetSelections([Selection.Caret(doc.Text.LineStart(line))]);
                Edits.Type(doc, "X", EditOptions.Default);
            }

            Assert.True(Ui.PumpUntil(() => tab.Editor!.Decorations[ShellViewModel.GitLayer].Gutter.Length >= 3, 10), "no change marks");
            doc.SetSelections([Selection.Caret(0)]);
            Run(shell, "workbench.action.editor.nextChange");
            Assert.Equal(5, Line());
            Run(shell, "workbench.action.editor.nextChange");
            Assert.Equal(30, Line());
            Run(shell, "workbench.action.editor.nextChange");
            Assert.Equal(5, Line()); // wraps to the first
            Run(shell, "workbench.action.editor.previousChange");
            Assert.Equal(30, Line()); // and back round to the last
            window.Close();
            return 0;
        });
    }
}

/// <summary>Word suggestions where no language server runs, and tags closing in HTML, typed through the window.</summary>
public sealed class WordsAndTagsWindowTests
{
    [Trait("Tier", "Window")]
    [Fact]
    public async Task APlainFileSuggestsItsWordsAndHtmlTagsCloseThemselves()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "notes.txt"), "alphabet apple banana\n");
        File.WriteAllText(Path.Combine(root, "page.html"), "<body>\n</body>\n");
        await Ui.Run(() =>
        {
            var (window, shell) = OpenWorkbench(profile, root);
            var start = shell.StartAsync();
            Assert.True(Ui.PumpUntil(() => start.IsCompleted, 10));

            // "al" at the end of notes.txt: alphabet is offered (no server for plain text), Enter puts it in.
            var notes = OpenByClicks(window, shell, "notes.txt");
            notes.Document.SetSelections([Selection.Caret(notes.Document.Text.Length)]);
            window.KeyTextInput("al");
            var ui = shell.Language.UiFor(notes.Editor)!;
            Assert.True(Ui.PumpUntil(() => ui.SuggestionsOpen && ui.Suggestions.Any(s => s.Label == "alphabet"), 10), "no word suggestions");
            Assert.DoesNotContain(ui.Suggestions, s => s.Label == "al");
            window.KeyPress(Avalonia.Input.Key.Enter, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Enter, null);
            Ui.Pump(0.2);
            Assert.EndsWith("\nalphabet", notes.Document.Text.ToString(), StringComparison.Ordinal);

            // In HTML, typing the end of an opening tag closes it, the caret between.
            var page = OpenByClicks(window, shell, "page.html");
            page.Document.SetSelections([Selection.Caret(page.Document.Text.LineStart(1))]);
            window.KeyTextInput("<main");
            window.KeyTextInput(">");
            Ui.Pump(0.1);
            Assert.Equal("<body>\n<main>|</main></body>\n", Wicked.Tests.Editor.Marked.Show(page.Document));
            window.Close();
            return 0;
        });
    }
}

/// <summary>Find in Selection (Alt+L) and the find box's history (Up, Down), through the widget.</summary>
public sealed class FindInSelectionTests
{
    [Trait("Tier", "Window")]
    [Fact]
    public async Task AltLLimitsFindAndReplaceToTheSelectionAndUpRecallsEarlierQueries()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "a.txt"), "one x\ntwo x x\nthree x\n");
        await Ui.Run(() =>
        {
            var (window, shell) = OpenWorkbench(profile, root);
            var tab = OpenByClicks(window, shell, "a.txt");
            var doc = tab.Document;
            var find = tab.Editor!.Find;
            void Press(Avalonia.Input.Key key, Avalonia.Input.RawInputModifiers mods = Avalonia.Input.RawInputModifiers.None) => Input.Chord(window, key, mods);

            // Line two selected, Ctrl+F, "x": four matches in the file.
            doc.SetSelections([new Selection(doc.Text.LineStart(1), doc.Text.LineStart(2))]);
            Press(Avalonia.Input.Key.F, Avalonia.Input.RawInputModifiers.Control);
            Assert.True(Ui.PumpUntil(() => find.IsOpen, 5));
            find.Query = "x";
            Assert.True(Ui.PumpUntil(() => find.Status.EndsWith(" of 4", StringComparison.Ordinal), 5), $"{find.Status}, in selection {find.InSelection}, query '{find.Query}', whole word {find.WholeWord}, case {find.MatchCase}, regex {find.Regex}");

            // Alt+L: only the two on line two.
            Press(Avalonia.Input.Key.L, Avalonia.Input.RawInputModifiers.Alt);
            Assert.True(find.InSelection);
            Assert.True(Ui.PumpUntil(() => find.Status.EndsWith(" of 2", StringComparison.Ordinal), 5), find.Status);

            // Replace All stays inside the selection.
            find.Replacement = "Y";
            find.ReplaceAll();
            Assert.True(Ui.PumpUntil(() => doc.Text.ToString() == "one x\ntwo Y Y\nthree x\n", 5), doc.Text.ToString());

            // History: two searches, then Up walks back through them and Down returns to an empty box.
            Press(Avalonia.Input.Key.L, Avalonia.Input.RawInputModifiers.Alt);
            Assert.False(find.InSelection);
            Press(Avalonia.Input.Key.Enter);
            find.Query = "three";
            Press(Avalonia.Input.Key.Enter);
            find.Query = "";
            Press(Avalonia.Input.Key.Up);
            Assert.Equal("three", find.Query);
            Press(Avalonia.Input.Key.Up);
            Assert.Equal("x", find.Query);
            Press(Avalonia.Input.Key.Down);
            Press(Avalonia.Input.Key.Down);
            Assert.Equal("", find.Query);
            window.Close();
            return 0;
        });
    }
}

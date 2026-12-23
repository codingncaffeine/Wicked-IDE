using Avalonia.Headless;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Wicked.App.ViewModels;
using Wicked.App.Views;
using static Wicked.Tests.WorkbenchWindowTests;

namespace Wicked.Tests;

/// <summary>The palette and every list it shows: the row Enter would take is the row that is marked.</summary>
public sealed class QuickInputWindowTests
{
    /// <summary>What the list shows as chosen: its own selected row, which must be the one the palette would take.</summary>
    private static string Marked(MainWindow window, ShellViewModel shell)
    {
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "List" && l.FindAncestorOfType<QuickInputView>() is not null);
        var rows = list.GetVisualDescendants().OfType<ListBoxItem>().Where(i => i.IsSelected).Select(i => (i.DataContext as QuickItem)?.Label).ToList();
        var taken = shell.QuickInput.Selected >= 0 && shell.QuickInput.Selected < shell.QuickInput.Items.Count ? shell.QuickInput.Items[shell.QuickInput.Selected].Label : "(none)";
        return $"marked [{string.Join(",", rows)}] index {list.SelectedIndex}; Enter takes {taken}";
    }

    private static void AssertFirstIsMarked(MainWindow window, ShellViewModel shell, string when)
    {
        Assert.True(Ui.PumpUntil(() => shell.QuickInput.Items.Count > 0, 10), $"{when}: the list stayed empty");
        var first = shell.QuickInput.Items[0].Label;
        Assert.True(Ui.PumpUntil(() => Marked(window, shell) == $"marked [{first}] index 0; Enter takes {first}", 5), $"{when}: {Marked(window, shell)}");
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task TheFirstRowIsMarkedWheneverAListOpensOrChanges()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "alpha.txt"), "a\n");
        File.WriteAllText(Path.Combine(root, "beta.txt"), "b\n");
        await Ui.Run(() =>
        {
            var (window, shell) = OpenWorkbench(profile, root);
            Assert.True(Ui.PumpUntil(() => shell.Workbench.Index?.Files.Length == 2, 10));

            // The command palette, the first time it opens.
            Input.Chord(window, Key.P, RawInputModifiers.Control | RawInputModifiers.Shift);
            Assert.True(Ui.PumpUntil(() => shell.QuickInput.IsOpen, 5));
            AssertFirstIsMarked(window, shell, "the command palette");

            // Typing narrows it: the first of what is left is marked.
            window.KeyTextInput("close");
            Assert.True(Ui.PumpUntil(() => shell.QuickInput.Items.Count > 0 && shell.QuickInput.Items.All(i => i.Label.Contains("lose", StringComparison.OrdinalIgnoreCase)), 5));
            AssertFirstIsMarked(window, shell, "after typing");

            // Moved down and typed on: back at the first row of the new list.
            Input.Chord(window, Key.Down, RawInputModifiers.None);
            Input.Chord(window, Key.Down, RawInputModifiers.None);
            Assert.Equal(2, shell.QuickInput.Selected);
            window.KeyTextInput(" all");
            Assert.True(Ui.PumpUntil(() => shell.QuickInput.Items.Count > 0 && shell.QuickInput.Items[0].Label.Contains("All", StringComparison.Ordinal), 5));
            AssertFirstIsMarked(window, shell, "after typing more");
            Input.Chord(window, Key.Escape, RawInputModifiers.None);
            Assert.False(shell.QuickInput.IsOpen);

            // Go to File, opened after the palette was used once.
            Input.Chord(window, Key.P, RawInputModifiers.Control);
            Assert.True(Ui.PumpUntil(() => shell.QuickInput.IsOpen, 5));
            window.KeyTextInput("a");
            Assert.True(Ui.PumpUntil(() => shell.QuickInput.Items.Any(i => i.Label == "alpha.txt"), 5));
            AssertFirstIsMarked(window, shell, "Go to File");
            Input.Chord(window, Key.Escape, RawInputModifiers.None);

            // A list of choices (Open Recent has none here; Change Language Mode has many) with its first row marked.
            OpenByClicks(window, shell, "alpha.txt");
            var run = shell.RunCommandAsync("workbench.action.editor.changeLanguageMode");
            Assert.True(Ui.PumpUntil(() => run.IsCompleted && shell.QuickInput.IsOpen, 5));
            AssertFirstIsMarked(window, shell, "a list of choices");
            Input.Chord(window, Key.Escape, RawInputModifiers.None);
            window.Close();
            return 0;
        });
    }
}

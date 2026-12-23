using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Wicked.App.Views;
using static Wicked.Tests.WorkbenchWindowTests;

namespace Wicked.Tests;

/// <summary>A sheet over the editors (Settings) never hides what the user has just asked to see.</summary>
public sealed class CoveredEditorsTests
{
    private static void Press(Window window, Key key, RawInputModifiers modifiers = RawInputModifiers.None) => Input.Chord(window, key, modifiers);

    [Trait("Tier", "Window")]
    [Fact]
    public async Task ATabAskedForWhileSettingsIsOpenIsNotLeftBehindTheSheet()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "alpha.txt"), "a\n");
        File.WriteAllText(Path.Combine(root, "beta.txt"), "b\n");
        await Ui.Run(() =>
        {
            var (window, shell) = OpenWorkbench(profile, root);
            OpenByClicks(window, shell, "alpha.txt");
            Assert.True(Ui.PumpUntil(() => shell.Workbench.Index is not null, 10), "the folder was not indexed");

            // Keyboard Shortcuts from the Settings sheet: the sheet closes and the tab is the one in front, with the keyboard.
            Press(window, Key.OemComma, RawInputModifiers.Control);
            Assert.True(Ui.PumpUntil(() => shell.SettingsOpen, 5), "Settings did not open");
            Press(window, Key.K, RawInputModifiers.Control);
            Press(window, Key.S, RawInputModifiers.Control);
            Assert.True(Ui.PumpUntil(() => window.GetVisualDescendants().OfType<ShortcutsView>().Any(v => v.IsEffectivelyVisible), 5), "no Keyboard Shortcuts tab");
            Assert.False(shell.SettingsOpen, "Keyboard Shortcuts opened behind the Settings sheet");
            var search = window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "ShortcutsSearch");
            Assert.True(Ui.PumpUntil(() => search.IsFocused, 5), "the shortcuts search does not have the keyboard");

            // The same when its tab is already the one in front: asking again still uncovers it.
            Press(window, Key.OemComma, RawInputModifiers.Control);
            Assert.True(Ui.PumpUntil(() => shell.SettingsOpen, 5), "Settings did not open again");
            Press(window, Key.K, RawInputModifiers.Control);
            Press(window, Key.S, RawInputModifiers.Control);
            Assert.True(Ui.PumpUntil(() => !shell.SettingsOpen, 5), "the tab in front stayed behind the Settings sheet");

            // Go to File works over the sheet: its list is on top, and the file picked takes the sheet's place.
            Press(window, Key.OemComma, RawInputModifiers.Control);
            Assert.True(Ui.PumpUntil(() => shell.SettingsOpen, 5), "Settings did not open a third time");
            Press(window, Key.P, RawInputModifiers.Control);
            var query = window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "QueryBox");
            Assert.True(Ui.PumpUntil(() => shell.QuickInput.IsOpen && query.IsFocused, 5), "Go to File did not open");
            var middle = query.TranslatePoint(new Point(query.Bounds.Width / 2, query.Bounds.Height / 2), window)!.Value;
            var hit = window.InputHitTest(middle) as Visual;
            Assert.True(hit is not null && (hit == query || query.IsVisualAncestorOf(hit)), $"the Settings sheet is over Go to File: a click there meets {hit?.GetType().Name}");
            window.KeyTextInput("beta");
            Assert.True(Ui.PumpUntil(() => shell.QuickInput.Items.Any(i => i.Label == "beta.txt"), 10), "beta.txt is not offered");
            Press(window, Key.Enter);
            Assert.True(Ui.PumpUntil(() => shell.Workbench.ActiveTab?.Title == "beta.txt", 5), "beta.txt did not open");
            Assert.False(shell.SettingsOpen, "the file opened behind the Settings sheet");

            // A file opened beside the user's work (the assistant changing it) leaves the sheet alone.
            Press(window, Key.OemComma, RawInputModifiers.Control);
            Assert.True(Ui.PumpUntil(() => shell.SettingsOpen, 5), "Settings did not open a fourth time");
            var beside = shell.Workbench.OpenBesideAsync(Path.Combine(root, "alpha.txt"));
            Assert.True(Ui.PumpUntil(() => beside.IsCompleted, 5));
            Ui.Pump(0.2);
            Assert.True(shell.SettingsOpen, "a file the user did not ask for closed the Settings sheet");
            window.Close();
            return 0;
        });
    }
}

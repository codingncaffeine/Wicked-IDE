using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Wicked.App.Language;
using Wicked.App.Views;
using Wicked.Core.Lsp;
using Wicked.Editor.Model;
using LspRange = Wicked.Core.Lsp.Range;

namespace Wicked.Tests.Lsp;

/// <summary>The breadcrumbs go on past the file's name: the class, then the method the cursor is in.</summary>
public sealed class BreadcrumbSymbolTests
{
    private static DocumentSymbol Symbol(string name, int kind, int fromLine, int toLine, params DocumentSymbol[] children) =>
        new(name, kind, new LspRange(new Position(fromLine, 0), new Position(toLine, 80)), new LspRange(new Position(fromLine, 4), new Position(fromLine, 4 + name.Length)), null, children);

    [Fact]
    public void TheSymbolsAroundAPlaceAreNamedOutermostFirstWithTheOnesBesideEach()
    {
        // Handed over out of order, as a server may: the path is in the file's order all the same.
        DocumentSymbol[] file =
        [
            Symbol("main", 12, 20, 24),
            Symbol("Cart", 5, 0, 10, Symbol("add", 6, 5, 8, Symbol("step", 13, 6, 6)), Symbol("total", 6, 1, 3)),
        ];
        string Path(int line, int character = 10) => string.Join(" > ", SymbolPath.At(file, new Position(line, character)).Select(s => s.Symbol.Name));

        Assert.Equal("Cart > add > step", Path(6));
        Assert.Equal("Cart > add", Path(7));
        Assert.Equal("Cart > total", Path(2));
        Assert.Equal("Cart", Path(9));
        Assert.Equal("main", Path(22));
        Assert.Equal("", Path(15));
        Assert.Equal("", Path(30));
        // The edges belong to the symbol: its first and its last character.
        Assert.Equal("Cart", Path(0, 0));
        Assert.Equal("main", Path(24, 80));
        Assert.Equal("", Path(24, 81));

        var steps = SymbolPath.At(file, new Position(7, 10));
        Assert.Equal(["Cart", "main"], steps[0].Level.Select(s => s.Name));
        Assert.Equal(["total", "add"], steps[1].Level.Select(s => s.Name));
        Assert.Empty(SymbolPath.At([], new Position(0, 0)));
    }

    private static string? Clangd => new[] { "/usr/bin/clangd", "/usr/local/bin/clangd" }.FirstOrDefault(File.Exists);

    private const string Source = """
        struct Cart {
            int total() const { return count; }
            void add(int n) {
                count += n;
            }
            int count = 0;
        };

        int main() {
            Cart cart;
            cart.add(2);
            return cart.total();
        }
        """;

    private static List<string> SymbolCrumbs(Window window) =>
        [.. window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("crumb") && b.IsEffectivelyVisible)
            .Select(b => Avalonia.Automation.AutomationProperties.GetName(b) ?? "")];

    /// <summary>Pictures of the window in the dark and the light theme, for a look, when WICKED_SHOTS names a folder.</summary>
    private static void Shot(Window window, Wicked.App.ViewModels.ShellViewModel shell, string name)
    {
        if (Environment.GetEnvironmentVariable("WICKED_SHOTS") is not { Length: > 0 } folder) return;
        Directory.CreateDirectory(folder);
        foreach (var theme in new[] { "Nordic Light", "Nordic" })
        {
            var set = shell.UpdateSettingsAsync(s => s with { ColorTheme = theme });
            Ui.PumpUntil(() => set.IsCompleted, 5);
            Ui.Pump(0.4);
            using var frame = window.CaptureRenderedFrame();
            frame?.Save(Path.Combine(folder, $"{name}-{theme.Replace(' ', '-').ToLowerInvariant()}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        }
    }

    private static int Handlers(Document document, string eventName) =>
        (typeof(Document).GetField(eventName, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(document) as Delegate)?.GetInvocationList().Length ?? 0;

    [Trait("Tier", "Window")]
    [Fact]
    public async Task TheBreadcrumbsNameTheClassAndMethodAtTheCursorFollowItAndLeadToTheOnesBeside()
    {
        Assert.SkipUnless(Clangd is not null, "clangd is not installed");
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "cart.cpp"), Source);
        File.WriteAllText(Path.Combine(root, "notes.txt"), "plain\n");
        await Ui.Run(() =>
        {
            var (window, shell) = WorkbenchWindowTests.OpenWorkbench(profile, root);
            var tab = WorkbenchWindowTests.OpenByClicks(window, shell, "cart.cpp");
            Assert.True(Ui.PumpUntil(() => shell.Language.DocumentFor(tab)?.Client is not null, 30), "clangd did not take the document");
            void CaretIn(string words) => tab.Document.SetSelections([Selection.Caret(tab.Document.Text.ToString().IndexOf(words, StringComparison.Ordinal) + 2)]);
            bool Shows(params string[] names) => Ui.PumpUntil(() => SymbolCrumbs(window).SequenceEqual(names), 15);

            // At the top of the file the cursor is in the class; inside a method, the method follows the class.
            Assert.True(Shows("Cart"), $"at the start: [{string.Join(" > ", SymbolCrumbs(window))}]");
            CaretIn("count += n");
            Assert.True(Shows("Cart", "add"), $"in add: [{string.Join(" > ", SymbolCrumbs(window))}]");
            CaretIn("cart.add(2)");
            Assert.True(Shows("main"), $"in main: [{string.Join(" > ", SymbolCrumbs(window))}]");
            Shot(window, shell, "breadcrumb-symbols");
            // The path's own crumbs stand before them, as they did.
            var path = window.GetVisualDescendants().OfType<TextBlock>().Where(t => (t.Classes.Contains("crumb") || t.Classes.Contains("crumb-last")) && t.IsEffectivelyVisible).Select(t => t.Text).ToList();
            Assert.Equal(["cart.cpp"], path);

            // A click on a symbol lists the ones at its level, in the file's order, with itself marked; picking one goes there.
            CaretIn("count += n");
            Assert.True(Shows("Cart", "add"));
            var add = window.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("crumb") && b.IsEffectivelyVisible && Avalonia.Automation.AutomationProperties.GetName(b) == "add");
            Assert.True(Ui.PumpUntil(() => add.Bounds.Width > 0, 5), "the crumb was never laid out");
            Input.Click(window, add);
            Assert.True(Ui.PumpUntil(() => shell.QuickInput.IsOpen && shell.QuickInput.Items.Count == 3, 5),
                $"the symbols beside add were not listed: open {shell.QuickInput.IsOpen}, [{string.Join(", ", shell.QuickInput.Items.Select(i => i.Label))}], button at {add.Bounds} visible {add.IsEffectivelyVisible}");
            Assert.Equal(["total", "add", "count"], shell.QuickInput.Items.Select(i => i.Label));
            Assert.Equal(1, shell.QuickInput.Selected);
            Input.Chord(window, Key.Up, RawInputModifiers.None);
            Input.Chord(window, Key.Enter, RawInputModifiers.None);
            Assert.True(Shows("Cart", "total"), $"after picking total: [{string.Join(" > ", SymbolCrumbs(window))}]");
            var (line, _) = tab.Document.Text.Position(tab.Document.Primary.Active);
            Assert.Equal(1, line);

            // A method renamed by typing: the crumb says the new name a moment after the typing stops.
            var at = tab.Document.Text.ToString().IndexOf("total()", StringComparison.Ordinal);
            tab.Document.Apply([new TextChange(at, "total".Length, "sum")], [Selection.Caret(at + 1)]);
            Assert.True(Shows("Cart", "sum"), $"after the rename: [{string.Join(" > ", SymbolCrumbs(window))}]");

            // Another file in front: its own crumbs (none, it has no symbols), and the first file is let go of. Coming back
            // takes it up again, once: after two round trips the file has exactly the listeners it had before the first.
            var (changed, moved) = (Handlers(tab.Document, nameof(Document.Changed)), Handlers(tab.Document, nameof(Document.SelectionsChanged)));
            for (var trip = 0; trip < 2; trip++)
            {
                var notes = shell.Workbench.OpenAsync(Path.Combine(root, "notes.txt"));
                Assert.True(Ui.PumpUntil(() => notes.IsCompleted && shell.Workbench.ActiveTab?.Title == "notes.txt", 5));
                Assert.True(Shows(), $"with notes.txt in front: [{string.Join(" > ", SymbolCrumbs(window))}]");
                Assert.True(Handlers(tab.Document, nameof(Document.Changed)) < changed && Handlers(tab.Document, nameof(Document.SelectionsChanged)) < moved, "the file out of sight is still listened to");
                shell.Workbench.ActiveGroup.Activate(tab);
                Assert.True(Shows("Cart", "sum"), $"back in cart.cpp: [{string.Join(" > ", SymbolCrumbs(window))}]");
                Assert.True(Ui.PumpUntil(() => (changed, moved) == (Handlers(tab.Document, nameof(Document.Changed)), Handlers(tab.Document, nameof(Document.SelectionsChanged))), 5),
                    $"trip {trip}: {changed} and {moved} listeners before, {Handlers(tab.Document, nameof(Document.Changed))} and {Handlers(tab.Document, nameof(Document.SelectionsChanged))} after");
            }

            // With the breadcrumbs turned off, the file's symbols are not followed at all.
            var off = shell.UpdateSettingsAsync(s => s with { Breadcrumbs = false });
            Assert.True(Ui.PumpUntil(() => off.IsCompleted && !window.GetVisualDescendants().OfType<EditorGroupView>().First().FindControl<Border>("Crumbs")!.IsVisible, 5), "the breadcrumbs stayed");
            Assert.Equal((changed - 1, moved - 1), (Handlers(tab.Document, nameof(Document.Changed)), Handlers(tab.Document, nameof(Document.SelectionsChanged))));
            window.Close();
            return 0;
        });
    }
}

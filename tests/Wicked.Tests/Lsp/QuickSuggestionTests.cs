using Avalonia.Headless;
using Avalonia.Input;
using Wicked.App.Language;
using Wicked.App.ViewModels;
using Wicked.App.Views;
using Wicked.App.Workbench;
using Wicked.Editor.Model;
using static Wicked.Tests.WorkbenchWindowTests;

namespace Wicked.Tests.Lsp;

/// <summary>
/// Where suggestions open by themselves and where they stay out of the way: in code, not in a comment, a string or prose;
/// and Enter is a new line whenever taking the suggestion would change nothing.
/// </summary>
public sealed class QuickSuggestionTests
{
    private const string Script = "const item = 1;\nconst items = [];\nconst itemCount = 0;\n";

    private static (MainWindow Window, ShellViewModel Shell, EditorTab Tab, EditorLanguageUi Ui) Open(TempProfile profile, string name, string text)
    {
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, name), text);
        var (window, shell) = OpenWorkbench(profile, root);
        var tab = OpenByClicks(window, shell, name);
        var ui = shell.Language.UiFor(tab.Editor!)!;
        // The highlighting has read the file: where a comment or a string is, is known.
        tab.Document.SetSelections([Selection.Caret(tab.Document.Text.Length)]);
        Wicked.Tests.Ui.Pump(0.5);
        return (window, shell, tab, ui);
    }

    /// <summary>Typed as a person types: a key at a time, the app working in between.</summary>
    private static void Type(MainWindow window, string text)
    {
        foreach (var c in text)
        {
            window.KeyTextInput(c.ToString());
            Wicked.Tests.Ui.Pump(0.06);
        }
    }

    private static void Enter(MainWindow window)
    {
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Wicked.Tests.Ui.Pump(0.15);
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task SuggestionsOpenInCodeButNotInACommentOrAString()
    {
        using var profile = new TempProfile();
        await Wicked.Tests.Ui.Run(() =>
        {
            var (window, _, tab, ui) = Open(profile, "notes.js", Script);
            var doc = tab.Document;

            // In code, a word being typed brings up the words that start like it.
            Type(window, "ite");
            Assert.True(Wicked.Tests.Ui.PumpUntil(() => ui.SuggestionsOpen && ui.Suggestions.Any(s => s.Label == "itemCount"), 5), "no suggestions while typing code");
            Input.Chord(window, Key.Escape, RawInputModifiers.None);
            Assert.False(ui.SuggestionsOpen);
            Type(window, "ms;");
            Enter(window);

            // In a comment the same word brings up nothing, and Enter starts the next line.
            var lines = doc.Text.LineCount;
            Type(window, "// a note about the ite");
            Wicked.Tests.Ui.Pump(0.8);
            Assert.False(ui.SuggestionsOpen, "suggestions opened inside a comment");
            Enter(window);
            Assert.Equal(lines + 1, doc.Text.LineCount);
            Assert.Equal("// a note about the ite", doc.Text.Line(lines - 1));

            // The same inside a string.
            Type(window, "const text = \"some ite");
            Wicked.Tests.Ui.Pump(0.8);
            Assert.False(ui.SuggestionsOpen, "suggestions opened inside a string");
            Assert.Contains("\"some ite", doc.Text.Line(doc.Text.LineOf(doc.Primary.Active)), StringComparison.Ordinal);

            // Ctrl+Space still asks for them anywhere.
            Input.Chord(window, Key.Space, RawInputModifiers.Control);
            Assert.True(Wicked.Tests.Ui.PumpUntil(() => ui.SuggestionsOpen, 5), "Ctrl+Space opened nothing inside a string");
            window.Close();
            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task EnterIsANewLineWhenTheSuggestionIsWhatWasTyped()
    {
        using var profile = new TempProfile();
        await Wicked.Tests.Ui.Run(() =>
        {
            var (window, _, tab, ui) = Open(profile, "notes.js", Script);
            var doc = tab.Document;

            // "item" is typed out; the list still shows it, with "items" and "itemCount" below. Enter breaks the line.
            Type(window, "item");
            Assert.True(Wicked.Tests.Ui.PumpUntil(() => ui.SuggestionsOpen && ui.Suggestions.Count >= 2 && ui.Suggestions[0].Label == "item", 5), $"the list: {string.Join(",", ui.Suggestions.Select(s => s.Label))}");
            var lines = doc.Text.LineCount;
            Enter(window);
            Assert.False(ui.SuggestionsOpen);
            Assert.Equal(lines + 1, doc.Text.LineCount);
            Assert.Equal("item", doc.Text.Line(lines - 1));

            // A suggestion that completes the word is still taken with Enter, and the line is not broken.
            Type(window, "itemC");
            Assert.True(Wicked.Tests.Ui.PumpUntil(() => ui.SuggestionsOpen && ui.Suggestions.Count > 0 && ui.Suggestions[0].Label == "itemCount", 5), $"the list: {string.Join(",", ui.Suggestions.Select(s => s.Label))}");
            lines = doc.Text.LineCount;
            Enter(window);
            Assert.True(Wicked.Tests.Ui.PumpUntil(() => doc.Text.Line(lines - 1) == "itemCount", 5), $"the line is '{doc.Text.Line(lines - 1)}'");
            Assert.Equal(lines, doc.Text.LineCount);
            window.Close();
            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task ProseIsNotInterruptedBySuggestions()
    {
        using var profile = new TempProfile();
        await Wicked.Tests.Ui.Run(() =>
        {
            var (window, _, tab, ui) = Open(profile, "notes.md", "# Items\n\nThe itemized list and the items in it.\n");
            var doc = tab.Document;
            var lines = doc.Text.LineCount;
            Type(window, "More ite");
            Wicked.Tests.Ui.Pump(0.8);
            Assert.False(ui.SuggestionsOpen, "suggestions opened while writing Markdown");
            Enter(window);
            Assert.Equal(lines + 1, doc.Text.LineCount);
            Assert.Equal("More ite", doc.Text.Line(lines - 1));
            window.Close();
            return 0;
        });
    }
}

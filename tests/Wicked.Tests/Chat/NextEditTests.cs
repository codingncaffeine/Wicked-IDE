using Avalonia.Input;
using Avalonia.Headless;
using Wicked.App.Assistant;
using Wicked.Core.Catalog;
using Wicked.Core.Chat;
using Wicked.Editor.Features;
using Wicked.Editor.Model;

namespace Wicked.Tests.Chat;

/// <summary>Next edits: the prompt, what of an answer is worth offering, and Tab through a rename in the window.</summary>
public sealed class NextEditTests
{
    [Fact]
    public void ThePromptIsInTheFormTheModelWasTrainedOn()
    {
        var prompt = NextEditEngine.Prompt(new NextEditRequest("m", "a.py", [new NextEditChange("a.py", "x = 1", "y = 1")], "x = 1\nprint(x)", "y = 1\nprint(x)"));
        Assert.Equal("<|file_sep|>a.py.diff\noriginal:\nx = 1\nupdated:\ny = 1\n<|file_sep|>original/a.py\nx = 1\nprint(x)\n<|file_sep|>current/a.py\ny = 1\nprint(x)\n<|file_sep|>updated/a.py", prompt);
        // Code that holds the separator cannot begin a section.
        Assert.DoesNotContain("<|file_sep|>evil", NextEditEngine.Prompt(new NextEditRequest("m", "a.py", [], "", "<|file_sep|>evil")), StringComparison.Ordinal);
    }

    [Fact]
    public void AnAnswerCutOffByTheLimitIsNoAnswer()
    {
        Assert.Null(NextEditEngine.Parse("""{"content":"a","stop_type":"limit"}"""));
        Assert.Equal("a\nb", NextEditEngine.Parse("""{"content":"a\r\nb","stop_type":"word"}"""));
    }

    [Theory]
    [InlineData("a\nb\nc", "\na\nB\nc\n", "1,1:B")]                 // one line changed
    [InlineData("a\nb\nc", "a\nB\nC", "1,1:B 2,1:C")]               // changed one for one: one at a time
    [InlineData("a\nb\nc", "a\nb\nx\ny\nc", "2,0:x|y")]             // lines added
    [InlineData("a\nb\nc", "a\nc", "1,1:")]                         // a line gone
    [InlineData("a\nb", "import x\n\na\nb", "")]                    // an import put before the stretch
    [InlineData("\na\nb\n\n", "a\nb", "")]                          // only the empty lines round it lost
    [InlineData("a\nb", "a  \nb", "")]                              // only spaces at a line's end
    [InlineData("a\nb", "", "")]
    public void OnlyEditsWorthAKeystrokeAreOffered(string current, string updated, string expected) =>
        Assert.Equal(expected, string.Join(' ', NextEdits.Find(current, updated).Select(h => $"{h.Start},{h.Count}:{string.Join('|', h.Lines)}")));

    [Fact]
    public void AnEditThatOnlyTakesTheLastChangeBackIsNotOffered() =>
        Assert.Empty(NextEdits.Find("int lines;\nuse(items);", "int items;\nuse(items);", new NextEditChange("a.cs", "int items;", "int lines;")));

    [Theory]
    [InlineData("sweepai/sweep-next-edit-1.5B", true)]
    [InlineData("someone/Sweep-Next-Edit-0.5B-GGUF", true)]
    [InlineData("someone/sweep-next-edit-v2-7B-GGUF", false)]
    [InlineData("ggml-org/Qwen2.5-Coder-1.5B-Q8_0-GGUF", false)]
    public void TheModelsWithThisPromptAreKnownByName(string id, bool expected) => Assert.Equal(expected, ModelUse.PredictsEdits(id));

    /// <summary>A picture of the window for a look, when WICKED_SHOTS names a folder.</summary>
    private static void Shot(Avalonia.Controls.Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("WICKED_SHOTS") is not { Length: > 0 } folder) return;
        Ui.Pump(0.3);
        using var frame = window.CaptureRenderedFrame();
        frame?.Save(Path.Combine(folder, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task ARenameIsFollowedThroughTheFileWithTabAndUndoneOneStepAtATime()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        var filler = string.Concat(Enumerable.Range(0, 40).Select(i => $"// {i}\n"));
        File.WriteAllText(Path.Combine(root, "cart.cs"), "var items = 1;\nuse(items);\n" + filler + "end(items);\n");
        var world = new ChatWorld();
        world.Runtime.Set(new RunningModel("chat:Q4", "Chat", RunState.Loaded, null, false, false, 8192, null),
                          new RunningModel("sweep:Q8_0", "Next Edit", RunState.Unloaded, null, false, false, 8192, null, Chats: false, NextEdits: true));
        world.NextEdits.Answer = r => r.Current.Replace("(items)", "(lines)", StringComparison.Ordinal);
        await Ui.Run(() =>
        {
            var (window, shell) = world.Start(profile.Paths);
            var opened = shell.OpenFolderAndRememberAsync(root);
            Assert.True(Ui.PumpUntil(() => opened.IsCompleted && WorkbenchWindowTests.Rows(window).Any(), 10));
            var tab = WorkbenchWindowTests.OpenByClicks(window, shell, "cart.cs");
            var doc = tab.Document;
            var edits = shell.NextEditsFor(tab.Editor)!;
            tab.Editor!.Focus();
            doc.SetSelections([new Selection(4, 9)]);
            window.KeyTextInput("lines");
            Assert.True(Ui.PumpUntil(() => edits.Suggestion is not null, 10), "nothing was suggested after the rename");
            var asked = world.NextEdits.Requests.Last();
            Assert.Equal(("sweep:Q8_0", "cart.cs"), (asked.Model, asked.File));
            Assert.Equal(new NextEditChange("cart.cs", "var items = 1;", "var lines = 1;"), asked.Changes.Single());
            Assert.StartsWith("var items = 1;\nuse(items);", asked.Original, StringComparison.Ordinal);
            Assert.StartsWith("var lines = 1;\nuse(items);", asked.Current, StringComparison.Ordinal);
            var drawn = tab.Editor.Decorations[NextEditSuggestions.Layer];
            Assert.Contains(drawn.Inline, i => i.Text == "lines" && i.Style == InlineStyle.Ghost);
            Assert.Contains(drawn.Inline, i => i.Text == "Tab: go to line 2");
            Assert.Equal("items", doc.Text.Substring(drawn.Ranges[0].Start, drawn.Ranges[0].End - drawn.Ranges[0].Start));

            Shot(window, "next-edit-1-suggested");

            // The first Tab goes to the line and changes nothing, the second takes the edit.
            Input.Chord(window, Key.Tab, RawInputModifiers.None);
            Assert.Equal(1, doc.Text.LineOf(doc.Primary.Active));
            Assert.Contains("use(items);", doc.Text.ToString(), StringComparison.Ordinal);
            Shot(window, "next-edit-2-on-the-line");
            Input.Chord(window, Key.Tab, RawInputModifiers.None);
            Assert.Contains("use(lines);", doc.Text.ToString(), StringComparison.Ordinal);

            // The last use is far below what was asked about: the old name leads there.
            Assert.True(Ui.PumpUntil(() => edits.Suggestion is not null, 10), "the use far below was not found");
            Assert.Equal(42, doc.Text.LineOf(edits.Suggestion!.Start));
            Input.Chord(window, Key.Tab, RawInputModifiers.None);
            Input.Chord(window, Key.Tab, RawInputModifiers.None);
            Assert.DoesNotContain("items", doc.Text.ToString(), StringComparison.Ordinal);
            doc.Undo();
            Assert.Contains("use(lines);", doc.Text.ToString(), StringComparison.Ordinal);
            Assert.Contains("end(items);", doc.Text.ToString(), StringComparison.Ordinal);

            // What Undo took back is not offered again.
            Ui.Pump(0.8);
            Assert.Null(edits.Suggestion);

            // Escape drops a suggestion, and with the setting off nothing is asked.
            doc.SetSelections([Selection.Caret(doc.Text.LineStart(40))]);
            window.KeyTextInput("z");
            Assert.True(Ui.PumpUntil(() => edits.Suggestion is not null, 10), "nothing after another change");
            Input.Chord(window, Key.Escape, RawInputModifiers.None);
            Assert.Null(edits.Suggestion);
            Assert.Empty(tab.Editor.Decorations[NextEditSuggestions.Layer].Inline);
            var off = shell.UpdateSettingsAsync(s => s with { NextEditSuggestions = false });
            Assert.True(Ui.PumpUntil(() => off.IsCompleted, 10));
            var before = world.NextEdits.Requests.Count;
            window.KeyTextInput("x");
            Ui.Pump(0.8);
            Assert.Equal(before, world.NextEdits.Requests.Count);
            window.Close();
            return 0;
        });
    }
}

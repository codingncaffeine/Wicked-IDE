using Avalonia.Input;
using Wicked.App.Editor;
using Wicked.App.Shell;
using Wicked.Core.Settings;

namespace Wicked.Tests;

public sealed class KeybindingsTests
{
    [Theory]
    [InlineData("ctrl+shift+k", "Ctrl+Shift+K")]
    [InlineData("ctrl+k ctrl+o", "Ctrl+K Ctrl+O")]
    [InlineData("ctrl+/", "Ctrl+Oem2")]
    [InlineData("alt+pagedown", "Alt+PageDown")]
    [InlineData("ctrl++", "Ctrl+OemPlus")]
    [InlineData("shift+f3", "Shift+F3")]
    [InlineData("cmd+1", "Meta+D1")]
    public void VsCodeKeysTranslate(string vscode, string avalonia) => Assert.Equal(avalonia, Keybindings.Translate(vscode));

    [Fact]
    public void UnknownKeysAreSkippedAndCommentsAllowed()
    {
        var (bindings, problem) = Keybindings.Parse("""
            // mine
            [
              { "key": "ctrl+shift+d", "command": "editor.action.copyLinesDownAction" },
              { "key": "ctrl+nosuchkey", "command": "x" },
              { "key": "ctrl+w", "command": "-workbench.action.closeActiveEditor" },
            ]
            """);
        Assert.Null(problem);
        Assert.Equal(2, bindings.Count);
        Assert.True(bindings[1].Remove);
        Assert.Equal("workbench.action.closeActiveEditor", bindings[1].Command);
    }

    [Fact]
    public void ABrokenFileSaysSo() => Assert.NotNull(Keybindings.Parse("[ { \"key\": ").Problem);

    [Fact]
    public void OverridesComeFirstAndRemovalsGo()
    {
        var commands = new List<WorkbenchCommand>
        {
            new("a", "", "A", "Ctrl+W", () => Task.CompletedTask),
            new("b", "", "B", null, () => Task.CompletedTask),
        };
        var keys = new KeyDispatcher(commands, [new Keybinding("Ctrl+W", "a", Remove: true), new Keybinding("Ctrl+K Ctrl+B", "b", Remove: false)]);
        Assert.Equal("", keys.KeysFor("a"));
        Assert.Equal("Ctrl+K Ctrl+B", keys.KeysFor("b"));
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task KeybindingsJsonEditedByHandRebindsAnEditorCommand()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "p");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "a.txt"), "one\ntwo\nthree\n");
        try
        {
            await Ui.Run(() =>
            {
                var (window, shell) = Ui.Start(profile.Paths);
                var start = shell.StartAsync();
                Assert.True(Ui.PumpUntil(() => start.IsCompleted, 10));
                var opening = shell.Workbench.OpenAsync(Path.Combine(root, "a.txt"));
                Assert.True(Ui.PumpUntil(() => opening.IsCompleted && shell.Workbench.ActiveTab?.Editor is not null, 5));
                var editor = shell.Workbench.ActiveTab!.Editor!;
                Input.Click(window, editor);
                editor.Document.SetSelections([Wicked.Editor.Model.Selection.Caret(0)]);

                Directory.CreateDirectory(profile.Paths.Config);
                File.WriteAllText(profile.Paths.KeybindingsFile, "[ { \"key\": \"ctrl+e\", \"command\": \"editor.action.deleteLines\" } ]");
                Assert.True(Ui.PumpUntil(() => EditorKeymap.Effective[0].Command.Id == "editor.action.deleteLines", 5), "the file was not applied");

                Input.Chord(window, Key.E, RawInputModifiers.Control);
                Assert.Equal("two\nthree\n", editor.Document.Text.ToString());
                window.Close();
                return 0;
            });
        }
        finally
        {
            EditorKeymap.Apply([]);
        }
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task AKeyWithAWhenClauseAppliesOnlyWhereTheClauseHolds()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "p");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "a.txt"), "one\ntwo\nthree\n");
        File.WriteAllText(Path.Combine(root, "b.md"), "one\ntwo\nthree\n");
        try
        {
            await Ui.Run(() =>
            {
                var (window, shell) = Ui.Start(profile.Paths);
                var start = shell.StartAsync();
                Assert.True(Ui.PumpUntil(() => start.IsCompleted, 10));

                // One key, two commands: it deletes a line in Markdown and shows or hides the side bar in plain text.
                Directory.CreateDirectory(profile.Paths.Config);
                File.WriteAllText(profile.Paths.KeybindingsFile, """
                    [
                      { "key": "ctrl+e", "command": "editor.action.deleteLines", "when": "editorTextFocus && editorLangId == markdown" },
                      { "key": "ctrl+e", "command": "workbench.action.toggleSidebarVisibility", "when": "editorLangId == plaintext" }
                    ]
                    """);
                Assert.True(Ui.PumpUntil(() => EditorKeymap.Effective[0].Command.Id == "editor.action.deleteLines", 5), "the file was not applied");

                var opening = shell.Workbench.OpenAsync(Path.Combine(root, "a.txt"));
                Assert.True(Ui.PumpUntil(() => opening.IsCompleted && shell.Workbench.ActiveTab?.Editor is not null, 5));
                var text = shell.Workbench.ActiveTab!.Editor!;
                Input.Click(window, text);
                text.Document.SetSelections([Wicked.Editor.Model.Selection.Caret(0)]);
                Assert.True(shell.SidebarVisible);
                Input.Chord(window, Key.E, RawInputModifiers.Control);
                Assert.True(Ui.PumpUntil(() => !shell.SidebarVisible, 5), "the side bar's key did not apply in a plain text file");
                Assert.Equal("one\ntwo\nthree\n", text.Document.Text.ToString());

                opening = shell.Workbench.OpenAsync(Path.Combine(root, "b.md"));
                Assert.True(Ui.PumpUntil(() => opening.IsCompleted && shell.Workbench.ActiveTab?.Editor is { } e && e != text, 5));
                var markdown = shell.Workbench.ActiveTab!.Editor!;
                Input.Click(window, markdown);
                markdown.Document.SetSelections([Wicked.Editor.Model.Selection.Caret(0)]);
                Input.Chord(window, Key.E, RawInputModifiers.Control);
                Assert.Equal("two\nthree\n", markdown.Document.Text.ToString());
                Ui.Pump(0.2);
                Assert.False(shell.SidebarVisible, "the side bar's key applied in a Markdown file too");
                window.Close();
                return 0;
            });
        }
        finally
        {
            EditorKeymap.Apply([]);
        }
    }

    [Fact]
    public void ACommandThatWasRenamedIsStillFoundUnderItsOldId()
    {
        // The command was spelled the British way until 0.0.6; a keybindings.json from then keeps working.
        var old = "wicked.selectCodeColo" + "urs";
        var (bindings, problem) = Keybindings.Parse($$"""[{ "key": "ctrl+alt+c", "command": "{{old}}" }, { "key": "ctrl+k ctrl+t", "command": "-{{old}}" }]""");

        Assert.Null(problem);
        Assert.Equal(["wicked.selectCodeColors", "wicked.selectCodeColors"], bindings.Select(b => b.Command));
        Assert.Equal([false, true], bindings.Select(b => b.Remove));
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Wicked.App.Editor;
using Wicked.App.Shell;
using Wicked.App.Views;

namespace Wicked.Tests;

/// <summary>What a build prints about a file in the Output panel is a link to that line of the file.</summary>
public sealed class OutputLinksTests
{
    [Trait("Tier", "Window")]
    [Fact]
    public async Task AFileNamedInTheOutputIsMarkedUnderThePointerAndCtrlClickOpensItAtItsLine()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "src", "cart.ts"), "const a = 1;\nconst b = 2;\nconst total: number = \"x\";\n");
        File.WriteAllText(Path.Combine(root, "README.md"), "# Shop\n");
        var notices = new Wicked.Core.NoticeBoard();
        await Ui.Run(() =>
        {
            var (window, shell) = Ui.Start(profile.Paths, notices);
            var opened = shell.OpenFolderAndRememberAsync(root);
            Assert.True(Ui.PumpUntil(() => opened.IsCompleted && shell.Workbench.Index is not null, 10), "the folder did not open");
            const string channel = "Task - build";
            shell.Output.Write(channel, "> tsc -p .");
            shell.Output.Write(channel, "src/cart.ts(3,7): error TS2322: Type 'string' is not assignable to type 'number'.");
            shell.Output.Write(channel, "cart.ts:2:1 - a note from a tool that ran inside src");
            shell.Output.Write(channel, "missing/none.ts(1,1): error TS6053: File not found.");
            shell.BottomPanel.Show(PanelIds.Output);
            Assert.True(Ui.PumpUntil(() => shell.Output.Channels.Any(c => c.Name == channel), 5), "the build's channel was not listed");
            shell.Output.Shown = shell.Output.Channel(channel);
            CodeEditor? Shown() => window.GetVisualDescendants().OfType<CodeEditor>().FirstOrDefault(e => e.Name == "OutputEditor" && e.IsEffectivelyVisible);
            Assert.True(Ui.PumpUntil(() => Shown()?.Document.Text.ToString().Contains("TS6053", StringComparison.Ordinal) == true, 10), "the output is not shown");
            var editor = Shown()!;
            Ui.Pump(0.2);
            var text = editor.Document.Text.ToString();
            Point Over(string words, int into)
            {
                var box = editor.RectOf(text.IndexOf(words, StringComparison.Ordinal) + into);
                return editor.TranslatePoint(new Point(box.X + 2, box.Y + box.Height / 2), window)!.Value;
            }

            string Marked() => string.Join("|", editor.Decorations[OutputLinks.Layer].Ranges.Select(r => text[r.Start..r.End]));

            // Over the file reference: it is marked as a link, whole, and the tip says how to follow it.
            window.MouseMove(Over("src/cart.ts(3,7)", 5), RawInputModifiers.None);
            Assert.True(Ui.PumpUntil(() => Marked() == "src/cart.ts(3,7)", 5), $"marked: [{Marked()}]");
            Assert.Equal(OutputLinks.Tip, ToolTip.GetTip(editor));

            // Over the words after it: nothing is marked.
            window.MouseMove(Over("is not assignable", 3), RawInputModifiers.None);
            Assert.True(Ui.PumpUntil(() => Marked() == "", 5), $"still marked: [{Marked()}]");
            Assert.Null(ToolTip.GetTip(editor));

            // A plain click on the reference places the caret there (the text is still to select and copy); nothing opens.
            var onLink = Over("src/cart.ts(3,7)", 5);
            window.MouseMove(onLink, RawInputModifiers.None);
            window.MouseDown(onLink, MouseButton.Left);
            window.MouseUp(onLink, MouseButton.Left);
            Ui.Pump(0.2);
            Assert.Null(shell.Workbench.ActiveTab);
            Assert.Equal(text.IndexOf("src/cart.ts(3,7)", StringComparison.Ordinal) + 5, editor.Document.Primary.Active);

            // Ctrl+click opens the file with the caret at the line and column of the message.
            window.MouseDown(onLink, MouseButton.Left, RawInputModifiers.Control);
            window.MouseUp(onLink, MouseButton.Left, RawInputModifiers.Control);
            Assert.True(Ui.PumpUntil(() => shell.Workbench.ActiveTab is { Title: "cart.ts" } tab && tab.Document.Text.Position(tab.Document.Primary.Active) == (2, 6), 10),
                $"cart.ts did not open at line 3, column 7: {shell.Workbench.ActiveTab?.Title} {shell.Workbench.ActiveTab?.Document.Primary.Active}");

            // A path written from inside a folder of the project finds the one file that ends that way.
            var bare = Over("cart.ts:2:1", 2);
            window.MouseMove(bare, RawInputModifiers.None);
            Assert.True(Ui.PumpUntil(() => Marked() == "cart.ts:2:1", 5), $"marked: [{Marked()}]");
            window.MouseDown(bare, MouseButton.Left, RawInputModifiers.Control);
            window.MouseUp(bare, MouseButton.Left, RawInputModifiers.Control);
            Assert.True(Ui.PumpUntil(() => shell.Workbench.ActiveTab is { Title: "cart.ts" } tab && tab.Document.Text.Position(tab.Document.Primary.Active) == (1, 0), 10), "cart.ts did not move to line 2");

            // A file that is not there: said, not ignored.
            var gone = Over("missing/none.ts(1,1)", 3);
            window.MouseMove(gone, RawInputModifiers.None);
            window.MouseDown(gone, MouseButton.Left, RawInputModifiers.Control);
            window.MouseUp(gone, MouseButton.Left, RawInputModifiers.Control);
            Assert.True(Ui.PumpUntil(() => notices.All.Any(n => n.Text == "missing/none.ts was not found in this folder"), 5), string.Join(" | ", notices.All.Select(n => n.Text)));
            window.Close();
            return 0;
        });
    }
}

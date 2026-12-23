using Avalonia.Input;
using Avalonia.VisualTree;
using Wicked.App.Shell;
using Wicked.App.Terminal;
using Wicked.Core.Terminal;
using Wicked.Editor.Model;

namespace Wicked.Tests.Terminal;

/// <summary>The terminal in the window: Ctrl+` opens one in the panel, and an editor's line runs in it.</summary>
public sealed class TerminalShellTests
{
    private static string ScreenOf(TerminalInstanceViewModel t)
    {
        var frame = t.Pane?.View.Frame;
        if (frame is null) return "";
        return string.Join('\n', frame.Lines.Select(row => string.Concat(row.Cells.Where(c => (c.Flags & CellFlags.WideTail) == 0).Select(c => frame.TextOf(c))).TrimEnd())).TrimEnd();
    }

    [Trait("Tier", "Smoke")]
    [Fact]
    public async Task CtrlBacktickOpensATerminalInThePanelAndTheEditorsLineRunsInIt()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "a POSIX shell");
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "run.sh"), "echo from-the-editor-$((40+2))\n");
        File.WriteAllText(Path.Combine(root, "empty-rc"), "");
        Directory.CreateDirectory(profile.Paths.Config);
        // A plain sh with an empty rc file: nothing of this machine's shell setup runs in the test.
        File.WriteAllText(profile.Paths.SettingsFile, """{ "terminal.integrated.defaultProfile": "sh" }""");
        Environment.SetEnvironmentVariable("ENV", Path.Combine(root, "empty-rc"));
        await Ui.Run(() =>
        {
            var (window, shell) = WorkbenchWindowTests.OpenWorkbench(profile, root);
            var tab = WorkbenchWindowTests.OpenByClicks(window, shell, "run.sh");

            Input.Chord(window, Key.OemTilde, RawInputModifiers.Control);
            Assert.True(shell.BottomPanel.IsVisible);
            Assert.Equal(PanelIds.Terminal, shell.BottomPanel.Active?.Id);
            var terminal = Assert.Single(shell.Terminal.AllTerminals());
            Assert.True(Ui.PumpUntil(() => terminal.Pane is not null && terminal.Session is not null, 20), "the shell did not start");
            Assert.True(Ui.PumpUntil(() => window.GetVisualDescendants().OfType<TerminalPanelView>().Any(v => v.IsEffectivelyVisible), 5));

            // Back in the editor: the line runs in the terminal.
            tab.Editor!.Focus();
            tab.Document.SetSelections([Selection.Caret(0)]);
            var command = shell.Commands.Single(c => c.Id == "workbench.action.terminal.runSelectedText");
            var run = command.Run();
            Assert.True(Ui.PumpUntil(() => run.IsCompleted, 20));
            Assert.True(Ui.PumpUntil(() => ScreenOf(terminal).Contains("from-the-editor-42", StringComparison.Ordinal), 20), ScreenOf(terminal));

            // Ctrl+` again hides the panel.
            Input.Chord(window, Key.OemTilde, RawInputModifiers.Control);
            Assert.False(shell.BottomPanel.IsVisible);
            window.Close();
            return 0;
        });
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task TheLastFailedCommandGoesToTheAssistantWithItsExitCodeAndItsOutput()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "a POSIX shell");
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        // The marks a shell with integration sends, around a command that fails and one that works after it.
        File.WriteAllText(Path.Combine(root, "marks.sh"), """
            printf '\033]633;A\007> \033]633;B\007make it\033]633;E;make it\007\n\033]633;C\007'
            printf 'error: no rule for it\n\033]633;D;2\007'
            printf '\033]633;A\007> \033]633;B\007echo fine\033]633;E;echo fine\007\n\033]633;C\007'
            printf 'fine\n\033]633;D;0\007\033]633;A\007> \033]633;B\007'
            """ + "\n");
        File.WriteAllText(Path.Combine(root, "empty-rc"), "");
        Directory.CreateDirectory(profile.Paths.Config);
        File.WriteAllText(profile.Paths.SettingsFile, """{ "terminal.integrated.defaultProfile": "sh" }""");
        Environment.SetEnvironmentVariable("ENV", Path.Combine(root, "empty-rc"));
        var world = new Wicked.Tests.Chat.ChatWorld();
        world.Runtime.Set(new Wicked.Core.Chat.RunningModel("agent:Q4", "Agent Model", Wicked.Core.Chat.RunState.Loaded, null, false, false, 8192, null));
        world.Engine.Script = (_, ct) => Wicked.Tests.Chat.FakeEngine.Reply("Looking.", 1, TimeSpan.FromMilliseconds(5), ct);
        await Ui.Run(() =>
        {
            var (window, shell) = world.Start(profile.Paths);
            var start = shell.StartAsync();
            Assert.True(Ui.PumpUntil(() => start.IsCompleted, 10));
            var opened = shell.OpenFolderAndRememberAsync(root);
            Assert.True(Ui.PumpUntil(() => opened.IsCompleted && shell.Chat.HasSelectedModel, 10));
            var fix = shell.Commands.Single(c => c.Id == "wicked.assistant.fixLastCommand");

            // Nothing has failed yet: it says so and sends nothing.
            var early = fix.Run();
            Assert.True(Ui.PumpUntil(() => early.IsCompleted, 10));
            Assert.Empty(world.Engine.Requests);

            var terminal = shell.Terminal.NewTerminal()!;
            Assert.True(Ui.PumpUntil(() => terminal.Pane is not null && terminal.Session is not null, 20), "the shell did not start");
            var typed = shell.Terminal.RunInActiveTerminal("sh ./marks.sh");
            Assert.True(Ui.PumpUntil(() => typed.IsCompleted && ScreenOf(terminal).Contains("\nfine", StringComparison.Ordinal), 20), ScreenOf(terminal));

            var run = fix.Run();
            Assert.True(Ui.PumpUntil(() => run.IsCompleted && world.Engine.Requests.Count == 1 && !shell.Chat.IsStreaming, 20), "nothing was sent");
            var sent = world.Engine.Requests[0].Messages.Last(m => m.Role == Wicked.Core.Chat.ChatRole.User).Content;
            Assert.Contains("exit code 2", sent, StringComparison.Ordinal);
            Assert.Contains("make it", sent, StringComparison.Ordinal);
            Assert.Contains("error: no rule for it", sent, StringComparison.Ordinal);
            Assert.DoesNotContain("fine", sent, StringComparison.Ordinal);

            // A message half written is kept, with the command added under it and nothing sent.
            shell.Chat.Draft = "Before you do anything:";
            var again = fix.Run();
            Assert.True(Ui.PumpUntil(() => again.IsCompleted, 10));
            Assert.StartsWith("Before you do anything:\n\nThis command failed", shell.Chat.Draft, StringComparison.Ordinal);
            Assert.Single(world.Engine.Requests);
            window.Close();
            return 0;
        });
    }
}

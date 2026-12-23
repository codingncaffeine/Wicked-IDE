using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Wicked.App.Assistant;
using Wicked.App.ViewModels;
using Wicked.Core.Acp;
using Wicked.Core.Chat;
using Wicked.Core.Files;
using Wicked.Editor.Model;

namespace Wicked.Tests.Chat;

/// <summary>Coding agents of the user's own in the chat: finding them, their questions, what they change, and taking it back.</summary>
public sealed class OutsideAgentTests
{
    private static string Fake => Path.Combine(AppContext.BaseDirectory, "Wicked.FakeAdapter.dll");

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    [Fact]
    public void AgentsAreFoundOnThePathAndInTheSettings()
    {
        using var profile = new TempProfile();
        var bin = Path.Combine(profile.Root, "bin");
        Directory.CreateDirectory(bin);
        var ending = OperatingSystem.IsWindows() ? ".cmd" : "";
        void Program(string name) => File.WriteAllText(Path.Combine(bin, name + ending), "");
        Assert.Empty(AgentFinder.Find(bin));
        Program("opencode");
        Program("claude");
        // Claude Code goes through an adapter that npx runs: without npx it is not offered.
        Assert.Equal(["OpenCode"], AgentFinder.Find(bin).Select(a => a.Name));
        Program("npx");
        var found = AgentFinder.Find(bin);
        Assert.Equal(["Claude Code", "OpenCode"], found.Select(a => a.Name));
        Assert.Equal((Path.Combine(bin, "opencode" + ending), "acp"), (found[1].Command, found[1].Args.Single()));
        Assert.Equal("--yes", found[0].Args[0]);
        // The user's own come first; one whose program is not there is left out.
        var own = Json(new Dictionary<string, object> { ["Mine"] = new { command = "opencode", args = new[] { "acp", "--pure" }, env = new { A = "1" } }, ["Gone"] = new { command = "nowhere" } });
        found = AgentFinder.Find(bin, own);
        Assert.Equal(["Mine", "Claude Code", "OpenCode"], found.Select(a => a.Name));
        Assert.Equal((2, "1"), (found[0].Args.Count, found[0].Env!["A"]));
    }

    [Fact]
    public void ChoicesInGroupsAreOneList()
    {
        var options = AcpClient.Options(Json(new
        {
            configOptions = new object[]
            {
                new { id = "model", name = "Model", type = "select", currentValue = "b", options = new object[] { new { group = "g", name = "G", options = new[] { new { value = "a", name = "A" }, new { value = "b", name = "B" } } } } },
                new { id = "one", name = "One", type = "select", currentValue = "x", options = new[] { new { value = "x", name = "X" } } },
                new { id = "fast", name = "Fast", type = "boolean", currentValue = true },
            },
        }));
        Assert.Equal(["A", "B"], Assert.Single(options).Choices.Select(c => c.Name));
        Assert.Equal("b\nc", AcpClient.Part("a\nb\nc\nd", 2, 2));
        Assert.Equal("a\nb", AcpClient.Part("a\nb", null, null));
    }

    [Fact]
    public void ASnapshotShowsWhatChangedAndLeavesOutWhatIsIgnored()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        void Write(string name, string text) => File.WriteAllText(Path.Combine(root, name), text);
        Write(".gitignore", "*.tmp\n");
        Write("a.txt", "one\r\n");
        Write("b.txt", "two\n");
        Write("same.txt", "same\n");
        File.WriteAllBytes(Path.Combine(root, "c.bin"), [1, 0, 2]);
        var before = FolderSnapshot.Take(root, null, TestContext.Current.CancellationToken);
        Write("a.txt", "one more\r\n");
        File.Delete(Path.Combine(root, "b.txt"));
        Write("d.txt", "new\n");
        Write("e.tmp", "ignored");
        File.WriteAllBytes(Path.Combine(root, "c.bin"), [1, 0, 3, 4]);
        File.SetLastWriteTimeUtc(Path.Combine(root, "same.txt"), DateTime.UtcNow.AddMinutes(1));
        Assert.Equal([new SnapshotChange("a.txt", "one\n", "one more\n"), new SnapshotChange("b.txt", "two\n", null), new SnapshotChange("d.txt", null, "new\n")],
            before.To(FolderSnapshot.Take(root, before, TestContext.Current.CancellationToken)));
    }

    /// <summary>A window on a project, with the scripted agent named in the settings and chosen in the picker.</summary>
    private static void WithAgent(Action<Window, ShellViewModel, string> test, params string[] flags)
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "notes.txt"), "hello world\n");
        File.WriteAllText(Path.Combine(profile.Root, "secret.txt"), "secret");
        var world = new ChatWorld();
        world.Runtime.Set(new RunningModel("local:Q4", "Local Model", RunState.Loaded, null, false, false, 8192, null));
        OutsideAgents.SearchPath = Path.Combine(profile.Root, "empty");
        var (window, shell) = world.Start(profile.Paths);
        try
        {
            var set = shell.UpdateSettingsAsync(s => s with
            {
                Other = new Dictionary<string, JsonElement>
                {
                    [AgentFinder.Setting] = Json(new Dictionary<string, object> { ["Scripted"] = new { command = Environment.ProcessPath is { } host && Path.GetFileNameWithoutExtension(host) == "dotnet" ? host : DotNet(), args = (string[])["exec", Fake, "--acp", .. flags] } }),
                    ["wicked.agent.deniedCommands"] = Json(new[] { "git push" }),
                },
            });
            var opened = shell.OpenFolderAndRememberAsync(root);
            Assert.True(Ui.PumpUntil(() => set.IsCompleted && opened.IsCompleted && shell.Workbench.Index is not null, 10));
            var chat = shell.Chat;
            // A local model answers until the user picks another: an agent is never chosen for them.
            Assert.True(Ui.PumpUntil(() => chat.HasSelectedModel, 5));
            Assert.Equal("Local Model", chat.SelectedModel!.Name);
            Input.Click(window, window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ModelChip"));
            Assert.True(Ui.PumpUntil(() => chat.OutsideAgents.Count == 1, 10), "the agent was not found");
            Shot(window, "outside-picker");
            chat.OutsideAgents[0].SelectCommand.Execute(null);
            window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ModelChip").Flyout!.Hide();
            Assert.True(chat.IsOutside);
            Assert.Contains("may leave this PC", chat.WelcomeText, StringComparison.Ordinal);
            // The window's own code work stays with the local model.
            Assert.Equal("local:Q4", shell.AssistantModel());
            test(window, shell, root);
        }
        finally
        {
            OutsideAgents.SearchPath = null;
            window.Close();
        }
    }

    /// <summary>A picture of the window for a look, when WICKED_SHOTS names a folder.</summary>
    private static void Shot(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("WICKED_SHOTS") is not { Length: > 0 } folder) return;
        Ui.Pump(0.3);
        using var frame = window.CaptureRenderedFrame();
        frame?.Save(Path.Combine(folder, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    private static string DotNet() =>
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host
        : Path.Combine(Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..")), OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");

    private static void Ask(ShellViewModel shell, string question)
    {
        shell.Chat.Draft = question;
        shell.Chat.SendCommand.Execute(null);
    }

    private static Wicked.App.Chat.ChatMessageViewModel Finish(ShellViewModel shell)
    {
        Assert.True(Ui.PumpUntil(() => !shell.Chat.IsStreaming && shell.Chat.Messages.Count > 0 && shell.Chat.Messages[^1].IsAssistant, 20), "the turn did not end");
        return shell.Chat.Messages[^1];
    }

    private static void Answer(Window window, ShellViewModel shell, string button)
    {
        Assert.True(Ui.PumpUntil(() => shell.Chat.Messages.LastOrDefault()?.Steps.Any(s => s.IsAsking) == true, 20), "it did not ask");
        Ui.Pump(0.2);
        Input.Click(window, window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == button && b.IsEffectivelyVisible));
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task ItsChoicesAreShownAndAConversationStaysInOneSession() => await Ui.Run(() =>
    {
        WithAgent((window, shell, _) =>
        {
            var chat = shell.Chat;
            Assert.True(Ui.PumpUntil(() => chat.ShowsOutsideOptions, 20), "its options did not come: " + chat.ComposerNote);
            Assert.False(window.GetVisualDescendants().OfType<ToggleButton>().Single(b => b.Name == "AgentToggle").IsVisible);
            Assert.Equal("Small", chat.OutsideOptions.Single().Choice!.Name);
            chat.OutsideOptions.Single().Choice = chat.OutsideOptions.Single().Choices[1];
            Assert.True(Ui.PumpUntil(() => chat.OutsideOptions.SingleOrDefault()?.Choice?.Name == "Large", 10));
            chat.IncludeActiveFile = false;
            Ask(shell, "first");
            Assert.Equal("[s1 large] first", Finish(shell).Text);
            Ask(shell, "second");
            Assert.Equal("[s1 large] second", Finish(shell).Text);

            // A new chat is a new session with the same choices.
            var fresh = chat.NewChat();
            Assert.True(Ui.PumpUntil(() => fresh.IsCompleted, 5));
            Ask(shell, "third");
            Assert.Equal("[s2 large] third", Finish(shell).Text);

            // A chat that began with the local model is told to the agent in the question.
            chat.Models[0].SelectCommand.Execute(null);
            Ask(shell, "to the local one");
            var local = Finish(shell).Text;
            chat.OutsideAgents[0].SelectCommand.Execute(null);
            Ask(shell, "fourth");
            var told = Finish(shell).Text;
            Assert.Contains("Earlier in this conversation:", told, StringComparison.Ordinal);
            Assert.Contains("Assistant: " + local, told, StringComparison.Ordinal);
            Assert.EndsWith("fourth", told, StringComparison.Ordinal);
        });
        return 0;
    });

    [Trait("Tier", "Window")]
    [Fact]
    public async Task ItAsksInTheChatAndUndoAllTakesItsWorkBack() => await Ui.Run(() =>
    {
        WithAgent((window, shell, root) =>
        {
            var notes = Path.Combine(root, "notes.txt");
            Ask(shell, "ask edit");
            Answer(window, shell, "StepDeny");
            Assert.Equal("The answer was no.", Finish(shell).Text);
            Assert.False(shell.Chat.Messages[^1].HasChanges);
            Assert.Equal("hello world\n", File.ReadAllText(notes));

            Ask(shell, "ask edit");
            Assert.True(Ui.PumpUntil(() => shell.Chat.Messages[^1].Steps.Any(s => s.IsAsking), 20));
            var step = shell.Chat.Messages[^1].Steps.Single(s => s.IsAsking);
            Assert.Equal(("Edit notes.txt", "Let Scripted do this?"), (step.Text, step.Question));
            Assert.EndsWith("- hello world\n+ hello agent", step.Detail, StringComparison.Ordinal);
            Assert.Contains(shell.Chat.Messages[^1].Steps, s => s.Text == "Plan: 0 of 1 done");
            Shot(window, "outside-agent");
            Answer(window, shell, "StepAllow");
            var reply = Finish(shell);
            Assert.Equal("The answer was yes.", reply.Text);
            Assert.Equal(StepState.Done, step.State);
            // It wrote the disk itself, and both files are known all the same.
            Assert.Equal(["new.txt", "notes.txt"], reply.Changes.Select(c => c.Name));
            Ui.Pump(0.2);
            Input.Click(window, window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "UndoChanges" && b.IsEffectivelyVisible));
            Assert.True(Ui.PumpUntil(() => !reply.CanUndoChanges, 10));
            Assert.Equal("Put 2 files back as they were.", reply.ChangesText);
            Assert.Equal("hello world\n", File.ReadAllText(notes));
            Assert.False(File.Exists(Path.Combine(root, "new.txt")));

            // An agent that names only its tool: the step still says what it is about, shows the change, and asks once.
            Ask(shell, "bare edit");
            Assert.True(Ui.PumpUntil(() => shell.Chat.Messages[^1].Steps.Any(s => s.IsAsking), 20));
            step = shell.Chat.Messages[^1].Steps.Single();
            Assert.Equal(("Edit notes.txt", "- hello world\n+ hello agent"), (step.Text, step.Detail));
            Answer(window, shell, "StepAllow");
            reply = Finish(shell);
            Assert.Equal(("Done.", "Edit notes.txt", 1), (reply.Text, reply.Steps[0].Text, reply.Steps.Count));
            var back = shell.Chat.UndoChangesAsync(reply);
            Assert.True(Ui.PumpUntil(() => back.IsCompleted, 10));
            Assert.Equal("hello world\n", File.ReadAllText(notes));

            Ask(shell, "delete");
            reply = Finish(shell);
            Assert.True(reply.Changes.Single().Deleted);
            var undo = shell.Chat.UndoChangesAsync(reply);
            Assert.True(Ui.PumpUntil(() => undo.IsCompleted, 10));
            Assert.Equal("hello world\n", File.ReadAllText(notes));
        });
        return 0;
    });

    [Trait("Tier", "Window")]
    [Fact]
    public async Task ItReadsAndWritesThroughTheEditorAndNotOutsideTheFolder() => await Ui.Run(() =>
    {
        WithAgent((window, shell, root) =>
        {
            var open = shell.Workbench.OpenAsync(Path.Combine(root, "notes.txt"));
            Assert.True(Ui.PumpUntil(() => open.IsCompleted, 10));
            var doc = open.Result!.Document;
            doc.Apply([new TextChange(0, 5, "HELLO")], [Selection.Caret(0)]);
            shell.Chat.IncludeActiveFile = false;
            Ask(shell, "read");
            Assert.StartsWith("HELLO world / ", Finish(shell).Text, StringComparison.Ordinal);
            Assert.EndsWith("is outside the project folder.", shell.Chat.Messages[^1].Text, StringComparison.Ordinal);
            Assert.Contains("notes.txt has unsaved changes", shell.Chat.ComposerNote, StringComparison.Ordinal);

            Ask(shell, "write");
            Answer(window, shell, "StepDeny");
            Assert.Equal("The user did not allow this.", Finish(shell).Text);
            Ask(shell, "write");
            Answer(window, shell, "StepAllow");
            Assert.Equal("On disk: written by the agent", Finish(shell).Text);
            Assert.Equal("written by the agent\n", doc.Text.ToString());
            Assert.Equal("notes.txt", shell.Chat.Messages[^1].Changes.Single().Name);
            // One step of the editor's own Undo brings the user's unsaved words back.
            doc.Undo();
            Assert.Equal("HELLO world\n", doc.Text.ToString());
        });
        return 0;
    });

    [Trait("Tier", "Window")]
    [Fact]
    public async Task ItCanBeStoppedAndItsEndIsExplained() => await Ui.Run(() =>
    {
        WithAgent((_, shell, _) =>
        {
            // A command the settings forbid is refused without a question.
            Ask(shell, "run");
            Assert.Equal("no", Finish(shell).Text);
            Assert.Equal((StepState.Denied, "Run git push origin main"), (shell.Chat.Messages[^1].Steps.Single().State, shell.Chat.Messages[^1].Steps.Single().Text));

            Ask(shell, "wait");
            Assert.True(Ui.PumpUntil(() => shell.Chat.Messages[^1].Text.Length > 0 || shell.Chat.Messages[^1].Blocks.Count > 0, 20));
            shell.Chat.StopCommand.Execute(null);
            Assert.Equal("Waiting.", Finish(shell).Text);
            Assert.Contains("stopped", shell.Chat.Messages[^1].Footer, StringComparison.Ordinal);

            Ask(shell, "die");
            Assert.Equal("Scripted is not running.\nscripted agent up\nout of luck", Finish(shell).Error);
            // The next question starts it again.
            shell.Chat.IncludeActiveFile = false;
            Ask(shell, "again");
            Assert.EndsWith("again", Finish(shell).Text, StringComparison.Ordinal);
        });
        return 0;
    });

    [Trait("Tier", "Window")]
    [Fact]
    public async Task ItSignsInWhenTheUserSaysSo() => await Ui.Run(() =>
    {
        WithAgent((window, shell, _) =>
        {
            Ask(shell, "hello");
            Answer(window, shell, "StepAllow");
            Assert.Equal("[s1 small] hello", Finish(shell).Text);
            Assert.Equal("Scripted needs you to sign in", shell.Chat.Messages[^1].Steps.Single().Text);
        }, "--sign-in");
        return 0;
    });
}

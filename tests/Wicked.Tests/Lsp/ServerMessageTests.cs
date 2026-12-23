using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.Extensions.Time.Testing;
using Wicked.App.Editor;
using Wicked.App.Language;
using Wicked.App.Shell;
using Wicked.Core;
using Wicked.Core.Lsp;
using Wicked.Editor.Model;

namespace Wicked.Tests.Lsp;

/// <summary>
/// What a language server tells the user and what it asks (a part of the toolchain that is missing, "reload the
/// project?"): at the client, against the scripted server; as notices, by themselves; and in the window, where a user
/// meets it in the footer.
/// </summary>
public sealed class ServerMessageTests : IDisposable
{
    private const string Id = "scripted-says";

    private readonly TempProfile _profile = new();
    private readonly string _root;

    public ServerMessageTests()
    {
        _root = Path.Combine(_profile.Root, "project");
        Directory.CreateDirectory(_root);
    }

    public void Dispose() => _profile.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task UntilAsync(Func<bool> done, Func<string> otherwise)
    {
        for (var i = 0; i < 800 && !done(); i++) await Task.Delay(25, Ct);
        Assert.True(done(), otherwise());
    }

    private Task<LanguageClient> StartAsync(Action<LanguageClient> attach, params string[] flags) =>
        LanguageClient.StartAsync(new LanguageServerCommand(PullDiagnosticsTests.Dotnet, ["exec", PullDiagnosticsTests.Fake, "--lsp", .. flags]), _root, Path.Combine(_profile.Root, "scripted.log"), Ct, attach);

    // ── At the client ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AServerIsHeardFromItsFirstWordOn()
    {
        var shown = new ConcurrentQueue<ServerMessage>();
        var lines = new ConcurrentQueue<string>();
        await using var client = await StartAsync(starting =>
        {
            starting.Message += (_, m) => lines.Enqueue(m.Message);
            starting.ShowMessage = (message, _) =>
            {
                shown.Enqueue(message);
                return Task.FromResult<string?>(null);
            };
        }, "--early");

        // Said before the server had finished starting: shown, and a line of its log like any other.
        await UntilAsync(() => !shown.IsEmpty, () => "the warning sent while the server started was not shown");
        var early = shown.Single();
        Assert.Equal((2, "scripted cannot read this folder's settings", false), (early.Type, early.Text, early.IsQuestion));
        Assert.Contains("scripted cannot read this folder's settings", lines);

        // Said later, in two lines.
        client.Open(LspPaths.ToUri(Path.Combine(_root, "a.txt")), "plaintext", 1, "SHOW 1 The standard library was not found\\nInstall its sources\n");
        await UntilAsync(() => shown.Count == 2, () => "the error was not shown");
        Assert.Equal((1, "The standard library was not found\nInstall its sources"), (shown.Last().Type, shown.Last().Text));
    }

    [Theory]
    [InlineData(true, "Reload", "answered Reload (kept)")] // with what the server put into its own item
    [InlineData(true, "Later", "answered Later")]
    [InlineData(true, null, "answered nothing")] // closed without an answer
    [InlineData(true, "Something it never offered", "answered nothing")]
    [InlineData(false, null, "answered nothing")] // nobody to show it
    public async Task AQuestionIsAnsweredWithTheServersOwnItemOrWithNothing(bool shows, string? chosen, string reported)
    {
        var asked = new ConcurrentQueue<ServerMessage>();
        var problems = new ConcurrentQueue<string>();
        await using var client = await StartAsync(starting =>
        {
            if (!shows) return;
            starting.ShowMessage = (message, _) =>
            {
                asked.Enqueue(message);
                return Task.FromResult(chosen);
            };
        });
        client.PulledDiagnostics += (_, report) =>
        {
            foreach (var problem in report.Diagnostics) problems.Enqueue(problem.Message);
        };
        client.Open(LspPaths.ToUri(Path.Combine(_root, "a.txt")), "plaintext", 1, "ASK 3 Reload the project? | Reload | Later\n");
        await UntilAsync(() => problems.Contains(reported), () => $"the server heard: [{string.Join("; ", problems.Distinct())}]");
        if (!shows) return;
        var question = asked.Single();
        Assert.Equal((3, "Reload the project?"), (question.Type, question.Text));
        Assert.Equal(["Reload", "Later"], question.Actions);
    }

    // ── As notices ───────────────────────────────────────────────────────────────────────────────

    private static (ServerMessages Messages, NoticeBoard Board, FakeTimeProvider Time) Notices()
    {
        var time = new FakeTimeProvider();
        var board = new NoticeBoard(time);
        return (new ServerMessages(board, id => $"{id} (language server)"), board, time);
    }

    private static ServerMessage Error(string text) => new(1, text, []);

    private static readonly ServerMessage Reload = new(3, "Reload the project?", ["Reload", "Later"]);

    [Fact]
    public void AnErrorStaysAndLeadsToTheServersMessagesAndAWordInPassingGoesByItself()
    {
        var (messages, board, time) = Notices();
        _ = messages.ShowAsync(Id, Error("The standard library was not found\nInstall its sources"), Ct);
        var error = Assert.Single(board.All);
        Assert.Equal(("scripted-says: The standard library was not found", NoticeKind.Error, "output/scripted-says (language server)", "Install its sources"),
            (error.Text, error.Kind, error.Route, error.Detail));
        Assert.False(ServerMessages.IsQuestion(error));

        // The same words again, with other line ends: one notice, not two.
        _ = messages.ShowAsync(Id, Error("The standard library was not found\r\nInstall its sources\r\n"), Ct);
        Assert.Single(board.All);

        // A server that names itself is not named twice; one line has nothing more under it.
        _ = messages.ShowAsync(Id, new ServerMessage(2, "Scripted-Says: the settings could not be read", []), Ct);
        var warning = board.All.Single(n => n.Kind == NoticeKind.Warning);
        Assert.Equal(("Scripted-Says: the settings could not be read", null), (warning.Text, warning.Detail));

        // A long line is cut in the footer, and whole under it in the list.
        var longLine = "It " + string.Concat(Enumerable.Repeat("goes on and on ", 20)) + "to its end";
        _ = messages.ShowAsync("other", Error(longLine), Ct);
        var cut = board.All.Single(n => n.Key.StartsWith(ServerMessages.Prefix + "other:", StringComparison.Ordinal));
        Assert.Equal(("other: " + longLine[..200].TrimEnd() + "…", longLine), (cut.Text, cut.Detail));

        // Nothing to say is not said.
        _ = messages.ShowAsync(Id, Error(" \n "), Ct);
        Assert.Equal(3, board.Count);

        // A word in passing is gone after its few seconds; the rest stays.
        _ = messages.ShowAsync(Id, new ServerMessage(3, "The project is loaded", []), Ct);
        Assert.Equal(NoticeKind.Info, board.All.Single(n => n.Text.EndsWith("The project is loaded", StringComparison.Ordinal)).Kind);
        time.Advance(Notice.Dwell + TimeSpan.FromSeconds(1));
        Assert.True(SpinWait.SpinUntil(() => board.Count == 3, TimeSpan.FromSeconds(5)), "the word in passing stayed");
        Assert.DoesNotContain(board.All, n => n.Kind == NoticeKind.Info);
    }

    [Fact]
    public async Task AQuestionWaitsForItsAnswerHoweverLongThatTakes()
    {
        var (messages, board, time) = Notices();
        var asked = messages.ShowAsync(Id, Reload, Ct);
        var question = Assert.Single(board.All);
        Assert.Equal(("scripted-says: Reload the project?", NoticeKind.Action), (question.Text, question.Kind));
        Assert.Equal(["Reload", "Later"], question.Actions!.Select(a => a.Label));
        Assert.True(ServerMessages.IsQuestion(question));

        // Not a word in passing, though its server called it information.
        time.Advance(TimeSpan.FromMinutes(10));
        await Task.Delay(100, Ct);
        Assert.False(asked.IsCompleted);
        Assert.Single(board.All);

        messages.Answer(question.Key, question.Actions![1].Id);
        Assert.Equal("Later", await asked.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Empty(board.All);

        // An error can be a question too, and keeps its kind. A button that is not one of its answers answers nothing.
        var failed = messages.ShowAsync(Id, new ServerMessage(1, "The build files changed. Load them again?", ["Load"]), Ct);
        Assert.Equal(NoticeKind.Error, board.All.Single().Kind);
        messages.Answer(board.All.Single().Key, "answer:7");
        Assert.Null(await failed.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Empty(board.All);
    }

    [Fact]
    public async Task AQuestionClearedByHandOrTakenBackIsAnsweredWithNothing()
    {
        var (messages, board, _) = Notices();

        // Cleared from the list: the server is not left waiting.
        var cleared = messages.ShowAsync(Id, Reload, Ct);
        board.Clear(board.All.Single().Key);
        Assert.Null(await cleared.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        // Taken back by the server, or the server is gone: the question goes with it.
        using var gone = new CancellationTokenSource();
        var withdrawn = messages.ShowAsync(Id, Reload, gone.Token);
        Assert.Single(board.All);
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => withdrawn.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Empty(board.All);

        // Asked twice before it was answered: one notice, and one answer for both.
        using var once = new CancellationTokenSource();
        var first = messages.ShowAsync(Id, Reload, once.Token);
        var second = messages.ShowAsync(Id, Reload, Ct);
        var question = Assert.Single(board.All);
        // One of the two gives up: the other still waits, and so does the notice.
        await once.CancelAsync();
        Assert.Single(board.All);
        Assert.False(second.IsCompleted);
        messages.Answer(question.Key, question.Actions![0].Id);
        Assert.Equal("Reload", await second.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.True(first.IsCanceled);
        Assert.Empty(board.All);
    }

    [Fact]
    public async Task WhatAServerSaidGoesWhenItStartsAgainAndOnlyItsNewestFewAreKept()
    {
        var (messages, board, _) = Notices();
        for (var i = 1; i <= 7; i++) _ = messages.ShowAsync(Id, Error($"problem {i}"), Ct);
        _ = messages.ShowAsync("other", Error("its own trouble"), Ct);
        Assert.Equal(["problem 3", "problem 4", "problem 5", "problem 6", "problem 7"], board.All.Where(n => n.Key.StartsWith(ServerMessages.Prefix + Id, StringComparison.Ordinal)).Select(n => n.Text[(Id.Length + 2)..]).Order());

        // Said again, an old one is the newest again.
        _ = messages.ShowAsync(Id, Error("problem 3"), Ct);
        _ = messages.ShowAsync(Id, Error("problem 8"), Ct);
        Assert.Equal(["problem 3", "problem 5", "problem 6", "problem 7", "problem 8"], board.All.Where(n => n.Key.StartsWith(ServerMessages.Prefix + Id, StringComparison.Ordinal)).Select(n => n.Text[(Id.Length + 2)..]).Order());

        // A question pushed out by newer messages is answered with nothing.
        var pushedOut = messages.ShowAsync(Id, Reload, Ct);
        for (var i = 9; i <= 13; i++) _ = messages.ShowAsync(Id, Error($"problem {i}"), Ct);
        Assert.Null(await pushedOut.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        // The server starts again: what it said is gone, a question it had open too; the other server's stays.
        var open = messages.ShowAsync(Id, Reload, Ct);
        messages.Forget(Id);
        Assert.Null(await open.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Equal(["other: its own trouble"], board.All.Select(n => n.Text));
    }

    // ── In the window ────────────────────────────────────────────────────────────────────────────

    private const string Missing = "The standard library was not found";

    [Trait("Tier", "Window")]
    [Fact]
    public async Task WhatAServerTellsAndAsksIsInTheFooterAndTheAnswerGoesBackToIt()
    {
        File.WriteAllText(Path.Combine(_root, "notes.ini"), $"SHOW 1 {Missing}\\nInstall its sources, then restart the server\n");
        var command = System.Text.Json.JsonSerializer.Serialize(new[] { PullDiagnosticsTests.Dotnet, "exec", PullDiagnosticsTests.Fake, "--lsp", "--early" });
        Directory.CreateDirectory(Path.GetDirectoryName(_profile.Paths.SettingsFile)!);
        File.WriteAllText(_profile.Paths.SettingsFile, $$"""{ "lsp.servers": { "{{Id}}": { "command": {{command}} } } }""");
        await Ui.Run(() =>
        {
            // For this window only: a server of its own for a kind of file that has none.
            using var registered = LanguageServerCatalog.Register("test", new LanguageServerSpec(Id, "Scripted", ["ini"], ["wicked-no-such-program"], [], Wicked.Core.Lsp.InstallKind.System));
            var (window, shell) = Ui.Start(_profile.Paths);
            var start = shell.StartAsync();
            Assert.True(Ui.PumpUntil(() => start.IsCompleted && shell.Language.Settings.Servers?.ContainsKey(Id) == true, 20), "the settings were not read");
            var opened = shell.OpenFolderAndRememberAsync(_root);
            Assert.True(Ui.PumpUntil(() => opened.IsCompleted && WorkbenchWindowTests.Rows(window).Any(), 10), "the folder did not open");
            var tab = WorkbenchWindowTests.OpenByClicks(window, shell, "notes.ini");
            IEnumerable<Notice> Said() => shell.Notices.All.Where(n => n.Key.StartsWith(ServerMessages.Prefix, StringComparison.Ordinal));
            IEnumerable<string> Problems() => shell.Language.Problems.Files.SelectMany(f => f.Items).Select(p => p.Message);
            Button FooterNotice() => window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "NoticeButton");
            string? FooterText() => window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "NoticeText").Text;

            // What it said while it started and what the file made it say: the error is the one in the footer.
            Assert.True(Ui.PumpUntil(() => Said().Count() == 2, 30), $"said: [{string.Join(" | ", Said().Select(n => n.Text))}]");
            Assert.Equal([NoticeKind.Error, NoticeKind.Warning], Said().Select(n => n.Kind));
            Assert.True(Ui.PumpUntil(() => FooterText() == $"Scripted: {Missing}", 5), $"the footer says: {FooterText()}");
            Assert.Equal($"Scripted: {Missing}\nInstall its sources, then restart the server\nClick to open it", shell.NoticeTip);

            // A click on it: the server's own messages, with this one among them.
            Input.Click(window, FooterNotice());
            Assert.True(Ui.PumpUntil(() => shell.BottomPanel.IsVisible && shell.BottomPanel.Active?.Id == PanelIds.Output && shell.Output.Shown?.Name == "Scripted (language server)", 5), "the click did not lead to the server's messages");
            Assert.True(Ui.PumpUntil(() => window.GetVisualDescendants().OfType<CodeEditor>().Any(e => e.Name == "OutputEditor" && e.IsEffectivelyVisible
                && e.Document.Text.ToString().Contains(Missing, StringComparison.Ordinal) && e.Document.Text.ToString().Contains("scripted cannot read this folder's settings", StringComparison.Ordinal)), 10), "the messages are not in the Output panel");

            // It asks: the question waits behind the error, and the list has its answers as buttons.
            var document = tab.Document;
            document.Apply([new TextChange(document.Text.Length, 0, "ASK 3 Reload the project? | Reload | Later\n")], [Selection.Caret(0)]);
            Assert.True(Ui.PumpUntil(() => Said().Any(ServerMessages.IsQuestion), 20), "the question was not shown");
            Assert.Equal($"Scripted: {Missing}", FooterText());
            Input.Click(window, window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "MoreNoticesButton"));
            Button? Answer(string label) => window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.IsEffectivelyVisible && b.Content as string == label);
            Assert.True(Ui.PumpUntil(() => shell.Notifications.IsOpen && Answer("Reload") is not null && Answer("Later") is not null, 5), "the list does not offer the server's answers");
            Input.Click(window, Answer("Reload")!);
            Assert.True(Ui.PumpUntil(() => Problems().Contains("answered Reload (kept)"), 20), $"the server heard: [{string.Join("; ", Problems())}]");
            Assert.DoesNotContain(Said(), ServerMessages.IsQuestion);
            shell.Notifications.IsOpen = false;

            // With nothing worse waiting, the question is the footer's own, and a click there opens the list with its answers.
            foreach (var notice in Said().ToList()) shell.Notices.Clear(notice.Key);
            document.Apply([new TextChange(document.Text.Length, 0, "ASK 3 Load the new settings? | Load | Not now\n")], [Selection.Caret(0)]);
            Assert.True(Ui.PumpUntil(() => FooterText() == "Scripted: Load the new settings?", 20), $"the footer says: {FooterText()}");
            Assert.EndsWith("\nClick to answer", shell.NoticeTip, StringComparison.Ordinal);
            Input.Click(window, FooterNotice());
            Assert.True(Ui.PumpUntil(() => shell.Notifications.IsOpen && Answer("Not now") is not null, 5), "a click on the question did not open its answers");

            // Cleared instead of answered: the server is told that nothing was chosen.
            var row = Answer("Not now")!.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("pick"));
            Input.Click(window, row.GetVisualDescendants().OfType<Button>().Single(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Clear"));
            Assert.True(Ui.PumpUntil(() => Problems().Contains("answered nothing"), 20), $"the server heard: [{string.Join("; ", Problems())}]");
            shell.Notifications.IsOpen = false;

            // Restart Language Server: what the old one said is gone, and the new one says what is still so.
            document.Apply([new TextChange(0, document.Text.Length, $"SHOW 2 {Missing} again\n")], [Selection.Caret(0)]);
            Assert.True(Ui.PumpUntil(() => Said().Any(n => n.Kind == NoticeKind.Warning && n.Text == $"Scripted: {Missing} again"), 20), "the warning was not shown");
            document.Apply([new TextChange(0, document.Text.Length, "nothing to say\n")], [Selection.Caret(0)]);
            Ui.Pump(0.5);
            Assert.Contains(Said(), n => n.Text == $"Scripted: {Missing} again");
            var restarted = shell.Language.RestartAsync(tab);
            Assert.True(Ui.PumpUntil(() => restarted.IsCompleted, 30), "the server did not start again");
            Assert.True(Ui.PumpUntil(() => Said().Select(n => n.Text).SequenceEqual(["scripted cannot read this folder's settings"]), 20), $"said after the restart: [{string.Join(" | ", Said().Select(n => n.Text))}]");
            window.Close();
            return 0;
        });
    }
}

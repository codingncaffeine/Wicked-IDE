using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Wicked.Core;
using Wicked.Core.Chat;
using Wicked.Core.Engines;
using Wicked.Core.Models;
using Wicked.Core.ProjectIndex;
using Wicked.Tests.Chat;

namespace Wicked.Tests.ProjectIndex;

/// <summary>The project index: how files are cut, what is read again after a change, the engine behind it, and the agent's tool.</summary>
public sealed class ProjectIndexTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Lines(int count, string word = "line") => string.Join('\n', Enumerable.Range(1, count).Select(i => $"{word} {i}"));

    [Fact]
    public void AFileIsCutIntoOverlappingPiecesThatCoverEveryLine()
    {
        Assert.Equal([(1, 50), (41, 90), (81, 120)], CodePieces.Cut("a.cs", Lines(120)).Select(p => (p.StartLine, p.EndLine)));
        // Ten lines left over are in the piece before already.
        Assert.Equal([(1, 50)], CodePieces.Cut("a.cs", Lines(50)).Select(p => (p.StartLine, p.EndLine)));
        Assert.Equal([(1, 3)], CodePieces.Cut("a.cs", Lines(3)).Select(p => (p.StartLine, p.EndLine)));
        Assert.Empty(CodePieces.Cut("a.cs", " \n\n"));
        Assert.Empty(CodePieces.Cut("bundle.js", new string('x', 5000)));
        Assert.Equal(CodePieces.Cut("a.cs", "a\r\nb")[0].Hash, CodePieces.Cut("a.cs", "a\nb")[0].Hash);
    }

    [Theory]
    [InlineData("src/a.cs", true)]
    [InlineData("README.md", true)]
    [InlineData(".env", false)]
    [InlineData("web/.env.local", false)]
    [InlineData("certs/site.pem", false)]
    [InlineData("web/package-lock.json", false)]
    [InlineData("web/app.min.js", false)]
    public void SecretsAndGeneratedFilesAreLeftOut(string path, bool wanted) => Assert.Equal(wanted, CodePieces.Wants(path));

    [Fact]
    public void AVectorIsCutAndScaledBackToLengthOne()
    {
        var cut = ProjectIndexer.Shorten([.. Enumerable.Repeat(1f, 768)]);
        Assert.Equal(ProjectIndexer.Dimensions, cut.Length);
        Assert.Equal(1f, cut.Sum(x => x * x), 3);
        Assert.Equal([0.6f, 0.8f], ProjectIndexer.Shorten([3, 4]));
    }

    [Fact]
    public async Task OnlyWhatChangedGoesBackToTheModel()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        void Write(string name, string text) => File.WriteAllText(Path.Combine(root, name), text);
        Write("net.cs", "void Resend() { }");
        Write("shop.cs", "int Total() => 1;");
        Write("long.cs", Lines(120, "price"));
        var model = new FakeEmbedder { Model = "m1" };
        var folder = Path.Combine(profile.Root, "index");
        var index = new ProjectIndexer(root, folder, model);
        var seen = new List<IndexProgress>();
        index.Progressed += seen.Add;
        string[] files = ["net.cs", "shop.cs", "long.cs"];
        await index.UpdateAsync(files, Ct);
        Assert.Equal(5, model.Texts.Count);
        Assert.Contains("title: net.cs | text: void Resend() { }", model.Texts);
        Assert.Equal((new IndexProgress(0, 3), new IndexProgress(3, 3)), (seen[0], seen[^1]));

        var found = await index.SearchAsync("where is a failed upload sent again", ct: Ct);
        Assert.Equal(("net.cs", 1, 1), (found[0].Path, found[0].StartLine, found[0].EndLine));
        Assert.Equal(1.0, found[0].Score, 3);
        Assert.Equal("task: code retrieval | query: where is a failed upload sent again", model.Texts.Last());
        // One long file does not fill the answer.
        Assert.Equal(2, (await index.SearchAsync("price", ct: Ct)).Count(m => m.Path == "long.cs"));

        // Nothing changed: nothing is asked, by this window or by one opened later.
        model.Texts.Clear();
        await index.UpdateAsync(files, Ct);
        var later = new ProjectIndexer(root, folder, model);
        await later.UpdateAsync(files, Ct);
        Assert.Empty(model.Texts);
        Assert.Equal("net.cs", (await later.SearchAsync("upload", ct: Ct))[0].Path);

        // The end of the long file changes: its first two pieces keep their vectors. A deleted file goes.
        model.Texts.Clear();
        Write("long.cs", Lines(119, "price") + "\nwindow");
        File.SetLastWriteTimeUtc(Path.Combine(root, "long.cs"), DateTime.UtcNow.AddMinutes(1));
        File.Delete(Path.Combine(root, "net.cs"));
        await index.UpdateAsync(["shop.cs", "long.cs"], Ct);
        Assert.Contains("price 81", Assert.Single(model.Texts), StringComparison.Ordinal);
        Assert.DoesNotContain(await index.SearchAsync("upload", ct: Ct), m => m.Path == "net.cs");

        // The other window catches up with what this one wrote.
        model.Texts.Clear();
        await later.UpdateAsync(["shop.cs", "long.cs"], Ct);
        Assert.Empty(model.Texts);
        Assert.DoesNotContain(await later.SearchAsync("upload", ct: Ct), m => m.Path == "net.cs");

        // Vectors of two models cannot be compared: another model starts over.
        model.Texts.Clear();
        model.Model = "m2";
        await index.UpdateAsync(["shop.cs", "long.cs"], Ct);
        Assert.Equal(4, model.Texts.Count);
    }

    [Fact]
    public async Task APassThatIsCutShortGoesOnWhereItStopped()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        for (var i = 0; i < 4; i++) File.WriteAllText(Path.Combine(root, $"{i}.cs"), $"int x{i};");
        using var stop = new CancellationTokenSource();
        var calls = 0;
        var model = new FakeEmbedder { Model = "m", Before = _ => { if (++calls == 3) stop.Cancel(); stop.Token.ThrowIfCancellationRequested(); return Task.CompletedTask; } };
        string[] files = ["0.cs", "1.cs", "2.cs", "3.cs"];
        var index = new ProjectIndexer(root, Path.Combine(profile.Root, "index"), model);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => index.UpdateAsync(files, stop.Token));
        Assert.Equal(2, model.Texts.Count);
        model.Before = null;
        await index.UpdateAsync(files, Ct);
        Assert.Equal(4, model.Texts.Count);
        Assert.True(index.Progress.Complete);
    }

    [Fact]
    public async Task TheModelRunsInAnEngineOfItsOwnThatEndsWhenIdle()
    {
        await using var rig = await RuntimeRig.StartAsync(RuntimeRig.Chat, "test/embeddinggemma-2");
        var embedder = rig.Services.Embedder;
        Assert.Equal("test/embeddinggemma-2:Q4_K_M", embedder.Model);
        var running = rig.Runtime.Models.Single(m => m.Embeds);
        Assert.False(running.Chats);
        embedder.IdleLimit = TimeSpan.FromMilliseconds(300);
        var vectors = await embedder.EmbedAsync(["one", "two"], Ct);
        Assert.Equal(2, vectors.Count);
        Assert.Equal([0.1f, 0.2f, 0.3f], vectors[0]);
        // The router was not started for it, and no model of the chat's was touched.
        Assert.Null(rig.Runtime.Router);
        for (var i = 0; i < 100 && embedder.IsRunning; i++) await Task.Delay(50, Ct);
        Assert.False(embedder.IsRunning);
        // The next question starts it again.
        Assert.Single(await embedder.EmbedAsync(["three"], Ct));
        await embedder.DisposeAsync();
        Assert.False(embedder.IsRunning);
    }

    [Trait("Tier", "Window")]
    [Fact]
    public async Task TheAgentFindsCodeFromAQuestionOnceTheProjectIsIndexed()
    {
        using var profile = new TempProfile();
        var root = Path.Combine(profile.Root, "project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "net.cs"), "void Resend()\n{\n}\n");
        File.WriteAllText(Path.Combine(root, "shop.cs"), "int Total() => 1;\n");
        var world = new ChatWorld();
        var hold = new TaskCompletionSource();
        world.Embedder.Before = ct => hold.Task.WaitAsync(ct);
        world.Runtime.Set(new RunningModel("agent:Q4", "Agent Model", RunState.Loaded, null, false, false, 32768, null));
        world.Engine.Script = (request, ct) => request.Messages.Last().Role == ChatRole.Tool
            ? FakeEngine.Reply("It is in net.cs.", 2, TimeSpan.FromMilliseconds(5), ct)
            : AgentWindowTests.Call("c1", "search_code", """{"question":"where is an upload tried again"}""", ct);
        await Ui.Run(() =>
        {
            var (window, shell) = world.Start(profile.Paths);
            var opened = shell.OpenFolderAndRememberAsync(root);
            Assert.True(Ui.PumpUntil(() => opened.IsCompleted && shell.Workbench.Index is not null, 10));
            var status = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ProjectIndexStatus");
            // No model for it: nothing is indexed, and the agent is not offered the tool.
            Assert.False(shell.ProjectIndex.CanSearch);
            Assert.False(status.IsVisible);

            // A model is installed.
            world.Embedder.Model = "embed:Q8_0";
            world.Runtime.Set([.. world.Runtime.Models, new RunningModel("embed:Q8_0", "EmbeddingGemma 2", RunState.Unloaded, null, false, false, null, null, Chats: false, Embeds: true)]);
            Assert.True(Ui.PumpUntil(() => status.IsVisible, 10), "the index did not start");
            Assert.Equal("Indexing 0 of 2 files", status.Text);
            hold.SetResult();
            Assert.True(Ui.PumpUntil(() => !status.IsVisible, 10), "the index did not finish");

            var chat = shell.Chat;
            Assert.True(Ui.PumpUntil(() => chat.HasSelectedModel && chat.AgentMode, 5), "no agent");
            Assert.Equal("agent:Q4", chat.SelectedModel!.Id);
            chat.Draft = "Where do we retry uploads?";
            chat.SendCommand.Execute(null);
            Assert.True(Ui.PumpUntil(() => !chat.IsStreaming && chat.Messages.Count == 2 && chat.Messages[1].Text.Length > 0, 15), "no answer");
            Assert.Contains(world.Engine.Requests.Last().Tools!, t => t.Name == "search_code");
            var answer = world.Engine.Requests.Last().Messages.Last(m => m.Role == ChatRole.Tool).Content;
            Assert.StartsWith("net.cs:1-4\n  void Resend()\n", answer, StringComparison.Ordinal);
            Assert.Equal("Looked for where is an upload tried again", chat.Messages[1].Steps.Single().Text);

            // A file saved outside is indexed again on its own.
            world.Embedder.Texts.Clear();
            File.WriteAllText(Path.Combine(root, "title.cs"), "string Title;\n");
            Assert.True(Ui.PumpUntil(() => world.Embedder.Texts.Any(t => t.StartsWith("title: title.cs", StringComparison.Ordinal)), 10), "the new file was not indexed");

            var off = shell.UpdateSettingsAsync(s => s with { ProjectIndex = false });
            Assert.True(Ui.PumpUntil(() => off.IsCompleted, 5));
            Assert.False(shell.ProjectIndex.CanSearch);
            window.Close();
            return 0;
        });
    }

    /// <summary>Opt-in: the real model on part of Wicked's own source, with questions that do not use the code's words.</summary>
    [Fact]
    public async Task TheRealModelFindsTheRightFiles()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("WICKED_REAL_ENGINE") == "1", "set WICKED_REAL_ENGINE=1 to download and run a real engine and model");
        const string Repo = "ggml-org/embeddinggemma-2-GGUF";
        var repo = RealInfillTests.Scratch();
        var paths = WickedPaths.Resolve(v => v == WickedPaths.HomeVariable ? Path.Combine(repo, "real-engine", "profile") : null);
        paths.EnsureCreated();
        await using var services = new ModelServices(paths);
        services.Configure(new ModelOptions(Backend: EngineBackendKind.Cpu));
        await services.InitializeAsync(allowNetwork: false, Ct);
        await services.EnsureEngineAsync(Ct);
        if (services.State.Installed.All(m => m.Id != Repo))
        {
            var detail = await services.GetHubRepoAsync(Repo, Ct);
            await services.InstallFromHubAsync(Repo, detail.Variants.Single(v => v.Quant == "Q8_0"), detail.Model, licenseAccepted: true, Ct);
        }

        for (var i = 0; i < 100 && services.Embedder.Model is null; i++) await Task.Delay(50, Ct);
        var root = Path.GetDirectoryName(repo)!;
        (string Question, string File)[] asked =
        [
            ("where are redirects to another site refused", "WebReader.cs"),
            ("how is a suggestion dropped when it only reverts what I typed", "NextEdit.cs"),
            ("which commands may the agent run without asking", "CommandRules.cs"),
            ("deciding how much context a model gets when it loads", "RunPlanner.cs"),
            ("old tool output removed when the conversation gets too long", "AgentContext.cs"),
            ("saved prompts typed with a slash", "PromptLibrary.cs"),
            ("turning web pages into readable text", "HtmlText.cs"),
            ("the gray text shown after the caret", "InlineCompletions.cs"),
        ];
        string[] others = ["ConversationStore.cs", "InlineEdit.cs", "EditReview.cs", "MentionContext.cs", "ModelUse.cs", "RouterKeys.cs", "WorkspaceAgentTools.Web.cs", "NextEditSuggestions.cs"];
        var files = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => asked.Any(a => a.File == Path.GetFileName(f)) || others.Contains(Path.GetFileName(f)))
            .Select(f => Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/')).ToList();
        using var temp = new TempProfile();
        var index = new ProjectIndexer(root, temp.Root, services.Embedder);
        var clock = Stopwatch.StartNew();
        await index.UpdateAsync(files, Ct);
        TestContext.Current.TestOutputHelper?.WriteLine($"{files.Count} files in {clock.Elapsed.TotalSeconds:0.0} s");
        var good = 0;
        foreach (var (question, file) in asked)
        {
            clock.Restart();
            var found = (await index.SearchAsync(question, ct: Ct)).Select(m => Path.GetFileName(m.Path)).Distinct().ToList();
            var rank = found.IndexOf(file) + 1;
            if (rank is 1 or 2 or 3) good++;
            TestContext.Current.TestOutputHelper?.WriteLine($"rank {rank}, {clock.ElapsedMilliseconds} ms: {question} -> {string.Join(", ", found)}");
        }

        Assert.True(good >= 7, $"{good} of {asked.Length} in the first three");
    }
}

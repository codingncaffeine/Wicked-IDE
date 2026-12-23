using Microsoft.Data.Sqlite;
using Wicked.Core.Chat;

namespace Wicked.Tests.Chat;

public sealed class ConversationStoreTests : IDisposable
{
    private readonly TempProfile _profile = new();
    private readonly ConversationStore _store;

    public ConversationStoreTests() => _store = new ConversationStore(Path.Combine(_profile.Paths.Data, "conversations.db"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _store.Dispose();
        _profile.Dispose();
    }

    private static Conversation Sample(string title, DateTimeOffset updated, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), title, "a/b:Q4_K_M", "Be brief.",
        [
            new ChatMessage(ChatRole.User, "What is this?", [new ChatImage("image/png", [0, 1, 2, 255]), new ChatImage("image/jpeg", [9, 8])]),
            new ChatMessage(ChatRole.Assistant, "A cat.", Reasoning: "Whiskers, so a cat."),
            new ChatMessage(ChatRole.User, "Thanks é中\n\nline two"),
        ],
        updated.AddMinutes(-5), updated);

    [Fact]
    public async Task AConversationRoundTripsWithImagesReasoningAndOrder()
    {
        var saved = Sample("Cats", DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000));
        await _store.SaveAsync(saved, Ct);

        var loaded = await _store.GetAsync(saved.Id, Ct);

        Assert.NotNull(loaded);
        Assert.Equal(("Cats", "a/b:Q4_K_M", "Be brief."), (loaded.Title, loaded.Model, loaded.SystemPrompt));
        Assert.Equal(saved.Created, loaded.Created);
        Assert.Equal(saved.Updated, loaded.Updated);
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.User], loaded.Messages.Select(m => m.Role));
        Assert.Equal(saved.Messages.Select(m => m.Content), loaded.Messages.Select(m => m.Content));
        Assert.Equal("Whiskers, so a cat.", loaded.Messages[1].Reasoning);
        Assert.Null(loaded.Messages[2].Images);
        var images = loaded.Messages[0].Images!;
        Assert.Equal(["image/png", "image/jpeg"], images.Select(i => i.MediaType));
        Assert.Equal(new byte[] { 0, 1, 2, 255 }, images[0].Data);
        Assert.Equal(new byte[] { 9, 8 }, images[1].Data);
    }

    [Fact]
    public async Task ListIsNewestFirstAndSavingAgainReplacesTheWholeConversation()
    {
        var t = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var older = Sample("older", t);
        var newer = Sample("newer", t.AddHours(1));
        await _store.SaveAsync(older, Ct);
        await _store.SaveAsync(newer, Ct);
        Assert.Equal(["newer", "older"], (await _store.ListAsync(Ct)).Select(s => s.Title));

        await _store.SaveAsync(older with { Title = "older, edited", Updated = t.AddHours(2), Messages = [new ChatMessage(ChatRole.User, "only one")] }, Ct);

        var list = await _store.ListAsync(Ct);
        Assert.Equal(["older, edited", "newer"], list.Select(s => s.Title));
        Assert.Equal("a/b:Q4_K_M", list[0].Model);
        var loaded = await _store.GetAsync(older.Id, Ct);
        Assert.Equal("only one", Assert.Single(loaded!.Messages).Content);
    }

    [Fact]
    public async Task DeleteRemovesTheConversationItsMessagesAndItsImages()
    {
        var keep = Sample("keep", DateTimeOffset.UtcNow);
        var drop = Sample("drop", DateTimeOffset.UtcNow);
        await _store.SaveAsync(keep, Ct);
        await _store.SaveAsync(drop, Ct);

        await _store.DeleteAsync(drop.Id, Ct);
        await _store.DeleteAsync(Guid.NewGuid(), Ct); // unknown: nothing happens

        Assert.Null(await _store.GetAsync(drop.Id, Ct));
        Assert.Equal([keep.Id], (await _store.ListAsync(Ct)).Select(s => s.Id));
        Assert.Equal((0L, 0L), (await Count("messages", drop.Id), await Count("images", drop.Id)));
        Assert.Equal(2L, await Count("images", keep.Id));
    }

    [Fact]
    public async Task TheDatabaseIsInWalModeAndRecordsItsVersion()
    {
        await _store.SaveAsync(Sample("x", DateTimeOffset.UtcNow), Ct);
        await using var connection = new SqliteConnection($"Data Source={_store.DatabasePath};Pooling=False");
        await connection.OpenAsync(Ct);

        Assert.Equal("wal", await Scalar(connection, "PRAGMA journal_mode"));
        Assert.Equal((long)ConversationStore.CurrentVersion, await Scalar(connection, "SELECT MAX(version) FROM schema_version"));
    }

    [Fact]
    public async Task AVersion1FileIsMigratedInPlaceAndKeepsItsConversations()
    {
        var path = Path.Combine(_profile.Root, "old.db");
        var id = Guid.NewGuid();
        await using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await connection.OpenAsync(Ct);
            await Run(connection, "CREATE TABLE schema_version (version INTEGER NOT NULL)");
            foreach (var statement in ConversationStore.Steps[0]) await Run(connection, statement);
            await Run(connection, "INSERT INTO schema_version VALUES (1)");
            await Run(connection, $"INSERT INTO conversations VALUES ('{id}', 'From v1', NULL, 1000, 2000)");
            await Run(connection, $"INSERT INTO messages VALUES ('{id}', 0, 1, 'hello', NULL)");
            await Run(connection, $"INSERT INTO messages VALUES ('{id}', 1, 2, 'hi', 'thinking')");
        }

        using var store = new ConversationStore(path);
        var loaded = await store.GetAsync(id, Ct);

        Assert.Equal("From v1", loaded!.Title);
        Assert.Null(loaded.SystemPrompt);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(2000), loaded.Updated);
        Assert.Equal(["hello", "hi"], loaded.Messages.Select(m => m.Content));
        Assert.Equal("thinking", loaded.Messages[1].Reasoning);
        Assert.All(loaded.Messages, m => Assert.True(m.ToolCalls is null && m.ToolCallId is null && m.Sent is null && m.Steps is null));
        await store.SaveAsync(loaded with { SystemPrompt = "now with a system prompt", Messages = [new ChatMessage(ChatRole.User, "x", [new ChatImage("image/png", [1])])] }, Ct);
        Assert.Equal("now with a system prompt", (await store.GetAsync(id, Ct))!.SystemPrompt);
        await using var check = new SqliteConnection($"Data Source={path};Pooling=False");
        await check.OpenAsync(Ct);
        Assert.Equal((long)ConversationStore.CurrentVersion, await Scalar(check, "SELECT MAX(version) FROM schema_version"));
    }

    [Fact]
    public async Task AnAgentTurnKeepsItsCallsTheirAnswersItsStepsAndWhatTheQuestionCarried()
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.FromUnixTimeMilliseconds(5000);
        ChatMessage[] messages =
        [
            new(ChatRole.User, "Fix it", Sent: "Context:\n\n<file path=\"a.cs\">\nint x;\n</file>\n\nFix it"),
            new(ChatRole.Assistant, "Looking.", ToolCalls: [new ChatToolCall("c1", "read_file", """{"path":"a.cs"}"""), new ChatToolCall("c2", "get_problems", "{}")]),
            new(ChatRole.Tool, "1: int x;", ToolCallId: "c1"),
            new(ChatRole.Tool, "No problems.", ToolCallId: "c2"),
            new(ChatRole.Assistant, "Nothing to fix.", Reasoning: "It is fine.", Steps: [new ChatStepNote("Icon.FileText", "Read a.cs", null, 2), new ChatStepNote("Icon.Terminal", "Ran make — exit 1", "error: no rule", 3)]),
        ];
        await _store.SaveAsync(new Conversation(id, "Agent", "m", null, messages, now, now), Ct);

        var loaded = (await _store.GetAsync(id, Ct))!.Messages;

        Assert.Equal(messages.Select(m => (m.Role, m.Content, m.Reasoning, m.ToolCallId, m.Sent)), loaded.Select(m => (m.Role, m.Content, m.Reasoning, m.ToolCallId, m.Sent)));
        Assert.Equal(messages[1].ToolCalls!, loaded[1].ToolCalls!);
        Assert.Equal(messages[4].Steps!, loaded[4].Steps!);
        // A plain turn has none of it: nothing is made up for a message that had no calls and no steps.
        Assert.Null(loaded[0].ToolCalls);
        Assert.Null(loaded[0].Steps);
        Assert.Null(loaded[2].Sent);
    }

    [Fact]
    public async Task PastChatsAreSearchedByTitleAndByWhatWasSaidNewestFirst()
    {
        var day = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);
        Conversation Chat(string title, int age, params ChatMessage[] messages) => new(Guid.NewGuid(), title, "m", null, messages, day.AddDays(-age), day.AddDays(-age));
        var parser = Chat("Fixing the Parser", 3, new ChatMessage(ChatRole.User, "It fails on nested braces."), new ChatMessage(ChatRole.Assistant, "Count the depth."));
        var deploy = Chat("Deploy notes", 1, new ChatMessage(ChatRole.User, "How do I ship?"),
            new ChatMessage(ChatRole.Assistant, "First run the tests.\nThen tag it, and the PARSER change goes out with everything else that was merged this week."));
        var tools = Chat("Agent run", 2, new ChatMessage(ChatRole.User, "Look around."),
            new ChatMessage(ChatRole.Assistant, "", ToolCalls: [new ChatToolCall("c1", "read_file", "{}")]), new ChatMessage(ChatRole.Tool, "the parser module, line 1", ToolCallId: "c1"),
            new ChatMessage(ChatRole.Assistant, "Looked: 100% done, no_change needed."));
        foreach (var chat in new[] { parser, deploy, tools }) await _store.SaveAsync(chat, Ct);

        // In a title or in something said, whatever the letter case; newest first. What a tool answered is not searched.
        var found = await _store.SearchAsync("parser", ct: Ct);
        Assert.Equal(["Deploy notes", "Fixing the Parser"], found.Select(m => m.Summary.Title));
        // Forty characters either side of the words, on one line, cut at whole words.
        Assert.Equal("…run the tests. Then tag it, and the PARSER change goes out with everything else…", found[0].Snippet);
        Assert.Equal("Count the depth.", ConversationStore.Snippet("Count the depth.", "depth"));
        Assert.Null(found[1].Snippet); // in the title only

        // The words are text to find, not a pattern.
        Assert.Equal(["Agent run"], (await _store.SearchAsync("100%", ct: Ct)).Select(m => m.Summary.Title));
        Assert.Equal(["Agent run"], (await _store.SearchAsync("no_change", ct: Ct)).Select(m => m.Summary.Title));
        Assert.Empty(await _store.SearchAsync("noXchange", ct: Ct));
        Assert.Empty(await _store.SearchAsync("%", ct: Ct).ContinueWith(t => t.Result.Where(m => m.Summary.Title != "Agent run"), Ct, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default));
        Assert.Empty(await _store.SearchAsync("   ", ct: Ct));
        Assert.Empty(await _store.SearchAsync("kubernetes", ct: Ct));
        Assert.Single(await _store.SearchAsync("e", limit: 1, ct: Ct));
    }

    [Fact]
    public async Task AFileFromANewerBuildIsRefusedRatherThanDamaged()
    {
        var path = Path.Combine(_profile.Root, "future.db");
        await using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await connection.OpenAsync(Ct);
            await Run(connection, "CREATE TABLE schema_version (version INTEGER NOT NULL)");
            await Run(connection, "INSERT INTO schema_version VALUES (99)");
        }

        using var store = new ConversationStore(path);

        var ex = await Assert.ThrowsAsync<IOException>(() => store.ListAsync(Ct));
        Assert.Contains("newer", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConcurrentSavesAllLand()
    {
        var conversations = Enumerable.Range(0, 20).Select(i => Sample($"c{i}", DateTimeOffset.UtcNow.AddSeconds(i))).ToList();

        await Task.WhenAll(conversations.Select(c => _store.SaveAsync(c, Ct)));

        Assert.Equal(20, (await _store.ListAsync(Ct)).Count);
    }

    [Fact]
    public async Task ACanceledCallDoesNothing()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.ListAsync(cts.Token));
    }

    private async Task<long> Count(string table, Guid id)
    {
        await using var connection = new SqliteConnection($"Data Source={_store.DatabasePath};Pooling=False");
        await connection.OpenAsync(Ct);
        return (long)(await Scalar(connection, $"SELECT COUNT(*) FROM {table} WHERE conversation_id = '{id}'"))!;
    }

    private static async Task<object?> Scalar(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(Ct);
    }

    private static async Task Run(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }
}

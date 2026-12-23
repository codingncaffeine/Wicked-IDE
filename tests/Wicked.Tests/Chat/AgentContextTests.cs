using Wicked.Core.Chat;

namespace Wicked.Tests.Chat;

/// <summary>An agent's conversation kept inside the model's context: what is dropped, in what order, and what is never touched.</summary>
public sealed class AgentContextTests
{
    private static readonly string Long = new('x', 3000);

    private static List<ChatMessage> Conversation() =>
    [
        new(ChatRole.System, "You are the agent. " + Long),
        new(ChatRole.User, "Build it. " + Long),
        new(ChatRole.Assistant, "", ToolCalls: [new ChatToolCall("c1", "read_file", """{"path":"a.cs"}""")]),
        new(ChatRole.Tool, "1: " + Long, ToolCallId: "c1"),
        new(ChatRole.Assistant, "Writing it.", ToolCalls: [new ChatToolCall("c2", "create_file", $$"""{"path":"b.cs","content":"{{Long}}"}""")]),
        new(ChatRole.Tool, "Created b.cs.", ToolCallId: "c2"),
        new(ChatRole.Assistant, "", ToolCalls: [new ChatToolCall("c3", "read_file", """{"path":"c.cs"}""")]),
        new(ChatRole.Tool, "2: " + Long, ToolCallId: "c3"),
    ];

    [Fact]
    public void TheOldestToolAnswerGoesFirstAndOnlyAsMuchAsIsNeeded()
    {
        var messages = Conversation();

        var freed = AgentContext.Trim(messages, excess: 500, keepLast: 2);

        Assert.True(freed >= 500, $"freed {freed}");
        Assert.Equal(AgentContext.Dropped, messages[3].Content);
        Assert.Equal("c1", messages[3].ToolCallId);
        // Enough was freed by the answer: the file the model wrote is still in its call.
        Assert.Contains(Long, messages[4].ToolCalls![0].Arguments, StringComparison.Ordinal);
    }

    [Fact]
    public void ThenTheLongValuesOfOldCallsGoAndTheCallStaysAJsonObject()
    {
        var messages = Conversation();

        AgentContext.Trim(messages, excess: 1800, keepLast: 2);

        var call = messages[4].ToolCalls![0];
        Assert.True(AgentContext.IsJsonObject(call.Arguments), call.Arguments);
        Assert.Contains("\"path\":\"b.cs\"", call.Arguments, StringComparison.Ordinal);
        Assert.Contains(AgentContext.DroppedValue, call.Arguments, StringComparison.Ordinal);
        Assert.DoesNotContain(Long, call.Arguments, StringComparison.Ordinal);
    }

    [Fact]
    public void TheNewestRoundTheSystemPromptAndTheUsersWordsAreNeverTouched()
    {
        var messages = Conversation();
        var before = Conversation();

        AgentContext.Trim(messages, excess: int.MaxValue, keepLast: 2);

        Assert.Equal(before[0], messages[0]);
        Assert.Equal(before[1], messages[1]);
        Assert.Equal(before[6].ToolCalls![0], messages[6].ToolCalls![0]);
        Assert.Equal(before[7], messages[7]);
        // Short answers are not worth dropping.
        Assert.Equal("Created b.cs.", messages[5].Content);
    }

    [Fact]
    public void NothingIsDroppedWhenNothingIsNeeded()
    {
        var messages = Conversation();

        Assert.Equal(0, AgentContext.Trim(messages, excess: 0, keepLast: 2));
        Assert.Equal(Conversation().Select(m => m.Content), messages.Select(m => m.Content));
    }

    [Theory]
    [InlineData("""{"path":"a.cs"}""", true)]
    [InlineData("{}", true)]
    [InlineData("""{"path":"a.cs","content":"using Avalonia;""", false)]
    [InlineData("", false)]
    [InlineData("[1]", false)]
    public void OnlyAWholeJsonObjectCountsAsACallsArguments(string arguments, bool whole) =>
        Assert.Equal(whole, AgentContext.IsJsonObject(arguments));

    [Fact]
    public void AToolAnswerIsCutToAQuarterOfTheContext()
    {
        var answer = new string('y', 40_000);

        var cut = AgentContext.Cap(answer, 16_384);

        Assert.True(AgentContext.Estimate(cut) <= 16_384 / 4 + 40, $"{AgentContext.Estimate(cut)} tokens");
        Assert.EndsWith("ask for a smaller part)", cut, StringComparison.Ordinal);
        Assert.Equal("short", AgentContext.Cap("short", 16_384));
        Assert.Equal(answer, AgentContext.Cap(answer, null));
    }

    [Fact]
    public void AReplyCutOffWithTheContextFullSaysSoAndOneCutOffByMaxTokensSaysThat()
    {
        Assert.Contains("filled the model's context (4,096 tokens)", AgentContext.CutOffReason(new ChatUsage(3682, 413, null, 4096), null), StringComparison.Ordinal);
        Assert.Contains("length limit", AgentContext.CutOffReason(new ChatUsage(1000, 512, null, 16_384), null), StringComparison.Ordinal);
        Assert.Contains("length limit", AgentContext.CutOffReason(null, null), StringComparison.Ordinal);
    }
}

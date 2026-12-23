using Avalonia.Input;
using Wicked.App.Shell;
using Wicked.Core.Settings;

namespace Wicked.Tests;

public sealed class WhenClauseTests
{
    private static readonly Dictionary<string, string> Context = new()
    {
        ["editorTextFocus"] = "true",
        ["terminalFocus"] = "false",
        ["editorLangId"] = "csharp",
        ["resourceExtname"] = ".cs",
        ["resourceFilename"] = "My File.cs",
        ["count"] = "3",
    };

    private static bool Holds(string clause) => WhenClause.Parse(clause)!.Applies(key => Context.GetValueOrDefault(key));

    [Theory]
    [InlineData("editorTextFocus", true)]
    [InlineData("terminalFocus", false)]
    [InlineData("noSuchKey", false)]
    [InlineData("!noSuchKey", true)]
    [InlineData("!editorTextFocus", false)]
    [InlineData("editorTextFocus && !terminalFocus", true)]
    [InlineData("editorTextFocus && terminalFocus", false)]
    [InlineData("terminalFocus || editorTextFocus", true)]
    [InlineData("terminalFocus || noSuchKey", false)]
    [InlineData("terminalFocus && noSuchKey || editorTextFocus", true)] // && binds tighter than ||
    [InlineData("terminalFocus && (noSuchKey || editorTextFocus)", false)]
    [InlineData("!(terminalFocus || noSuchKey)", true)]
    [InlineData("editorLangId == csharp", true)]
    [InlineData("editorLangId == 'csharp'", true)]
    [InlineData("editorLangId == python", false)]
    [InlineData("editorLangId != python", true)]
    [InlineData("noSuchKey != python", true)]
    [InlineData("noSuchKey == python", false)]
    [InlineData("resourceFilename == 'My File.cs'", true)]
    [InlineData("resourceExtname =~ /^\\.(cs|fs)$/", true)]
    [InlineData("resourceExtname =~ /^\\.CS$/", false)]
    [InlineData("resourceExtname =~ /^\\.CS$/i", true)]
    [InlineData("noSuchKey =~ /.*/", false)]
    [InlineData("count > 2", true)]
    [InlineData("count >= 4", false)]
    [InlineData("count <= 3 && count < 4", true)]
    [InlineData("true", true)]
    [InlineData("false || editorTextFocus", true)]
    [InlineData("editorTextFocus&&editorLangId==csharp", true)]
    public void AClauseHoldsOrNot(string clause, bool expected) => Assert.Equal(expected, Holds(clause));

    [Theory]
    [InlineData("editorTextFocus &&")]
    [InlineData("(editorTextFocus")]
    [InlineData("editorLangId == ")]
    [InlineData("&& editorTextFocus")]
    [InlineData("editorTextFocus terminalFocus")]
    [InlineData("resourceExtname =~ /[/")]
    [InlineData("resourceExtname =~ cs")]
    [InlineData("editorLangId == 'csharp")]
    [InlineData("count > many")]
    public void AClauseThatCannotBeReadNeverAppliesAndSaysWhy(string clause)
    {
        var when = WhenClause.Parse(clause);
        Assert.NotNull(when);
        Assert.NotNull(when.Problem);
        Assert.False(when.Applies(_ => "true"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void NoClauseIsNoCondition(string? clause) => Assert.Null(WhenClause.Parse(clause));

    private static KeyEventArgs Press(Key key, KeyModifiers modifiers) => new() { Key = key, KeyModifiers = modifiers, RoutedEvent = InputElement.KeyDownEvent };

    [Fact]
    public void AUsersKeyAppliesWhileItsClauseHoldsAndTheKeyGoesOnToTheNextBindingOtherwise()
    {
        var commands = new List<WorkbenchCommand>
        {
            new("a", "", "A", "Ctrl+E", () => Task.CompletedTask),
            new("b", "", "B", null, () => Task.CompletedTask),
            new("c", "", "C", null, () => Task.CompletedTask),
        };
        var terminal = false;
        var keys = new KeyDispatcher(
            commands,
            [new Keybinding("Ctrl+E", "b", Remove: false, When: "terminalFocus"), new Keybinding("Ctrl+K Ctrl+E", "c", Remove: false, When: "terminalFocus && !editorTextFocus")],
            key => key == "terminalFocus" ? (terminal ? "true" : "false") : null);

        Assert.Equal("a", keys.Match(Press(Key.E, KeyModifiers.Control))?.Id);
        // A chord whose clause does not hold is not begun: Ctrl+K stays free for whatever else has it.
        Assert.Null(keys.Match(Press(Key.K, KeyModifiers.Control)));
        Assert.False(keys.ChordPending);

        terminal = true;
        Assert.Equal("b", keys.Match(Press(Key.E, KeyModifiers.Control))?.Id);
        Assert.Null(keys.Match(Press(Key.K, KeyModifiers.Control)));
        Assert.True(keys.ChordPending);
        Assert.Equal("c", keys.Match(Press(Key.E, KeyModifiers.Control))?.Id);
    }

    [Fact]
    public void AKeyWhoseClauseCannotBeReadIsNeverTaken()
    {
        var commands = new List<WorkbenchCommand> { new("a", "", "A", null, () => Task.CompletedTask) };
        var keys = new KeyDispatcher(commands, [new Keybinding("Ctrl+E", "a", Remove: false, When: "editorTextFocus &&")], _ => "true");
        Assert.Null(keys.Match(Press(Key.E, KeyModifiers.Control)));
    }
}

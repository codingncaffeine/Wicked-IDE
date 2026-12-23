namespace Wicked.App.Assistant;

/// <summary>What the user's rules say about a command the agent wants to run.</summary>
public enum CommandVerdict
{
    /// <summary>No rule covers it: the user is asked, as for any command.</summary>
    Ask,

    /// <summary>The user's settings allow commands that begin this way: it runs without asking.</summary>
    Allow,

    /// <summary>A rule says never: it is not run and not asked about.</summary>
    Deny,
}

/// <summary>
/// The rules for commands the agent may run without asking, and those it may never run. They are beginnings of commands
/// ("dotnet test", "git status") from <c>wicked.agent.allowedCommands</c> and <c>wicked.agent.deniedCommands</c> in
/// the user's settings.json. A rule that allows is only ever the user's own: a project cannot bring one, or a
/// repository could let itself run anything. An allowed beginning covers one plain command and nothing chained to it:
/// "dotnet test; curl … | sh" begins with "dotnet test" and is asked about all the same. A denied beginning is looked
/// for in every part of a chained command. This is a guard against slips, not a sandbox.
/// </summary>
public static class CommandRules
{
    /// <summary>What joins commands or sends one's output on: with any of these a command is more than the one it begins with.</summary>
    private static readonly string[] Joins = [";", "&", "|", "`", "$(", ">", "<", "\n", "\r"];

    /// <summary>The beginnings a setting lists.</summary>
    public static IReadOnlyList<string> FromSettings(Wicked.Core.Settings.WickedSettings settings, string key) =>
        settings.Other?.TryGetValue(key, out var list) == true && list.ValueKind == System.Text.Json.JsonValueKind.Array
            ? [.. list.EnumerateArray().Where(e => e.ValueKind == System.Text.Json.JsonValueKind.String).Select(e => e.GetString()!)] : [];

    public static (CommandVerdict Verdict, string? Rule) Decide(string command, IEnumerable<string> allowed, IEnumerable<string> denied)
    {
        command = command.Trim();
        var parts = command.Split([";", "&&", "||", "|", "&", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var rule in denied.Select(r => r.Trim()).Where(r => r.Length > 0))
        {
            if (parts.Any(part => Begins(part, rule))) return (CommandVerdict.Deny, rule);
        }

        if (Joins.Any(j => command.Contains(j, StringComparison.Ordinal))) return (CommandVerdict.Ask, null);
        foreach (var rule in allowed.Select(r => r.Trim()).Where(r => r.Length > 0))
        {
            if (Begins(command, rule)) return (CommandVerdict.Allow, rule);
        }

        return (CommandVerdict.Ask, null);
    }

    /// <summary>The command is the rule, or the rule followed by a space: "git status" covers "git status -s", not "git statusx".</summary>
    private static bool Begins(string command, string rule) =>
        command.StartsWith(rule, StringComparison.Ordinal) && (command.Length == rule.Length || char.IsWhiteSpace(command[rule.Length]));
}

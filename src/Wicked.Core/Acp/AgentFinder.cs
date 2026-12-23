using System.Text.Json;

namespace Wicked.Core.Acp;

/// <summary>
/// The coding agents on this PC that speak the Agent Client Protocol: those whose program is on the PATH, and those the
/// user's settings name under <c>wicked.agents</c>.
/// </summary>
public static class AgentFinder
{
    /// <summary>The setting that names more agents: a name, its command, arguments and environment.</summary>
    public const string Setting = "wicked.agents";

    private sealed record Known(string Id, string Name, string Program, string[] Args, string? Adapter = null);

    // How each is started comes from the protocol's public agent registry (2026-12-22). Two need an adapter: the program
    // itself does not speak the protocol, so a small package does, run with npx at the version the registry names.
    private static readonly Known[] All =
    [
        new("claude", "Claude Code", "claude", [], "@agentclientprotocol/claude-agent-acp@0.119.2"),
        new("codex", "Codex", "codex", [], "@agentclientprotocol/codex-acp@2.17.0"),
        new("opencode", "OpenCode", "opencode", ["acp"]),
        new("gemini", "Gemini CLI", "gemini", ["--acp"]),
        new("copilot", "GitHub Copilot", "copilot", ["--acp"]),
        new("goose", "goose", "goose", ["acp"]),
        new("qwen", "Qwen Code", "qwen", ["--acp"]),
        new("cline", "Cline", "cline", ["--acp"]),
        new("kimi", "Kimi Code", "kimi", ["acp"]),
        new("auggie", "Auggie CLI", "auggie", ["--acp"]),
    ];

    /// <param name="path">The PATH to look in.</param>
    /// <param name="setting">The value of <see cref="Setting"/> in the user's own settings, when there is one.</param>
    public static IReadOnlyList<AcpAgent> Find(string? path, JsonElement? setting = null)
    {
        var agents = new List<AcpAgent>();
        if (setting is { ValueKind: JsonValueKind.Object } own)
        {
            foreach (var entry in own.EnumerateObject())
            {
                var command = AcpClient.Text(entry.Value, "command");
                if (command.Length == 0 || (Path.IsPathRooted(command) ? (File.Exists(command) ? command : null) : OnPath(path, command)) is not { } program) continue;
                var env = entry.Value.TryGetProperty("env", out var e) && e.ValueKind == JsonValueKind.Object
                    ? e.EnumerateObject().Where(v => v.Value.ValueKind == JsonValueKind.String).ToDictionary(v => v.Name, v => v.Value.GetString()!, StringComparer.Ordinal) : null;
                agents.Add(new AcpAgent("agent:own:" + entry.Name, entry.Name, program, [.. AcpClient.Items(entry.Value, "args").Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!)], env));
            }
        }

        foreach (var known in All)
        {
            if (OnPath(path, known.Program) is not { } program) continue;
            if (known.Adapter is null) agents.Add(new AcpAgent("agent:" + known.Id, known.Name, program, known.Args));
            else if (OnPath(path, "npx") is { } npx) agents.Add(new AcpAgent("agent:" + known.Id, known.Name, npx, ["--yes", known.Adapter]));
        }

        return agents;
    }

    private static string? OnPath(string? path, string name)
    {
        string[] endings = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat"] : [""];
        foreach (var folder in (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ending in endings)
            {
                var file = Path.Combine(folder, name.EndsWith(ending, StringComparison.OrdinalIgnoreCase) ? name : name + ending);
                if (File.Exists(file)) return file;
            }
        }

        return null;
    }
}

using System.Globalization;
using System.Text;
using Wicked.Core.Chat;

namespace Wicked.App.Assistant;

/// <summary>The agent's search by meaning, in the project index; offered while there is a model for it.</summary>
public sealed partial class WorkspaceAgentTools
{
    private const int ShownLines = 14;

    private static readonly ChatTool SearchCode = new("search_code", "Find code in the project from a plain question, such as \"where is a failed upload retried\". Finds code that uses other words, too. Answers places and their first lines: read them with read_file. For an exact name use search_text.",
        Schema("""{"type":"object","properties":{"question":{"type":"string"}},"required":["question"]}"""));

    private async Task<string> SearchCodeAsync(string question, CancellationToken ct)
    {
        if (question.Trim().Length == 0) throw new AgentToolException("The question was empty.");
        var (matches, progress) = await shell.ProjectIndex.SearchAsync(question, ct);
        var sb = new StringBuilder();
        if (!progress.Complete || progress.Total == 0) sb.Append(CultureInfo.InvariantCulture, $"The project is still being indexed ({progress.Done} of {progress.Total} files): something may be missing here. search_text sees every file.\n\n");
        var found = false;
        foreach (var match in matches)
        {
            string? text;
            try
            {
                text = await TextOfAsync(Resolve(match.Path), ct);
            }
            catch (AgentToolException)
            {
                continue;
            }

            // The file may have changed since it was indexed: what is shown is what it says now.
            var lines = text?.Split('\n') ?? [];
            if (match.StartLine > lines.Length) continue;
            found = true;
            sb.Append(CultureInfo.InvariantCulture, $"{match.Path}:{match.StartLine}-{Math.Min(match.EndLine, lines.Length)}\n");
            for (var i = match.StartLine - 1; i < Math.Min(match.StartLine - 1 + ShownLines, lines.Length); i++) sb.Append("  ").Append(lines[i].Length > 200 ? lines[i][..200] + "…" : lines[i]).Append('\n');
            sb.Append('\n');
        }

        return found ? sb.ToString() : sb + "Nothing was found.";
    }
}

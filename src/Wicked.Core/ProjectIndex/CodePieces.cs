using System.Security.Cryptography;
using System.Text;

namespace Wicked.Core.ProjectIndex;

/// <summary>A stretch of a file as it is indexed: 1-based lines, inclusive, and a hash of what the model reads.</summary>
public sealed record CodePiece(int StartLine, int EndLine, string Text, string Hash);

/// <summary>Cuts a file into the stretches a search answers with.</summary>
public static class CodePieces
{
    /// <summary>Raised when files are cut or described to the model in another way: an older index is then built again.</summary>
    public const int Version = 1;

    private const int Step = 40;
    private const int Overlap = 10;
    private const int MaxChars = 3000;

    /// <summary>Files past this size are data or generated code, seldom something a question is about.</summary>
    public const long MaxFileBytes = 256 * 1024;

    private static readonly HashSet<string> SkippedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "package-lock.json", "yarn.lock", "pnpm-lock.yaml", "Cargo.lock", "poetry.lock", "uv.lock", "composer.lock", "Gemfile.lock", "go.sum", "packages.lock.json",
    };

    private static readonly HashSet<string> SkippedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".svg", ".map", ".csv", ".tsv", ".log", ".lock", ".pem", ".key", ".sig",
    };

    /// <summary>Whether a file is worth indexing, by its name. Files that hold secrets by convention are left out.</summary>
    public static bool Wants(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var name = relativePath[(relativePath.LastIndexOf('/') + 1)..]; // not a path: an index path, always with '/'
        return !SkippedNames.Contains(name) && !SkippedExtensions.Contains(Path.GetExtension(name))
            && !name.Contains(".min.", StringComparison.OrdinalIgnoreCase)
            && name != ".env" && !name.StartsWith(".env.", StringComparison.Ordinal);
    }

    public static IReadOnlyList<CodePiece> Cut(string path, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        // Lines this long on average are generated or packed.
        if (text.Length / lines.Length > 300) return [];
        var pieces = new List<CodePiece>();
        for (var i = 0; i < lines.Length; i += Step)
        {
            // What is left is inside the overlap of the piece before.
            if (i > 0 && lines.Length - i <= Overlap) break;
            var end = Math.Min(lines.Length, i + Step + Overlap);
            var body = string.Join('\n', lines[i..end]);
            if (string.IsNullOrWhiteSpace(body)) continue;
            if (body.Length > MaxChars) body = body[..MaxChars];
            pieces.Add(new CodePiece(i + 1, end, body, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path + "\n" + body)))));
        }

        return pieces;
    }
}

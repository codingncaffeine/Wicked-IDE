using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Wicked.App.Shell;

/// <summary>
/// An icon's resource key (Icon.Folder, Icon.FileCode, ...) to its geometry; and which icon and color a file gets by its name,
/// so the files of a folder can be told apart without reading their endings.
/// </summary>
public sealed class FileIcons : IValueConverter
{
    public static readonly FileIcons Instance = new();

    /// <summary>A file's name to its icon's color.</summary>
    public static readonly IValueConverter Tint = new FuncValueConverter<string?, IBrush?>(name => name is null ? null : TintOf(name));

    /// <summary>A file's name to its icon's geometry.</summary>
    public static readonly IValueConverter ForName = new FuncValueConverter<string?, object?>(name => Instance.Convert(KeyOf(name ?? ""), typeof(Geometry), null, CultureInfo.InvariantCulture));

    // Middle tones: they read on a dark and on a light panel.
    private static readonly IBrush Purple = Of(0xFFA07BD8), Blue = Of(0xFF4C97D8), Yellow = Of(0xFFCDA23A), Orange = Of(0xFFD9824F), Green = Of(0xFF5FA868),
        Teal = Of(0xFF3FA9B5), Red = Of(0xFFD4646C), Gray = Of(0xFF8790A3);

    private static ImmutableSolidColorBrush Of(uint color) => new(Color.FromUInt32(color));

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string key && Application.Current?.TryGetResource(key, null, out var geometry) == true ? geometry as Geometry : null;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();

    public static string KeyOf(string name) => Kind(name) switch
    {
        "text" or "markdown" => "Icon.FileText",
        "data" => "Icon.Braces",
        "settings" => "Icon.Settings",
        "project" => "Icon.Box",
        "image" => "Icon.Image",
        "archive" => "Icon.Archive",
        "shell" => "Icon.Terminal",
        "git" => "Icon.GitBranch",
        "lock" => "Icon.KeyRound",
        "web" => "Icon.Globe",
        "style" => "Icon.Palette",
        _ => "Icon.FileCode",
    };

    public static IBrush TintOf(string name) => Kind(name) switch
    {
        "csharp" or "project" or "image" or "php" => Purple,
        "python" or "typescript" or "c" or "style" or "markdown" => Blue,
        "javascript" or "data" => Yellow,
        "rust" or "web" or "java" or "git" => Orange,
        "shell" => Green,
        "go" => Teal,
        "ruby" => Red,
        _ => Gray,
    };

    private static string Kind(string name)
    {
        var lower = name.ToLowerInvariant();
        if (lower.StartsWith(".git", StringComparison.Ordinal)) return "git";
        if (lower is "dockerfile" or "makefile" or "cmakelists.txt" or ".editorconfig" || lower.StartsWith(".env", StringComparison.Ordinal)) return "settings";
        return Path.GetExtension(lower) switch
        {
            ".cs" or ".fs" or ".vb" or ".axaml" or ".xaml" or ".razor" => "csharp",
            ".csproj" or ".fsproj" or ".vbproj" or ".sln" or ".slnx" => "project",
            ".py" or ".pyi" or ".ipynb" => "python",
            ".ts" or ".tsx" => "typescript",
            ".js" or ".jsx" or ".mjs" or ".cjs" => "javascript",
            ".c" or ".h" or ".cpp" or ".hpp" or ".cc" or ".cxx" or ".hh" => "c",
            ".rs" => "rust",
            ".java" or ".kt" or ".kts" => "java",
            ".go" => "go",
            ".rb" => "ruby",
            ".php" => "php",
            ".html" or ".htm" or ".svelte" or ".vue" => "web",
            ".css" or ".scss" or ".less" => "style",
            ".json" or ".jsonc" => "data",
            ".yaml" or ".yml" or ".toml" or ".ini" or ".conf" or ".cfg" or ".props" or ".targets" => "settings",
            ".md" => "markdown",
            ".txt" or ".log" or ".pdf" or ".csv" => "text",
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".svg" or ".webp" or ".ico" or ".bmp" => "image",
            ".zip" or ".gz" or ".xz" or ".zst" or ".7z" or ".tar" => "archive",
            ".sh" or ".bash" or ".zsh" or ".fish" or ".ps1" or ".bat" or ".cmd" => "shell",
            ".lock" or ".pem" or ".key" => "lock",
            _ => "other",
        };
    }
}

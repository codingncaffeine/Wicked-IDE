using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Wicked.Core.Themes;

/// <summary>
/// A Firefox or Chrome theme (the <c>theme</c> block of a <c>manifest.json</c>) as a Wicked theme. A browser theme colors
/// a window's frame, its tab strip, the selected tab and toolbar, the fields, the side bar and the popups, and each of
/// those has a part of Wicked's window that plays the same role. It says nothing about code, so the code's colors are
/// the stock dark or light set that suits the editor's background (and can be chosen apart, as with any theme). A
/// theme's pictures are not used: Wicked's panels are flat.
/// </summary>
public static class BrowserTheme
{
    /// <summary>The file names a browser theme arrives as: the bare manifest, Firefox's .xpi, Chrome's .crx, or either unpacked and zipped.</summary>
    public static bool IsBrowserThemeFile(string path) =>
        Path.GetFileName(path).Equals("manifest.json", StringComparison.OrdinalIgnoreCase)
        || Path.GetExtension(path).ToLowerInvariant() is ".xpi" or ".crx" or ".zip";

    /// <summary>
    /// Reads the manifest (and the strings its name may point into) out of <paramref name="file"/>: a manifest.json, with
    /// its <c>_locales</c> beside it, or an archive. Null when there is no manifest in it.
    /// </summary>
    public static (string Manifest, string? Messages)? ReadManifest(string file)
    {
        if (Path.GetFileName(file).Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
        {
            var manifest = File.ReadAllText(file);
            var locale = DefaultLocale(manifest);
            var messages = locale is null ? null : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, "_locales", locale, "messages.json");
            return (manifest, messages is not null && File.Exists(messages) ? File.ReadAllText(messages) : null);
        }

        // A .crx is a zip behind a signed header: the archive starts at the first local-file mark.
        var bytes = File.ReadAllBytes(file);
        var start = bytes.AsSpan().IndexOf("PK\u0003\u0004"u8);
        if (start < 0) return null;
        try
        {
            using var zip = new ZipArchive(new MemoryStream(bytes, start, bytes.Length - start), ZipArchiveMode.Read);
            if (zip.GetEntry("manifest.json") is not { } entry) return null;
            var manifest = Read(entry);
            var locale = DefaultLocale(manifest);
            var strings = locale is null ? null : zip.GetEntry($"_locales/{locale}/messages.json"); // archive path
            return (manifest, strings is null ? null : Read(strings));
        }
        catch (InvalidDataException)
        {
            return null;
        }

        static string Read(ZipArchiveEntry entry)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            return reader.ReadToEnd();
        }
    }

    private static string? DefaultLocale(string manifest)
    {
        try
        {
            using var doc = JsonDocument.Parse(manifest, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("default_locale", out var l) && l.ValueKind == JsonValueKind.String
                && l.GetString() is { Length: > 0 } locale && !locale.Contains('/') && !locale.Contains('\\') && !locale.Contains("..", StringComparison.Ordinal) ? locale : null; // not a path: a locale name
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The theme as the JSON of a Wicked theme (a name, a type, and colors by Wicked's own keys), or why it cannot be one.
    /// </summary>
    public static (string? Json, string? Problem) Convert(string manifestJson, string? messagesJson = null)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(manifestJson, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException ex)
        {
            return (null, $"manifest.json could not be read: {ex.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("theme", out var theme) || theme.ValueKind != JsonValueKind.Object)
            {
                return (null, "This is not a browser theme: its manifest has no \"theme\".");
            }

            var given = new Dictionary<string, uint>(StringComparer.Ordinal);
            if (theme.TryGetProperty("colors", out var colors) && colors.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in colors.EnumerateObject())
                {
                    if (ParseColor(p.Value) is { } color) given[p.Name] = color;
                }
            }

            uint? Color(params string[] keys) => keys.Where(given.ContainsKey).Select(k => (uint?)given[k]).FirstOrDefault();
            if (Color("frame", "toolbar") is null) return (null, "This theme sets no frame or toolbar color, so there is nothing to color the window with (its pictures are not used).");

            // The window's frame, then what lies on it; a see-through color is laid over what it sits on in a browser.
            var frame = Over(Color("frame") ?? Color("toolbar")!.Value, 0xFF202020);
            var toolbar = Over(Color("toolbar") ?? frame, frame);
            var selected = Over(Color("tab_selected") ?? toolbar, frame);
            var side = Over(Color("sidebar") ?? toolbar, frame);
            var editor = Over(Color("ntp_background") ?? toolbar, toolbar);
            var field = Color("toolbar_field", "omnibox_background") is { } f ? Over(f, toolbar) : Color("popup") is { } popup ? Over(popup, toolbar) : (uint?)null;

            var frameText = Ink(Color("tab_background_text"), frame);
            var text = Ink(Color("toolbar_text", "bookmark_text"), toolbar);
            var result = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["wicked.Brush.Ground"] = Hex(frame),
                ["wicked.Brush.TitleBar"] = Hex(frame),
                ["wicked.Brush.TitleBar.Text"] = Hex(frameText),
                ["wicked.Brush.Rail"] = Hex(frame),
                ["wicked.Brush.Rail.Text"] = Hex(WickedTheme.Mix(frameText, frame, 0.35)),
                ["wicked.Brush.Rail.Active.Text"] = Hex(frameText),
                ["wicked.Brush.StatusBar"] = Hex(frame),
                ["wicked.Brush.StatusBar.Text"] = Hex(WickedTheme.Mix(frameText, frame, 0.2)),
                ["wicked.Brush.Tabs"] = Hex(frame),
                ["wicked.Brush.Tab.Text"] = Hex(WickedTheme.Mix(frameText, frame, 0.25)),
                ["wicked.Brush.Tab.Active"] = Hex(selected),
                ["wicked.Brush.Tab.Active.Text"] = Hex(Ink(Color("tab_text", "toolbar_text", "bookmark_text"), selected)),
                ["wicked.Brush.Surface"] = Hex(toolbar),
                ["wicked.Brush.Text"] = Hex(text),
                ["wicked.Brush.SideBar"] = Hex(side),
                ["wicked.Brush.SideBar.Text"] = Hex(Ink(Color("sidebar_text", "toolbar_text", "bookmark_text"), side)),
                ["wicked.Brush.Assistant"] = Hex(side),
                ["wicked.Brush.Panel"] = Hex(side),
                ["wicked.Brush.Editor"] = Hex(editor),
                ["editor.background"] = Hex(editor),
                ["editor.foreground"] = Hex(Ink(Color("ntp_text", "toolbar_text", "bookmark_text"), editor)),
            };
            if (field is { } raised) result["wicked.Brush.Raised"] = Hex(raised);
            if (Color("toolbar_field_border", "popup_border") is { } border) result["wicked.Brush.Border"] = Hex(Over(border, toolbar));
            if (Color("sidebar_border", "toolbar_bottom_separator", "toolbar_top_separator") is { } line) result["wicked.Brush.Border.Subtle"] = Hex(Over(line, toolbar));

            // The accent: the line on the selected tab, the focus ring of a field, or the nearest thing the theme has.
            if (Color("tab_line", "toolbar_field_focus", "icons_attention", "popup_highlight", "ntp_link", "toolbar_button_icon") is { } accentGiven
                && WickedTheme.Contrast(Over(accentGiven, toolbar), toolbar) >= 1.6)
            {
                var accent = Over(accentGiven, toolbar);
                result["wicked.Brush.Accent"] = Hex(accent);
                result["wicked.Brush.Border.Focus"] = Hex(accent);
                result["wicked.Brush.Accent.Subtle"] = Hex(accent)[..7] + "2E";
                result["editor.selectionBackground"] = Hex(accent)[..7] + "40";
                result["editorCursor.foreground"] = Hex(accent);
            }

            var dark = WickedTheme.Luminance(editor) <= 0.5;
            var name = Name(root, messagesJson);
            var json = new StringBuilder();
            json.Append("{\n");
            json.Append(CultureInfo.InvariantCulture, $"  \"name\": {JsonSerializer.Serialize(name)},\n");
            json.Append(CultureInfo.InvariantCulture, $"  \"type\": \"{(dark ? "dark" : "light")}\",\n");
            json.Append(CultureInfo.InvariantCulture, $"  \"wicked.codeTheme\": \"{(dark ? "DarkPlus" : "LightPlus")}\",\n");
            json.Append("  \"wicked.importedFrom\": \"browser\",\n");
            json.Append("  \"colors\": {\n");
            json.AppendJoin(",\n", result.Select(p => $"    \"{p.Key}\": \"{p.Value}\""));
            json.Append("\n  }\n}\n");
            return (json.ToString(), null);
        }
    }

    /// <summary>The theme's name: its own, or the string a <c>__MSG_key__</c> name points to; "Browser theme" when it has none.</summary>
    private static string Name(JsonElement root, string? messagesJson)
    {
        var name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
        if (name.StartsWith("__MSG_", StringComparison.Ordinal) && name.EndsWith("__", StringComparison.Ordinal) && messagesJson is not null)
        {
            var key = name[6..^2];
            try
            {
                using var messages = JsonDocument.Parse(messagesJson, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (messages.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in messages.RootElement.EnumerateObject())
                    {
                        if (string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object
                            && p.Value.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String) name = message.GetString() ?? name;
                    }
                }
            }
            catch (JsonException)
            {
                // The name stays as the manifest wrote it.
            }
        }

        name = name.Trim();
        return name.Length == 0 || name.StartsWith("__MSG_", StringComparison.Ordinal) ? "Browser theme" : name;
    }

    /// <summary>The text color a theme gives for a surface, or black or white when it gives none or one that cannot be read on it.</summary>
    private static uint Ink(uint? given, uint surface)
    {
        if (given is { } color && WickedTheme.Contrast(Over(color, surface), surface) >= 4.5) return Over(color, surface);
        // The soft black or white that reads better; on a mid-gray neither reaches 4.5, and the pure one does.
        var soft = new[] { 0xFF1B1D23u, 0xFFF2F3F5u }.MaxBy(ink => WickedTheme.Contrast(ink, surface));
        return WickedTheme.Contrast(soft, surface) >= 4.5 ? soft : new[] { 0xFF000000u, 0xFFFFFFFFu }.MaxBy(ink => WickedTheme.Contrast(ink, surface));
    }

    /// <summary>A color that may be see-through, laid on what is under it.</summary>
    private static uint Over(uint color, uint under)
    {
        var alpha = (color >> 24) / 255.0;
        if (alpha >= 0.999) return color | 0xFF000000;
        uint Channel(int shift) => (uint)Math.Round(((color >> shift) & 0xFF) * alpha + ((under >> shift) & 0xFF) * (1 - alpha));
        return 0xFF000000 | (Channel(16) << 16) | (Channel(8) << 8) | Channel(0);
    }

    private static string Hex(uint argb) => WickedTheme.Hex(argb | 0xFF000000);

    /// <summary>
    /// A color as browser themes write them: <c>[r, g, b]</c> or <c>[r, g, b, a]</c> (Chrome), a hex color, <c>rgb()</c>,
    /// <c>rgba()</c>, <c>hsl()</c> or <c>hsla()</c> (Firefox), as 0xAARRGGBB; null for anything else.
    /// </summary>
    internal static uint? ParseColor(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            var parts = value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Number).Select(e => e.GetDouble()).ToArray();
            return parts.Length is 3 or 4 && parts.Length == value.GetArrayLength() ? Rgb(parts[0], parts[1], parts[2], parts.Length == 4 ? parts[3] : 1) : null;
        }

        return value.ValueKind == JsonValueKind.String ? ParseColor(value.GetString()!) : null;
    }

    internal static uint? ParseColor(string text)
    {
        text = text.Trim().ToLowerInvariant();
        if (text.StartsWith('#')) return WickedTheme.ParseColor(text);
        switch (text)
        {
            case "white": return 0xFFFFFFFF;
            case "black": return 0xFF000000;
            case "transparent": return 0x00000000;
        }

        var open = text.IndexOf('(');
        if (open < 0 || !text.EndsWith(')')) return null;
        var kind = text[..open].Trim();
        var parts = text[(open + 1)..^1].Split([',', '/', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length is not (3 or 4)) return null;
        double? Number(string part, double percentOf)
        {
            var percent = part.EndsWith('%');
            if (!double.TryParse(percent ? part[..^1] : part.Replace("deg", "", StringComparison.Ordinal), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return null;
            return percent ? n / 100 * percentOf : n;
        }

        var alpha = parts.Length == 4 ? Number(parts[3], 1) : 1;
        if (alpha is null) return null;
        if (kind is "rgb" or "rgba")
        {
            return Number(parts[0], 255) is { } r && Number(parts[1], 255) is { } g && Number(parts[2], 255) is { } b ? Rgb(r, g, b, alpha.Value) : null;
        }

        if (kind is "hsl" or "hsla")
        {
            if (Number(parts[0], 360) is not { } h || Number(parts[1], 1) is not { } s || Number(parts[2], 1) is not { } l) return null;
            if (!parts[1].EndsWith('%')) s /= 100;
            if (!parts[2].EndsWith('%')) l /= 100;
            h = ((h % 360) + 360) % 360 / 360;
            double Channel(double t)
            {
                var q = l < 0.5 ? l * (1 + s) : l + s - l * s;
                var p = 2 * l - q;
                t = ((t % 1) + 1) % 1;
                return t < 1.0 / 6 ? p + (q - p) * 6 * t : t < 0.5 ? q : t < 2.0 / 3 ? p + (q - p) * (2.0 / 3 - t) * 6 : p;
            }

            return Rgb(Channel(h + 1.0 / 3) * 255, Channel(h) * 255, Channel(h - 1.0 / 3) * 255, alpha.Value);
        }

        return null;
    }

    private static uint Rgb(double r, double g, double b, double alpha)
    {
        static uint Byte(double v) => (uint)Math.Clamp(Math.Round(v), 0, 255);
        return (Byte(alpha * 255) << 24) | (Byte(r) << 16) | (Byte(g) << 8) | Byte(b);
    }
}

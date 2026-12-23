using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Wicked.Core.Settings;

/// <summary>
/// The changes the Keyboard Shortcuts editor makes to keybindings.json, as VS Code makes them: a new key for a command
/// adds a line for it and a "-command" line taking its default away; Remove takes a default away or deletes the user's
/// line; Reset deletes every line of the user's for the command. Keys go in and out in Avalonia's names ("Ctrl+K Ctrl+S")
/// and are written in VS Code's ("ctrl+k ctrl+s"). The file is changed in place: its comments, its order and its layout
/// stay as the user wrote them, and only the lines the change concerns are touched.
/// </summary>
public static class KeybindingsEdit
{
    public const string Header =
        "// Your key bindings, in VS Code's format. A binding adds keys to a command; \"-command\" removes a default.\n" +
        "// The Keyboard Shortcuts editor (Ctrl+K Ctrl+S) writes this file; you can edit it by hand too.\n";

    // Relaxed escaping: a key such as ctrl+k is written as it reads, not with its plus escaped, for whoever edits the file by hand.
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// <paramref name="command"/> takes <paramref name="keys"/>: the user's line for the keys it had replaced (or a new line),
    /// and when the keys it had were a default, a line taking that default away.
    /// </summary>
    /// <param name="json">keybindings.json as it is.</param>
    /// <param name="command">The command id.</param>
    /// <param name="keys">The new keys, in Avalonia's names.</param>
    /// <param name="old">The keys the row showed; null for a command that had none.</param>
    /// <param name="oldIsDefault">Those keys were a default, not a line of the user's.</param>
    /// <param name="when">The line's "when", kept when a line of the user's is rewritten.</param>
    public static string Change(string json, string command, string keys, string? old, bool oldIsDefault, string? when = null)
    {
        var file = new Lines(json);
        var vs = Keybindings.ToVsCode(keys);
        var oldVs = old is null ? null : Keybindings.ToVsCode(old);
        if (old is not null && !oldIsDefault && file.Find(command, oldVs) is { } mine)
        {
            file.SetKey(mine, vs);
        }
        else
        {
            var line = new JsonObject { ["key"] = vs, ["command"] = command };
            if (when is not null) line["when"] = when;
            file.Add(line);
            if (old is not null && oldIsDefault && file.Find("-" + command, oldVs) is null) file.Add(new JsonObject { ["key"] = oldVs, ["command"] = "-" + command });
        }

        return file.Write();
    }

    /// <summary>The command loses <paramref name="keys"/>: the user's line goes, or a default is taken away.</summary>
    public static string Remove(string json, string command, string keys, bool isDefault)
    {
        var file = new Lines(json);
        var vs = Keybindings.ToVsCode(keys);
        if (isDefault)
        {
            if (file.Find("-" + command, vs) is null) file.Add(new JsonObject { ["key"] = vs, ["command"] = "-" + command });
        }
        else
        {
            file.RemoveAll(e => Is(e, command, vs));
        }

        return file.Write();
    }

    /// <summary>The command back to its defaults: every line of the user's for it goes, additions and removals.</summary>
    public static string Reset(string json, string command)
    {
        var file = new Lines(json);
        file.RemoveAll(e => Text(e, "command") is { } c && (c == command || c == "-" + command));
        return file.Write();
    }

    private static string? Text(JsonObject entry, string name) => entry[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool Is(JsonObject entry, string command, string? vsKeys) =>
        Text(entry, "command") == command && (vsKeys is null || string.Equals(Text(entry, "key"), vsKeys, StringComparison.OrdinalIgnoreCase));

    /// <summary>One entry of the file's array: where it sits in the text, the comma after it, and where its "key" value sits.</summary>
    private sealed record Item(int Start, int End, int Comma, int KeyStart, int KeyEnd, JsonObject? Object);

    /// <summary>keybindings.json as text, with the changes asked of it; <see cref="Write"/> makes them where they belong.</summary>
    private sealed class Lines
    {
        private readonly string _text;
        private readonly List<Item> _items = [];
        private readonly bool _fresh;
        private readonly Dictionary<Item, string> _keys = [];
        private readonly HashSet<Item> _removed = [];
        private readonly List<JsonObject> _added = [];

        public Lines(string json)
        {
            _text = json;
            // A file that is empty, or that does not hold an array, is written anew; one that cannot be read is the caller's to report.
            if (string.IsNullOrWhiteSpace(json) || JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is not JsonArray array
                || !Scan(json, _items, out _, out _) || _items.Count != array.Count)
            {
                _fresh = true;
                _items.Clear();
                return;
            }

            for (var i = 0; i < _items.Count; i++) _items[i] = _items[i] with { Object = array[i] as JsonObject };
        }

        private IEnumerable<Item> Live => _items.Where(i => i.Object is not null && !_removed.Contains(i));

        /// <summary>The line for a command (and its keys, when given), among those in the file and those being added.</summary>
        public object? Find(string command, string? vsKeys) =>
            (object?)Live.FirstOrDefault(i => Is(i.Object!, command, vsKeys)) ?? _added.FirstOrDefault(o => Is(o, command, vsKeys));

        public void SetKey(object line, string vsKeys)
        {
            if (line is JsonObject added) added["key"] = vsKeys;
            else if (line is Item { KeyStart: >= 0 } item) _keys[item] = vsKeys;
        }

        public void Add(JsonObject line) => _added.Add(line);

        public void RemoveAll(Func<JsonObject, bool> match)
        {
            foreach (var item in Live.Where(i => match(i.Object!)).ToList()) _removed.Add(item);
            _added.RemoveAll(o => match(o));
        }

        public string Write()
        {
            if (_fresh)
            {
                var array = new JsonArray([.. _added]);
                return Header + array.ToJsonString(Indented).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
            }

            var text = Insert(Cut());
            // Nothing left between the brackets: written as an empty array, as a new file is.
            var items = new List<Item>();
            if (Scan(text, items, out var open, out var close) && items.Count == 0 && string.IsNullOrWhiteSpace(text[(open + 1)..close])) text = text[..(open + 1)] + text[close..];
            return text;
        }

        /// <summary>The text with the changed keys in and the removed lines out, each with the comma and the line it had to itself.</summary>
        private string Cut()
        {
            var edits = new List<(int Start, int End, string Text)>();
            foreach (var (item, keys) in _keys)
            {
                if (!_removed.Contains(item)) edits.Add((item.KeyStart, item.KeyEnd, JsonSerializer.Serialize(keys, Indented)));
            }

            foreach (var item in _removed)
            {
                var start = item.Start;
                var end = item.Comma >= 0 ? item.Comma + 1 : item.End;
                // A comment at the end of the line was about the line: it goes with it.
                var rest = end;
                while (rest < _text.Length && _text[rest] is ' ' or '\t') rest++;
                if (rest + 1 < _text.Length && _text[rest] == '/' && _text[rest + 1] == '/')
                {
                    while (rest < _text.Length && _text[rest] is not ('\n' or '\r')) rest++;
                    end = rest;
                }

                // A line the entry had to itself goes whole, its line break included.
                var lineStart = start;
                while (lineStart > 0 && _text[lineStart - 1] is ' ' or '\t') lineStart--;
                var lineEnd = end;
                while (lineEnd < _text.Length && _text[lineEnd] is ' ' or '\t') lineEnd++;
                if ((lineStart == 0 || _text[lineStart - 1] == '\n') && lineEnd < _text.Length && _text[lineEnd] is '\n' or '\r')
                {
                    start = lineStart;
                    end = lineEnd + (_text[lineEnd] == '\r' && lineEnd + 1 < _text.Length && _text[lineEnd + 1] == '\n' ? 2 : 1);
                }

                edits.Add((start, end, ""));
            }

            // The last entry left standing loses its comma when the entries after it went and the array ended without one.
            var lastKept = _items.FindLastIndex(i => !_removed.Contains(i));
            if (lastKept >= 0 && lastKept < _items.Count - 1 && _items[^1].Comma < 0 && _items[lastKept].Comma >= 0)
            {
                edits.Add((_items[lastKept].Comma, _items[lastKept].Comma + 1, ""));
            }

            var result = new StringBuilder(_text);
            foreach (var (start, end, replacement) in edits.OrderByDescending(e => e.Start))
            {
                result.Remove(start, end - start).Insert(start, replacement);
            }

            return result.ToString();
        }

        /// <summary>The new lines, after the last entry and any comment that follows it, laid out as the file's own entries are.</summary>
        private string Insert(string text)
        {
            if (_added.Count == 0) return text;
            var items = new List<Item>();
            if (!Scan(text, items, out var open, out var close)) return text;
            var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var indent = "  ";
            if (items.Count > 0)
            {
                var lineStart = items[^1].Start;
                while (lineStart > 0 && text[lineStart - 1] is ' ' or '\t') lineStart--;
                if (lineStart == 0 || text[lineStart - 1] == '\n') indent = text[lineStart..items[^1].Start];
            }

            var at = close;
            while (at > open + 1 && char.IsWhiteSpace(text[at - 1])) at--;
            var body = string.Join("," + newline, _added.Select(o => indent + o.ToJsonString(Indented).ReplaceLineEndings(newline + indent)));
            var ownLine = text[at..close].Contains('\n');
            var result = new StringBuilder(text);
            result.Insert(at, newline + body + (ownLine ? "" : newline));
            if (items.Count > 0 && items[^1].Comma < 0) result.Insert(items[^1].End, ",");
            return result.ToString();
        }
    }

    // ── Reading the text: where the array's entries are, comments and all ──

    /// <summary>Finds the array's brackets and its entries in JSON with comments; false when the text is not an array.</summary>
    private static bool Scan(string text, List<Item> items, out int open, out int close)
    {
        close = -1;
        open = Trivia(text, 0);
        if (open >= text.Length || text[open] != '[') return false;
        var i = open + 1;
        while (true)
        {
            i = Trivia(text, i);
            if (i >= text.Length) return false;
            if (text[i] == ']')
            {
                close = i;
                return true;
            }

            var start = i;
            var (keyStart, keyEnd) = (-1, -1);
            var end = text[i] == '{' ? Object(text, i, ref keyStart, ref keyEnd) : Value(text, i);
            if (end <= start) return false;
            i = Trivia(text, end);
            var comma = -1;
            if (i < text.Length && text[i] == ',') comma = i++;
            items.Add(new Item(start, end, comma, keyStart, keyEnd, null));
        }
    }

    /// <summary>The first place at or after <paramref name="i"/> that is not white space or a comment.</summary>
    private static int Trivia(string text, int i)
    {
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
            }
            else if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
            }
            else if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2;
            }
            else
            {
                break;
            }
        }

        return i;
    }

    /// <summary>The place after the value that starts at <paramref name="i"/>; -1 when it does not end.</summary>
    private static int Value(string text, int i)
    {
        if (text[i] == '"')
        {
            for (var j = i + 1; j < text.Length; j++)
            {
                if (text[j] == '\\') j++;
                else if (text[j] == '"') return j + 1;
            }

            return -1;
        }

        if (text[i] is '{' or '[')
        {
            var depth = 0;
            var j = i;
            while (j < text.Length)
            {
                j = Trivia(text, j);
                if (j >= text.Length) return -1;
                if (text[j] == '"')
                {
                    j = Value(text, j);
                    if (j < 0) return -1;
                    continue;
                }

                if (text[j] is '{' or '[') depth++;
                else if (text[j] is '}' or ']' && --depth == 0) return j + 1;
                j++;
            }

            return -1;
        }

        var end = i;
        while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] is not (',' or ']' or '}' or '/')) end++;
        return end;
    }

    /// <summary>The place after the object that starts at <paramref name="i"/>, noting where its "key" value sits.</summary>
    private static int Object(string text, int i, ref int keyStart, ref int keyEnd)
    {
        var j = i + 1;
        while (true)
        {
            j = Trivia(text, j);
            if (j >= text.Length) return -1;
            if (text[j] == '}') return j + 1;
            if (text[j] != '"') return -1;
            var nameEnd = Value(text, j);
            if (nameEnd < 0) return -1;
            var name = text[(j + 1)..(nameEnd - 1)];
            j = Trivia(text, nameEnd);
            if (j >= text.Length || text[j] != ':') return -1;
            j = Trivia(text, j + 1);
            if (j >= text.Length) return -1;
            var valueEnd = Value(text, j);
            if (valueEnd < 0) return -1;
            if (name == "key" && text[j] == '"') (keyStart, keyEnd) = (j, valueEnd);
            j = Trivia(text, valueEnd);
            if (j < text.Length && text[j] == ',') j++;
        }
    }
}

using System.Net;
using System.Text;

namespace Wicked.Core.Web;

/// <summary>
/// The readable text of a web page, for a model: headings, lists, code and links as Markdown, without scripts, styles,
/// navigation and footers. It is a reader, not a parser: tags that are left open or out of order cost some formatting
/// and never the text.
/// </summary>
public static class HtmlText
{
    /// <summary>Elements whose content is not text to read.</summary>
    private static readonly HashSet<string> Skipped = new(StringComparer.Ordinal) { "script", "style", "noscript", "template", "svg", "nav", "footer", "iframe", "select", "button", "canvas", "video", "audio", "object" };

    /// <summary>Elements whose content holds no tags: only their own end tag ends them.</summary>
    private static readonly HashSet<string> Raw = new(StringComparer.Ordinal) { "script", "style", "noscript", "iframe" };

    private static readonly HashSet<string> Blocks = new(StringComparer.Ordinal)
    {
        "p", "div", "section", "article", "main", "header", "aside", "ul", "ol", "dl", "dt", "dd", "table", "tr", "blockquote",
        "figure", "figcaption", "form", "fieldset", "details", "summary", "hr", "h1", "h2", "h3", "h4", "h5", "h6", "pre", "li",
    };

    /// <param name="html">The page.</param>
    /// <param name="address">Where it came from: relative links are made whole against it.</param>
    public static (string Title, string Text) Read(string html, Uri? address = null)
    {
        var text = new StringBuilder();
        var title = "";
        var pre = 0;
        string? link = null;
        var linkStart = 0;
        var i = 0;
        while (i < html.Length)
        {
            if (html[i] != '<')
            {
                var next = html.IndexOf('<', i);
                if (next < 0) next = html.Length;
                Append(text, WebUtility.HtmlDecode(html[i..next]), pre > 0);
                i = next;
                continue;
            }

            if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
            {
                var close = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = close < 0 ? html.Length : close + 3;
                continue;
            }

            var closing = i + 1 < html.Length && html[i + 1] == '/';
            var nameStart = i + (closing ? 2 : 1);
            var nameEnd = nameStart;
            while (nameEnd < html.Length && (char.IsAsciiLetterOrDigit(html[nameEnd]) || html[nameEnd] == '-')) nameEnd++;
            if (nameEnd == nameStart)
            {
                // "<!DOCTYPE" goes; a bare "<" is text.
                if (nameStart < html.Length && html[nameStart] is '!' or '?')
                {
                    i = TagEnd(html, nameStart);
                    continue;
                }

                text.Append('<');
                i++;
                continue;
            }

            var name = html[nameStart..nameEnd].ToLowerInvariant();
            var end = TagEnd(html, nameEnd);
            var attributes = html[nameEnd..Math.Max(nameEnd, end - 1)];
            i = end;
            if (!closing && name == "title" && title.Length == 0)
            {
                var stop = EndOf(html, i, "title", nested: false, out var after);
                title = string.Join(' ', WebUtility.HtmlDecode(html[i..stop]).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                i = after;
                continue;
            }

            if (!closing && Skipped.Contains(name) && !attributes.EndsWith('/')) // not a path
            {
                EndOf(html, i, name, nested: !Raw.Contains(name), out i);
                continue;
            }

            switch (name)
            {
                case "br":
                    text.Append('\n');
                    break;
                case "a" when !closing:
                    link = Href(attributes, address);
                    linkStart = text.Length;
                    break;
                case "a":
                    if (link is not null && linkStart <= text.Length)
                    {
                        var label = text.ToString(linkStart, text.Length - linkStart);
                        if (label.Trim().Length > 0 && !label.Contains('\n', StringComparison.Ordinal))
                        {
                            text.Length = linkStart;
                            text.Append('[').Append(label.Trim()).Append("](").Append(link).Append(')');
                            if (label.EndsWith(' ')) text.Append(' ');
                        }
                    }

                    link = null;
                    break;
                case "code" when pre == 0:
                    text.Append('`');
                    break;
                case "td" or "th" when closing:
                    text.Append(" | ");
                    break;
                case "pre":
                    Break(text, closing ? 1 : 2);
                    text.Append("```\n");
                    pre = closing ? Math.Max(0, pre - 1) : pre + 1;
                    if (closing) text.Append('\n');
                    break;
                default:
                    if (!Blocks.Contains(name)) break;
                    Break(text, name is "li" or "tr" or "dt" or "dd" or "div" ? 1 : 2);
                    if (closing) break;
                    if (name == "li") text.Append("- ");
                    else if (name.Length == 2 && name[0] == 'h' && char.IsAsciiDigit(name[1])) text.Append('#', name[1] - '0').Append(' ');
                    break;
            }
        }

        return (title, Tidy(text.ToString()));
    }

    /// <summary>Just past a tag's ">", which inside a quoted attribute does not count.</summary>
    private static int TagEnd(string html, int from)
    {
        var quote = '\0';
        for (var i = from; i < html.Length; i++)
        {
            var c = html[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
            }
            else if (c is '"' or '\'' && html[i - 1] == '=') quote = c;
            else if (c == '>') return i + 1;
        }

        return html.Length;
    }

    /// <summary>Where an element's content ends, and (in <paramref name="after"/>) where the page goes on.</summary>
    private static int EndOf(string html, int from, string name, bool nested, out int after)
    {
        var depth = 1;
        var i = from;
        while (i < html.Length)
        {
            var at = html.IndexOf('<', i);
            if (at < 0) break;
            var closing = at + 1 < html.Length && html[at + 1] == '/';
            var start = at + (closing ? 2 : 1);
            var matches = string.Compare(html, start, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0
                && (start + name.Length >= html.Length || !char.IsAsciiLetterOrDigit(html[start + name.Length]) && html[start + name.Length] != '-');
            i = at + 1;
            if (!matches || !closing && !nested) continue;
            i = TagEnd(html, start + name.Length);
            depth += closing ? -1 : 1;
            if (depth > 0) continue;
            after = i;
            return at;
        }

        after = html.Length;
        return html.Length;
    }

    /// <summary>A link's address when it leads to another page; null for a place in this one, a script or a mail address.</summary>
    private static string? Href(string attributes, Uri? address)
    {
        var at = -1;
        do at = attributes.IndexOf("href", at + 1, StringComparison.OrdinalIgnoreCase);
        while (at > 0 && !char.IsWhiteSpace(attributes[at - 1]));
        if (at < 0) return null;
        var rest = attributes[(at + 4)..].TrimStart();
        if (!rest.StartsWith('=')) return null;
        rest = rest[1..].TrimStart();
        if (rest.Length == 0) return null;
        var stop = rest[0] is '"' or '\'' ? rest.IndexOf(rest[0], 1) : rest.IndexOfAny([' ', '\t', '\n', '\r']);
        var value = WebUtility.HtmlDecode(rest[0] is '"' or '\'' ? rest[1..(stop < 0 ? rest.Length : stop)] : rest[..(stop < 0 ? rest.Length : stop)]).Trim();
        if (value.Length == 0 || value[0] == '#') return null;
        var whole = address is not null ? Uri.TryCreate(address, value, out var joined) ? joined : null
            : Uri.TryCreate(value, UriKind.Absolute, out var absolute) ? absolute : null;
        return whole is not null && (whole.Scheme == Uri.UriSchemeHttps || whole.Scheme == Uri.UriSchemeHttp) ? whole.AbsoluteUri : null;
    }

    /// <summary>Text as a page shows it: runs of white space are one space, except in preformatted text.</summary>
    private static void Append(StringBuilder text, string piece, bool pre)
    {
        if (pre)
        {
            text.Append(piece);
            return;
        }

        foreach (var c in piece)
        {
            if (!char.IsWhiteSpace(c)) text.Append(c);
            else if (text.Length > 0 && text[^1] is not (' ' or '\n')) text.Append(' ');
        }
    }

    private static void Break(StringBuilder text, int lines)
    {
        while (text.Length > 0 && text[^1] == ' ') text.Length--;
        if (text.Length == 0) return;
        var have = 0;
        while (have < text.Length && have < lines && text[^(have + 1)] == '\n') have++;
        text.Append('\n', lines - have);
    }

    /// <summary>No spaces at the ends of lines, and never more than one empty line in a row.</summary>
    private static string Tidy(string text)
    {
        var tidy = new StringBuilder(text.Length);
        var empty = 0;
        foreach (var raw in text.Replace("\r", "", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.TrimEnd();
            empty = line.Length == 0 ? empty + 1 : 0;
            if (empty < 2) tidy.Append(line).Append('\n');
        }

        return tidy.ToString().Trim('\n');
    }
}

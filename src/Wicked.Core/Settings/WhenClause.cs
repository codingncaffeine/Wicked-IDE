using System.Globalization;
using System.Text.RegularExpressions;

namespace Wicked.Core.Settings;

/// <summary>
/// A keybinding's "when" clause in VS Code's syntax: context keys joined by <c>!</c>, <c>&amp;&amp;</c> and <c>||</c>,
/// compared with <c>==</c>, <c>!=</c>, <c>=~ /regex/</c>, <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c> and <c>&gt;=</c>, with
/// parentheses. A key the app does not know is undefined, which is false, as in VS Code. A clause that cannot be read
/// never applies: a binding nobody can parse must not fire everywhere.
/// </summary>
public sealed class WhenClause
{
    private readonly Node? _root;

    private WhenClause(string text, Node? root, string? problem)
    {
        Text = text;
        _root = root;
        Problem = problem;
    }

    /// <summary>The clause as written.</summary>
    public string Text { get; }

    /// <summary>Why the clause could not be read; null when it could.</summary>
    public string? Problem { get; }

    /// <summary>Null for no clause (the binding always applies); otherwise the clause, readable or not.</summary>
    public static WhenClause? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            var parser = new Parser(Tokenize(text));
            var root = parser.Or();
            if (!parser.AtEnd) throw new FormatException($"unexpected \"{parser.Peek}\"");
            return new WhenClause(text, root, null);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return new WhenClause(text, null, ex.Message);
        }
    }

    /// <summary>Whether the clause holds; <paramref name="context"/> gives a key's value ("true", "false", a name) or null when it has none.</summary>
    public bool Applies(Func<string, string?> context)
    {
        if (_root is null) return false;
        try
        {
            return _root.Evaluate(context);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool Truthy(string? value) => !string.IsNullOrEmpty(value) && value != "false" && value != "0";

    // ── The tree ──

    private abstract record Node
    {
        public abstract bool Evaluate(Func<string, string?> context);
    }

    private sealed record Constant(bool Value) : Node
    {
        public override bool Evaluate(Func<string, string?> context) => Value;
    }

    private sealed record Key(string Name) : Node
    {
        public override bool Evaluate(Func<string, string?> context) => Truthy(context(Name));
    }

    private sealed record Not(Node Inner) : Node
    {
        public override bool Evaluate(Func<string, string?> context) => !Inner.Evaluate(context);
    }

    private sealed record And(Node Left, Node Right) : Node
    {
        public override bool Evaluate(Func<string, string?> context) => Left.Evaluate(context) && Right.Evaluate(context);
    }

    private sealed record Or(Node Left, Node Right) : Node
    {
        public override bool Evaluate(Func<string, string?> context) => Left.Evaluate(context) || Right.Evaluate(context);
    }

    private sealed record Equal(string Name, string Value, bool Negated) : Node
    {
        public override bool Evaluate(Func<string, string?> context) =>
            (context(Name) is { } actual && string.Equals(actual, Value, StringComparison.Ordinal)) != Negated;
    }

    private sealed record Matches(string Name, Regex Pattern) : Node
    {
        public override bool Evaluate(Func<string, string?> context) => context(Name) is { } actual && Pattern.IsMatch(actual);
    }

    private sealed record Compare(string Name, string Operator, double Value) : Node
    {
        public override bool Evaluate(Func<string, string?> context)
        {
            if (!double.TryParse(context(Name), NumberStyles.Float, CultureInfo.InvariantCulture, out var actual)) return false;
            return Operator switch
            {
                "<" => actual < Value,
                "<=" => actual <= Value,
                ">" => actual > Value,
                _ => actual >= Value,
            };
        }
    }

    // ── Reading it ──

    private enum Kind
    {
        Word,
        Text,
        Pattern,
        Operator,
    }

    private readonly record struct Token(Kind Kind, string Value, string Flags = "");

    private static readonly string[] Operators = ["!==", "===", "&&", "||", "!=", "==", "=~", "<=", ">=", "!", "(", ")", "<", ">"];

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c is '\'' or '"')
            {
                var end = text.IndexOf(c, i + 1);
                if (end < 0) throw new FormatException("a quoted value is not closed");
                tokens.Add(new Token(Kind.Text, text[(i + 1)..end]));
                i = end + 1;
                continue;
            }

            // A pattern follows "=~" only: anywhere else a slash is part of a word.
            if (c == '/' && tokens.Count > 0 && tokens[^1] is { Kind: Kind.Operator, Value: "=~" })
            {
                var end = i + 1;
                while (end < text.Length && text[end] != '/') end += text[end] == '\\' ? 2 : 1;
                if (end >= text.Length) throw new FormatException("a pattern is not closed");
                var flags = end + 1;
                while (flags < text.Length && char.IsAsciiLetter(text[flags])) flags++;
                tokens.Add(new Token(Kind.Pattern, text[(i + 1)..end], text[(end + 1)..flags]));
                i = flags;
                continue;
            }

            if (Operators.FirstOrDefault(o => string.CompareOrdinal(text, i, o, 0, o.Length) == 0) is { } op)
            {
                tokens.Add(new Token(Kind.Operator, op));
                i += op.Length;
                continue;
            }

            var start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('(' or ')' or '!' or '=' or '<' or '>' or '&' or '|' or '\'' or '"')) i++;
            if (i == start) throw new FormatException($"unexpected \"{c}\"");
            tokens.Add(new Token(Kind.Word, text[start..i]));
        }

        return tokens;
    }

    private sealed class Parser(List<Token> tokens)
    {
        private int _at;

        public bool AtEnd => _at >= tokens.Count;

        public string Peek => AtEnd ? "the end" : tokens[_at].Value;

        private bool Take(string op)
        {
            if (AtEnd || tokens[_at] is not { Kind: Kind.Operator } token || token.Value != op) return false;
            _at++;
            return true;
        }

        public Node Or()
        {
            var left = And();
            while (Take("||")) left = new Or(left, And());
            return left;
        }

        private Node And()
        {
            var left = Unary();
            while (Take("&&")) left = new And(left, Unary());
            return left;
        }

        private Node Unary()
        {
            if (Take("!")) return new Not(Unary());
            if (Take("("))
            {
                var inner = Or();
                if (!Take(")")) throw new FormatException("a parenthesis is not closed");
                return inner;
            }

            if (AtEnd || tokens[_at].Kind != Kind.Word) throw new FormatException($"a context key was expected, not \"{Peek}\"");
            var name = tokens[_at++].Value;
            if (Take("==") || Take("===")) return new Equal(name, Value(), Negated: false);
            if (Take("!=") || Take("!==")) return new Equal(name, Value(), Negated: true);
            if (Take("=~"))
            {
                if (AtEnd || tokens[_at].Kind != Kind.Pattern) throw new FormatException("a /pattern/ was expected after =~");
                var pattern = tokens[_at++];
                var options = RegexOptions.CultureInvariant | (pattern.Flags.Contains('i') ? RegexOptions.IgnoreCase : RegexOptions.None);
                return new Matches(name, new Regex(pattern.Value, options, TimeSpan.FromMilliseconds(50)));
            }

            foreach (var op in (string[])["<=", ">=", "<", ">"])
            {
                if (!Take(op)) continue;
                if (!double.TryParse(Value(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) throw new FormatException($"a number was expected after {op}");
                return new Compare(name, op, number);
            }

            return name switch
            {
                "true" => new Constant(true),
                "false" => new Constant(false),
                _ => new Key(name),
            };
        }

        private string Value()
        {
            if (AtEnd || tokens[_at].Kind is not (Kind.Word or Kind.Text)) throw new FormatException($"a value was expected, not \"{Peek}\"");
            return tokens[_at++].Value;
        }
    }
}

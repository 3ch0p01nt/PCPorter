using System.Text;

namespace PCPorter.Migration.Rules;

/// <summary>A node of <see cref="MiniYaml"/>: a mapping (keys in file order), a sequence, or a text scalar.</summary>
public abstract record YamlNode;
public sealed record YamlMap(IReadOnlyList<KeyValuePair<string, YamlNode>> Entries) : YamlNode
{
    public YamlNode? this[string key] => Entries.FirstOrDefault(e => e.Key == key).Value;
}
public sealed record YamlSeq(IReadOnlyList<YamlNode> Items) : YamlNode;
public sealed record YamlScalar(string Value) : YamlNode;

/// <summary>
/// The block-style YAML subset the Ludusavi manifest uses: indented mappings and "- " sequences, plain, 'single' and
/// "double" quoted scalars, {} and [], # comments. Everything else (anchors and aliases, tags, block scalars, flow
/// collections with content, tabs, documents) is refused, so a hostile file cannot expand, recurse or hang: each line
/// is read once, nesting is capped at <see cref="MaxDepth"/> and the node count at <see cref="MaxNodes"/>.
/// </summary>
public static class MiniYaml
{
    public const int MaxDepth = 16;
    public const int MaxNodes = 5_000_000;

    readonly record struct Line(int Number, int Indent, string Text);

    /// <exception cref="InvalidDataException">Not in the supported subset.</exception>
    public static YamlNode Parse(string text)
    {
        var lines = new List<Line>();
        int number = 0;
        // Line by line without splitting the whole text first, and blank lines without a string each: a manifest of
        // short lines stops at the node cap (every kept line makes at least one node) after reading only that many.
        for (int start = 0; start <= text.Length; )
        {
            int end = text.IndexOf('\n', start);
            if (end < 0) end = text.Length;
            var raw = text.AsSpan(start, end - start).TrimEnd('\r');
            start = end + 1;
            number++;
            if (number == 1 && raw.Length > 0 && raw[0] == (char)0xFEFF) raw = raw[1..];
            if (raw.Contains('\t')) throw Bad(number, "tabs are not allowed");
            if (raw.IsWhiteSpace()) continue;
            var content = StripComment(raw.ToString(), number).TrimEnd();
            if (content.Length == 0) continue;
            if (content is "---" or "...") { if (lines.Count == 0) continue; throw Bad(number, "more than one document"); }
            if (lines.Count == MaxNodes) throw new InvalidDataException($"The file has more than {MaxNodes:N0} entries.");
            int indent = content.Length - content.TrimStart(' ').Length;
            lines.Add(new Line(number, indent, content.TrimStart(' ')));
        }
        if (lines.Count == 0) return new YamlMap([]);
        var parser = new Parser(lines);
        var node = parser.Block(lines[0].Indent, 0);
        if (parser.Position < lines.Count) throw Bad(lines[parser.Position].Number, "unexpected indentation");
        return node;
    }

    sealed class Parser(List<Line> lines)
    {
        public int Position;
        int _nodes;

        YamlNode Count(YamlNode n)
        {
            if (++_nodes > MaxNodes) throw new InvalidDataException($"The file has more than {MaxNodes:N0} entries.");
            return n;
        }

        public YamlNode Block(int indent, int depth)
        {
            if (depth > MaxDepth) throw Bad(lines[Position].Number, $"nested deeper than {MaxDepth} levels");
            return IsItem(lines[Position].Text) ? Sequence(indent, depth) : Map(indent, depth);
        }

        YamlNode Map(int indent, int depth)
        {
            var entries = new List<KeyValuePair<string, YamlNode>>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            while (Position < lines.Count && lines[Position].Indent == indent && !IsItem(lines[Position].Text))
            {
                var line = lines[Position];
                var (key, rest) = SplitKey(line);
                if (!keys.Add(key)) throw Bad(line.Number, $"the key \"{Short(key)}\" appears twice");
                Position++;
                entries.Add(new(key, Value(rest, indent, depth, line.Number)));
            }
            return Count(new YamlMap(entries));
        }

        YamlNode Sequence(int indent, int depth)
        {
            var items = new List<YamlNode>();
            while (Position < lines.Count && lines[Position].Indent == indent && IsItem(lines[Position].Text))
            {
                var line = lines[Position];
                var rest = line.Text.Length == 1 ? "" : line.Text[2..].TrimStart(' ');
                if (rest.Length == 0)
                {
                    Position++;
                    items.Add(Nested(indent, depth, line.Number, allowSameIndentSequence: false));
                }
                else if (LooksLikeKey(rest))
                {
                    // "- os: windows" starts a mapping whose keys sit where "os" sits.
                    int inner = indent + (line.Text.Length - rest.Length);
                    lines[Position] = line with { Indent = inner, Text = rest };
                    items.Add(Block(inner, depth + 1));
                }
                else
                {
                    Position++;
                    items.Add(Count(Scalar(rest, line.Number)));
                }
            }
            return Count(new YamlSeq(items));
        }

        YamlNode Value(string rest, int indent, int depth, int number) => rest switch
        {
            "" => Nested(indent, depth, number, allowSameIndentSequence: true),
            "{}" => Count(new YamlMap([])),
            "[]" => Count(new YamlSeq([])),
            _ => Count(Scalar(rest, number)),
        };

        /// <summary>The block under a key or a "-": deeper lines, or (YAML allows it) a sequence at the key's own indent.</summary>
        YamlNode Nested(int indent, int depth, int number, bool allowSameIndentSequence)
        {
            if (Position < lines.Count && (lines[Position].Indent > indent || (allowSameIndentSequence && lines[Position].Indent == indent && IsItem(lines[Position].Text))))
                return Block(lines[Position].Indent, depth + 1);
            return Count(new YamlScalar(""));         // an empty value (null in YAML)
        }
    }

    static bool IsItem(string text) => text == "-" || text.StartsWith("- ", StringComparison.Ordinal);

    static bool LooksLikeKey(string text)
    {
        if (text[0] is '"' or '\'') return QuotedEnd(text) is int end && end + 1 < text.Length && text[end + 1] == ':';
        int colon = text.IndexOf(": ", StringComparison.Ordinal);
        return colon > 0 || text.EndsWith(':');
    }

    static (string Key, string Value) SplitKey(Line line)
    {
        var t = line.Text;
        if (t[0] is '"' or '\'')
        {
            int end = QuotedEnd(t) ?? throw Bad(line.Number, "a quoted key is not closed");
            if (end + 1 >= t.Length || t[end + 1] != ':') throw Bad(line.Number, "a key must be followed by \":\"");
            return (Unquote(t[..(end + 1)], line.Number), t[(end + 2)..].Trim());
        }
        int colon = t.IndexOf(": ", StringComparison.Ordinal);
        if (colon < 0 && t.EndsWith(':')) colon = t.Length - 1;
        if (colon <= 0) throw Bad(line.Number, "expected \"key: value\"");
        var key = t[..colon];
        if (key[0] is '&' or '*' or '!' or '?' or '[' or '{' or '|' or '>' or '%' or '@' or '`') throw Bad(line.Number, $"\"{key[0]}\" is not supported here");
        return (key, t[(colon + 1)..].Trim());
    }

    static YamlScalar Scalar(string text, int number)
    {
        if (text[0] is '"' or '\'')
        {
            if (QuotedEnd(text) is not int end || end != text.Length - 1) throw Bad(number, "a quoted value is not closed, or has text after it");
            return new YamlScalar(Unquote(text, number));
        }
        if (text[0] is '&' or '*' or '!' or '|' or '>' or '[' or '{' or '%' or '@' or '`')
            throw Bad(number, $"\"{text[0]}\" (anchors, aliases, tags, block text, flow lists) is not supported");
        return new YamlScalar(text);
    }

    /// <summary>Where the quote that opens <paramref name="text"/> closes; '' and \" are escapes inside.</summary>
    static int? QuotedEnd(string text)
    {
        char q = text[0];
        for (int i = 1; i < text.Length; i++)
        {
            if (q == '"' && text[i] == '\\') { i++; continue; }
            if (text[i] != q) continue;
            if (q == '\'' && i + 1 < text.Length && text[i + 1] == '\'') { i++; continue; }
            return i;
        }
        return null;
    }

    static string Unquote(string text, int number)
    {
        var inner = text[1..^1];
        if (text[0] == '\'') return inner.Replace("''", "'");
        var sb = new StringBuilder(inner.Length);
        for (int i = 0; i < inner.Length; i++)
        {
            if (inner[i] != '\\') { sb.Append(inner[i]); continue; }
            if (++i >= inner.Length) throw Bad(number, "a \\ at the end of a quoted value");
            switch (inner[i])
            {
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'u' when i + 4 < inner.Length && ushort.TryParse(inner.AsSpan(i + 1, 4), System.Globalization.NumberStyles.HexNumber, null, out var u):
                    sb.Append((char)u); i += 4; break;
                default: throw Bad(number, $"the escape \\{inner[i]} is not supported");
            }
        }
        return sb.ToString();
    }

    /// <summary>Drops a # comment (at the start, or after a space, outside quotes).</summary>
    static string StripComment(string line, int number)
    {
        char quote = '\0';
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quote != '\0')
            {
                if (quote == '"' && c == '\\') { i++; continue; }
                if (c == quote) quote = '\0';
                continue;
            }
            if ((c is '"' or '\'') && (i == 0 || line[i - 1] is ' ' or ':' or '-')) { quote = c; continue; }
            if (c == '#' && (i == 0 || line[i - 1] == ' ')) return line[..i];
        }
        return line;
    }

    static string Short(string s) => s.Length > 60 ? s[..60] + "..." : s;

    static InvalidDataException Bad(int line, string why) => new($"Line {line}: {why}.");
}

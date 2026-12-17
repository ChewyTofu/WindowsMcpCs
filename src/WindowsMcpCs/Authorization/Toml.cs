using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace WindowsMcpCs.Authorization;

/// <summary>A TOML datetime value, kept as its source text.</summary>
public sealed record TomlDateTime(string Text);

/// <summary>
/// A real TOML parser (the subset the config file can contain, parsed
/// correctly rather than by line regex): basic/literal strings incl.
/// multiline and escapes, integers (dec/hex/oct/bin, underscores),
/// floats (exp/inf/nan), booleans, datetimes, arrays (multiline,
/// nested, trailing commas, comments), inline tables, dotted and
/// quoted keys, [table] and [[array-of-tables]] headers, and duplicate
/// definition detection. Invalid input throws FormatException with a
/// line number, like tomllib failing the whole load.
/// Values map to: Dictionary&lt;string, object?&gt; (table),
/// List&lt;object?&gt; (array), string, long, double, bool, TomlDateTime.
/// </summary>
public static partial class Toml
{
    public static Dictionary<string, object?> Parse(string text)
    {
        var parser = new Parser(text.TrimStart('\uFEFF'));
        return parser.ParseDocument();
    }

    private sealed class Table : Dictionary<string, object?>
    {
        public bool Defined;      // [header] or inline/dotted assignment seen
        public bool Inline;       // created by inline table / dotted key value
        public Table() : base(StringComparer.Ordinal) { }
    }

    private sealed partial class Parser(string text)
    {
        private int _pos;
        private int _line = 1;

        private bool Eof => _pos >= text.Length;
        private char Peek => Eof ? '\0' : text[_pos];
        private char PeekAt(int offset) =>
            _pos + offset < text.Length ? text[_pos + offset] : '\0';

        private FormatException Error(string message) =>
            new($"TOML parse error at line {_line}: {message}");

        private char Take()
        {
            var c = text[_pos++];
            if (c == '\n') _line++;
            return c;
        }

        private bool Eat(char c)
        {
            if (Peek != c) return false;
            Take();
            return true;
        }

        private void Expect(char c, string what)
        {
            if (!Eat(c)) throw Error($"expected {what}");
        }

        private void SkipWhitespace()
        {
            while (Peek is ' ' or '\t') Take();
        }

        private void SkipWhitespaceAndCommentsAndNewlines()
        {
            while (true)
            {
                if (Peek is ' ' or '\t' or '\n' or '\r') { Take(); continue; }
                if (Peek == '#')
                {
                    while (!Eof && Peek != '\n') Take();
                    continue;
                }
                return;
            }
        }

        public Dictionary<string, object?> ParseDocument()
        {
            var root = new Table { Defined = true };
            var current = root;
            while (true)
            {
                SkipWhitespace();
                if (Eof) return root;
                if (Peek is '\n' or '\r') { Take(); continue; }
                if (Peek == '#')
                {
                    while (!Eof && Peek != '\n') Take();
                    continue;
                }
                if (Peek == '[')
                {
                    current = ParseHeader(root);
                }
                else
                {
                    ParseKeyValue(current);
                }
                // Rest of line: optional comment, then newline/EOF.
                SkipWhitespace();
                if (Peek == '#')
                    while (!Eof && Peek != '\n') Take();
                if (!Eof && Peek is not ('\n' or '\r'))
                    throw Error($"expected newline, found '{Peek}'");
            }
        }

        private Table ParseHeader(Table root)
        {
            Expect('[', "'['");
            var arrayOfTables = Eat('[');
            SkipWhitespace();
            var keys = ParseKey();
            SkipWhitespace();
            Expect(']', "']' closing table header");
            if (arrayOfTables) Expect(']', "']]' closing array-of-tables header");

            var table = root;
            for (var i = 0; i < keys.Count - 1; i++)
                table = Descend(table, keys[i]);
            var last = keys[^1];
            if (arrayOfTables)
            {
                if (!table.TryGetValue(last, out var existing))
                {
                    var list = new List<object?>();
                    table[last] = list;
                    var item = new Table { Defined = true };
                    list.Add(item);
                    return item;
                }
                if (existing is List<object?> items &&
                    items.All(x => x is Table))
                {
                    var item = new Table { Defined = true };
                    items.Add(item);
                    return item;
                }
                throw Error($"duplicate key '{last}'");
            }
            if (!table.TryGetValue(last, out var value))
            {
                var created = new Table { Defined = true };
                table[last] = created;
                return created;
            }
            if (value is Table existingTable)
            {
                if (existingTable.Defined || existingTable.Inline)
                    throw Error($"duplicate table '{string.Join(".", keys)}'");
                existingTable.Defined = true;
                return existingTable;
            }
            if (value is List<object?> { Count: > 0 } arr &&
                arr[^1] is Table lastItem)
                throw Error($"duplicate table '{string.Join(".", keys)}'");
            throw Error($"duplicate key '{last}'");
        }

        private Table Descend(Table table, string key)
        {
            if (!table.TryGetValue(key, out var value))
            {
                var created = new Table();
                table[key] = created;
                return created;
            }
            switch (value)
            {
                case Table t when !t.Inline:
                    return t;
                case List<object?> { Count: > 0 } arr
                    when arr[^1] is Table last:
                    return last;
                default:
                    throw Error($"duplicate key '{key}'");
            }
        }

        private List<string> ParseKey()
        {
            var keys = new List<string>();
            while (true)
            {
                SkipWhitespace();
                keys.Add(ParseKeyPart());
                SkipWhitespace();
                if (!Eat('.')) return keys;
            }
        }

        private string ParseKeyPart()
        {
            if (Peek == '"') return ParseBasicString();
            if (Peek == '\'') return ParseLiteralString();
            var start = _pos;
            while (Peek is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or
                   (>= '0' and <= '9') or '_' or '-')
                Take();
            if (_pos == start) throw Error("expected a key");
            return text[start.._pos];
        }

        private void ParseKeyValue(Table table)
        {
            var keys = ParseKey();
            SkipWhitespace();
            Expect('=', "'=' after key");
            SkipWhitespace();
            var value = ParseValue();
            var target = table;
            for (var i = 0; i < keys.Count - 1; i++)
            {
                // Dotted keys create intermediate tables that cannot be
                // redefined later by a [header] (tomllib semantics).
                if (!target.TryGetValue(keys[i], out var existing))
                {
                    var created = new Table { Defined = true, Inline = true };
                    target[keys[i]] = created;
                    target = created;
                }
                else if (existing is Table t && t.Inline)
                {
                    target = t;
                }
                else
                {
                    throw Error($"duplicate key '{keys[i]}'");
                }
            }
            if (target.ContainsKey(keys[^1]))
                throw Error($"duplicate key '{keys[^1]}'");
            target[keys[^1]] = value;
        }

        private object? ParseValue()
        {
            switch (Peek)
            {
                case '"':
                    return PeekAt(1) == '"' && PeekAt(2) == '"'
                        ? ParseMultilineBasicString()
                        : ParseBasicString();
                case '\'':
                    return PeekAt(1) == '\'' && PeekAt(2) == '\''
                        ? ParseMultilineLiteralString()
                        : ParseLiteralString();
                case '[':
                    return ParseArray();
                case '{':
                    return ParseInlineTable();
                default:
                    return ParseBareValue();
            }
        }

        private string ParseBasicString()
        {
            Expect('"', "opening quote");
            var sb = new StringBuilder();
            while (true)
            {
                if (Eof || Peek == '\n')
                    throw Error("unterminated string");
                var c = Take();
                if (c == '"') return sb.ToString();
                if (c == '\\') sb.Append(ParseEscape());
                else if (c < 0x20 && c != '\t')
                    throw Error("control character in string");
                else sb.Append(c);
            }
        }

        private string ParseEscape()
        {
            if (Eof) throw Error("unterminated escape");
            var c = Take();
            return c switch
            {
                'b' => "\b",
                't' => "\t",
                'n' => "\n",
                'f' => "\f",
                'r' => "\r",
                'e' => "\x1b",
                '"' => "\"",
                '\\' => "\\",
                'u' => ParseUnicodeEscape(4),
                'U' => ParseUnicodeEscape(8),
                _ => throw Error($"invalid escape '\\{c}'"),
            };
        }

        private string ParseUnicodeEscape(int digits)
        {
            var hex = "";
            for (var i = 0; i < digits; i++)
            {
                if (Eof || !Uri.IsHexDigit(Peek))
                    throw Error("invalid unicode escape");
                hex += Take();
            }
            var code = int.Parse(hex, NumberStyles.HexNumber,
                CultureInfo.InvariantCulture);
            if (code > 0x10FFFF || code is >= 0xD800 and <= 0xDFFF)
                throw Error("invalid unicode scalar value");
            return char.ConvertFromUtf32(code);
        }

        private string ParseLiteralString()
        {
            Expect('\'', "opening quote");
            var start = _pos;
            while (true)
            {
                if (Eof || Peek == '\n')
                    throw Error("unterminated literal string");
                if (Peek == '\'')
                {
                    var value = text[start.._pos];
                    Take();
                    return value;
                }
                Take();
            }
        }

        private string ParseMultilineBasicString()
        {
            Take(); Take(); Take(); // """
            if (Peek == '\r' && PeekAt(1) == '\n') { Take(); Take(); }
            else if (Peek == '\n') Take();
            var sb = new StringBuilder();
            while (true)
            {
                if (Eof) throw Error("unterminated multiline string");
                if (Peek == '"' && PeekAt(1) == '"' && PeekAt(2) == '"')
                {
                    Take(); Take(); Take();
                    // Up to two extra quotes belong to the value.
                    var extra = 0;
                    while (Peek == '"' && extra < 2) { sb.Append(Take()); extra++; }
                    return sb.ToString();
                }
                var c = Take();
                if (c == '\\')
                {
                    // Line-ending backslash trims following whitespace.
                    var savePos = _pos;
                    var saveLine = _line;
                    var probe = _pos;
                    while (probe < text.Length && text[probe] is ' ' or '\t')
                        probe++;
                    if (probe < text.Length && text[probe] is '\n' or '\r')
                    {
                        while (!Eof && Peek is ' ' or '\t' or '\n' or '\r')
                            Take();
                        continue;
                    }
                    _pos = savePos;
                    _line = saveLine;
                    sb.Append(ParseEscape());
                }
                else
                {
                    sb.Append(c);
                }
            }
        }

        private string ParseMultilineLiteralString()
        {
            Take(); Take(); Take(); // '''
            if (Peek == '\r' && PeekAt(1) == '\n') { Take(); Take(); }
            else if (Peek == '\n') Take();
            var sb = new StringBuilder();
            while (true)
            {
                if (Eof) throw Error("unterminated multiline literal string");
                if (Peek == '\'' && PeekAt(1) == '\'' && PeekAt(2) == '\'')
                {
                    Take(); Take(); Take();
                    var extra = 0;
                    while (Peek == '\'' && extra < 2) { sb.Append(Take()); extra++; }
                    return sb.ToString();
                }
                sb.Append(Take());
            }
        }

        private List<object?> ParseArray()
        {
            Expect('[', "'['");
            var list = new List<object?>();
            while (true)
            {
                SkipWhitespaceAndCommentsAndNewlines();
                if (Eat(']')) return list;
                list.Add(ParseValue());
                SkipWhitespaceAndCommentsAndNewlines();
                if (Eat(']')) return list;
                Expect(',', "',' or ']' in array");
            }
        }

        private Table ParseInlineTable()
        {
            Expect('{', "'{'");
            var table = new Table { Defined = true, Inline = true };
            SkipWhitespace();
            if (Eat('}')) return table;
            while (true)
            {
                SkipWhitespace();
                ParseKeyValue(table);
                SkipWhitespace();
                if (Eat('}')) return table;
                Expect(',', "',' or '}' in inline table");
            }
        }

        [GeneratedRegex(
            @"^(\d{4}-\d{2}-\d{2}([Tt ]\d{2}:\d{2}:\d{2}(\.\d+)?([Zz]|[+-]\d{2}:\d{2})?)?|\d{2}:\d{2}:\d{2}(\.\d+)?)$")]
        private static partial Regex DateTimeRe();

        private object ParseBareValue()
        {
            var start = _pos;
            while (!Eof && Peek is not ('\n' or '\r' or ',' or ']' or '}' or '#'))
                Take();
            var raw = text[start.._pos].Trim();
            // A datetime may contain a space: "1979-05-27 07:32:00".
            if (raw.Length == 0) throw Error("expected a value");
            if (raw == "true") return true;
            if (raw == "false") return false;
            if (DateTimeRe().IsMatch(raw)) return new TomlDateTime(raw);
            var cleaned = raw.Replace("_", "");
            if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                cleaned.StartsWith("0o", StringComparison.OrdinalIgnoreCase) ||
                cleaned.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
            {
                var radix = char.ToLowerInvariant(cleaned[1]) switch
                {
                    'x' => 16,
                    'o' => 8,
                    _ => 2,
                };
                try
                {
                    return Convert.ToInt64(cleaned[2..], radix);
                }
                catch (Exception)
                {
                    throw Error($"invalid integer '{raw}'");
                }
            }
            if (long.TryParse(cleaned, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var integer) &&
                IsValidDecimalInteger(raw))
                return integer;
            var floatText = cleaned.ToLowerInvariant() switch
            {
                "inf" or "+inf" => "Infinity",
                "-inf" => "-Infinity",
                "nan" or "+nan" or "-nan" => "NaN",
                _ => cleaned,
            };
            if (double.TryParse(floatText, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var number) &&
                IsValidFloat(raw))
                return number;
            throw Error($"invalid value '{raw}'");
        }

        private static bool IsValidDecimalInteger(string raw)
        {
            var s = raw.TrimStart('+', '-');
            if (s.Length == 0) return false;
            if (s.Length > 1 && s[0] == '0' && char.IsDigit(s[1]))
                return false; // leading zeros not allowed
            return s.All(c => char.IsDigit(c) || c == '_') &&
                   !s.StartsWith('_') && !s.EndsWith('_') &&
                   !s.Contains("__");
        }

        private static bool IsValidFloat(string raw)
        {
            var s = raw.TrimStart('+', '-').ToLowerInvariant();
            if (s is "inf" or "nan") return true;
            // Must contain '.' or exponent, digits around them.
            if (!s.Contains('.') && !s.Contains('e')) return false;
            return Regex.IsMatch(s,
                @"^\d(_?\d)*(\.\d(_?\d)*)?([eE][+-]?\d(_?\d)*)?$");
        }
    }
}

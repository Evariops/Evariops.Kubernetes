using System.Globalization;
using System.Text;

namespace Evariops.Kubernetes.Yaml;

/// <summary>A node of a YAML document: a mapping, a sequence or a scalar.</summary>
internal abstract class YamlNode
{
    public int Line { get; init; }
}

internal sealed class YamlMapping : YamlNode
{
    public List<KeyValuePair<string, YamlNode>> Entries { get; } = [];

    public YamlNode? this[string key]
    {
        get
        {
            foreach (KeyValuePair<string, YamlNode> entry in Entries)
            {
                if (entry.Key == key)
                {
                    return entry.Value;
                }
            }
            return null;
        }
    }

    public string? Scalar(string key) => this[key] is YamlScalar { IsNull: false } scalar ? scalar.Value : null;
}

internal sealed class YamlSequence : YamlNode
{
    public List<YamlNode> Items { get; } = [];
}

internal sealed class YamlScalar : YamlNode
{
    public required string Value { get; init; }

    public bool Quoted { get; init; }

    public bool IsNull => !Quoted && Value is "" or "~" or "null" or "Null" or "NULL";

    /// <summary>A boolean, YAML 1.1's words included: kubectl reads <c>yes</c> and <c>on</c> as such.</summary>
    public bool? AsBoolean() => Quoted ? null : Value switch
    {
        "true" or "True" or "TRUE" or "yes" or "Yes" or "YES" or "on" or "On" or "ON" or "y" or "Y" => true,
        "false" or "False" or "FALSE" or "no" or "No" or "NO" or "off" or "Off" or "OFF" or "n" or "N" => false,
        _ => null,
    };

    /// <summary>
    /// A number, as kubectl reads it: an integer of 64 bits, decimal, hexadecimal (<c>0x</c>), binary (<c>0b</c>) or
    /// octal (<c>0o</c>, or a zero alone in front: <c>0644</c>), or a finite float. Underscores separate the digits.
    /// </summary>
    /// <param name="negative">Whether the integer is negative.</param>
    /// <param name="integer">The integer's magnitude.</param>
    /// <param name="real">The float; not a number for an integer.</param>
    public bool TryNumber(out bool negative, out ulong integer, out double real)
    {
        negative = false;
        integer = 0;
        real = double.NaN;
        if (Quoted || Value.Length == 0 || !(char.IsAsciiDigit(Value[0]) || Value[0] is '+' or '-' or '.'))
        {
            return false;
        }
        string digits = Value.Replace("_", "", StringComparison.Ordinal);
        if (Integer(digits, out negative, out integer))
        {
            return true;
        }
        if (IsFloat(digits) && double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number))
        {
            real = number;
            return true;
        }
        return false;
    }

    private static bool Integer(string value, out bool negative, out ulong integer)
    {
        integer = 0;
        negative = value[0] == '-';
        ReadOnlySpan<char> digits = value.AsSpan(value[0] is '+' or '-' ? 1 : 0);
        uint radix = 10;
        if (digits.Length > 1 && digits[0] == '0')
        {
            (radix, int prefix) = digits[1] switch
            {
                'x' or 'X' => (16u, 2),
                'b' or 'B' => (2u, 2),
                'o' or 'O' => (8u, 2),
                _ => (8u, 1),
            };
            digits = digits[prefix..];
        }
        if (digits.IsEmpty)
        {
            return false;
        }
        foreach (char c in digits)
        {
            uint digit = char.IsAsciiDigit(c) ? (uint)(c - '0') : char.IsAsciiHexDigit(c) ? (uint)((c | 0x20) - 'a' + 10) : uint.MaxValue;
            if (digit >= radix || integer > (ulong.MaxValue - digit) / radix)
            {
                return false;
            }
            integer = (integer * radix) + digit;
        }
        return !negative || integer <= (ulong)long.MaxValue + 1;
    }

    private static bool IsFloat(string value)
    {
        int i = value.Length > 0 && value[0] is '+' or '-' ? 1 : 0;
        bool digits = false;
        for (; i < value.Length && char.IsAsciiDigit(value[i]); i++)
        {
            digits = true;
        }
        if (i < value.Length && value[i] == '.')
        {
            for (i++; i < value.Length && char.IsAsciiDigit(value[i]); i++)
            {
                digits = true;
            }
        }
        if (!digits)
        {
            return false;
        }
        if (i < value.Length && value[i] is 'e' or 'E')
        {
            i++;
            if (i < value.Length && value[i] is '+' or '-')
            {
                i++;
            }
            int start = i;
            for (; i < value.Length && char.IsAsciiDigit(value[i]); i++)
            {
            }
            if (i == start)
            {
                return false;
            }
        }
        return i == value.Length;
    }
}

/// <summary>A YAML document the reader does not read, with the line at fault.</summary>
public sealed class YamlException : FormatException
{
    /// <summary>Creates the exception.</summary>
    public YamlException()
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">What is wrong.</param>
    public YamlException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">What is wrong.</param>
    /// <param name="innerException">The cause.</param>
    public YamlException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    internal YamlException(int line, string message)
        : base($"Line {line}: {message}")
    {
    }
}

/// <summary>
/// Reads the YAML of kubeconfig files and of the API's manifests, as kubectl does: block mappings and sequences, flow
/// collections (hence JSON), plain and quoted scalars, on several lines too, literal and folded blocks, comments, a
/// stream of documents. Anchors, aliases, tags and directives are refused with the line at fault, never misread.
/// </summary>
internal sealed class YamlReader
{
    // Deeper, a document is a mistake or an attack: the reader is recursive, and a full stack kills the process.
    private const int MaxDepth = 128;

    // YAML's white space. A non-breaking space is text.
    private static readonly char[] White = [' ', '\t'];

    private readonly List<(int Number, int Indent, string Text)> _lines = [];
    private int _index;
    private int _depth;

    private YamlReader()
    {
    }

    /// <summary>The one document of a text; an empty mapping when it has none.</summary>
    public static YamlNode Read(string text)
    {
        List<YamlNode> documents = ReadStream(text);
        return documents.Count switch
        {
            0 => new YamlMapping { Line = 1 },
            1 => documents[0],
            _ => throw new YamlException(documents[1].Line, "several documents are not supported here"),
        };
    }

    /// <summary>The documents of a stream, those that hold nothing left out.</summary>
    public static List<YamlNode> ReadStream(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var documents = new List<YamlNode>();
        var reader = new YamlReader();
        string[] raw = (text.StartsWith('\uFEFF') ? text[1..] : text).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        // What follows the last line break is not a line.
        int count = raw[^1].Length == 0 ? raw.Length - 1 : raw.Length;
        for (int i = 0; i < count; i++)
        {
            string line = raw[i];
            // A marker is one at the first column alone: further, in a block of text, it is text.
            if (IsMarker(line, "---") || IsMarker(line, "..."))
            {
                reader.End(documents);
                if (!IsBlank(line[3..]))
                {
                    throw new YamlException(i + 1, "content on the line of a document marker is not supported");
                }
                continue;
            }
            if (line.AsSpan().ContainsAny('\u0085', '\u2028', '\u2029'))
            {
                throw new YamlException(i + 1, "a Unicode line separator is a line break for some readers, kubectl's included: escape it in a quoted scalar");
            }
            if (line.StartsWith('%'))
            {
                throw new YamlException(i + 1, "directives are not supported");
            }
            reader._lines.Add((i + 1, line.Length - line.TrimStart(' ').Length, line));
        }
        reader.End(documents);
        return documents;
    }

    private static bool IsMarker(string line, string marker)
        => line.StartsWith(marker, StringComparison.Ordinal) && (line.Length == 3 || line[3] is ' ' or '\t');

    private void End(List<YamlNode> documents)
    {
        _index = 0;
        SkipBlank();
        if (_index < _lines.Count)
        {
            documents.Add(ReadBlock(-1));
            SkipBlank();
            if (_index < _lines.Count)
            {
                throw new YamlException(_lines[_index].Number, "unexpected indentation");
            }
        }
        _lines.Clear();
    }

    private static bool IsBlank(string line)
    {
        string content = line.Trim(White);
        return content.Length == 0 || content[0] == '#';
    }

    // To the next line that says something.
    private void SkipBlank()
    {
        while (_index < _lines.Count && IsBlank(_lines[_index].Text))
        {
            _index++;
        }
        if (_index < _lines.Count && _lines[_index].Text[_lines[_index].Indent] == '\t')
        {
            throw new YamlException(_lines[_index].Number, "tabs are not allowed for indentation");
        }
    }

    // What a line says, its comment and its trailing spaces off. Those of a quoted scalar the line leaves open stay.
    private string Content()
    {
        (_, int indent, string text) = _lines[_index];
        Scanned scanned = Scan(text, indent, 0);
        return scanned.Open ? text[indent..] : text[indent..scanned.End].TrimEnd(White);
    }

    private static bool IsDash(string content) => content[0] == '-' && (content.Length == 1 || content[1] is ' ' or '\t');

    private YamlNode ReadBlock(int parentIndent)
    {
        SkipBlank();
        (int number, int indent, _) = _lines[_index];
        if (++_depth > MaxDepth)
        {
            throw new YamlException(number, "nested too deep");
        }
        string content = Content();
        YamlNode node;
        if (IsDash(content))
        {
            node = ReadSequence(indent);
        }
        else if (Scan(content, 0, 0).Colon >= 0)
        {
            node = ReadMapping(indent);
        }
        else
        {
            _index++;
            node = ReadValue(content, parentIndent, number);
        }
        _depth--;
        return node;
    }

    private YamlMapping ReadMapping(int indent)
    {
        var mapping = new YamlMapping { Line = _lines[_index].Number };
        var keys = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            SkipBlank();
            if (_index >= _lines.Count || _lines[_index].Indent < indent)
            {
                return mapping;
            }
            (int number, int lineIndent, _) = _lines[_index];
            if (lineIndent > indent)
            {
                throw new YamlException(number, "unexpected indentation");
            }
            string content = Content();
            if (IsDash(content))
            {
                return mapping; // a sequence at the mapping's indentation belongs to the key above
            }
            int colon = Scan(content, 0, 0).Colon;
            if (colon < 0)
            {
                throw new YamlException(number, $"expected 'key: value', got '{content}'");
            }
            string key = ReadKey(content[..colon].Trim(White), number);
            string rest = content[(colon + 1)..].TrimStart(White);
            _index++;
            YamlNode value = ReadValue(rest, indent, number);
            if (!keys.Add(key))
            {
                throw new YamlException(number, $"the key '{key}' appears twice");
            }
            mapping.Entries.Add(new KeyValuePair<string, YamlNode>(key, value));
        }
    }

    private YamlSequence ReadSequence(int indent)
    {
        var sequence = new YamlSequence { Line = _lines[_index].Number };
        while (true)
        {
            SkipBlank();
            if (_index >= _lines.Count || _lines[_index].Indent != indent)
            {
                return sequence;
            }
            (int number, _, string text) = _lines[_index];
            string content = Content();
            if (!IsDash(content))
            {
                return sequence;
            }
            string rest = content[1..].TrimStart(White);
            if (rest.Length > 0 && (IsDash(rest) || Scan(rest, 0, 0).Colon >= 0))
            {
                // "- key: value" and "- - item": a collection that starts on the dash's line, the rest of it below, aligned.
                int offset = content.Length - rest.Length;
                if (content.AsSpan(0, offset).Contains('\t'))
                {
                    throw new YamlException(number, "tabs are not allowed for indentation");
                }
                _lines[_index] = (number, indent + offset, new string(' ', indent + offset) + text[(indent + offset)..]);
                sequence.Items.Add(ReadBlock(indent));
                continue;
            }
            _index++;
            sequence.Items.Add(ReadValue(rest, indent, number, item: true));
        }
    }

    // The value after "key:" or, for an item, "- ": inline, a block of text, or a nested block below. A sequence may
    // start at its key's own indentation; after a dash, it is the next item.
    private YamlNode ReadValue(string rest, int parentIndent, int number, bool item = false)
    {
        if (rest.Length == 0)
        {
            SkipBlank();
            if (_index < _lines.Count
                && (_lines[_index].Indent > parentIndent || (!item && _lines[_index].Indent == parentIndent && IsDash(Content()))))
            {
                return ReadBlock(parentIndent);
            }
            return new YamlScalar { Value = "", Line = number };
        }
        return rest[0] switch
        {
            '|' or '>' => ReadBlockScalar(rest, parentIndent, number),
            '{' or '[' => ReadFlowLines(rest, number),
            '"' or '\'' => ReadQuotedLines(rest, number),
            _ => ReadPlainLines(rest, parentIndent, number),
        };
    }

    // A plain scalar, and the lines it goes on over: those further to the right than its parent.
    private YamlScalar ReadPlainLines(string rest, int parentIndent, int number)
    {
        CheckPlain(rest, number);
        if (Scan(rest, 0, 0, plain: true).Colon >= 0)
        {
            throw new YamlException(number, $"a second ': ' on the line: quote '{rest}' if it is a text");
        }
        if (_lines[_index - 1].Text.TrimEnd(White).Length > Scan(_lines[_index - 1].Text, _lines[_index - 1].Indent, 0).End)
        {
            return new YamlScalar { Value = rest, Line = number }; // a comment ends it
        }
        StringBuilder? value = null;
        int blank = 0;
        for (int i = _index; i < _lines.Count; i++)
        {
            (int next, int indent, string text) = _lines[i];
            string trimmed = text.Trim(White);
            if (trimmed.Length == 0)
            {
                blank++;
                continue;
            }
            if (indent <= parentIndent || trimmed[0] == '#')
            {
                break;
            }
            Scanned scanned = Scan(text, indent, 0, plain: true);
            if (scanned.Colon >= 0)
            {
                throw new YamlException(next, "unexpected indentation");
            }
            value ??= new StringBuilder(rest);
            Fold(value, blank).Append(text[indent..scanned.End].Trim(White));
            blank = 0;
            _index = i + 1;
            if (scanned.End < text.Length)
            {
                break;
            }
        }
        return new YamlScalar { Value = value?.ToString() ?? rest, Line = number };
    }

    // A line break is a space; a break and empty lines, as many newlines as empty lines.
    private static StringBuilder Fold(StringBuilder value, int blank) => blank == 0 ? value.Append(' ') : value.Append('\n', blank);

    private YamlScalar ReadQuotedLines(string rest, int number)
    {
        char quote = rest[0];
        int end = QuoteEnd(rest, 1, quote);
        if (end < 0)
        {
            var lines = new StringBuilder(rest);
            while (end < 0)
            {
                if (_index >= _lines.Count)
                {
                    throw new YamlException(number, "unclosed quoted scalar");
                }
                string line = _lines[_index].Text;
                int close = QuoteEnd(line, 0, quote);
                end = close < 0 ? -1 : lines.Length + 1 + close;
                lines.Append('\n').Append(line);
                _index++;
            }
            rest = lines.ToString();
        }
        int position = 0;
        string value = ReadQuoted(rest, ref position, number);
        if (position < rest.Length && !(rest[position] is ' ' or '\t' && IsBlank(rest[position..])))
        {
            throw new YamlException(number, "content after a quoted scalar");
        }
        return new YamlScalar { Value = value, Quoted = true, Line = number };
    }

    // The quote that closes a scalar opened before this position; -1 when it is on another line.
    private static int QuoteEnd(string line, int from, char quote)
    {
        for (int i = from; i < line.Length; i++)
        {
            if (line[i] == '\\' && quote == '"')
            {
                i++;
            }
            else if (line[i] == quote)
            {
                if (quote != '\'' || i + 1 >= line.Length || line[i + 1] != '\'')
                {
                    return i;
                }
                i++;
            }
        }
        return -1;
    }

    private YamlNode ReadFlowLines(string rest, int number)
    {
        // A flow collection may span lines: gathered until its brackets close.
        Scanned scanned = Scan(rest, 0, 0);
        var flow = new StringBuilder(rest);
        int last = number;
        while (scanned.Depth > 0)
        {
            if (scanned.Open)
            {
                throw new YamlException(last, "a quoted scalar on several lines is not supported in a flow collection");
            }
            if (_index >= _lines.Count)
            {
                throw new YamlException(number, "unclosed flow collection");
            }
            (last, _, string text) = _lines[_index];
            scanned = Scan(text, 0, scanned.Depth);
            flow.Append('\n').Append(text, 0, scanned.Open ? text.Length : scanned.End);
            _index++;
        }
        string all = flow.ToString();
        int position = 0;
        var lines = new Lines(number);
        YamlNode node = ReadFlow(all, ref position, ref lines, 0);
        SkipSpaces(all, ref position);
        if (position < all.Length)
        {
            throw new YamlException(lines.At(all, position), "content after a flow collection");
        }
        return node;
    }

    private YamlScalar ReadBlockScalar(string header, int parentIndent, int number)
    {
        bool literal = header[0] == '|';
        char chomping = '\0';
        int blockIndent = -1;
        foreach (char indicator in header.AsSpan(1))
        {
            if (indicator is '-' or '+' && chomping == '\0')
            {
                chomping = indicator;
            }
            else if (indicator is >= '1' and <= '9' && blockIndent < 0)
            {
                blockIndent = Math.Max(parentIndent, 0) + indicator - '0';
            }
            else
            {
                throw new YamlException(number, $"block scalar indicator '{header}' is not supported");
            }
        }
        var lines = new List<string>();
        for (; _index < _lines.Count; _index++)
        {
            (int next, int indent, string text) = _lines[_index];
            if (indent == text.Length)
            {
                // Spaces alone: those past the block's indentation are text.
                lines.Add(blockIndent >= 0 && indent > blockIndent ? text[blockIndent..] : "");
                continue;
            }
            if (indent <= parentIndent)
            {
                break;
            }
            if (blockIndent < 0)
            {
                blockIndent = indent;
            }
            if (indent < blockIndent)
            {
                if (text[indent] == '#')
                {
                    break;
                }
                throw new YamlException(next, "a line of a block of text is indented less than its first");
            }
            lines.Add(text[blockIndent..]);
        }
        int count = lines.Count;
        while (count > 0 && lines[count - 1].Length == 0)
        {
            count--;
        }
        var value = new StringBuilder();
        int blank = 0;
        for (int i = 0; i < count; i++)
        {
            string line = lines[i];
            if (literal)
            {
                value.Append(i > 0 ? "\n" : "").Append(line);
            }
            else if (line.Length == 0)
            {
                blank++;
            }
            else
            {
                // Folded: a break between two lines of text is a space; around a line indented further, it stays.
                bool first = i == blank;
                if (first || line[0] is ' ' or '\t' || lines[i - blank - 1][0] is ' ' or '\t')
                {
                    value.Append('\n', first ? blank : blank + 1);
                }
                else
                {
                    Fold(value, blank);
                }
                value.Append(line);
                blank = 0;
            }
        }
        // The last break, unless stripped; the empty lines after it, when kept.
        if (chomping == '+')
        {
            value.Append('\n', lines.Count - count + (count > 0 ? 1 : 0));
        }
        else if (chomping != '-' && count > 0)
        {
            value.Append('\n');
        }
        return new YamlScalar { Value = value.ToString(), Quoted = true, Line = number };
    }

    private static void CheckPlain(string text, int number)
    {
        switch (text[0])
        {
            case '&':
                throw new YamlException(number, "anchors are not supported");
            case '*':
                throw new YamlException(number, "aliases are not supported");
            case '!':
                throw new YamlException(number, "tags are not supported");
            case '@' or '`' or '%' or ',' or ']' or '}' or '[' or '{' or '|' or '>' or '#':
            case '-' or '?' or ':' when text.Length == 1 || text[1] is ' ' or '\t':
                throw new YamlException(number, $"a plain scalar cannot start with '{text[0]}'");
        }
    }

    private static string ReadKey(string key, int number)
    {
        if (key.Length == 0)
        {
            throw new YamlException(number, "empty key");
        }
        if (key[0] is '"' or '\'')
        {
            int position = 0;
            string value = ReadQuoted(key, ref position, number);
            return position == key.Length ? value : throw new YamlException(number, "content after a quoted key");
        }
        if (key[0] == '?')
        {
            throw new YamlException(number, "complex keys are not supported");
        }
        CheckPlain(key, number);
        CheckKey(key, number);
        return key;
    }

    // A plain key is typed as a value is, then written back: kubectl makes "1.1" of 1.10, and "true" of yes. Said rather
    // than guessed.
    private static void CheckKey(string key, int number)
    {
        if (key == "<<")
        {
            throw new YamlException(number, "merge keys are not supported");
        }
        var scalar = new YamlScalar { Value = key };
        string? read = scalar.IsNull ? "null"
            : scalar.AsBoolean() is { } flag ? (flag ? "true" : "false")
            : !scalar.TryNumber(out bool negative, out ulong integer, out double real) ? key
            : !double.IsNaN(real) ? ((float)real).ToString("R", CultureInfo.InvariantCulture)
            : (negative ? "-" : "") + integer.ToString(CultureInfo.InvariantCulture);
        if (read != key)
        {
            throw new YamlException(number, $"the key {key} is not a text, and would read '{read}': quote it");
        }
    }

    /// <summary>What a line holds: where its content ends and its comment starts, the colon that ends its first key, how
    /// many flow collections it leaves open, and whether it leaves a quoted scalar open.</summary>
    private readonly record struct Scanned(int End, int Colon, int Depth, bool Open);

    // A quote opens a scalar, and a bracket a collection, only where a value starts: within a plain scalar they are
    // characters like others.
    private static Scanned Scan(string line, int from, int depth, bool plain = false)
    {
        bool start = !plain;
        int colon = -1;
        for (int i = from; i < line.Length; i++)
        {
            char c = line[i];
            if (c is ' ' or '\t')
            {
                continue;
            }
            bool spaced = i + 1 == line.Length || line[i + 1] is ' ' or '\t';
            if (c == '#' && (i == from || line[i - 1] is ' ' or '\t'))
            {
                return new Scanned(i, colon, depth, false);
            }
            if (start && c is '"' or '\'')
            {
                i = QuoteEnd(line, i + 1, c);
                if (i < 0)
                {
                    return new Scanned(line.Length, colon, depth, true);
                }
                start = false;
            }
            else if (c is '[' or '{' && (start || depth > 0))
            {
                depth++;
                start = true;
            }
            else if (depth > 0 && c is ']' or '}')
            {
                depth--;
                start = false;
            }
            else if (depth > 0 && c is ',' or ':')
            {
                start = true;
            }
            else if (c == ':' && spaced && colon < 0)
            {
                colon = i;
                start = true;
            }
            else if (!(start && c == '-' && spaced))
            {
                start = false;
            }
        }
        return new Scanned(line.Length, colon, depth, false);
    }

    /// <summary>
    /// The line of a position in a flow collection, counted from the last one asked: each node has its line, and counted
    /// from the first, those of a list of 800 KB took 5 s.
    /// </summary>
    private struct Lines(int first)
    {
        private int _position;
        private int _line = first;

        public int At(string text, int position)
        {
            position = Math.Min(position, text.Length);
            _line += position >= _position
                ? text.AsSpan(_position, position - _position).Count('\n')
                : -text.AsSpan(position, _position - position).Count('\n');
            _position = position;
            return _line;
        }
    }

    private static YamlNode ReadFlow(string text, ref int position, ref Lines lines, int depth)
    {
        SkipSpaces(text, ref position);
        int line = lines.At(text, position);
        if (position >= text.Length)
        {
            throw new YamlException(line, "unexpected end of a flow collection");
        }
        if (depth > MaxDepth)
        {
            throw new YamlException(line, "nested too deep");
        }
        char c = text[position];
        if (c == '{')
        {
            position++;
            var mapping = new YamlMapping { Line = line };
            var keys = new HashSet<string>(StringComparer.Ordinal);
            while (!Closes(text, ref position, '}', ref lines))
            {
                bool quoted = text[position] is '"' or '\'';
                string key = quoted ? ReadQuoted(text, ref position, lines.At(text, position)) : ReadPlainFlow(text, ref position, ref lines);
                SkipSpaces(text, ref position);
                YamlNode value = new YamlScalar { Value = "", Line = line };
                if (position < text.Length && text[position] == ':')
                {
                    position++;
                    SkipSpaces(text, ref position);
                    if (position < text.Length && text[position] is not (',' or '}'))
                    {
                        value = ReadFlow(text, ref position, ref lines, depth + 1);
                    }
                }
                else if (!quoted && key.Contains(':', StringComparison.Ordinal))
                {
                    throw new YamlException(lines.At(text, position), $"expected ': ' after a key, got '{key}'");
                }
                if (!quoted)
                {
                    CheckKey(key, lines.At(text, position));
                }
                if (!keys.Add(key))
                {
                    throw new YamlException(lines.At(text, position), $"the key '{key}' appears twice");
                }
                mapping.Entries.Add(new KeyValuePair<string, YamlNode>(key, value));
                Separator(text, ref position, '}', ref lines);
            }
            return mapping;
        }
        if (c == '[')
        {
            position++;
            var sequence = new YamlSequence { Line = line };
            while (!Closes(text, ref position, ']', ref lines))
            {
                sequence.Items.Add(ReadFlow(text, ref position, ref lines, depth + 1));
                Separator(text, ref position, ']', ref lines);
            }
            return sequence;
        }
        return c is '"' or '\''
            ? new YamlScalar { Value = ReadQuoted(text, ref position, line), Quoted = true, Line = line }
            : new YamlScalar { Value = ReadPlainFlow(text, ref position, ref lines), Line = line };
    }

    private static bool Closes(string text, ref int position, char bracket, ref Lines lines)
    {
        SkipSpaces(text, ref position);
        if (position >= text.Length)
        {
            throw new YamlException(lines.At(text, position), "unexpected end of a flow collection");
        }
        if (text[position] != bracket)
        {
            return false;
        }
        position++;
        return true;
    }

    private static void Separator(string text, ref int position, char bracket, ref Lines lines)
    {
        SkipSpaces(text, ref position);
        if (position < text.Length && text[position] == ',')
        {
            position++;
        }
        else if (position >= text.Length || text[position] != bracket)
        {
            throw new YamlException(lines.At(text, position), $"expected ',' or '{bracket}' in a flow collection");
        }
    }

    // A plain scalar in a flow collection: to a separator, a bracket, or a colon followed by a space.
    private static string ReadPlainFlow(string text, ref int position, ref Lines lines)
    {
        int start = position;
        while (position < text.Length && text[position] is not (',' or '[' or ']' or '{' or '}' or '\n')
            && !(text[position] == ':' && (position + 1 == text.Length || text[position + 1] is ' ' or '\t' or '\n')))
        {
            position++;
        }
        string value = text[start..position].Trim(White);
        int line = lines.At(text, start);
        if (value.Length == 0)
        {
            throw new YamlException(line, "expected a value in a flow collection");
        }
        CheckPlain(value, line);
        return value;
    }

    private static string ReadQuoted(string text, ref int position, int line)
    {
        char quote = text[position++];
        var value = new StringBuilder();
        while (position < text.Length)
        {
            char c = text[position++];
            if (c == quote)
            {
                if (quote == '"' || position >= text.Length || text[position] != '\'')
                {
                    return value.ToString();
                }
                value.Append('\'');
                position++;
            }
            else if (c == '\\' && quote == '"')
            {
                Escape(text, ref position, value, line);
            }
            else if (c is ' ' or '\t' or '\n')
            {
                // Spaces around a break go with it.
                int blank = position - 1;
                int breaks = 0;
                for (position--; position < text.Length && text[position] is ' ' or '\t' or '\n'; position++)
                {
                    breaks += text[position] == '\n' ? 1 : 0;
                }
                _ = breaks == 0 ? value.Append(text, blank, position - blank) : Fold(value, breaks - 1);
            }
            else
            {
                value.Append(c);
            }
        }
        throw new YamlException(line, "unclosed quoted scalar");
    }

    private static void Escape(string text, ref int position, StringBuilder value, int line)
    {
        if (position >= text.Length)
        {
            throw new YamlException(line, "unclosed quoted scalar");
        }
        char escape = text[position++];
        switch (escape)
        {
            case '0': value.Append('\0'); break;
            case 'a': value.Append('\a'); break;
            case 'b': value.Append('\b'); break;
            case 't' or '\t': value.Append('\t'); break;
            case 'n': value.Append('\n'); break;
            case 'v': value.Append('\v'); break;
            case 'f': value.Append('\f'); break;
            case 'r': value.Append('\r'); break;
            case 'e': value.Append('\e'); break;
            case ' ' or '"' or '/' or '\\': value.Append(escape); break;
            case 'N': value.Append('\u0085'); break;
            case '_': value.Append('\u00a0'); break;
            case 'L': value.Append('\u2028'); break;
            case 'P': value.Append('\u2029'); break;
            case 'x': CodePoint(text, ref position, 2, value, line); break;
            case 'u': CodePoint(text, ref position, 4, value, line); break;
            case 'U': CodePoint(text, ref position, 8, value, line); break;
            case '\n':
                // The break is escaped: the text goes on with the next line's first character, empty lines kept.
                for (; position < text.Length && text[position] is ' ' or '\t' or '\n'; position++)
                {
                    if (text[position] == '\n')
                    {
                        value.Append('\n');
                    }
                }
                break;
            default:
                throw new YamlException(line, $"unknown escape '\\{escape}'");
        }
    }

    private static void CodePoint(string text, ref int position, int digits, StringBuilder value, int line)
    {
        if (position + digits > text.Length
            || !uint.TryParse(text.AsSpan(position, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint point) || point > 0x10FFFF)
        {
            throw new YamlException(line, "an escaped character does not read");
        }
        position += digits;
        if (point > 0xFFFF)
        {
            value.Append(char.ConvertFromUtf32((int)point));
        }
        else
        {
            value.Append((char)point); // half a surrogate pair included: JSON writes them so
        }
    }

    private static void SkipSpaces(string text, ref int position)
    {
        while (position < text.Length && text[position] is ' ' or '\t' or '\n')
        {
            position++;
        }
    }
}

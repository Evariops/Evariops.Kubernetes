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

    public bool? AsBoolean() => Quoted ? null : Value switch
    {
        "true" or "True" or "TRUE" => true,
        "false" or "False" or "FALSE" => false,
        _ => null,
    };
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
/// Reads the subset of YAML that kubeconfig files and the API's manifests use: block mappings and sequences, flow
/// collections (hence JSON), plain, single- and double-quoted scalars, literal and folded block scalars, comments, one
/// document. Anchors, aliases, tags and several documents are refused with the line at fault, never misread.
/// </summary>
internal sealed class YamlReader
{
    private readonly List<(int Number, int Indent, string Text)> _lines = [];
    private int _index;

    private YamlReader(string text)
    {
        string[] raw = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        bool documentStarted = false;
        for (int i = 0; i < raw.Length; i++)
        {
            string line = raw[i];
            if (line.Contains('\t') && line.TrimStart(' ').StartsWith('\t'))
            {
                throw new YamlException(i + 1, "tabs are not allowed for indentation");
            }
            string trimmed = line.Trim();
            if (trimmed == "---" || trimmed.StartsWith("--- ", StringComparison.Ordinal))
            {
                if (documentStarted || _lines.Count > 0)
                {
                    throw new YamlException(i + 1, "several documents are not supported");
                }
                documentStarted = true;
                continue;
            }
            if (trimmed == "...")
            {
                break;
            }
            if (trimmed.StartsWith("%", StringComparison.Ordinal))
            {
                throw new YamlException(i + 1, "directives are not supported");
            }
            _lines.Add((i + 1, line.Length - line.TrimStart(' ').Length, line));
        }
    }

    public static YamlNode Read(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var reader = new YamlReader(text);
        reader.SkipBlank();
        if (reader._index >= reader._lines.Count)
        {
            return new YamlMapping { Line = 1 };
        }
        (int number, int indent, string line) = reader._lines[reader._index];
        string content = StripComment(line[indent..]);
        if (content.StartsWith('{') || content.StartsWith('['))
        {
            // A flow document, JSON included: the rest of the text is one value.
            var flow = new StringBuilder();
            for (int i = reader._index; i < reader._lines.Count; i++)
            {
                flow.Append(StripComment(reader._lines[i].Text)).Append('\n');
            }
            int position = 0;
            string all = flow.ToString();
            YamlNode node = ReadFlow(all, ref position, number);
            SkipSpaces(all, ref position);
            if (position < all.Length)
            {
                throw new YamlException(number, "content after the end of the document");
            }
            return node;
        }
        YamlNode root = reader.ReadBlock(indent);
        reader.SkipBlank();
        if (reader._index < reader._lines.Count)
        {
            throw new YamlException(reader._lines[reader._index].Number, "unexpected indentation");
        }
        return root;
    }

    private void SkipBlank()
    {
        while (_index < _lines.Count && StripComment(_lines[_index].Text).Trim().Length == 0)
        {
            _index++;
        }
    }

    private YamlNode ReadBlock(int indent)
    {
        SkipBlank();
        (int number, int lineIndent, string text) = _lines[_index];
        string content = StripComment(text[lineIndent..]).TrimEnd();
        if (content == "-" || content.StartsWith("- ", StringComparison.Ordinal))
        {
            return ReadSequence(lineIndent);
        }
        if (FindMappingColon(content) >= 0)
        {
            return ReadMapping(lineIndent);
        }
        _index++;
        return ReadInlineScalar(content, number);
    }

    private YamlMapping ReadMapping(int indent)
    {
        var mapping = new YamlMapping { Line = _lines[_index].Number };
        while (true)
        {
            SkipBlank();
            if (_index >= _lines.Count || _lines[_index].Indent < indent)
            {
                return mapping;
            }
            (int number, int lineIndent, string text) = _lines[_index];
            if (lineIndent > indent)
            {
                throw new YamlException(number, "unexpected indentation");
            }
            string content = StripComment(text[lineIndent..]).TrimEnd();
            if (content.StartsWith("- ", StringComparison.Ordinal) || content == "-")
            {
                return mapping; // a sequence at the mapping's indentation belongs to the key above
            }
            int colon = FindMappingColon(content);
            if (colon < 0)
            {
                throw new YamlException(number, $"expected 'key: value', got '{content}'");
            }
            string key = ReadKey(content[..colon].Trim(), number);
            string rest = content[(colon + 1)..].Trim();
            _index++;
            YamlNode value = ReadValue(rest, indent, number);
            foreach (KeyValuePair<string, YamlNode> existing in mapping.Entries)
            {
                if (existing.Key == key)
                {
                    throw new YamlException(number, $"the key '{key}' appears twice");
                }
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
            (int number, int lineIndent, string text) = _lines[_index];
            string content = StripComment(text[lineIndent..]).TrimEnd();
            if (content != "-" && !content.StartsWith("- ", StringComparison.Ordinal))
            {
                return sequence;
            }
            string rest = content.Length == 1 ? "" : content[2..].TrimStart();
            if (rest.Length > 0 && !rest.StartsWith('{') && !rest.StartsWith('[') && !rest.StartsWith('"') && !rest.StartsWith('\'')
                && FindMappingColon(rest) >= 0)
            {
                // "- key: value": a mapping whose first key sits on the dash's line, the next ones below, aligned.
                int itemIndent = lineIndent + (content.Length - rest.Length);
                _lines[_index] = (number, itemIndent, new string(' ', itemIndent) + rest);
                sequence.Items.Add(ReadMapping(itemIndent));
                continue;
            }
            _index++;
            sequence.Items.Add(ReadValue(rest, indent, number));
        }
    }

    // The value after "key:" or "- ": inline, a block scalar, or a nested block below.
    private YamlNode ReadValue(string rest, int parentIndent, int number)
    {
        if (rest.Length == 0)
        {
            SkipBlank();
            if (_index < _lines.Count)
            {
                (_, int nextIndent, string nextText) = _lines[_index];
                string next = StripComment(nextText[nextIndent..]).TrimEnd();
                if (nextIndent > parentIndent || (nextIndent == parentIndent && (next == "-" || next.StartsWith("- ", StringComparison.Ordinal))))
                {
                    return ReadBlock(nextIndent);
                }
            }
            return new YamlScalar { Value = "", Line = number };
        }
        if (rest[0] is '|' or '>')
        {
            return ReadBlockScalar(rest, parentIndent, number);
        }
        if (rest[0] is '{' or '[')
        {
            // A flow collection may span lines: gather them until its brackets close.
            var flow = new StringBuilder(rest);
            while (!Balanced(flow.ToString()))
            {
                if (_index >= _lines.Count)
                {
                    throw new YamlException(number, "unclosed flow collection");
                }
                flow.Append('\n').Append(StripComment(_lines[_index].Text));
                _index++;
            }
            int position = 0;
            string text = flow.ToString();
            YamlNode node = ReadFlow(text, ref position, number);
            SkipSpaces(text, ref position);
            if (position < text.Length)
            {
                throw new YamlException(number, "content after a flow collection");
            }
            return node;
        }
        return ReadInlineScalar(rest, number);
    }

    private YamlScalar ReadBlockScalar(string header, int parentIndent, int number)
    {
        bool literal = header[0] == '|';
        string chomping = header.Length > 1 ? header[1..].Trim() : "";
        if (chomping.Length > 0 && chomping is not "-" and not "+")
        {
            throw new YamlException(number, $"block scalar indicator '{header}' is not supported");
        }
        var lines = new List<string>();
        int blockIndent = -1;
        while (_index < _lines.Count)
        {
            (_, int indent, string text) = _lines[_index];
            if (text.Trim().Length == 0)
            {
                lines.Add("");
                _index++;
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
                break;
            }
            lines.Add(text[blockIndent..]);
            _index++;
        }
        while (lines.Count > 0 && lines[^1].Length == 0 && chomping != "+")
        {
            lines.RemoveAt(lines.Count - 1);
        }
        var value = new StringBuilder();
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0)
            {
                value.Append(literal || lines[i].Length == 0 || lines[i - 1].Length == 0 ? '\n' : ' ');
            }
            value.Append(lines[i]);
        }
        if (chomping != "-" && lines.Count > 0)
        {
            value.Append('\n');
        }
        return new YamlScalar { Value = value.ToString(), Quoted = true, Line = number };
    }

    private static YamlScalar ReadInlineScalar(string text, int number)
    {
        if (text.Length == 0)
        {
            return new YamlScalar { Value = "", Line = number };
        }
        if (text[0] is '"' or '\'')
        {
            int position = 0;
            string value = ReadQuoted(text, ref position, number);
            if (text[position..].Trim().Length > 0)
            {
                throw new YamlException(number, "content after a quoted scalar");
            }
            return new YamlScalar { Value = value, Quoted = true, Line = number };
        }
        CheckPlain(text, number);
        return new YamlScalar { Value = text.Trim(), Line = number };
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
            case '@' or '`':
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
            return ReadQuoted(key, ref position, number);
        }
        if (key[0] == '?')
        {
            throw new YamlException(number, "complex keys are not supported");
        }
        CheckPlain(key, number);
        return key;
    }

    // The colon that ends a key: followed by a space or the end, outside quotes and flow brackets.
    private static int FindMappingColon(string content)
    {
        char quote = '\0';
        int depth = 0;
        for (int i = 0; i < content.Length; i++)
        {
            char c = content[i];
            if (quote != '\0')
            {
                if (c == quote && (quote == '\'' || content[i - 1] != '\\'))
                {
                    quote = '\0';
                }
                continue;
            }
            switch (c)
            {
                case '"' or '\'' when i == 0 || content[i - 1] is ' ' or ',' or '[' or '{':
                    quote = c;
                    break;
                case '[' or '{':
                    depth++;
                    break;
                case ']' or '}':
                    depth--;
                    break;
                case ':' when depth == 0 && (i + 1 == content.Length || content[i + 1] == ' '):
                    return i;
            }
        }
        return -1;
    }

    private static string StripComment(string line)
    {
        char quote = '\0';
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quote != '\0')
            {
                if (c == quote && (quote == '\'' || line[i - 1] != '\\'))
                {
                    quote = '\0';
                }
                continue;
            }
            if ((c == '"' || c == '\'') && (i == 0 || line[i - 1] is ' ' or ':' or ',' or '[' or '{' or '-'))
            {
                quote = c;
            }
            else if (c == '#' && (i == 0 || line[i - 1] == ' '))
            {
                return line[..i];
            }
        }
        return line;
    }

    private static bool Balanced(string text)
    {
        int depth = 0;
        char quote = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quote != '\0')
            {
                if (c == '\\' && quote == '"')
                {
                    i++;
                }
                else if (c == quote)
                {
                    quote = '\0';
                }
                continue;
            }
            switch (c)
            {
                case '"' or '\'':
                    quote = c;
                    break;
                case '[' or '{':
                    depth++;
                    break;
                case ']' or '}':
                    depth--;
                    break;
            }
        }
        return depth <= 0;
    }

    private static YamlNode ReadFlow(string text, ref int position, int line)
    {
        SkipSpaces(text, ref position);
        if (position >= text.Length)
        {
            throw new YamlException(line, "unexpected end of a flow collection");
        }
        char c = text[position];
        if (c == '{')
        {
            position++;
            var mapping = new YamlMapping { Line = line };
            while (true)
            {
                SkipSpaces(text, ref position);
                if (position < text.Length && text[position] == '}')
                {
                    position++;
                    return mapping;
                }
                string key = text[position] is '"' or '\'' ? ReadQuoted(text, ref position, line) : ReadPlainFlow(text, ref position, line, key: true);
                SkipSpaces(text, ref position);
                if (position >= text.Length || text[position] != ':')
                {
                    throw new YamlException(line, $"expected ':' after the key '{key}'");
                }
                position++;
                YamlNode value = ReadFlow(text, ref position, line);
                mapping.Entries.Add(new KeyValuePair<string, YamlNode>(key, value));
                SkipSpaces(text, ref position);
                if (position < text.Length && text[position] == ',')
                {
                    position++;
                    continue;
                }
                if (position < text.Length && text[position] == '}')
                {
                    position++;
                    return mapping;
                }
                throw new YamlException(line, "expected ',' or '}' in a flow mapping");
            }
        }
        if (c == '[')
        {
            position++;
            var sequence = new YamlSequence { Line = line };
            while (true)
            {
                SkipSpaces(text, ref position);
                if (position < text.Length && text[position] == ']')
                {
                    position++;
                    return sequence;
                }
                sequence.Items.Add(ReadFlow(text, ref position, line));
                SkipSpaces(text, ref position);
                if (position < text.Length && text[position] == ',')
                {
                    position++;
                    continue;
                }
                if (position < text.Length && text[position] == ']')
                {
                    position++;
                    return sequence;
                }
                throw new YamlException(line, "expected ',' or ']' in a flow sequence");
            }
        }
        if (c is '"' or '\'')
        {
            return new YamlScalar { Value = ReadQuoted(text, ref position, line), Quoted = true, Line = line };
        }
        return new YamlScalar { Value = ReadPlainFlow(text, ref position, line, key: false), Line = line };
    }

    private static string ReadPlainFlow(string text, ref int position, int line, bool key)
    {
        int start = position;
        while (position < text.Length && text[position] is not (',' or ']' or '}' or '\n') && !(key && text[position] == ':'))
        {
            if (!key && text[position] == ':' && position + 1 < text.Length && text[position + 1] == ' ')
            {
                break;
            }
            position++;
        }
        string value = text[start..position].Trim();
        if (value.Length > 0)
        {
            CheckPlain(value, line);
        }
        return value;
    }

    private static string ReadQuoted(string text, ref int position, int line)
    {
        char quote = text[position++];
        var value = new StringBuilder();
        while (position < text.Length)
        {
            char c = text[position++];
            if (quote == '\'' && c == '\'')
            {
                if (position < text.Length && text[position] == '\'')
                {
                    value.Append('\'');
                    position++;
                    continue;
                }
                return value.ToString();
            }
            if (quote == '"' && c == '"')
            {
                return value.ToString();
            }
            if (quote == '"' && c == '\\')
            {
                if (position >= text.Length)
                {
                    break;
                }
                char escape = text[position++];
                switch (escape)
                {
                    case 'n': value.Append('\n'); break;
                    case 't': value.Append('\t'); break;
                    case 'r': value.Append('\r'); break;
                    case '0': value.Append('\0'); break;
                    case '"': value.Append('"'); break;
                    case '\\': value.Append('\\'); break;
                    case '/': value.Append('/'); break;
                    case ' ': value.Append(' '); break;
                    case 'u' when position + 4 <= text.Length:
                        value.Append((char)int.Parse(text.AsSpan(position, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        position += 4;
                        break;
                    default:
                        throw new YamlException(line, $"unknown escape '\\{escape}'");
                }
                continue;
            }
            if (c == '\n')
            {
                throw new YamlException(line, "multi-line quoted scalars are not supported");
            }
            value.Append(c);
        }
        throw new YamlException(line, "unclosed quoted scalar");
    }

    private static void SkipSpaces(string text, ref int position)
    {
        while (position < text.Length && char.IsWhiteSpace(text[position]))
        {
            position++;
        }
    }
}

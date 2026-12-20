using System.Buffers;
using System.Globalization;
using System.Text;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Yaml;

namespace Evariops.Kubernetes.Manifests;

/// <summary>
/// Writes YAML from JSON (PLAN L6): block style, two-space indentation, members in the order of the document, so that
/// the same objects always give the same bytes. A string that a YAML reader could take for something else (<c>yes</c>,
/// <c>on</c>, <c>1.0</c>, <c>null</c>, a leading indicator, <c>: </c>, <c> #</c>) is quoted; text on several lines
/// is a literal block.
/// </summary>
public static class YamlWriter
{
    /// <summary>A resource as a YAML document.</summary>
    /// <typeparam name="T">The resource's type.</typeparam>
    /// <param name="value">The resource.</param>
    /// <returns>The YAML, ending with a newline.</returns>
    public static string Write<T>(T value) where T : ISimdJsonSerializable<T>
    {
        ArgumentNullException.ThrowIfNull(value);
        var json = new ArrayBufferWriter<byte>(4096);
        JsonCodec.Serialize(value, json);
        return FromJson(json.WrittenSpan);
    }

    /// <summary>A JSON document as a YAML document.</summary>
    /// <param name="json">The JSON, UTF-8.</param>
    /// <returns>The YAML, ending with a newline.</returns>
    public static string FromJson(ReadOnlySpan<byte> json)
    {
        var parser = new SimdJsonParser();
        SimdJsonElement root = parser.Parse(json);
        var text = new StringBuilder();
        switch (root.ValueKind)
        {
            case SimdJsonValueKind.Object when root.EnumerateObject().GetEnumerator().MoveNext():
                Mapping(root, 0, text);
                break;
            case SimdJsonValueKind.Array when root.EnumerateArray().GetEnumerator().MoveNext():
                Sequence(root, 0, text);
                break;
            default:
                text.Append(Inline(root)).Append('\n');
                break;
        }
        return text.ToString();
    }

    /// <summary>YAML documents in one stream, separated by <c>---</c>.</summary>
    /// <param name="documents">The documents, each from <see cref="Write{T}"/> or <see cref="FromJson"/>.</param>
    /// <returns>The stream.</returns>
    public static string Documents(IEnumerable<string> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        var text = new StringBuilder();
        foreach (string document in documents)
        {
            text.Append("---\n").Append(document);
            if (document.Length > 0 && document[^1] != '\n')
            {
                text.Append('\n');
            }
        }
        return text.ToString();
    }

    private static void Mapping(SimdJsonElement value, int indent, StringBuilder text, bool firstInline = false)
    {
        bool first = true;
        foreach (SimdJsonProperty property in value.EnumerateObject())
        {
            if (!(first && firstInline))
            {
                text.Append(' ', indent);
            }
            first = false;
            text.Append(Scalar(property.Name)).Append(':');
            Child(property.Value, indent, text);
        }
    }

    private static void Sequence(SimdJsonElement value, int indent, StringBuilder text)
    {
        foreach (SimdJsonElement item in value.EnumerateArray())
        {
            text.Append(' ', indent).Append('-');
            if (item.ValueKind == SimdJsonValueKind.Object && item.EnumerateObject().GetEnumerator().MoveNext())
            {
                // The item's first member on the dash's line, the others under it.
                text.Append(' ');
                Mapping(item, indent + 2, text, firstInline: true);
            }
            else if (item.ValueKind == SimdJsonValueKind.Array && item.EnumerateArray().GetEnumerator().MoveNext())
            {
                text.Append('\n');
                Sequence(item, indent + 2, text);
            }
            else
            {
                Value(item, indent + 2, text);
            }
        }
    }

    /// <summary>The value after <c>key:</c>: on the same line when it fits there, else below, indented.</summary>
    private static void Child(SimdJsonElement value, int indent, StringBuilder text)
    {
        switch (value.ValueKind)
        {
            case SimdJsonValueKind.Object when value.EnumerateObject().GetEnumerator().MoveNext():
                text.Append('\n');
                Mapping(value, indent + 2, text);
                break;
            case SimdJsonValueKind.Array when value.EnumerateArray().GetEnumerator().MoveNext():
                text.Append('\n');
                Sequence(value, indent + 2, text);
                break;
            default:
                Value(value, indent + 2, text);
                break;
        }
    }

    /// <summary>A scalar or an empty collection, after a key or a dash, and its newline.</summary>
    private static void Value(SimdJsonElement value, int indent, StringBuilder text)
    {
        if (value.ValueKind == SimdJsonValueKind.String && value.GetString() is { } multiline && multiline.Contains('\n') && Literal(multiline, indent) is { } block)
        {
            text.Append(block);
            return;
        }
        text.Append(' ').Append(Inline(value)).Append('\n');
    }

    private static string Inline(SimdJsonElement value) => value.ValueKind switch
    {
        SimdJsonValueKind.Object => "{}",
        SimdJsonValueKind.Array => "[]",
        SimdJsonValueKind.String => Scalar(value.GetString() ?? ""),
        SimdJsonValueKind.True => "true",
        SimdJsonValueKind.False => "false",
        SimdJsonValueKind.Number => Number(value),
        _ => "null",
    };

    private static string Number(SimdJsonElement value) => value.NumberType switch
    {
        SimdJsonNumberType.Int64 => value.GetInt64().ToString(CultureInfo.InvariantCulture),
        SimdJsonNumberType.UInt64 => value.GetUInt64().ToString(CultureInfo.InvariantCulture),
        _ => Double(value.GetDouble()),
    };

    private static string Double(double number)
    {
        string text = number.ToString("R", CultureInfo.InvariantCulture);
        // A float stays a float when read back: 1.0, not the integer 1.
        return text.Contains('.', StringComparison.Ordinal) || text.Contains('E', StringComparison.Ordinal) ? text.Replace("E+", "e+", StringComparison.Ordinal).Replace("E-", "e-", StringComparison.Ordinal) : text + ".0";
    }

    /// <summary>A literal block (<c>|</c>), with the chomping that keeps its trailing newlines; null when it cannot be one.</summary>
    private static string? Literal(string value, int indent)
    {
        if (value.Length == 0 || value[0] is ' ' or '\n')
        {
            return null;
        }
        foreach (char c in value)
        {
            if ((c < 0x20 && c is not '\n' and not '\t') || c == 0x7f)
            {
                return null;
            }
        }
        string body = value.TrimEnd('\n');
        int trailing = value.Length - body.Length;
        if (trailing > 1)
        {
            // Kept trailing lines (|+) read differently from one reader to the next at the end of a document: quoted.
            return null;
        }
        var text = new StringBuilder(" ").Append(trailing == 0 ? "|-" : "|").Append('\n');
        foreach (string line in body.Split('\n'))
        {
            if (line.Length > 0)
            {
                text.Append(' ', indent).Append(line);
            }
            text.Append('\n');
        }
        return text.ToString();
    }

    /// <summary>A string as a plain scalar when no reader can misread it, else double-quoted.</summary>
    internal static string Scalar(string value) => Plain(value) ? value : Quoted(value);

    private static bool Plain(string value)
    {
        if (value.Length == 0 || value[0] is ' ' || value[^1] is ' ' or ':')
        {
            return false;
        }
        if (value[0] is '-' or '?' or ':' or ',' or '[' or ']' or '{' or '}' or '#' or '&' or '*' or '!' or '|' or '>' or '\'' or '"' or '%' or '@' or '`')
        {
            return false;
        }
        if (value.Contains(": ", StringComparison.Ordinal) || value.Contains(" #", StringComparison.Ordinal))
        {
            return false;
        }
        foreach (char c in value)
        {
            if (c < 0x20 || c == 0x7f)
            {
                return false;
            }
        }
        // Words that YAML 1.1 or 1.2 reads as booleans or null, and anything that starts like a number.
        if (value.ToLowerInvariant() is "true" or "false" or "yes" or "no" or "on" or "off" or "y" or "n" or "null" or "~"
            or ".inf" or "-.inf" or "+.inf" or ".nan")
        {
            return false;
        }
        char first = value[0];
        if (char.IsAsciiDigit(first) || (first is '+' or '.' && value.Length > 1 && char.IsAsciiDigit(value[1])))
        {
            return false;
        }
        return true;
    }

    private static string Quoted(string value)
    {
        var text = new StringBuilder(value.Length + 2).Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '"':
                    text.Append("\\\"");
                    break;
                case '\\':
                    text.Append("\\\\");
                    break;
                case '\n':
                    text.Append("\\n");
                    break;
                case '\r':
                    text.Append("\\r");
                    break;
                case '\t':
                    text.Append("\\t");
                    break;
                default:
                    if (c < 0x20 || c == 0x7f)
                    {
                        text.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        text.Append(c);
                    }
                    break;
            }
        }
        return text.Append('"').ToString();
    }
}

/// <summary>Reads YAML manifests as JSON (PLAN L6): several documents, YAML 1.2's core types for plain scalars.</summary>
public static class YamlManifests
{
    /// <summary>The documents of a YAML stream, each as JSON; the empty ones are left out.</summary>
    /// <param name="yaml">The stream.</param>
    /// <returns>Each document's JSON, UTF-8.</returns>
    /// <exception cref="YamlException">A document does not read.</exception>
    public static IReadOnlyList<byte[]> ToJson(string yaml)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        var documents = new List<byte[]>();
        foreach (string document in Split(yaml))
        {
            if (Blank(document))
            {
                continue;
            }
            var buffer = new ArrayBufferWriter<byte>(1024);
            var writer = new SimdJsonWriter(buffer);
            Write(YamlReader.Read(document), ref writer);
            writer.Flush();
            documents.Add(buffer.WrittenSpan.ToArray());
        }
        return documents;
    }

    /// <summary>The documents of a YAML stream, read as <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">The type of each document.</typeparam>
    /// <param name="yaml">The stream.</param>
    /// <returns>The documents.</returns>
    public static IReadOnlyList<T> Read<T>(string yaml) where T : ISimdJsonSerializable<T>
    {
        var values = new List<T>();
        foreach (byte[] json in ToJson(yaml))
        {
            values.Add(JsonCodec.Deserialize<T>(json));
        }
        return values;
    }

    private static bool Blank(string document)
    {
        foreach (string line in document.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length > 0 && trimmed[0] != '#')
            {
                return false;
            }
        }
        return true;
    }

    private static IEnumerable<string> Split(string yaml)
    {
        var current = new StringBuilder();
        foreach (string line in yaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line == "---" || line.StartsWith("--- ", StringComparison.Ordinal))
            {
                yield return current.ToString();
                current.Clear();
                continue;
            }
            if (current.Length > 0)
            {
                current.Append('\n');
            }
            current.Append(line);
        }
        yield return current.ToString();
    }

    private static void Write(YamlNode node, ref SimdJsonWriter writer)
    {
        switch (node)
        {
            case YamlMapping mapping:
                writer.WriteRaw("{"u8);
                bool first = true;
                foreach (KeyValuePair<string, YamlNode> entry in mapping.Entries)
                {
                    if (!first)
                    {
                        writer.WriteRaw(","u8);
                    }
                    first = false;
                    writer.WritePropertyName(entry.Key);
                    Write(entry.Value, ref writer);
                }
                writer.WriteRaw("}"u8);
                break;
            case YamlSequence sequence:
                writer.WriteRaw("["u8);
                for (int i = 0; i < sequence.Items.Count; i++)
                {
                    if (i > 0)
                    {
                        writer.WriteRaw(","u8);
                    }
                    Write(sequence.Items[i], ref writer);
                }
                writer.WriteRaw("]"u8);
                break;
            case YamlScalar scalar:
                Scalar(scalar, ref writer);
                break;
        }
    }

    /// <summary>A plain scalar is a null, a boolean, an integer or a float when YAML 1.2's core schema says so; else a string.</summary>
    private static void Scalar(YamlScalar scalar, ref SimdJsonWriter writer)
    {
        if (scalar.Quoted)
        {
            writer.WriteString(scalar.Value);
            return;
        }
        string value = scalar.Value;
        if (scalar.IsNull)
        {
            writer.WriteRaw("null"u8);
        }
        else if (scalar.AsBoolean() is { } flag)
        {
            writer.WriteRaw(flag ? "true"u8 : "false"u8);
        }
        else if (long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long integer))
        {
            writer.WriteNumber(integer);
        }
        else if (value.StartsWith("0x", StringComparison.Ordinal) && long.TryParse(value.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long hex))
        {
            writer.WriteNumber(hex);
        }
        else if (IsFloat(value) && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
        {
            writer.WriteNumber(number);
        }
        else
        {
            writer.WriteString(value);
        }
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

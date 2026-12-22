using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Evariops.Kubernetes.SourceGeneration.Crds;

/// <summary>A JSON object that keeps the order its members were set in: the generated CRDs are deterministic.</summary>
internal sealed class JsonObject
{
    private readonly List<KeyValuePair<string, object>> _members = [];

    public int Count => _members.Count;

    /// <summary>Sets a member; a <see langword="null"/> value leaves it out.</summary>
    public JsonObject Set(string name, object? value)
    {
        for (int i = 0; i < _members.Count; i++)
        {
            if (_members[i].Key == name)
            {
                if (value is null)
                {
                    _members.RemoveAt(i);
                }
                else
                {
                    _members[i] = new KeyValuePair<string, object>(name, value);
                }
                return this;
            }
        }
        if (value is not null)
        {
            _members.Add(new KeyValuePair<string, object>(name, value));
        }
        return this;
    }

    public object? Get(string name)
    {
        foreach (KeyValuePair<string, object> member in _members)
        {
            if (member.Key == name)
            {
                return member.Value;
            }
        }
        return null;
    }

    public IEnumerable<KeyValuePair<string, object>> Members => _members;
}

/// <summary>Writes the JSON model: objects, lists, strings, booleans, integers and numbers.</summary>
internal static class JsonText
{
    public static string Write(object value)
    {
        var builder = new StringBuilder();
        Write(builder, value);
        return builder.ToString();
    }

    private static void Write(StringBuilder builder, object value)
    {
        switch (value)
        {
            case JsonObject obj:
                builder.Append('{');
                bool first = true;
                foreach (KeyValuePair<string, object> member in obj.Members)
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }
                    first = false;
                    String(builder, member.Key);
                    builder.Append(':');
                    Write(builder, member.Value);
                }
                builder.Append('}');
                break;
            case IEnumerable<object> list:
                builder.Append('[');
                bool firstItem = true;
                foreach (object item in list)
                {
                    if (!firstItem)
                    {
                        builder.Append(',');
                    }
                    firstItem = false;
                    Write(builder, item);
                }
                builder.Append(']');
                break;
            case string text:
                String(builder, text);
                break;
            case bool flag:
                builder.Append(flag ? "true" : "false");
                break;
            case int or long:
                builder.Append(System.Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                break;
            case double number:
                builder.Append(number == System.Math.Floor(number) && System.Math.Abs(number) < 1e15
                    ? ((long)number).ToString(CultureInfo.InvariantCulture)
                    : number.ToString("R", CultureInfo.InvariantCulture));
                break;
            default:
                String(builder, System.Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
                break;
        }
    }

    private static void String(StringBuilder builder, string text)
    {
        builder.Append('"');
        foreach (char c in text)
        {
            switch (c)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (c < 0x20)
                    {
                        builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(c);
                    }
                    break;
            }
        }
        builder.Append('"');
    }
}

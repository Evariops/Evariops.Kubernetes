using System.Text.Json.Nodes;

namespace Evariops.Kubernetes.Testing.Internal;

/// <summary>
/// Label selectors, with the API server's whole grammar: <c>k=v</c>, <c>k==v</c>, <c>k!=v</c>, <c>k in (a,b)</c>,
/// <c>k notin (a,b)</c>, <c>k</c>, <c>!k</c>, joined by commas.
/// </summary>
internal sealed class LabelSelector
{
    private enum Operator
    {
        Equals,
        NotEquals,
        In,
        NotIn,
        Exists,
        DoesNotExist,
    }

    private readonly List<(string Key, Operator Op, string[] Values)> _requirements = [];

    public static LabelSelector Parse(string? text)
    {
        var selector = new LabelSelector();
        if (string.IsNullOrWhiteSpace(text))
        {
            return selector;
        }
        int i = 0;
        while (i < text.Length)
        {
            SkipSpaces(text, ref i);
            if (text[i] == '!')
            {
                i++;
                selector._requirements.Add((ReadKey(text, ref i), Operator.DoesNotExist, []));
            }
            else
            {
                string key = ReadKey(text, ref i);
                SkipSpaces(text, ref i);
                if (i >= text.Length || text[i] == ',')
                {
                    selector._requirements.Add((key, Operator.Exists, []));
                }
                else if (text[i] == '=')
                {
                    i += i + 1 < text.Length && text[i + 1] == '=' ? 2 : 1;
                    selector._requirements.Add((key, Operator.Equals, [ReadValue(text, ref i)]));
                }
                else if (text[i] == '!' && i + 1 < text.Length && text[i + 1] == '=')
                {
                    i += 2;
                    selector._requirements.Add((key, Operator.NotEquals, [ReadValue(text, ref i)]));
                }
                else if (Matches(text, i, "in"))
                {
                    i += 2;
                    selector._requirements.Add((key, Operator.In, ReadSet(text, ref i)));
                }
                else if (Matches(text, i, "notin"))
                {
                    i += 5;
                    selector._requirements.Add((key, Operator.NotIn, ReadSet(text, ref i)));
                }
                else
                {
                    throw new FormatException($"Unable to parse the label selector '{text}' at {i}.");
                }
            }
            SkipSpaces(text, ref i);
            if (i < text.Length)
            {
                if (text[i] != ',')
                {
                    throw new FormatException($"Unable to parse the label selector '{text}' at {i}.");
                }
                i++;
                SkipSpaces(text, ref i);
                if (i >= text.Length)
                {
                    throw new FormatException($"Unable to parse the label selector '{text}': a requirement is expected after ','.");
                }
            }
        }
        return selector;
    }

    public bool Matches(JsonObject? labels)
    {
        foreach ((string key, Operator op, string[] values) in _requirements)
        {
            string? value = labels is not null && labels.TryGetPropertyValue(key, out JsonNode? node) ? (string?)node : null;
            bool exists = labels is not null && labels.ContainsKey(key);
            bool ok = op switch
            {
                Operator.Equals => value == values[0],
                Operator.NotEquals => value != values[0],
                Operator.In => exists && Array.IndexOf(values, value) >= 0,
                Operator.NotIn => !exists || Array.IndexOf(values, value) < 0,
                Operator.Exists => exists,
                _ => !exists,
            };
            if (!ok)
            {
                return false;
            }
        }
        return true;
    }

    private static bool Matches(string text, int i, string word)
        => string.CompareOrdinal(text, i, word, 0, word.Length) == 0
            && (i + word.Length >= text.Length || text[i + word.Length] is ' ' or '(');

    private static void SkipSpaces(string text, ref int i)
    {
        while (i < text.Length && text[i] == ' ')
        {
            i++;
        }
    }

    private static string ReadKey(string text, ref int i)
    {
        int start = i;
        while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] is '-' or '_' or '.' or '/'))
        {
            i++;
        }
        if (i == start)
        {
            throw new FormatException($"Unable to parse the label selector '{text}' at {i}: a key is expected.");
        }
        return text[start..i];
    }

    private static string ReadValue(string text, ref int i)
    {
        SkipSpaces(text, ref i);
        int start = i;
        while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] is '-' or '_' or '.'))
        {
            i++;
        }
        return text[start..i];
    }

    private static string[] ReadSet(string text, ref int i)
    {
        SkipSpaces(text, ref i);
        if (i >= text.Length || text[i] != '(')
        {
            throw new FormatException($"Unable to parse the label selector '{text}' at {i}: '(' is expected.");
        }
        i++;
        var values = new List<string>();
        while (true)
        {
            values.Add(ReadValue(text, ref i));
            SkipSpaces(text, ref i);
            if (i < text.Length && text[i] == ',')
            {
                i++;
                continue;
            }
            if (i < text.Length && text[i] == ')')
            {
                i++;
                return [.. values];
            }
            throw new FormatException($"Unable to parse the label selector '{text}' at {i}: ')' is expected.");
        }
    }
}

/// <summary>Field selectors: <c>path=value</c>, <c>path==value</c>, <c>path!=value</c>, joined by commas.</summary>
internal sealed class FieldSelector
{
    private readonly List<(string[] Path, bool Equal, string Value)> _requirements = [];

    public static FieldSelector Parse(string? text)
    {
        var selector = new FieldSelector();
        if (string.IsNullOrWhiteSpace(text))
        {
            return selector;
        }
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            int not = part.IndexOf("!=", StringComparison.Ordinal);
            int eq = part.IndexOf('=');
            if (not > 0)
            {
                selector._requirements.Add((part[..not].Trim().Split('.'), false, part[(not + 2)..].Trim()));
            }
            else if (eq > 0)
            {
                int valueStart = eq + 1 < part.Length && part[eq + 1] == '=' ? eq + 2 : eq + 1;
                selector._requirements.Add((part[..eq].Trim().Split('.'), true, part[valueStart..].Trim()));
            }
            else
            {
                throw new FormatException($"'{part}' is not a field selector requirement.");
            }
        }
        return selector;
    }

    public bool Matches(JsonObject item)
    {
        foreach ((string[] path, bool equal, string value) in _requirements)
        {
            JsonNode? node = item;
            foreach (string segment in path)
            {
                node = node is JsonObject obj && obj.TryGetPropertyValue(segment, out JsonNode? child) ? child : null;
            }
            string actual = node is JsonValue scalar ? scalar.ToString() : "";
            if ((actual == value) != equal)
            {
                return false;
            }
        }
        return true;
    }
}

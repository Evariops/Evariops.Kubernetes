using System.Text.Json.Nodes;

namespace Evariops.Kubernetes.Testing.Internal;

/// <summary>The metadata checks of the API server that the fake reproduces: qualified names for label and annotation keys, label values.</summary>
internal static class Validation
{
    public static string? CheckMetadata(JsonObject metadata)
    {
        if (metadata["labels"] is JsonObject labels)
        {
            foreach (KeyValuePair<string, JsonNode?> label in labels)
            {
                if (!IsQualifiedName(label.Key))
                {
                    return $"metadata.labels: Invalid value: \"{label.Key}\": a qualified name must consist of alphanumeric characters, '-', '_' or '.'";
                }
                string value = (string?)label.Value ?? "";
                if (value.Length > 63 || (value.Length > 0 && !IsNamePart(value)))
                {
                    return $"metadata.labels: Invalid value: \"{value}\": a valid label must be an empty string or consist of alphanumeric characters, '-', '_' or '.'";
                }
            }
        }
        if (metadata["annotations"] is JsonObject annotations)
        {
            foreach (KeyValuePair<string, JsonNode?> annotation in annotations)
            {
                if (!IsQualifiedName(annotation.Key))
                {
                    return $"metadata.annotations: Invalid value: \"{annotation.Key}\": name part must consist of alphanumeric characters, '-', '_' or '.'";
                }
            }
        }
        return null;
    }

    // [prefix/]name: a DNS subdomain prefix of 253 characters at most, a name part of 63.
    private static bool IsQualifiedName(string key)
    {
        int slash = key.IndexOf('/');
        string name = slash < 0 ? key : key[(slash + 1)..];
        if (slash >= 0)
        {
            string prefix = key[..slash];
            if (prefix.Length == 0 || prefix.Length > 253 || !IsSubdomain(prefix))
            {
                return false;
            }
        }
        return name.Length is > 0 and <= 63 && IsNamePart(name);
    }

    private static bool IsNamePart(string name)
    {
        if (!char.IsAsciiLetterOrDigit(name[0]) || !char.IsAsciiLetterOrDigit(name[^1]))
        {
            return false;
        }
        foreach (char c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.')
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsSubdomain(string value)
    {
        foreach (string label in value.Split('.'))
        {
            if (label.Length == 0 || label.Length > 63 || !char.IsAsciiLetterLower(label[0]) && !char.IsAsciiDigit(label[0])
                || !char.IsAsciiLetterLower(label[^1]) && !char.IsAsciiDigit(label[^1]))
            {
                return false;
            }
            foreach (char c in label)
            {
                if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-')
                {
                    return false;
                }
            }
        }
        return true;
    }
}

using System.Text;

namespace Evariops.Kubernetes;

/// <summary>
/// JSON pointers (RFC 6901), built from their segments and never by interpolation (PLAN invariant 8): <c>~</c> becomes
/// <c>~0</c> and then <c>/</c> becomes <c>~1</c>, in that order, so that an annotation key such as
/// <c>example.com/owner</c> addresses one member and not two.
/// </summary>
public static class JsonPointer
{
    /// <summary>The pointer to a member of <c>metadata.annotations</c>.</summary>
    /// <param name="key">The annotation key.</param>
    /// <returns><c>/metadata/annotations/</c> and the escaped key.</returns>
    public static string Annotation(string key) => Of("metadata", "annotations", key);

    /// <summary>The pointer to a member of <c>metadata.labels</c>.</summary>
    /// <param name="key">The label key.</param>
    /// <returns><c>/metadata/labels/</c> and the escaped key.</returns>
    public static string Label(string key) => Of("metadata", "labels", key);

    /// <summary>The pointer made of segments, each escaped.</summary>
    /// <param name="segments">The member names and array indices, from the root.</param>
    /// <returns>The pointer.</returns>
    public static string Of(params ReadOnlySpan<string> segments)
    {
        var pointer = new StringBuilder();
        foreach (string segment in segments)
        {
            ArgumentNullException.ThrowIfNull(segment);
            pointer.Append('/');
            AppendEscaped(pointer, segment);
        }
        return pointer.ToString();
    }

    /// <summary>Escapes one segment.</summary>
    /// <param name="segment">The member name.</param>
    /// <returns>The segment with <c>~</c> and <c>/</c> escaped.</returns>
    public static string Escape(string segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        if (segment.AsSpan().IndexOfAny('~', '/') < 0)
        {
            return segment;
        }
        var escaped = new StringBuilder(segment.Length + 4);
        AppendEscaped(escaped, segment);
        return escaped.ToString();
    }

    private static void AppendEscaped(StringBuilder pointer, string segment)
    {
        foreach (char c in segment)
        {
            _ = c switch
            {
                '~' => pointer.Append("~0"),
                '/' => pointer.Append("~1"),
                _ => pointer.Append(c),
            };
        }
    }
}

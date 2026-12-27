using System.Text;

namespace Evariops.Kubernetes.Internal;

/// <summary>Builds the URI of a request from a resource's descriptor, which holds its prefix (PLAN ALLOC-4).</summary>
internal static class RequestUri
{
    public static string Of(string server, ResourceDescriptor descriptor, string? ns, string? name, string? subresource, string? query = null)
    {
        if (descriptor.IsNamespaced)
        {
            if (name is not null && string.IsNullOrEmpty(ns))
            {
                throw new ArgumentException($"{descriptor} is namespaced: give the namespace of '{name}'.", nameof(ns));
            }
        }
        else if (!string.IsNullOrEmpty(ns))
        {
            throw new ArgumentException($"{descriptor} is cluster-scoped: it takes no namespace.", nameof(ns));
        }
        if (!string.IsNullOrEmpty(ns))
        {
            CheckSegment(ns, "namespace", nameof(ns));
        }
        if (name is not null)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            CheckSegment(name, "name", nameof(name));
        }
        if (subresource is not null)
        {
            CheckSegment(subresource, "subresource", nameof(subresource));
        }

        var uri = new StringBuilder(server.Length + 96);
        uri.Append(server).Append(descriptor.ApiPrefix);
        if (!string.IsNullOrEmpty(ns))
        {
            uri.Append("/namespaces/");
            AppendSegment(uri, ns);
        }
        uri.Append('/').Append(descriptor.Plural);
        if (name is not null)
        {
            uri.Append('/');
            AppendSegment(uri, name);
            if (subresource is not null)
            {
                // Escaped as a name is: a '?' or a '#' would start the query or the fragment.
                uri.Append('/');
                AppendSegment(uri, subresource);
            }
        }
        if (!string.IsNullOrEmpty(query))
        {
            uri.Append('?').Append(query);
        }
        return uri.ToString();
    }

    /// <summary>
    /// Refuses what a path does not carry as one segment, as client-go does: <c>..</c> would climb to another resource
    /// (deleting the ConfigMap <c>..</c> deletes its namespace), <c>.</c> would name the whole collection, and a
    /// <c>/</c> or a <c>%</c> is read again as a separator or an escape by what stands between the client and the
    /// resource. No object has such a name; a name read from a spec may.
    /// </summary>
    private static void CheckSegment(string segment, string what, string parameter)
    {
        if (segment is "." or ".." || segment.AsSpan().IndexOfAny('/', '%') >= 0)
        {
            throw new ArgumentException($"'{segment}' is not a {what}: '.', '..', and what holds a '/' or a '%' would reach another resource.", parameter);
        }
    }

    /// <summary>Refuses the segments <c>.</c> and <c>..</c>, escaped or not, in a path the caller wrote: a URI collapses them.</summary>
    public static void CheckPath(string path, string parameter)
    {
        ReadOnlySpan<char> rest = path;
        int end = rest.IndexOfAny('?', '#');
        if (end >= 0)
        {
            rest = rest[..end];
        }
        foreach (Range range in rest.Split('/'))
        {
            ReadOnlySpan<char> segment = rest[range];
            if (segment.Length is > 0 and <= 6 && Uri.UnescapeDataString(segment.ToString()) is "." or "..")
            {
                throw new ArgumentException($"The path '{path}' holds a '.' or '..' segment, which would reach another resource.", parameter);
            }
        }
    }

    private static void AppendSegment(StringBuilder uri, string segment)
    {
        foreach (char c in segment)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or ':')
            {
                uri.Append(c);
            }
            else
            {
                uri.Append(Uri.EscapeDataString(c.ToString()));
            }
        }
    }
}

/// <summary>Appends query parameters, escaped.</summary>
internal struct QueryBuilder
{
    private StringBuilder? _query;

    public void Add(string name, string? value)
    {
        if (value is null)
        {
            return;
        }
        _query ??= new StringBuilder(64);
        if (_query.Length > 0)
        {
            _query.Append('&');
        }
        _query.Append(name).Append('=').Append(Uri.EscapeDataString(value));
    }

    public void Add(string name, long value) => Add(name, value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public void Add(string name, bool value)
    {
        if (value)
        {
            Add(name, "true");
        }
    }

    public readonly override string? ToString() => _query?.ToString();
}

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
        if (name is not null)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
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
                uri.Append('/').Append(subresource);
            }
        }
        if (!string.IsNullOrEmpty(query))
        {
            uri.Append('?').Append(query);
        }
        return uri.ToString();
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

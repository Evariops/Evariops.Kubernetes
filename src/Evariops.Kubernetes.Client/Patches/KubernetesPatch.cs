namespace Evariops.Kubernetes;

/// <summary>The kinds of patch the API server accepts.</summary>
public enum PatchType
{
    /// <summary>A JSON patch (RFC 6902): a list of operations, <c>test</c> included, which makes a write conditional.</summary>
    Json,

    /// <summary>A JSON merge patch (RFC 7386): the fields to set, <c>null</c> to remove one; lists are replaced whole.</summary>
    Merge,

    /// <summary>A strategic merge patch: a merge patch that merges some lists by key. Built-in types only.</summary>
    StrategicMerge,

    /// <summary>Server-side apply: the fields this field manager owns.</summary>
    Apply,
}

/// <summary>A patch: its kind and its UTF-8 JSON body.</summary>
/// <param name="Type">The kind of patch.</param>
/// <param name="Body">The body, which the client copies before sending: the caller may reuse its buffer.</param>
public readonly record struct KubernetesPatch(PatchType Type, ReadOnlyMemory<byte> Body)
{
    /// <summary>A patch from its JSON text.</summary>
    /// <param name="type">The kind of patch.</param>
    /// <param name="json">The body.</param>
    /// <returns>The patch.</returns>
    public static KubernetesPatch FromJson(PatchType type, string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return new KubernetesPatch(type, System.Text.Encoding.UTF8.GetBytes(json));
    }
}

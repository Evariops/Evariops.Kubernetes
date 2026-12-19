namespace Evariops.Kubernetes;

/// <summary>
/// The namespace and the name of an object: the key of caches, indexes and work queues. A value, never a concatenated
/// <c>"ns/name"</c> string (PLAN ALLOC-5).
/// </summary>
/// <param name="Namespace">The namespace; <see langword="null"/> for a cluster-scoped object.</param>
/// <param name="Name">The name.</param>
public readonly record struct ResourceKey(string? Namespace, string Name)
{
    /// <summary>The key of an object, from its metadata.</summary>
    /// <param name="resource">The object.</param>
    /// <returns>Its namespace and name.</returns>
    /// <exception cref="ArgumentException">The object has no name.</exception>
    public static ResourceKey Of(IKubernetesObject resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        string name = resource.Metadata?.Name
            ?? throw new ArgumentException("The object has no metadata.name.", nameof(resource));
        string? ns = resource.Metadata.Namespace;
        return new ResourceKey(string.IsNullOrEmpty(ns) ? null : ns, name);
    }

    /// <summary><c>namespace/name</c>, or <c>name</c> for a cluster-scoped object.</summary>
    /// <returns>The key as text, for logs and messages.</returns>
    public override string ToString() => Namespace is null ? Name : Namespace + "/" + Name;
}

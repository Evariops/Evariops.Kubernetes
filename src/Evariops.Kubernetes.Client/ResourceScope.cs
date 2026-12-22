namespace Evariops.Kubernetes;

/// <summary>Where a resource lives.</summary>
public enum ResourceScope
{
    /// <summary>In a namespace: <c>/namespaces/{namespace}/{plural}/{name}</c>.</summary>
    Namespaced,

    /// <summary>In the cluster, outside any namespace: <c>/{plural}/{name}</c>.</summary>
    Cluster,
}

/// <summary>The subresources of a resource that the client writes through.</summary>
[Flags]
public enum ResourceSubresources
{
    /// <summary>Neither.</summary>
    None = 0,

    /// <summary><c>/status</c>: the status is written apart from the spec.</summary>
    Status = 1,

    /// <summary><c>/scale</c>: the replica count is read and written as a <c>Scale</c>.</summary>
    Scale = 2,
}

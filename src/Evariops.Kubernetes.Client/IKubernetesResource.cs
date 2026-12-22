using Evariops.Formats.SimdJson;

namespace Evariops.Kubernetes;

/// <summary>
/// A resource of the Kubernetes API, described by static abstract members rather than by attributes read at run time:
/// a generic method finds its path and its codec through its type argument, with no reflection and no dictionary of
/// types, which keeps every call compatible with Native AOT (PLAN AOT-3).
/// </summary>
/// <remarks>
/// The generated models implement it. A custom resource declares it with <c>[KubernetesResource]</c> on a partial
/// class, and the source generator writes the descriptor; SimdJson's source generator writes the codec of its spec and
/// its status.
/// </remarks>
/// <typeparam name="TSelf">The resource's own type.</typeparam>
public interface IKubernetesResource<TSelf> : IKubernetesObject, ISimdJsonSerializable<TSelf>
    where TSelf : class, IKubernetesResource<TSelf>
{
    /// <summary>The resource's group, version, kind, plural, scope and subresources.</summary>
    static abstract ResourceDescriptor Descriptor { get; }
}

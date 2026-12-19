using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes;

/// <summary>
/// An object of the Kubernetes API that carries its type and its metadata: a resource, or an object the API exchanges
/// without storing it under a path of its own, such as an <c>Eviction</c>.
/// </summary>
public interface IKubernetesObject
{
    /// <summary>The group and version of the object's schema: <c>v1</c>, <c>apps/v1</c>.</summary>
    string? ApiVersion { get; set; }

    /// <summary>The object's kind: <c>Pod</c>, <c>Deployment</c>.</summary>
    string? Kind { get; set; }

    /// <summary>The object's metadata: name, namespace, labels, annotations, versions.</summary>
    V1ObjectMeta? Metadata { get; set; }
}

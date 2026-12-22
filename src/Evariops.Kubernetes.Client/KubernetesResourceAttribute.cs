namespace Evariops.Kubernetes;

/// <summary>
/// Makes a <c>partial</c> class that derives from <see cref="CustomResource{TSpec, TStatus}"/>, or from
/// <see cref="CustomResource{TSpec}"/> when it has no status, a Kubernetes resource:
/// the generator of Evariops.Kubernetes.Client writes its <see cref="ResourceDescriptor"/> and its codec, and the class
/// can then be read, listed, written and watched like any built-in resource (PLAN §3.4, L1.4).
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class KubernetesResourceAttribute : Attribute
{
    /// <summary>The API group: <c>garnet.io</c>.</summary>
    public string Group { get; set; } = "";

    /// <summary>The version: <c>v1alpha1</c>.</summary>
    public string Version { get; set; } = "";

    /// <summary>The kind; the class's name when left empty.</summary>
    public string Kind { get; set; } = "";

    /// <summary>The plural, the resource's name in its paths: <c>garnetclusters</c>.</summary>
    public string Plural { get; set; } = "";

    /// <summary>Namespaced, the default, or cluster-wide.</summary>
    public ResourceScope Scope { get; set; } = ResourceScope.Namespaced;

    /// <summary>The subresources the CRD declares; <see cref="ResourceSubresources.Status"/> by default, for a resource that has one.</summary>
    public ResourceSubresources Subresources { get; set; } = ResourceSubresources.Status;
}

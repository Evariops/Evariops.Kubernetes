using System.Text;

namespace Evariops.Kubernetes;

/// <summary>
/// What the client needs to address a resource: its group, version, kind, plural, scope and subresources. The paths
/// are computed once, here, rather than at each request (PLAN ALLOC-4).
/// </summary>
public sealed class ResourceDescriptor
{
    /// <summary>Describes a resource.</summary>
    /// <param name="group">The API group; empty for the core group (<c>v1</c>).</param>
    /// <param name="version">The version: <c>v1</c>, <c>v1alpha1</c>.</param>
    /// <param name="kind">The kind: <c>Pod</c>.</param>
    /// <param name="plural">The plural, the resource's name in paths: <c>pods</c>.</param>
    /// <param name="scope">Whether the resource lives in a namespace.</param>
    /// <param name="subresources">The subresources the client writes through.</param>
    public ResourceDescriptor(string group, string version, string kind, string plural, ResourceScope scope,
        ResourceSubresources subresources = ResourceSubresources.None)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentException.ThrowIfNullOrEmpty(version);
        ArgumentException.ThrowIfNullOrEmpty(kind);
        ArgumentException.ThrowIfNullOrEmpty(plural);
        Group = group;
        Version = version;
        Kind = kind;
        Plural = plural;
        Scope = scope;
        Subresources = subresources;
        ApiVersion = group.Length == 0 ? version : group + "/" + version;
        ApiPrefix = group.Length == 0 ? "/api/" + version : "/apis/" + group + "/" + version;
        ApiVersionUtf8 = Encoding.UTF8.GetBytes(ApiVersion);
        KindUtf8 = Encoding.UTF8.GetBytes(kind);
    }

    /// <summary>The API group; empty for the core group.</summary>
    public string Group { get; }

    /// <summary>The version.</summary>
    public string Version { get; }

    /// <summary>The kind.</summary>
    public string Kind { get; }

    /// <summary>The plural.</summary>
    public string Plural { get; }

    /// <summary>Whether the resource lives in a namespace.</summary>
    public ResourceScope Scope { get; }

    /// <summary>The subresources the client writes through.</summary>
    public ResourceSubresources Subresources { get; }

    /// <summary><c>v1</c> or <c>group/version</c>, as objects carry it.</summary>
    public string ApiVersion { get; }

    /// <summary>Whether the resource lives in a namespace.</summary>
    public bool IsNamespaced => Scope == ResourceScope.Namespaced;

    /// <summary><c>/api/v1</c> or <c>/apis/group/version</c>.</summary>
    internal string ApiPrefix { get; }

    internal byte[] ApiVersionUtf8 { get; }

    internal byte[] KindUtf8 { get; }

    private ResourceDescriptor? _metadataOnly;

    /// <summary>Whether reads of this descriptor ask for <c>PartialObjectMetadata</c>: the one of <see cref="PartialObjectMetadata{T}"/>.</summary>
    internal bool IsMetadataOnly { get; private init; }

    /// <summary>The same resource, read as its metadata alone; made once.</summary>
    internal ResourceDescriptor MetadataOnly()
        => _metadataOnly ??= new ResourceDescriptor(Group, Version, Kind, Plural, Scope, Subresources) { IsMetadataOnly = true };

    private string? _statusLabel;
    private string? _scaleLabel;

    /// <summary>The resource as metrics and spans name it: <c>widgets</c>, <c>widgets/status</c>; made once.</summary>
    internal string Label(string? subresource) => subresource switch
    {
        null => Plural,
        "status" => _statusLabel ??= Plural + "/status",
        "scale" => _scaleLabel ??= Plural + "/scale",
        _ => Plural + "/" + subresource,
    };

    /// <summary><c>plural.group</c>, or the plural alone for the core group, as RBAC rules and logs name it.</summary>
    /// <returns>The resource's name.</returns>
    public override string ToString() => Group.Length == 0 ? Plural : Plural + "." + Group;
}

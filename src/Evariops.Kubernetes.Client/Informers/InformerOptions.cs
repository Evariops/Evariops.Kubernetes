namespace Evariops.Kubernetes;

/// <summary>How an informer lists before it watches.</summary>
public enum InformerListMode
{
    /// <summary>
    /// A streamed list (<c>sendInitialEvents</c>): the objects arrive on the watch itself, and no page of a LIST is held
    /// in memory. Falls back to <see cref="Paginated"/> when the API server refuses it. The default.
    /// </summary>
    Streamed,

    /// <summary>A LIST, page by page, then a watch from its version.</summary>
    Paginated,
}

/// <summary>What an informer watches, and how. The scope and the selectors are the application's (PLAN F4).</summary>
public sealed record InformerOptions
{
    /// <summary>Every object of the resource, in every namespace.</summary>
    public static InformerOptions Default { get; } = new();

    /// <summary>The namespace; <see langword="null"/> for every namespace, or for a cluster-scoped resource.</summary>
    public string? Namespace { get; init; }

    /// <summary>A label selector: <c>app.kubernetes.io/managed-by=my-operator</c>.</summary>
    public string? LabelSelector { get; init; }

    /// <summary>A field selector: <c>spec.nodeName=node-1</c> for the pods of one node, <c>metadata.name=x</c> for one object.</summary>
    public string? FieldSelector { get; init; }

    /// <summary>How to list before watching.</summary>
    public InformerListMode ListMode { get; init; } = InformerListMode.Streamed;

    /// <summary>What the first list waits for: the CRD of the resource, when this process installs it (<c>SchemaGate</c>).</summary>
    internal Task? StartAfter { get; init; }

    /// <summary>The page size of a paginated list.</summary>
    public int PageSize { get; init; } = 500;

    /// <summary>
    /// The interval at which the API server sends bookmarks (a minute). The watchdog reconnects a watch that has received
    /// nothing for three of them, from the last version seen.
    /// </summary>
    public TimeSpan BookmarkInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// For a resource that may not exist, or that the client may not read: a 404 or a 403 is not a fault then. <see
    /// cref="ResourceInformer{T}.WaitForSyncAsync"/> throws instead of waiting for it, the log says it once, and the
    /// readiness of the operator does not wait for it. The informer asks again all the same (<see
    /// cref="ResourceInformer{T}.IsUnavailable"/>): a CRD may be installed later, and a 403 may be a moment's.
    /// </summary>
    public bool Optional { get; init; }

    /// <summary>
    /// Keeps <c>metadata.managedFields</c> in the cached objects. Off by default: they are the largest part of most
    /// objects and few controllers read them (PLAN ALLOC-14).
    /// </summary>
    public bool KeepManagedFields { get; init; }

    /// <summary>After how many failures in a row the informer logs them as warnings rather than at debug level.</summary>
    public int WarnAfterFailures { get; init; } = 5;
}

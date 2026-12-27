namespace Evariops.Kubernetes;

/// <summary>How a list or a watch selects and pages.</summary>
public sealed record ListOptions
{
    /// <summary>No selector, the default page size.</summary>
    public static ListOptions Default { get; } = new();

    /// <summary>A label selector: <c>app=garnet,tier!=cache</c>.</summary>
    public string? LabelSelector { get; init; }

    /// <summary>A field selector: <c>spec.nodeName=node-1</c>.</summary>
    public string? FieldSelector { get; init; }

    /// <summary>The size of a page. Lists are always paged, so that a response stays bounded (PLAN ALLOC-3).</summary>
    public int Limit { get; init; } = 500;

    /// <summary>
    /// The bytes a page of <c>ListAllAsync</c>, <c>EnumerateAsync</c> or an informer's list aims at: the first page holds
    /// at most 100 objects, and each next one as many as fit this size at the largest size per object seen so far, never
    /// more than <see cref="Limit"/>. A page's parser keeps about ten times the page: 1 MiB by default keeps it within
    /// the budget of the parsers the process keeps, where 500 pods with their <c>managedFields</c> make 3 to 7 MB. Zero
    /// to page by <see cref="Limit"/> alone.
    /// </summary>
    public int PageBytes { get; init; } = 1 << 20;

    /// <summary>
    /// <see langword="false"/> (the default) reads from etcd, consistently. <see langword="true"/> reads from the API
    /// server's watch cache (<c>resourceVersion=0</c>): cheaper, possibly stale.
    /// </summary>
    public bool FromCache { get; init; }
}

/// <summary>How a create, a replace or a patch is written.</summary>
public sealed record WriteOptions
{
    /// <summary>The defaults: written for real, the API server's own field manager.</summary>
    public static WriteOptions Default { get; } = new();

    /// <summary>The field manager the write is recorded under. Server-side apply requires one.</summary>
    public string? FieldManager { get; init; }

    /// <summary>Validates and admits the write without persisting it.</summary>
    public bool DryRun { get; init; }
}

/// <summary>What deleting an object does to its dependents.</summary>
public enum PropagationPolicy
{
    /// <summary>The API server's default for the resource.</summary>
    Default,

    /// <summary>The object goes now; the garbage collector deletes the dependents afterwards.</summary>
    Background,

    /// <summary>The object stays, with a finalizer, until its dependents are gone.</summary>
    Foreground,

    /// <summary>The dependents stay, without their owner reference.</summary>
    Orphan,
}

/// <summary>How a delete is guarded and what it does to dependents.</summary>
public sealed record DeleteOptions
{
    /// <summary>No precondition, the default propagation.</summary>
    public static DeleteOptions Default { get; } = new();

    /// <summary>Deletes only the incarnation with this uid, not one recreated under the same name since.</summary>
    public string? Uid { get; init; }

    /// <summary>Deletes only if the object is still at this version.</summary>
    public string? ResourceVersion { get; init; }

    /// <summary>What happens to the dependents.</summary>
    public PropagationPolicy Propagation { get; init; }

    /// <summary>The grace period of a pod, in seconds; <see langword="null"/> for its own.</summary>
    public long? GracePeriodSeconds { get; init; }

    /// <summary>Validates the delete without performing it.</summary>
    public bool DryRun { get; init; }
}

/// <summary>What an eviction did.</summary>
public enum EvictionResult
{
    /// <summary>The pod is being deleted.</summary>
    Evicted,

    /// <summary>A PodDisruptionBudget does not allow it now (429): try again later.</summary>
    Blocked,

    /// <summary>The pod was gone already.</summary>
    Gone,
}

/// <summary>Where a command run in a container (<see cref="KubernetesApi.ExecStreamAsync"/>) reads and writes.</summary>
public sealed record ExecOptions
{
    /// <summary>The container; the pod's only one, or its default container, when <see langword="null"/>.</summary>
    public string? Container { get; init; }

    /// <summary>
    /// What the command reads, to its end, which then closes the command's standard input; none when
    /// <see langword="null"/>. Read until the command ends: a read that does not listen to cancellation (a console's)
    /// may go on once the call has returned, and what it reads then is dropped.
    /// </summary>
    public Stream? StandardInput { get; init; }

    /// <summary>Where its standard output goes; discarded when <see langword="null"/>.</summary>
    public Stream? StandardOutput { get; init; }

    /// <summary>Where its standard error goes; discarded when <see langword="null"/>.</summary>
    public Stream? StandardError { get; init; }
}

/// <summary>How a command run in a container ended, and what it wrote.</summary>
/// <param name="ExitCode">Its exit code.</param>
/// <param name="StandardOutput">Its standard output, as UTF-8.</param>
/// <param name="StandardError">Its standard error, as UTF-8.</param>
public sealed record ExecResult(int ExitCode, string StandardOutput, string StandardError);

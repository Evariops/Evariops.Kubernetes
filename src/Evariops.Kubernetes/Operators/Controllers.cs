using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Diagnostics;

namespace Evariops.Kubernetes.Operators;

/// <summary>What a pass decided: success or failure, and when to look again.</summary>
public readonly record struct ReconcileResult
{
    /// <summary>Whether the pass succeeded; a failure is logged and backed off.</summary>
    public bool IsSuccess { get; init; }

    /// <summary>Why it failed.</summary>
    public string? Error { get; init; }

    /// <summary>When to look again; <see langword="null"/> for the runtime's resync.</summary>
    public TimeSpan? RequeueAfter { get; init; }

    /// <summary>Whether the next look goes in the urgent lane.</summary>
    public bool Urgent { get; init; }

    /// <summary>Success, looked at again at the resync.</summary>
    public static ReconcileResult Done => new() { IsSuccess = true };

    /// <summary>Success, looked at again after a delay.</summary>
    /// <param name="requeueAfter">The delay.</param>
    /// <param name="urgent">Whether the next look goes in the urgent lane.</param>
    /// <returns>The result.</returns>
    public static ReconcileResult Success(TimeSpan? requeueAfter = null, bool urgent = false)
        => new() { IsSuccess = true, RequeueAfter = requeueAfter, Urgent = urgent };

    /// <summary>Failure: logged, and looked at again after a backoff.</summary>
    /// <param name="error">Why.</param>
    /// <returns>The result.</returns>
    public static ReconcileResult Failure(string error) => new() { IsSuccess = false, Error = error };
}

/// <summary>
/// The application's controller of a resource (PLAN L4, per-entity model): it makes the world match the resource, and
/// hears of its deletion. The names are those of both lineages, for the migration.
/// </summary>
/// <typeparam name="T">The resource.</typeparam>
public interface IEntityController<T>
    where T : class, IKubernetesResource<T>
{
    /// <summary>Makes the world match <paramref name="entity"/>; called with the resource as cached, its finalizer set.</summary>
    /// <param name="entity">
    /// The resource, as the cache holds it for everyone: modify nothing of it, its status included, but a copy
    /// (<see cref="KubernetesResources.DeepCopy{T}"/>). With <see cref="EntityRuntimeOptions.FreshRead"/>, it is the pass's own.
    /// </param>
    /// <param name="context">The pass.</param>
    /// <returns>What the pass decided.</returns>
    ValueTask<ReconcileResult> ReconcileAsync(T entity, ReconcileContext context);

    /// <summary>Hears that the resource is gone, once, with its last known state; a failure is retried.</summary>
    /// <param name="last">The resource as last seen.</param>
    /// <param name="context">The pass.</param>
    /// <returns>A task that completes once done.</returns>
    ValueTask DeletedAsync(T last, ReconcileContext context) => default;
}

/// <summary>
/// The application's finalizer of a resource (PLAN L4): its identifier is set on the resource before any other work,
/// and removed once <see cref="FinalizeAsync"/> succeeded. The identifier is the application's (PLAN §3.1, F2).
/// </summary>
/// <typeparam name="T">The resource.</typeparam>
public interface IEntityFinalizer<T>
    where T : class, IKubernetesResource<T>
{
    /// <summary>The finalizer's identifier: <c>example.com/cleanup</c>.</summary>
    string Identifier { get; }

    /// <summary>Identifiers an earlier version used: recognized, and migrated to <see cref="Identifier"/>.</summary>
    IReadOnlyList<string> LegacyIdentifiers => [];

    /// <summary>Cleans up before the resource goes; the finalizer is removed only once this succeeds.</summary>
    /// <param name="entity">The resource, with its deletion timestamp; shared with the cache, as in a pass.</param>
    /// <param name="context">The pass.</param>
    /// <returns>Success, or the failure that keeps the finalizer.</returns>
    ValueTask<ReconcileResult> FinalizeAsync(T entity, ReconcileContext context);
}

/// <summary>
/// One pass of a key: its token (the runtime's stop, the pass's deadline and the leadership's end), its id in the log,
/// and the leadership it runs under. One instance per worker, reused from one pass to the next: keep nothing of it
/// beyond the pass.
/// </summary>
public sealed class ReconcileContext
{
    internal ReconcileContext(KubernetesApi api, ILeadership? leadership, KubernetesLog log)
    {
        Api = api;
        Leadership = leadership;
        Log = log;
    }

    /// <summary>The client.</summary>
    public KubernetesApi Api { get; }

    /// <summary>The leadership the runtime runs under; <see langword="null"/> without election.</summary>
    public ILeadership? Leadership { get; }

    /// <summary>The runtime's log.</summary>
    public KubernetesLog Log { get; }

    /// <summary>The key of the pass.</summary>
    public ResourceKey Key { get; internal set; }

    /// <summary>The pass's number, unique in the process: it names the pass in the log.</summary>
    public long PassId { get; internal set; }

    /// <summary>Cancelled by the runtime's stop, the pass's deadline or the end of the leadership.</summary>
    public CancellationToken CancellationToken { get; internal set; }

    /// <summary>The failpoints of the runtime (<see cref="EntityRuntimeOptions.Failpoints"/>): none by default.</summary>
    public IFailpoints Failpoints { get; internal init; } = Operators.Failpoints.None;

    /// <summary>The term of the leadership; <see langword="null"/> without election.</summary>
    public LeadershipTerm? Term => Leadership?.Term;

    /// <summary>
    /// Checks the leadership again, before an action or a publication (PLAN L4): the window between the check and the
    /// write stays, and the writes to the API carry their preconditions (PLAN invariant 5).
    /// </summary>
    /// <exception cref="OperationCanceledException">The leadership ended, or the pass was cancelled.</exception>
    public void EnsureLeader()
    {
        CancellationToken.ThrowIfCancellationRequested();
        if (Leadership is { IsLeader: false })
        {
            throw new OperationCanceledException("The leadership ended.", Leadership.LeadershipEnded);
        }
    }
}

/// <summary>
/// The gate of a runtime that waits for its resource's schema (PLAN L4): one per runtime instance, never static (PLAN
/// §3.1, F7). <c>CrdInstaller</c> opens it once the CRD is established; open by default.
/// </summary>
public sealed class SchemaGate
{
    private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A gate, open or closed.</summary>
    /// <param name="open">Whether it starts open.</param>
    public SchemaGate(bool open = false)
    {
        if (open)
        {
            _open.TrySetResult();
        }
    }

    /// <summary>Whether the gate is open.</summary>
    public bool IsOpen => _open.Task.IsCompleted;

    /// <summary>Opens the gate.</summary>
    public void Open() => _open.TrySetResult();

    /// <summary>Waits until the gate is open.</summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>A task that completes once open.</returns>
    public Task WaitAsync(CancellationToken cancellationToken = default) => _open.Task.WaitAsync(cancellationToken);

    /// <summary>The options of an informer that starts once the gate is open.</summary>
    internal InformerOptions Before(InformerOptions? options) => (options ?? InformerOptions.Default) with { StartAfter = _open.Task };
}

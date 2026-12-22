using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Operators;

/// <summary>
/// Whether a change of a cache matters: to a child's parent (<c>Owns</c>), or to a reconciler's key
/// (<see cref="CacheEdgeSource{T, TKey}"/>), where it is a predicate on what the reconciler reads, not on what it writes.
/// </summary>
/// <typeparam name="T">The resource.</typeparam>
/// <param name="change">The change.</param>
/// <returns>Whether it matters: the parent is queued, the key woken.</returns>
public delegate bool ResourceChangeFilter<T>(in ResourceChange<T> change)
    where T : class, IKubernetesResource<T>;

/// <summary>How a runtime watches the children it owns. Every label is the application's (PLAN §3.1, F2).</summary>
public sealed record OwnsOptions
{
    /// <summary>The defaults: the cluster, routed by controller reference.</summary>
    public static OwnsOptions Default { get; } = new();

    /// <summary>What is watched: a namespace or the cluster, a selector of the managed children.</summary>
    public InformerOptions Watch { get; init; } = InformerOptions.Default;

    /// <summary>
    /// The label a child without an owner reference carries its parent's uid in: a Secret that outlives its resource, a
    /// StatefulSet's volume claim. <see langword="null"/> (the default): routed by controller reference alone.
    /// </summary>
    public string? OwnerUidLabel { get; init; }

    /// <summary>The label that names the parent's kind, next to <see cref="OwnerUidLabel"/>; checked when set.</summary>
    public string? OwnerKindLabel { get; init; }

    /// <summary>Whether a child's change queues its parent in the urgent lane.</summary>
    public bool Urgent { get; init; }
}

/// <summary>The filters of the children's changes (PLAN L4).</summary>
public static class OwnedChanges
{
    /// <summary>
    /// The default: an addition, a deletion, or a change of what a controller acts on (generation, labels, annotations,
    /// finalizers, deletion); every change of a child without a generation (a ConfigMap, a Secret).
    /// </summary>
    /// <typeparam name="T">The child's resource.</typeparam>
    /// <param name="change">The change.</param>
    /// <returns>Whether it matters.</returns>
    public static bool Default<T>(in ResourceChange<T> change)
        where T : class, IKubernetesResource<T>
        => change.Current.Metadata?.Generation is null || ResourcePredicates.IsSpecChange(change);

    /// <summary>
    /// A pod's: the default, and its phase, readiness, node and disruption signals, which its generation hides (a pod
    /// counts a generation since Kubernetes 1.33, mssql-operator).
    /// </summary>
    /// <param name="change">The change.</param>
    /// <returns>Whether it matters.</returns>
    public static bool Pod(in ResourceChange<V1Pod> change)
    {
        if (ResourcePredicates.IsSpecChange(change) || change.Previous is not { } before)
        {
            return true;
        }
        V1Pod after = change.Current;
        return before.Status?.Phase != after.Status?.Phase
            || before.Spec?.NodeName != after.Spec?.NodeName
            || Condition(before, "Ready") != Condition(after, "Ready")
            || Condition(before, "DisruptionTarget") != Condition(after, "DisruptionTarget");
    }

    private static string? Condition(V1Pod pod, string type)
    {
        if (pod.Status?.Conditions is { } conditions)
        {
            foreach (V1PodCondition condition in conditions)
            {
                if (condition.Type == type)
                {
                    return condition.Status;
                }
            }
        }
        return null;
    }
}

/// <summary>A watch of children that queues their parent (PLAN L4, from mssql-operator's owned-resource watch).</summary>
internal interface IOwnedWatch : IAsyncDisposable
{
    void Start();

    /// <summary>What keeps the children's changes from reaching their parents for now; <see langword="null"/> when nothing does.</summary>
    string? Fault { get; }
}

/// <summary>
/// The children of one type, routed to the parent runtime: by the controller reference (group, kind and uid), or by the
/// owner labels. The informer is the one of the client: one watch per child type, whatever the parents.
/// </summary>
internal sealed class OwnedWatch<TChild, TParent> : IOwnedWatch
    where TChild : class, IKubernetesResource<TChild>
    where TParent : class, IKubernetesResource<TParent>
{
    private const int MaxLeaksTold = 1024;

    private readonly EntityRuntime<TParent> _runtime;
    private readonly KubernetesApi _api;
    private readonly OwnsOptions _options;
    private readonly ResourceChangeFilter<TChild> _matters;
    private readonly KubernetesLog _log;
    private readonly HashSet<string> _leaksTold = new(StringComparer.Ordinal);
    private ResourceInformer<TChild>? _informer;
    private IDisposable? _subscription;

    public OwnedWatch(EntityRuntime<TParent> runtime, KubernetesApi api, OwnsOptions options, ResourceChangeFilter<TChild>? matters, KubernetesLog log)
    {
        _runtime = runtime;
        _api = api;
        _options = options;
        _matters = matters ?? OwnedChanges.Default;
        _log = log;
    }

    public void Start()
    {
        _informer = _api.Informer<TChild>(_options.Watch with { Optional = true });
        _subscription = _informer.Subscribe(OnChange);
    }

    public async ValueTask DisposeAsync()
    {
        _subscription?.Dispose();
        if (_informer is { } informer)
        {
            await informer.DisposeAsync().ConfigureAwait(false);
        }
    }

    public string? Fault => _informer switch
    {
        null => null,
        { IsUnavailable: true } => $"the watch of the owned {TChild.Descriptor.Plural} is refused, or they are not served",
        { IsSynced: false } => $"the watch of the owned {TChild.Descriptor.Plural} has not synced",
        { Unreadable: { Count: > 0 } unreadable } => $"{unreadable.Count} owned {TChild.Descriptor.Plural} do not read ({unreadable[0].Key}: {unreadable[0].Reason})",
        _ => null,
    };

    private void OnChange(in ResourceChange<TChild> change)
    {
        string? uid = ParentOf(change.Current);
        // A child that changes hands concerns the parent that loses it, whatever else changed.
        string? before = change.Previous is { } previous ? ParentOf(previous) : uid;
        bool moved = before != uid;
        if (moved && before is not null)
        {
            Wake(before);
        }
        if (!moved && !_matters(change))
        {
            return;
        }
        if (uid is null)
        {
            Leak(change.Current);
            return;
        }
        Wake(uid);
    }

    private void Wake(string uid)
    {
        if (_runtime.KeyOfUid(uid) is { } key)
        {
            _runtime.Enqueue(key, _options.Urgent);
        }
    }

    private string? ParentOf(TChild child)
    {
        string? uid = OwnerReferences.ControllerUid(child, TParent.Descriptor);
        if (uid is null && _options.OwnerUidLabel is { } uidLabel && child.Metadata?.Labels is { } labels && labels.TryGetValue(uidLabel, out string? labelled)
            && (_options.OwnerKindLabel is not { } kindLabel || (labels.TryGetValue(kindLabel, out string? kind) && kind == TParent.Descriptor.Kind)))
        {
            uid = labelled;
        }
        return uid;
    }

    /// <summary>A child selected as managed that names no parent: it would be watched and never routed.</summary>
    private void Leak(TChild child)
    {
        if (_options.Watch.LabelSelector is null || OwnerReferences.ControllerOf(child) is not null || child.Metadata?.Uid is not { } uid)
        {
            return;
        }
        lock (_leaksTold)
        {
            if (_leaksTold.Count >= MaxLeaksTold || !_leaksTold.Add(uid))
            {
                return;
            }
        }
        _log.Warning($"{TChild.Descriptor.Kind} {child.Metadata.Namespace}/{child.Metadata.Name} is selected as managed by {TParent.Descriptor.Kind} but names no parent (no controller reference, no owner label): it is never routed.");
    }
}

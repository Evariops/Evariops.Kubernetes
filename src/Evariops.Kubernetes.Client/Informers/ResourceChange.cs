namespace Evariops.Kubernetes;

/// <summary>What happened to an object in an informer's cache.</summary>
public enum ResourceChangeKind
{
    /// <summary>The object appeared in the cache.</summary>
    Added,

    /// <summary>The object changed: a new <c>resourceVersion</c>.</summary>
    Updated,

    /// <summary>The object left the cache: deleted, no longer selected, or found missing when listing again.</summary>
    Deleted,
}

/// <summary>A change of the cache, given to subscribers by reference (PLAN ALLOC-7): nothing is copied per event.</summary>
/// <typeparam name="T">The resource.</typeparam>
public readonly struct ResourceChange<T>
    where T : class, IKubernetesResource<T>
{
    internal ResourceChange(ResourceChangeKind kind, ResourceKey key, T? previous, T current, bool missed)
    {
        Kind = kind;
        Key = key;
        Previous = previous;
        Current = current;
        IsMissedDeletion = missed;
    }

    /// <summary>What happened.</summary>
    public ResourceChangeKind Kind { get; }

    /// <summary>The object's namespace and name.</summary>
    public ResourceKey Key { get; }

    /// <summary>The state before, for an update.</summary>
    public T? Previous { get; }

    /// <summary>The state now; for a deletion, the last state known.</summary>
    public T Current { get; }

    /// <summary>
    /// Whether this deletion was found after a gap, by listing again or by another object under its name, rather than
    /// seen: <see cref="Current"/> is then the last state the cache knew, possibly older than the object's last.
    /// </summary>
    public bool IsMissedDeletion { get; }
}

/// <summary>Receives the changes of an informer's cache, on the informer's own flow: it should be quick.</summary>
/// <typeparam name="T">The resource.</typeparam>
/// <param name="change">The change.</param>
public delegate void ResourceChangeHandler<T>(in ResourceChange<T> change)
    where T : class, IKubernetesResource<T>;

/// <summary>Tests of what changed between two states of an object.</summary>
public static class ResourcePredicates
{
    /// <summary>
    /// Whether a change concerns what a controller acts on (PLAN L2, <c>SpecChange</c>): the generation (the spec, for
    /// resources that count it), labels, annotations, finalizers or the deletion timestamp; or another object under the
    /// same name (its <c>uid</c>), whose generation starts again at one. A status-only change is not one.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="change">The change.</param>
    /// <returns>Whether it is a spec change; always for an addition or a deletion.</returns>
    public static bool IsSpecChange<T>(in ResourceChange<T> change)
        where T : class, IKubernetesResource<T>
    {
        if (change.Kind != ResourceChangeKind.Updated || change.Previous is null)
        {
            return true;
        }
        Models.V1ObjectMeta? before = change.Previous.Metadata;
        Models.V1ObjectMeta? after = change.Current.Metadata;
        if (before is null || after is null)
        {
            return true;
        }
        return before.Generation != after.Generation
            || before.Uid != after.Uid
            || before.DeletionTimestamp != after.DeletionTimestamp
            || !SameMap(before.Labels, after.Labels)
            || !SameMap(before.Annotations, after.Annotations)
            || !SameList(before.Finalizers, after.Finalizers);
    }

    private static bool SameMap(Dictionary<string, string>? a, Dictionary<string, string>? b)
    {
        if (a is null || a.Count == 0)
        {
            return b is null || b.Count == 0;
        }
        if (b is null || a.Count != b.Count)
        {
            return false;
        }
        foreach (KeyValuePair<string, string> pair in a)
        {
            if (!b.TryGetValue(pair.Key, out string? value) || !string.Equals(value, pair.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool SameList(List<string>? a, List<string>? b)
    {
        if (a is null || a.Count == 0)
        {
            return b is null || b.Count == 0;
        }
        if (b is null || a.Count != b.Count)
        {
            return false;
        }
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }
}

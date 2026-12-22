using System.Diagnostics.CodeAnalysis;
using Evariops.Kubernetes.Internal;

namespace Evariops.Kubernetes;

/// <summary>
/// A cache of a resource's objects kept up to date by a list and a watch, and the changes it sees given to its
/// subscribers (PLAN L2). One list, one watch and one cache per (resource, scope, selectors) and per <see
/// cref="KubernetesApi"/>: each caller of <see cref="KubernetesApi.Informer{T}"/> holds a share of its own, with its
/// subscriptions and its indexes, and the last <see cref="DisposeAsync"/> stops the watch.
/// </summary>
/// <remarks>
/// <para>The watch resumes from the last version it saw, whatever ended it: a rotation by the server, a lost connection,
/// or a silent one (three bookmark intervals without a byte). Only a version the API server no longer knows (410), or
/// does not know yet (an etcd restored), lists again: the list is then the state, and the objects that went away
/// meanwhile are found by difference and reported with their last known state.</para>
/// <para>Only real changes reach the subscribers: an event older than the cached object is ignored (an API server that
/// replays its state as ADDED after a reconnection included), and the deletion of an old incarnation (another
/// <c>uid</c>) leaves the new one. An object deleted and created again while nothing watched is a deletion, then an
/// addition. A subscriber that throws is logged and isolated from the others.</para>
/// <para>An object whose fields do not fit <typeparamref name="T"/> is left out of the cache, or stays there as it last
/// read (<see cref="Unreadable"/>); the others are not held up by it. A resource refused or not served (403, 404) is
/// asked for again, at most every 30 s (<see cref="IsUnavailable"/>).</para>
/// </remarks>
/// <typeparam name="T">The resource.</typeparam>
public sealed class ResourceInformer<T> : IAsyncDisposable
    where T : class, IKubernetesResource<T>
{
    private readonly KubernetesApi _api;
    private readonly InformerCore<T> _core;
    private readonly Lock _gate = new();
    private readonly List<ResourceChangeHandler<T>> _handlers = [];
    private readonly Dictionary<string, ResourceIndex<T>> _indexes = new(StringComparer.Ordinal);
    private bool _released;

    internal ResourceInformer(KubernetesApi api, InformerCore<T> core, InformerOptions options)
    {
        _api = api;
        _core = core;
        Options = options;
    }

    /// <summary>What this caller asked for; how it is listed is the choice of the first one.</summary>
    public InformerOptions Options { get; }

    /// <summary>Whether the first list has completed: the cache holds every object that reads. False once disposed: the cache is no longer kept.</summary>
    public bool IsSynced => !Volatile.Read(ref _released) && _core.IsSynced;

    /// <summary>
    /// Whether the API server refuses the resource, or does not serve it, for now (403, 404): the cache stays as it was,
    /// and the informer asks again, at most every 30 s.
    /// </summary>
    public bool IsUnavailable => _core.Refusal is not null;

    /// <summary>Whether the watch is open now; between two watches, the cache may miss changes, which come once it resumes.</summary>
    public bool IsWatching => !Volatile.Read(ref _released) && _core.IsWatching;

    /// <summary>When the informer last heard from the API server (an event or a bookmark); <see langword="null"/> before.</summary>
    public DateTimeOffset? LastObservedAt => _core.LastObservedAt;

    /// <summary>The version the cache has reached.</summary>
    public string? ResourceVersion => _core.ResourceVersion;

    /// <summary>The number of objects in the cache.</summary>
    public int Count => _core.Count;

    /// <summary>
    /// The objects that do not read as <typeparamref name="T"/>: a field of another type than the model's, which a CRD
    /// changed or never checked. Each is logged as an error, once per version, and counted by a gauge.
    /// </summary>
    /// <returns>A copy.</returns>
    public IReadOnlyList<UnreadableResource> Unreadable => _core.Unreadable();

    /// <summary>How long, in all, the informer has watched, as far as it can answer for.</summary>
    internal TimeSpan SeenFor => _core.SeenFor;

    /// <summary>Waits until the first list has completed.</summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>A task that completes once synced.</returns>
    /// <exception cref="InvalidOperationException">The resource is <see cref="InformerOptions.Optional"/> and unavailable for now: the informer goes on asking, and <see cref="IsSynced"/> tells when it is served.</exception>
    /// <exception cref="ObjectDisposedException">The informer was disposed.</exception>
    public async Task WaitForSyncAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _released), this);
        if (!Options.Optional)
        {
            await _core.Synced.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        await _core.Settled.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!_core.IsSynced && _core.Refusal is { } refusal)
        {
            throw new InvalidOperationException($"{T.Descriptor} is unavailable: {refusal.Message}", refusal);
        }
    }

    /// <summary>An object of the cache, without a request.</summary>
    /// <param name="ns">The namespace; <see langword="null"/> for a cluster-scoped resource.</param>
    /// <param name="name">The name.</param>
    /// <param name="value">The object, shared: treat it as read-only.</param>
    /// <returns>Whether the cache holds it.</returns>
    public bool TryGet(string? ns, string name, [NotNullWhen(true)] out T? value)
        => _core.TryGet(new ResourceKey(string.IsNullOrEmpty(ns) ? null : ns, name), out value);

    /// <summary>A copy of the cache's objects, made on demand (PLAN ALLOC-7): the objects are shared, treat them as read-only.</summary>
    /// <returns>The objects.</returns>
    public List<T> Snapshot() => _core.Snapshot();

    /// <summary>
    /// Receives the changes from now on, after the objects already in the cache, each given as
    /// <see cref="ResourceChangeKind.Added"/>, so that a late subscriber misses nothing.
    /// </summary>
    /// <param name="handler">The handler, called on the informer's flow.</param>
    /// <returns>Disposed, the handler receives nothing more; the disposal of the informer does it too.</returns>
    public IDisposable Subscribe(ResourceChangeHandler<T> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_released, this);
            _handlers.Add(handler);
        }
        // Outside the lock: the handler runs, and may use this informer.
        _core.Subscribe(handler);
        if (Volatile.Read(ref _released))
        {
            _core.Unsubscribe(handler);
        }
        return new Subscription(this, handler);
    }

    /// <summary>Adds a named index, built from the cache and then kept up to date by difference. Its name is this caller's own.</summary>
    /// <param name="name">The index's name.</param>
    /// <param name="indexer">The keys of an object in the index: its node, its owner's uid, a label's value.</param>
    public void AddIndex(string name, ResourceIndexer<T> indexer)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(indexer);
        var index = new ResourceIndex<T>(name, indexer);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_released, this);
            if (!_indexes.TryAdd(name, index))
            {
                throw new InvalidOperationException($"The informer of {T.Descriptor} already has an index named '{name}'.");
            }
        }
        _core.AddIndex(index);
        if (Volatile.Read(ref _released))
        {
            _core.RemoveIndex(index);
        }
    }

    /// <summary>The objects an index files under a key, from the cache.</summary>
    /// <param name="name">The index's name.</param>
    /// <param name="key">The key: a node's name, an owner's uid.</param>
    /// <returns>The objects; empty when there is none.</returns>
    public List<T> GetByIndex(string name, string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        ResourceIndex<T>? index;
        lock (_gate)
        {
            if (!_indexes.TryGetValue(name, out index))
            {
                throw new KeyNotFoundException($"The informer of {T.Descriptor} has no index named '{name}'.");
            }
        }
        return _core.GetByIndex(index, key);
    }

    /// <summary>Releases this caller's share, with its subscriptions and its indexes, once however many times it is called; the last share stops the watch.</summary>
    /// <returns>A task that completes once stopped, when it was the last.</returns>
    public async ValueTask DisposeAsync()
    {
        ResourceChangeHandler<T>[] handlers;
        ResourceIndex<T>[] indexes;
        lock (_gate)
        {
            if (_released)
            {
                return;
            }
            Volatile.Write(ref _released, true);
            handlers = [.. _handlers];
            _handlers.Clear();
            indexes = [.. _indexes.Values];
        }
        foreach (ResourceChangeHandler<T> handler in handlers)
        {
            _core.Unsubscribe(handler);
        }
        foreach (ResourceIndex<T> index in indexes)
        {
            _core.RemoveIndex(index);
        }
        await _api.ReleaseAsync(_core).ConfigureAwait(false);
    }

    private void Unsubscribe(ResourceChangeHandler<T> handler)
    {
        lock (_gate)
        {
            if (!_handlers.Remove(handler))
            {
                return;
            }
        }
        _core.Unsubscribe(handler);
    }

    private sealed class Subscription(ResourceInformer<T> informer, ResourceChangeHandler<T> handler) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                informer.Unsubscribe(handler);
            }
        }
    }
}

/// <summary>An object of an informer's scope that does not read as its type (<see cref="ResourceInformer{T}.Unreadable"/>).</summary>
/// <param name="Key">Its namespace and name.</param>
/// <param name="ResourceVersion">The version that does not read.</param>
/// <param name="Reason">Why, with the JSON path at fault.</param>
public sealed record UnreadableResource(ResourceKey Key, string? ResourceVersion, string Reason);

/// <summary>The keys under which an index files an object, written into a list the informer reuses.</summary>
/// <typeparam name="T">The resource.</typeparam>
/// <param name="resource">The object.</param>
/// <param name="keys">The keys to add.</param>
public delegate void ResourceIndexer<T>(T resource, List<string> keys)
    where T : class, IKubernetesResource<T>;

/// <summary>Indexers for the usual questions: an object's node, its owners, a label's value.</summary>
public static class ResourceIndexers
{
    /// <summary>The value of a label.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="label">The label's key.</param>
    /// <returns>The indexer.</returns>
    public static ResourceIndexer<T> ByLabel<T>(string label)
        where T : class, IKubernetesResource<T>
    {
        ArgumentException.ThrowIfNullOrEmpty(label);
        return (resource, keys) =>
        {
            if (resource.Metadata?.Labels is { } labels && labels.TryGetValue(label, out string? value))
            {
                keys.Add(value);
            }
        };
    }

    /// <summary>The <c>uid</c> of each owner: the objects a controller owns, by their owner.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <returns>The indexer.</returns>
    public static ResourceIndexer<T> ByOwnerUid<T>()
        where T : class, IKubernetesResource<T>
        => static (resource, keys) =>
        {
            if (resource.Metadata?.OwnerReferences is { } owners)
            {
                foreach (Models.V1OwnerReference owner in owners)
                {
                    if (owner.Uid is { Length: > 0 } uid)
                    {
                        keys.Add(uid);
                    }
                }
            }
        };

    /// <summary>A field of the object: a pod's node (<c>pod => pod.Spec?.NodeName</c>).</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="field">The field; <see langword="null"/> files nothing.</param>
    /// <returns>The indexer.</returns>
    public static ResourceIndexer<T> ByField<T>(Func<T, string?> field)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(field);
        return (resource, keys) =>
        {
            if (field(resource) is { } value)
            {
                keys.Add(value);
            }
        };
    }
}

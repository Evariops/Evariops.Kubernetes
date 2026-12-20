using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Internal;

namespace Evariops.Kubernetes;

/// <summary>
/// A cache of a resource's objects kept up to date by a list and a watch, and the changes it sees given to its
/// subscribers (PLAN L2). One per (resource, scope, selectors) and per <see cref="KubernetesApi"/>:
/// <see cref="KubernetesApi.Informer{T}"/> shares it, and the last <see cref="DisposeAsync"/> stops it.
/// </summary>
/// <remarks>
/// <para>The watch resumes from the last version it saw after a bookmark, a rotation by the server or a silent
/// connection (three bookmark intervals without a byte), without listing again; only a 410 lists again, and the objects
/// that went away meanwhile are found by difference and reported with their last known state.</para>
/// <para>Only real changes reach the subscribers: an event older than the cached object is ignored (an API server that
/// replays its state as ADDED after a reconnection included), and the deletion of an old incarnation (another
/// <c>uid</c>) leaves the new one. A subscriber that throws is logged and isolated from the others.</para>
/// </remarks>
/// <typeparam name="T">The resource.</typeparam>
public sealed class ResourceInformer<T> : IAsyncDisposable, IStoppable, IInformerHealth
    where T : class, IKubernetesResource<T>
{
    private readonly KubernetesApi _api;
    private readonly InformerKey _key;
    private readonly ConcurrentDictionary<ResourceKey, T> _items = new();
    private readonly Dictionary<string, ResourceIndex<T>> _indexes = new(StringComparer.Ordinal);
    private readonly Lock _changes = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _synced = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ResourceChangeHandler<T>[] _subscribers = [];
    private Task? _loop;
    private int _references;
    private string? _version;
    private long _lastObserved;
    private bool _streamedRefused;
    private int _failures;
    private volatile bool _unavailable;

    internal ResourceInformer(KubernetesApi api, InformerOptions options, InformerKey key)
    {
        _api = api;
        Options = options;
        _key = key;
    }

    /// <summary>What the informer watches, and how.</summary>
    public InformerOptions Options { get; }

    /// <summary>Whether the first list has completed: the cache holds every object.</summary>
    public bool IsSynced => _synced.Task.IsCompletedSuccessfully;

    /// <summary>Whether an optional informer stopped on a 404 or a 403 (<see cref="InformerOptions.Optional"/>).</summary>
    public bool IsUnavailable => _unavailable;

    /// <summary>When the informer last heard from the API server (an event or a bookmark); <see langword="null"/> before.</summary>
    public DateTimeOffset? LastObservedAt
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastObserved);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>The version the cache has reached.</summary>
    public string? ResourceVersion => Volatile.Read(ref _version);

    /// <summary>The number of objects in the cache.</summary>
    public int Count => _items.Count;

    /// <summary>Waits until the first list has completed.</summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>A task that completes once synced.</returns>
    /// <exception cref="InvalidOperationException">An optional informer found its resource unavailable.</exception>
    public Task WaitForSyncAsync(CancellationToken cancellationToken = default) => _synced.Task.WaitAsync(cancellationToken);

    /// <summary>An object of the cache, without a request.</summary>
    /// <param name="ns">The namespace; <see langword="null"/> for a cluster-scoped resource.</param>
    /// <param name="name">The name.</param>
    /// <param name="value">The object, shared: treat it as read-only.</param>
    /// <returns>Whether the cache holds it.</returns>
    public bool TryGet(string? ns, string name, [NotNullWhen(true)] out T? value)
        => _items.TryGetValue(new ResourceKey(string.IsNullOrEmpty(ns) ? null : ns, name), out value);

    /// <summary>A copy of the cache's objects, made on demand (PLAN ALLOC-7): the objects are shared, treat them as read-only.</summary>
    /// <returns>The objects.</returns>
    public List<T> Snapshot()
    {
        var items = new List<T>(_items.Count);
        foreach (KeyValuePair<ResourceKey, T> pair in _items)
        {
            items.Add(pair.Value);
        }
        return items;
    }

    /// <summary>
    /// Receives the changes from now on, after the objects already in the cache, each given as
    /// <see cref="ResourceChangeKind.Added"/>, so that a late subscriber misses nothing.
    /// </summary>
    /// <param name="handler">The handler, called on the informer's flow.</param>
    /// <returns>Disposed, the handler receives nothing more.</returns>
    public IDisposable Subscribe(ResourceChangeHandler<T> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_changes)
        {
            foreach (KeyValuePair<ResourceKey, T> pair in _items)
            {
                var change = new ResourceChange<T>(ResourceChangeKind.Added, pair.Key, null, pair.Value, false);
                Deliver(handler, change);
            }
            _subscribers = [.. _subscribers, handler];
        }
        return new Subscription(this, handler);
    }

    /// <summary>Adds a named index, built from the cache and then kept up to date by difference.</summary>
    /// <param name="name">The index's name.</param>
    /// <param name="indexer">The keys of an object in the index: its node, its owner's uid, a label's value.</param>
    public void AddIndex(string name, ResourceIndexer<T> indexer)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(indexer);
        lock (_changes)
        {
            if (_indexes.ContainsKey(name))
            {
                throw new InvalidOperationException($"The informer of {T.Descriptor} already has an index named '{name}'.");
            }
            var index = new ResourceIndex<T>(indexer);
            foreach (KeyValuePair<ResourceKey, T> pair in _items)
            {
                index.Update(pair.Key, pair.Value);
            }
            _indexes.Add(name, index);
        }
    }

    /// <summary>The objects an index files under a key, from the cache.</summary>
    /// <param name="name">The index's name.</param>
    /// <param name="key">The key: a node's name, an owner's uid.</param>
    /// <returns>The objects; empty when there is none.</returns>
    public List<T> GetByIndex(string name, string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var found = new List<T>();
        lock (_changes)
        {
            if (!_indexes.TryGetValue(name, out ResourceIndex<T>? index))
            {
                throw new KeyNotFoundException($"The informer of {T.Descriptor} has no index named '{name}'.");
            }
            foreach (ResourceKey item in index.Get(key))
            {
                if (_items.TryGetValue(item, out T? value))
                {
                    found.Add(value);
                }
            }
        }
        return found;
    }

    /// <summary>Releases this holder's share; the last one stops the informer.</summary>
    /// <returns>A task that completes once stopped, when it was the last.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Decrement(ref _references) > 0)
        {
            return;
        }
        _api.Forget(_key, this);
        await StopAsync().ConfigureAwait(false);
    }

    internal void AddReference() => Interlocked.Increment(ref _references);

    string IInformerHealth.Resource => T.Descriptor.ToString();

    TimeSpan? IInformerHealth.SinceLastObserved => LastObservedAt is { } at ? _api.Options.TimeProvider.GetUtcNow() - at : null;

    internal void Start()
    {
        KubernetesTelemetry.Track(this);
        _loop = Task.Run(() => RunAsync(_stop.Token));
    }

    /// <summary>Stops the informer, whoever still shares it.</summary>
    /// <returns>A task that completes once stopped.</returns>
    async Task IStoppable.StopAsync() => await StopAsync().ConfigureAwait(false);

    internal async Task StopAsync()
    {
        if (!_stop.IsCancellationRequested)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }
        if (_loop is { } loop)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                // The stop asked for just above.
            }
        }
        KubernetesTelemetry.Untrack(this);
        _synced.TrySetCanceled();
    }

    private async Task RunAsync(CancellationToken stop)
    {
        bool relist = true;
        while (!stop.IsCancellationRequested)
        {
            long started = _api.Options.TimeProvider.GetTimestamp();
            int events = 0;
            try
            {
                if (relist)
                {
                    if (Options.ListMode == InformerListMode.Streamed && !_streamedRefused)
                    {
                        events = await WatchAsync(streamedList: true, stop).ConfigureAwait(false);
                    }
                    else
                    {
                        await ListAsync(stop).ConfigureAwait(false);
                        events = await WatchAsync(streamedList: false, stop).ConfigureAwait(false);
                    }
                    relist = false;
                }
                else
                {
                    events = await WatchAsync(streamedList: false, stop).ConfigureAwait(false);
                }
                // A clean end: the server's rotation, or the watchdog. A watch that ends at once with nothing, again and
                // again, is a hot loop: it waits like a failure.
                if (events == 0 && _api.Options.TimeProvider.GetElapsedTime(started) < TimeSpan.FromSeconds(1))
                {
                    await FailedAsync(null, stop).ConfigureAwait(false);
                }
                else
                {
                    _failures = 0;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (GoneException)
            {
                relist = true;
                Relisting();
            }
            catch (KubernetesApiException exception) when (exception.IsGone)
            {
                relist = true;
                Relisting();
            }
            catch (KubernetesApiException exception) when (relist && Options.ListMode == InformerListMode.Streamed && !_streamedRefused
                && exception.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.UnprocessableEntity)
            {
                _streamedRefused = true;
                _api.Log.Information($"The API server refuses a streamed list of {T.Descriptor} ({(int)exception.StatusCode}): listing page by page.");
            }
            catch (KubernetesApiException exception) when (Options.Optional && (exception.IsNotFound || exception.IsForbidden))
            {
                _unavailable = true;
                _api.Log.Information($"The informer of {T.Descriptor} stops: {(int)exception.StatusCode} {exception.Reason}, and the resource is optional.");
                _synced.TrySetException(new InvalidOperationException($"{T.Descriptor} is unavailable: {exception.Message}", exception));
                return;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stop.IsCancellationRequested)
            {
                await FailedAsync(exception, stop).ConfigureAwait(false);
            }
        }
    }

    private async Task FailedAsync(Exception? exception, CancellationToken stop)
    {
        _failures++;
        TimeSpan delay = Backoff.Delay(_failures - 1, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(30));
        string reason = exception is null ? "the watch ended at once" : exception.GetType().FullName + ": " + exception.Message;
        if (_failures >= Options.WarnAfterFailures)
        {
            _api.Log.Warning($"The informer of {T.Descriptor} failed {_failures} times in a row ({reason}); trying again in {delay.TotalMilliseconds:0} ms.");
        }
        else
        {
            _api.Log.Debug($"The informer of {T.Descriptor} failed ({reason}); trying again in {delay.TotalMilliseconds:0} ms.");
        }
        try
        {
            await Task.Delay(delay, _api.Options.TimeProvider, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    private void Relisting()
    {
        _api.Log.Information($"The watch of {T.Descriptor} is too old (410): listing again.");
        KubernetesTelemetry.InformerRelists.Add(1, new TagList { { "k8s.resource", T.Descriptor.Plural } });
    }

    private async Task ListAsync(CancellationToken stop)
    {
        var options = new ListOptions { LabelSelector = Options.LabelSelector, FieldSelector = Options.FieldSelector, Limit = Options.PageSize };
        KubernetesList<T> list = await _api.ListAllAsync<T>(Options.Namespace, options, stop).ConfigureAwait(false);
        lock (_changes)
        {
            var seen = new HashSet<ResourceKey>();
            foreach (T item in list.Items)
            {
                seen.Add(Upsert(item));
            }
            RemoveUnseen(seen);
            Volatile.Write(ref _version, list.Metadata?.ResourceVersion);
        }
        Observed();
        _synced.TrySetResult();
    }

    /// <summary>One watch, until it ends; returns the number of events received.</summary>
    private async Task<int> WatchAsync(bool streamedList, CancellationToken stop)
    {
        TimeProvider time = _api.Options.TimeProvider;
        TimeSpan silence = Options.BookmarkInterval * 3;
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(stop);
        // The watchdog: three bookmark intervals without a byte cancel this watch, which resumes from the last version.
        using ITimer watchdog = time.CreateTimer(static state => ((CancellationTokenSource)state!).Cancel(), watch, silence, Timeout.InfiniteTimeSpan);
        var options = new WatchOptions
        {
            LabelSelector = Options.LabelSelector,
            FieldSelector = Options.FieldSelector,
            ResourceVersion = streamedList ? null : Volatile.Read(ref _version),
            SendInitialEvents = streamedList,
            Timeout = TimeSpan.FromMinutes(5 + (Random.Shared.NextDouble() * 5)),
        };
        HashSet<ResourceKey>? seen = streamedList ? [] : null;
        int count = 0;
        try
        {
            await foreach (WatchEvent<T> next in _api.WatchAsync<T>(Options.Namespace, options, watch.Token).ConfigureAwait(false))
            {
                count++;
                watchdog.Change(silence, Timeout.InfiniteTimeSpan);
                Apply(next, seen);
                if (seen is not null && next.IsInitialEventsEnd)
                {
                    lock (_changes)
                    {
                        RemoveUnseen(seen);
                    }
                    seen = null;
                    _synced.TrySetResult();
                }
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            _api.Log.Information($"The watch of {T.Descriptor} was silent for {silence.TotalSeconds:0} s: resuming from {Volatile.Read(ref _version)}.");
            if (seen is not null)
            {
                throw new GoneException(); // a streamed list cut short lists again
            }
        }
        if (seen is not null)
        {
            throw new GoneException(); // ended before the end of its initial events: list again
        }
        return count;
    }

    internal void Apply(in WatchEvent<T> next, HashSet<ResourceKey>? seen)
    {
        switch (next.Type)
        {
            case WatchEventType.Added:
            case WatchEventType.Modified:
                lock (_changes)
                {
                    ResourceKey key = Upsert(next.Object!);
                    seen?.Add(key);
                    Volatile.Write(ref _version, next.ResourceVersion ?? _version);
                }
                break;
            case WatchEventType.Deleted:
                lock (_changes)
                {
                    Remove(next.Object!, missed: false);
                    Volatile.Write(ref _version, next.ResourceVersion ?? _version);
                }
                break;
            case WatchEventType.Bookmark:
                Volatile.Write(ref _version, next.ResourceVersion ?? _version);
                break;
            case WatchEventType.Error:
                if (next.IsGone)
                {
                    throw new GoneException();
                }
                throw new KubernetesApiException($"The watch of {T.Descriptor} ended with an error: {next.Status?.Message}",
                    (System.Net.HttpStatusCode)(next.Status?.Code ?? 500), next.Status);
        }
        Observed();
    }

    private void Observed() => Interlocked.Exchange(ref _lastObserved, _api.Options.TimeProvider.GetUtcNow().UtcTicks);

    /// <summary>Puts an object in the cache if it is new or newer, and tells the subscribers. Under the lock.</summary>
    private ResourceKey Upsert(T item)
    {
        if (!Options.KeepManagedFields && item.Metadata is { } metadata)
        {
            metadata.ManagedFields = null;
        }
        ResourceKey key = ResourceKey.Of(item);
        if (_items.TryGetValue(key, out T? cached))
        {
            if (SameIncarnation(cached, item) && !IsNewer(item.Metadata?.ResourceVersion, cached.Metadata?.ResourceVersion))
            {
                return key; // the same version, or an older one: nothing changed
            }
            _items[key] = item;
            UpdateIndexes(key, item);
            Notify(new ResourceChange<T>(ResourceChangeKind.Updated, key, cached, item, false));
        }
        else
        {
            _items[key] = item;
            UpdateIndexes(key, item);
            Notify(new ResourceChange<T>(ResourceChangeKind.Added, key, null, item, false));
        }
        return key;
    }

    /// <summary>Takes an object out of the cache, unless the deletion is of another incarnation. Under the lock.</summary>
    private void Remove(T item, bool missed)
    {
        ResourceKey key = ResourceKey.Of(item);
        if (!_items.TryGetValue(key, out T? cached) || !SameIncarnation(cached, item))
        {
            return;
        }
        _items.TryRemove(key, out _);
        foreach (ResourceIndex<T> index in _indexes.Values)
        {
            index.Remove(key);
        }
        Notify(new ResourceChange<T>(ResourceChangeKind.Deleted, key, null, item, missed));
    }

    /// <summary>The objects a new list no longer holds went away during the gap: deleted, with their last known state.</summary>
    private void RemoveUnseen(HashSet<ResourceKey> seen)
    {
        List<T>? gone = null;
        foreach (KeyValuePair<ResourceKey, T> pair in _items)
        {
            if (!seen.Contains(pair.Key))
            {
                (gone ??= []).Add(pair.Value);
            }
        }
        if (gone is null)
        {
            return;
        }
        foreach (T item in gone)
        {
            Remove(item, missed: true);
        }
    }

    private void UpdateIndexes(ResourceKey key, T item)
    {
        foreach (KeyValuePair<string, ResourceIndex<T>> index in _indexes)
        {
            try
            {
                index.Value.Update(key, item);
            }
            catch (Exception exception)
            {
                // An indexer that throws would stop the cache on this event forever: the object goes unindexed instead.
                index.Value.Remove(key);
                _api.Log.Error($"The index '{index.Key}' of {T.Descriptor} failed on {key}.", exception);
            }
        }
    }

    private static bool SameIncarnation(T a, T b)
        => a.Metadata?.Uid is not { Length: > 0 } left || b.Metadata?.Uid is not { Length: > 0 } right || left == right;

    // Resource versions are opaque, but etcd's are increasing integers: when both read as numbers, an older event is
    // recognized and ignored; otherwise any different version is a change.
    private static bool IsNewer(string? candidate, string? current)
    {
        if (candidate == current)
        {
            return false;
        }
        if (ulong.TryParse(candidate, NumberStyles.None, CultureInfo.InvariantCulture, out ulong a)
            && ulong.TryParse(current, NumberStyles.None, CultureInfo.InvariantCulture, out ulong b))
        {
            return a > b;
        }
        return true;
    }

    private void Notify(in ResourceChange<T> change)
    {
        foreach (ResourceChangeHandler<T> handler in _subscribers)
        {
            Deliver(handler, change);
        }
    }

    private void Deliver(ResourceChangeHandler<T> handler, in ResourceChange<T> change)
    {
        try
        {
            handler(change);
        }
        catch (Exception exception)
        {
            // Isolated: the other subscribers, and the cache, go on.
            _api.Log.Error($"A subscriber of {T.Descriptor} failed on {change.Kind} {change.Key}.", exception);
        }
    }

    private void Unsubscribe(ResourceChangeHandler<T> handler)
    {
        lock (_changes)
        {
            int at = Array.IndexOf(_subscribers, handler);
            if (at >= 0)
            {
                ResourceChangeHandler<T>[] next = new ResourceChangeHandler<T>[_subscribers.Length - 1];
                Array.Copy(_subscribers, 0, next, 0, at);
                Array.Copy(_subscribers, at + 1, next, at, _subscribers.Length - at - 1);
                _subscribers = next;
            }
        }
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

    /// <summary>The watch's version is gone (410): list again.</summary>
    private sealed class GoneException : Exception;
}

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

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes;

/// <summary>
/// The list, the watch and the cache behind the <see cref="ResourceInformer{T}"/> of every caller that asked for the
/// same scope. It runs from the first share to the last, and never gives up: a resource refused or not served is asked
/// for again, at most every 30 s.
/// </summary>
internal sealed class InformerCore<T> : IInformerCore, IInformerHealth
    where T : class, IKubernetesResource<T>
{
    /// <summary>A watch that lived this long worked: what ended it is not one more failure in a row.</summary>
    private static readonly TimeSpan Lived = TimeSpan.FromSeconds(10);

    private readonly KubernetesApi _api;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<ResourceKey, T> _items = new();
    private readonly Lock _changes = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _synced = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ResourceIndex<T>[] _indexes = [];
    private ResourceChangeHandler<T>[] _subscribers = [];
    private Dictionary<ResourceKey, UnreadableResource>? _unreadable;
    private Task? _loop;
    private string? _version;
    private long _lastObserved;
    private bool _relist = true;
    private bool _streamedRefused;
    private int _failures;
    private volatile bool _stopped;
    private volatile bool _required;
    private volatile KubernetesApiException? _refusal;

    // What the watch has seen, in time: see SeenFor.
    private readonly Lock _seeing = new();
    private TimeSpan _seenBefore;
    private TimeSpan _doubt;
    private long _openedAt;
    private long _heardAt;
    private bool _open;
    private bool _worked;

    public InformerCore(KubernetesApi api, InformerOptions options, InformerKey key)
    {
        _api = api;
        _time = api.Options.TimeProvider;
        Options = options;
        Key = key;
    }

    public InformerOptions Options { get; }

    public InformerKey Key { get; }

    /// <summary>The shares, counted under the client's lock.</summary>
    public int References { get; set; }

    public bool IsSynced => !_stopped && _synced.Task.IsCompletedSuccessfully;

    /// <summary>Completes once synced; cancelled when the informer stops first.</summary>
    public Task Synced => _synced.Task;

    /// <summary>Completes once synced, or refused (<see cref="Refusal"/>).</summary>
    public Task Settled => _settled.Task;

    /// <summary>The 403 or 404 the API server answers for now.</summary>
    public KubernetesApiException? Refusal => _refusal;

    public bool IsWatching
    {
        get
        {
            lock (_seeing)
            {
                return _open;
            }
        }
    }

    public DateTimeOffset? LastObservedAt
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastObserved);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    public string? ResourceVersion => Volatile.Read(ref _version);

    public int Count => _items.Count;

    string IInformerHealth.Resource => T.Descriptor.ToString();

    TimeSpan? IInformerHealth.SinceLastObserved => LastObservedAt is { } at ? _time.GetUtcNow() - at : null;

    int IInformerHealth.Unreadable
    {
        get
        {
            lock (_changes)
            {
                return _unreadable?.Count ?? 0;
            }
        }
    }

    /// <summary>
    /// How long, in all, this informer has been watching, up to the last instant it can answer for: the time between two
    /// events of an object, on this clock, is time without a change; a watch that is down adds nothing. An open watch
    /// answers for now less the time a dead connection takes to be found out, or for the last event or bookmark.
    /// </summary>
    public TimeSpan SeenFor
    {
        get
        {
            lock (_seeing)
            {
                return _open ? _seenBefore + Seen() : _seenBefore;
            }
        }
    }

    /// <summary>Whether a caller needs the resource: its refusal is then worth a warning.</summary>
    public void Require() => _required = true;

    public bool TryGet(ResourceKey key, [NotNullWhen(true)] out T? value) => _items.TryGetValue(key, out value);

    public List<T> Snapshot()
    {
        var items = new List<T>(_items.Count);
        foreach (KeyValuePair<ResourceKey, T> pair in _items)
        {
            items.Add(pair.Value);
        }
        return items;
    }

    public List<UnreadableResource> Unreadable()
    {
        lock (_changes)
        {
            return _unreadable is null ? [] : [.. _unreadable.Values];
        }
    }

    public void Subscribe(ResourceChangeHandler<T> handler)
    {
        lock (_changes)
        {
            foreach (KeyValuePair<ResourceKey, T> pair in _items)
            {
                var change = new ResourceChange<T>(ResourceChangeKind.Added, pair.Key, null, pair.Value, false);
                Deliver(handler, change);
            }
            _subscribers = [.. _subscribers, handler];
        }
    }

    public void Unsubscribe(ResourceChangeHandler<T> handler)
    {
        lock (_changes)
        {
            _subscribers = Without(_subscribers, handler);
        }
    }

    /// <summary>Adds an index, built from the cache and then kept up to date.</summary>
    public void AddIndex(ResourceIndex<T> index)
    {
        lock (_changes)
        {
            foreach (KeyValuePair<ResourceKey, T> pair in _items)
            {
                index.Update(pair.Key, pair.Value);
            }
            _indexes = [.. _indexes, index];
        }
    }

    public void RemoveIndex(ResourceIndex<T> index)
    {
        lock (_changes)
        {
            _indexes = Without(_indexes, index);
        }
    }

    public List<T> GetByIndex(ResourceIndex<T> index, string key)
    {
        var found = new List<T>();
        lock (_changes)
        {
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

    private static TItem[] Without<TItem>(TItem[] items, TItem item)
    {
        int at = Array.IndexOf(items, item);
        if (at < 0)
        {
            return items;
        }
        var next = new TItem[items.Length - 1];
        Array.Copy(items, 0, next, 0, at);
        Array.Copy(items, at + 1, next, at, items.Length - at - 1);
        return next;
    }

    public void Start()
    {
        KubernetesTelemetry.Track(this);
        _loop = Task.Run(() => RunAsync(_stop.Token));
    }

    public async Task StopAsync()
    {
        _stopped = true;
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
        _settled.TrySetCanceled();
    }

    private async Task RunAsync(CancellationToken stop)
    {
        if (Options.StartAfter is { } before)
        {
            await before.WaitAsync(stop).ConfigureAwait(false);
        }
        while (!stop.IsCancellationRequested)
        {
            long started = _time.GetTimestamp();
            _worked = false;
            Exception? failure = null;
            try
            {
                if (_relist && (Options.ListMode != InformerListMode.Streamed || _streamedRefused))
                {
                    await ListAsync(stop).ConfigureAwait(false);
                }
                await WatchAsync(streamedList: _relist, stop).ConfigureAwait(false);
                // A clean end: the server's rotation, or the watchdog. A watch that ends as soon as it starts, again and
                // again, would be a hot loop, whatever it brought: it waits like a failure.
                if (_time.GetElapsedTime(started) >= TimeSpan.FromSeconds(1))
                {
                    _failures = 0;
                    continue;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (GoneException exception)
            {
                if (!Relist(exception.Message, started))
                {
                    continue;
                }
                failure = exception;
            }
            catch (KubernetesApiException exception) when (exception.IsGone || IsAhead(exception))
            {
                if (!Relist(exception.IsGone ? "is too old (410)" : "is ahead of the API server's", started))
                {
                    continue;
                }
                failure = exception;
            }
            catch (KubernetesApiException exception) when (_relist && Options.ListMode == InformerListMode.Streamed && !_streamedRefused
                && exception.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
            {
                _streamedRefused = true;
                _api.Log.Information($"The API server refuses a streamed list of {T.Descriptor} ({(int)exception.StatusCode}): listing page by page.");
                continue;
            }
            catch (KubernetesApiException exception) when (exception.IsNotFound || exception.IsForbidden)
            {
                Refused(exception);
                failure = exception;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                failure = exception;
            }
            await FailedAsync(failure, stop).ConfigureAwait(false);
        }
    }

    private async Task FailedAsync(Exception? exception, CancellationToken stop)
    {
        if (_worked)
        {
            // A connection cut every minute by what stands between is a minute of watch each time, not a failure in a row.
            _failures = 0;
        }
        _failures++;
        TimeSpan delay = Backoff.Delay(_failures - 1, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(30));
        string reason = exception is null ? "the watch ended at once" : exception.GetType().FullName + ": " + exception.Message;
        // A resource that may be absent, and has never been there, is not a fault.
        bool expected = _refusal is not null && !_required && !_synced.Task.IsCompletedSuccessfully;
        if (_failures >= Options.WarnAfterFailures && !expected)
        {
            _api.Log.Warning($"The informer of {T.Descriptor} failed {_failures} times in a row ({reason}); trying again in {delay.TotalMilliseconds:0} ms.");
        }
        else
        {
            _api.Log.Debug($"The informer of {T.Descriptor} failed ({reason}); trying again in {delay.TotalMilliseconds:0} ms.");
        }
        try
        {
            await Task.Delay(delay, _time, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    /// <summary>The API server refuses the resource, or does not serve it: said once, and asked again.</summary>
    private void Refused(KubernetesApiException exception)
    {
        // Said before it is seen: a reader of IsUnavailable finds the log already written.
        bool first = _refusal is null;
        if (first)
        {
            string answer = $"The API server answers {(int)exception.StatusCode} {exception.Reason} to the informer of {T.Descriptor}";
            if (_synced.Task.IsCompletedSuccessfully)
            {
                _api.Log.Warning($"{answer}: its cache stays as it was at version {ResourceVersion}, and it asks again.");
            }
            else if (_required)
            {
                _api.Log.Warning($"{answer}: it asks again until it is served.");
            }
            else
            {
                _api.Log.Information($"{answer}, and the resource is optional: it asks again, at most every 30 s.");
            }
        }
        _refusal = exception;
        _settled.TrySetResult();
    }

    private void Served()
    {
        if (_refusal is not null)
        {
            _refusal = null;
            _api.Log.Information($"The API server serves {T.Descriptor} to its informer again.");
        }
    }

    /// <summary>Lists again. <see langword="true"/> when it comes too soon after the last one to do so at once.</summary>
    private bool Relist(string why, long started)
    {
        _relist = true;
        _api.Log.Information($"The version of the watch of {T.Descriptor} {why}: listing again.");
        KubernetesTelemetry.InformerRelists.Add(1, new TagList { { "k8s.resource", T.Descriptor.Plural } });
        return _time.GetElapsedTime(started) < TimeSpan.FromSeconds(1) && ++_goneInARow > 1;
    }

    private int _goneInARow;

    /// <summary>A version the API server has not reached: its etcd was restored to an older state.</summary>
    private static bool IsAhead(KubernetesApiException exception)
        => exception.Message.Contains("Too large resource version", StringComparison.OrdinalIgnoreCase);

    private async Task ListAsync(CancellationToken stop)
    {
        var options = new ListOptions { LabelSelector = Options.LabelSelector, FieldSelector = Options.FieldSelector, Limit = Options.PageSize };
        var unreadable = new List<UnreadableItem>();
        KubernetesList<T> list = await _api.ListReadableAsync<T>(Options.Namespace, options, unreadable, stop).ConfigureAwait(false);
        lock (_changes)
        {
            var seen = new HashSet<ResourceKey>();
            foreach (T item in list.Items)
            {
                seen.Add(Upsert(item, authoritative: true));
            }
            foreach (UnreadableItem item in unreadable)
            {
                if (item.Identity is null)
                {
                    _api.Log.Error($"An object of the list of {T.Descriptor} does not read, its metadata either: it is left out.", item.Fault);
                    continue;
                }
                seen.Add(Unread(item.Identity, item.Fault));
            }
            RemoveUnseen(seen);
            Volatile.Write(ref _version, list.Metadata?.ResourceVersion);
        }
        Observed();
        Listed();
    }

    /// <summary>The cache holds every object: a watch that ends resumes from the last version, whatever ended it.</summary>
    private void Listed()
    {
        _relist = false;
        Served();
        _synced.TrySetResult();
        _settled.TrySetResult();
    }

    // On a timer's thread: a callback already started when the watch ended runs after the timer and the source are
    // disposed, which ITimer.Dispose does not wait for. An exception there would end the process.
    internal static void Bark(object? watch)
    {
        try
        {
            ((CancellationTokenSource)watch!).Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The watch has ended: nothing to cancel.
        }
    }

    /// <summary>One watch, until it ends; returns the number of events received.</summary>
    private async Task<int> WatchAsync(bool streamedList, CancellationToken stop)
    {
        TimeSpan silence = Options.BookmarkInterval * 3;
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(stop);
        // The watchdog: three bookmark intervals without a byte cancel this watch, which resumes from the last version.
        using ITimer watchdog = _time.CreateTimer(Bark, watch, silence, Timeout.InfiniteTimeSpan);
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
        bool clean = false;
        try
        {
            await foreach (WatchEvent<T> next in _api.WatchAsync<T>(Options.Namespace, options, new WatchHooks(Opened), watch.Token).ConfigureAwait(false))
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
                    Listed();
                }
            }
            clean = true;
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            _api.Log.Information($"The watch of {T.Descriptor} was silent for {silence.TotalSeconds:0} s: resuming from {Volatile.Read(ref _version)}.");
        }
        finally
        {
            TimeSpan lived = Closed(clean);
            // It moved the cache forward, or held long enough: what ended it is new.
            _worked = seen is null && (count > 0 || lived >= Lived);
        }
        if (seen is not null)
        {
            // Without the end of its initial events, a streamed list says nothing of the objects it did not send.
            throw new KubernetesTransportException($"The streamed list of {T.Descriptor} ended before its last object.", null, timeout: !clean, whileReading: true);
        }
        if (count > 0)
        {
            _goneInARow = 0;
        }
        return count;
    }

    private void Opened(Version protocol)
    {
        if (_synced.Task.IsCompletedSuccessfully)
        {
            Served();
        }
        lock (_seeing)
        {
            _open = true;
            _openedAt = _time.GetTimestamp();
            Volatile.Write(ref _heardAt, _openedAt);
            // HTTP/2 pings find a dead connection; without them only the watchdog does.
            _doubt = protocol.Major >= 2 ? _api.Options.KeepAlivePingDelay + _api.Options.KeepAlivePingTimeout : Options.BookmarkInterval * 3;
        }
    }

    /// <summary>The end of a watch; returns how long it was open.</summary>
    private TimeSpan Closed(bool clean)
    {
        lock (_seeing)
        {
            if (!_open)
            {
                return TimeSpan.Zero;
            }
            TimeSpan lived = _time.GetElapsedTime(_openedAt);
            // Ended by the server, the watch had seen everything until then; cut, only what SeenFor could answer for.
            _seenBefore += clean ? lived : Seen();
            _open = false;
            return lived;
        }
    }

    /// <summary>What the open watch can answer for, from its opening. Under the lock.</summary>
    private TimeSpan Seen()
    {
        TimeSpan heard = _time.GetElapsedTime(_openedAt, Volatile.Read(ref _heardAt));
        TimeSpan sure = _time.GetElapsedTime(_openedAt) - _doubt;
        return sure > heard ? sure : heard;
    }

    internal void Apply(in WatchEvent<T> next, HashSet<ResourceKey>? seen)
    {
        // Before the subscribers: they may ask what the watch has seen, this event included.
        Observed();
        switch (next.Type)
        {
            case WatchEventType.Added:
            case WatchEventType.Modified:
                lock (_changes)
                {
                    ResourceKey key = next.Fault is { } fault ? Unread(next.Identity!, fault) : Upsert(next.Object!, authoritative: seen is not null);
                    seen?.Add(key);
                    Volatile.Write(ref _version, next.ResourceVersion ?? _version);
                }
                break;
            case WatchEventType.Deleted:
                lock (_changes)
                {
                    if (next.Fault is null)
                    {
                        Remove(ResourceKey.Of(next.Object!), next.Object!, missed: false);
                    }
                    else
                    {
                        RemoveUnread(next.Identity!);
                    }
                    Volatile.Write(ref _version, next.ResourceVersion ?? _version);
                }
                break;
            case WatchEventType.Bookmark:
                if (IsNewer(_version, next.ResourceVersion) && next.ResourceVersion is not null && _version is not null && AreNumbers(_version, next.ResourceVersion))
                {
                    // The history was rewritten under the watch: what the cache holds may never have been.
                    throw new GoneException("is ahead of the API server's");
                }
                Volatile.Write(ref _version, next.ResourceVersion ?? _version);
                break;
            case WatchEventType.Error:
                if (next.IsGone)
                {
                    throw new GoneException("is too old (410)");
                }
                throw new KubernetesApiException($"The watch of {T.Descriptor} ended with an error: {next.Status?.Message}",
                    (HttpStatusCode)(next.Status?.Code ?? 500), next.Status);
        }
    }

    private void Observed()
    {
        Interlocked.Exchange(ref _lastObserved, _time.GetUtcNow().UtcTicks);
        Volatile.Write(ref _heardAt, _time.GetTimestamp());
    }

    /// <summary>
    /// Puts an object in the cache if it is new or newer, and tells the subscribers. A list is
    /// <paramref name="authoritative"/>: what it holds is the state, an older version included. Under the lock.
    /// </summary>
    private ResourceKey Upsert(T item, bool authoritative)
    {
        if (!Options.KeepManagedFields && item.Metadata is { } metadata)
        {
            metadata.ManagedFields = null;
        }
        ResourceKey key = ResourceKey.Of(item);
        if (_items.TryGetValue(key, out T? cached))
        {
            string? version = item.Metadata?.ResourceVersion;
            string? known = cached.Metadata?.ResourceVersion;
            if (authoritative ? version == known && SameIncarnation(cached, item) : !IsNewer(version, known))
            {
                return key; // the same version, or an older one: nothing changed
            }
            if (!SameIncarnation(cached, item))
            {
                // Deleted and created again while nothing watched: two objects, and the first one's end was missed.
                Remove(key, cached, missed: true);
                cached = null;
            }
        }
        if (_unreadable is not null && _unreadable.Remove(key))
        {
            _api.Log.Information($"{T.Descriptor.Kind} {key} reads again.");
        }
        _items[key] = item;
        UpdateIndexes(key, item);
        Notify(new ResourceChange<T>(cached is null ? ResourceChangeKind.Added : ResourceChangeKind.Updated, key, cached, item, false));
        return key;
    }

    /// <summary>
    /// An object whose fields do not fit its type any more: one of them must not cost the others their cache. Its last
    /// readable state stays, and it is said once per version. Under the lock.
    /// </summary>
    private ResourceKey Unread(V1ObjectMeta identity, KubernetesSerializationException fault)
    {
        var key = new ResourceKey(string.IsNullOrEmpty(identity.Namespace) ? null : identity.Namespace, identity.Name ?? "");
        bool cached = _items.TryGetValue(key, out T? last);
        if (cached && identity.Uid is { Length: > 0 } uid && last!.Metadata?.Uid is { Length: > 0 } known && uid != known)
        {
            Remove(key, last, missed: true);
            cached = false;
        }
        _unreadable ??= [];
        if (!_unreadable.TryGetValue(key, out UnreadableResource? said) || said.ResourceVersion != identity.ResourceVersion)
        {
            string kept = cached ? "keeps its version " + last!.Metadata?.ResourceVersion : "goes without it";
            _api.Log.Error($"{T.Descriptor.Kind} {key} does not read as its type at version {identity.ResourceVersion}: the cache {kept}.", fault);
        }
        _unreadable[key] = new UnreadableResource(key, identity.ResourceVersion, fault.Message);
        return key;
    }

    private void RemoveUnread(V1ObjectMeta identity)
    {
        var key = new ResourceKey(string.IsNullOrEmpty(identity.Namespace) ? null : identity.Namespace, identity.Name ?? "");
        _unreadable?.Remove(key);
        if (_items.TryGetValue(key, out T? last) && (identity.Uid is not { Length: > 0 } uid || last.Metadata?.Uid is not { Length: > 0 } known || uid == known))
        {
            // With the last state that read: the one of the event does not.
            Remove(key, last, missed: true);
        }
    }

    /// <summary>Takes an object out of the cache, unless the deletion is of another incarnation. Under the lock.</summary>
    private void Remove(ResourceKey key, T item, bool missed)
    {
        _unreadable?.Remove(key);
        if (!_items.TryGetValue(key, out T? cached) || !SameIncarnation(cached, item))
        {
            return;
        }
        _items.TryRemove(key, out _);
        foreach (ResourceIndex<T> index in _indexes)
        {
            index.Remove(key);
        }
        Notify(new ResourceChange<T>(ResourceChangeKind.Deleted, key, null, item, missed));
    }

    /// <summary>The objects a new list no longer holds went away during the gap: deleted, with their last known state.</summary>
    private void RemoveUnseen(HashSet<ResourceKey> seen)
    {
        List<KeyValuePair<ResourceKey, T>>? gone = null;
        foreach (KeyValuePair<ResourceKey, T> pair in _items)
        {
            if (!seen.Contains(pair.Key))
            {
                (gone ??= []).Add(pair);
            }
        }
        if (gone is not null)
        {
            foreach (KeyValuePair<ResourceKey, T> pair in gone)
            {
                Remove(pair.Key, pair.Value, missed: true);
            }
        }
        if (_unreadable is { Count: > 0 } unreadable)
        {
            foreach (ResourceKey key in unreadable.Keys)
            {
                if (!seen.Contains(key))
                {
                    unreadable.Remove(key);
                }
            }
        }
    }

    private void UpdateIndexes(ResourceKey key, T item)
    {
        foreach (ResourceIndex<T> index in _indexes)
        {
            try
            {
                index.Update(key, item);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // An indexer that throws would stop the cache on this event forever: the object goes unindexed instead.
                index.Remove(key);
                _api.Log.Error($"The index '{index.Name}' of {T.Descriptor} failed on {key}.", exception);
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
        return !TryNumber(candidate, out ulong a) || !TryNumber(current, out ulong b) || a > b;
    }

    private static bool AreNumbers(string a, string b) => TryNumber(a, out _) && TryNumber(b, out _);

    private static bool TryNumber(string? version, out ulong number) => ulong.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out number);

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
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Isolated: the other subscribers, and the cache, go on.
            _api.Log.Error($"A subscriber of {T.Descriptor} failed on {change.Kind} {change.Key}.", exception);
        }
    }

    /// <summary>The cache's version is of no use to the API server: list again.</summary>
    private sealed class GoneException(string why) : Exception(why);
}

/// <summary>What the client keeps of an informer, whatever its resource.</summary>
internal interface IInformerCore
{
    Task StopAsync();
}

/// <summary>What the informer hears of its watch beside its events: its opening, with the protocol it runs on. Its presence also asks for the events that do not read.</summary>
internal sealed record WatchHooks(Action<Version> Opened);

/// <summary>An object of a list that does not read as its type: its metadata, when that reads, and why.</summary>
internal readonly record struct UnreadableItem(V1ObjectMeta? Identity, KubernetesSerializationException Fault);

using System.Diagnostics;
using System.Threading.Channels;
using Evariops.Kubernetes.Diagnostics;

namespace Evariops.Kubernetes.Operators;


/// <summary>The keys an object wakes: itself, its owner, the volumes on a node.</summary>
/// <typeparam name="T">The resource.</typeparam>
/// <typeparam name="TKey">The key.</typeparam>
/// <param name="resource">The object.</param>
/// <param name="keys">Where to add its keys; empty on entry.</param>
public delegate void KeyMap<in T, TKey>(T resource, List<TKey> keys);

/// <summary>
/// Wakes the keys of the objects of a cache that change (PLAN L5): the edges spdk wrote by hand in each domain. The
/// filter reads what the reconciler reads (the spec, a label, a condition another writes), so that a reconciler's own
/// status writes do not wake it again; the keys of the state before and of the state after are both woken, so an object
/// that moves from one key to another wakes both. A deletion wakes the keys of its last state. With a trace annotation,
/// a new stamp wakes its keys in its context (<see cref="TraceStamp"/>).
/// </summary>
/// <typeparam name="T">The resource.</typeparam>
/// <typeparam name="TKey">The key.</typeparam>
public sealed class CacheEdgeSource<T, TKey> : IEdgeSource<TKey>
    where T : class, IKubernetesResource<T>
{
    private readonly ResourceInformer<T> _informer;
    private readonly KeyMap<T, TKey> _keys;
    private readonly ResourceChangeFilter<T>? _filter;
    private readonly string? _traceAnnotation;

    // Up to this many keys, a scan costs less than a set.
    private const int Scanned = 16;

    /// <summary>A source over a cache.</summary>
    /// <param name="informer">The cache.</param>
    /// <param name="keys">The keys of an object.</param>
    /// <param name="filter">The changes worth a wake; every change when left out.</param>
    /// <param name="traceAnnotation">The annotation that carries a trace stamp; none when left out.</param>
    public CacheEdgeSource(ResourceInformer<T> informer, KeyMap<T, TKey> keys, ResourceChangeFilter<T>? filter = null, string? traceAnnotation = null)
    {
        ArgumentNullException.ThrowIfNull(informer);
        ArgumentNullException.ThrowIfNull(keys);
        _informer = informer;
        _keys = keys;
        _filter = filter;
        _traceAnnotation = traceAnnotation;
    }

    /// <inheritdoc/>
    public IDisposable Subscribe(Wake<TKey> wake)
    {
        ArgumentNullException.ThrowIfNull(wake);
        // The informer calls its subscribers one change at a time: one list serves them all, and one set.
        var keys = new List<TKey>();
        var named = new HashSet<TKey>();
        return _informer.Subscribe((in ResourceChange<T> change) =>
        {
            if (_filter is not null && !_filter(in change))
            {
                return;
            }
            ActivityContext context = default;
            if (_traceAnnotation is not null)
            {
                ActivityContext now = TraceStamp.Read(change.Current.Metadata, _traceAnnotation);
                // A stamp wakes its keys once: the next changes of the object are not that operation's.
                if (now != default && (change.Previous is null || TraceStamp.Read(change.Previous.Metadata, _traceAnnotation) != now))
                {
                    context = now;
                }
            }
            keys.Clear();
            if (change.Previous is { } previous)
            {
                _keys(previous, keys);
            }
            int before = keys.Count;
            _keys(change.Current, keys);
            // A key named before and after wakes once. It is in the same place as a rule; elsewhere, a node with a thousand
            // volumes would scan them all for each, at each of its changes.
            int same = 0;
            try
            {
                for (int i = 0; i < keys.Count; i++)
                {
                    if (i >= before)
                    {
                        if (same < before && EqualityComparer<TKey>.Default.Equals(keys[i], keys[same]))
                        {
                            same++;
                            continue;
                        }
                        if (before <= Scanned)
                        {
                            if (keys.IndexOf(keys[i], 0, before) >= 0)
                            {
                                continue;
                            }
                        }
                        else
                        {
                            if (named.Count == 0)
                            {
                                for (int j = 0; j < before; j++)
                                {
                                    named.Add(keys[j]);
                                }
                            }
                            if (named.Contains(keys[i]))
                            {
                                continue;
                            }
                        }
                    }
                    wake(keys[i], EdgeCause.Changed, context);
                }
            }
            finally
            {
                // Emptied whatever a wake throws: the next change would read it as its own.
                named.Clear();
            }
        });
    }
}

/// <summary>
/// Wakes every key at a period (PLAN L5): what catches an edge lost, so that the other sources may lose one. A reconciler
/// whose passes are all of this cause has edges that do not fire (<c>PassesBy</c>). A period whose keys are still being
/// listed when the next one falls due skips it; one that fails is logged, and the next one tries again.
/// </summary>
/// <typeparam name="TKey">The key.</typeparam>
public sealed class ResyncEdgeSource<TKey> : IEdgeSource<TKey>
{
    private readonly Action<List<TKey>> _keys;
    private readonly TimeSpan _period;
    private readonly TimeProvider _time;
    private readonly KubernetesLog _log;

    /// <summary>A resync.</summary>
    /// <param name="keys">Adds the keys to resync: the cache's objects, the nodes.</param>
    /// <param name="period">The period.</param>
    /// <param name="time">The clock; the system's by default.</param>
    /// <param name="log">Where a resync that fails is told.</param>
    public ResyncEdgeSource(Action<List<TKey>> keys, TimeSpan period, TimeProvider? time = null, IKubernetesLog? log = null)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(period, TimeSpan.Zero);
        _keys = keys;
        _period = period;
        _time = time ?? TimeProvider.System;
        _log = new KubernetesLog(log ?? NullKubernetesLog.Instance, "Evariops.Kubernetes.Operators");
    }

    /// <inheritdoc/>
    public IDisposable Subscribe(Wake<TKey> wake)
    {
        ArgumentNullException.ThrowIfNull(wake);
        var keys = new List<TKey>();
        int running = 0;
        return _time.CreateTimer(_ =>
        {
            // The callbacks of a timer overlap: waiting for the one before would pile threads up behind a slow listing.
            if (Interlocked.Exchange(ref running, 1) != 0)
            {
                return;
            }
            try
            {
                keys.Clear();
                _keys(keys);
                foreach (TKey key in keys)
                {
                    wake(key, EdgeCause.Resync, default);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // On a timer's thread, it would end the process.
                _log.Error($"A resync failed; the next one is in {_period.TotalSeconds:0.###} s.", exception);
            }
            finally
            {
                Volatile.Write(ref running, 0);
            }
        }, null, _period, _period);
    }
}

/// <summary>
/// Serves a cache's changes to its subscribers from a task of its own, in their order (PLAN L5, spdk's RT-5): the
/// informer calls its subscribers on the flow that reads the watch, where a slow one delays every later change, for every
/// other subscriber. A subscriber that throws is reported and the others go on.
/// </summary>
/// <typeparam name="T">The resource.</typeparam>
public sealed class ChangeRelay<T> : IAsyncDisposable
    where T : class, IKubernetesResource<T>
{
    private readonly Channel<ResourceChange<T>> _changes = Channel.CreateUnbounded<ResourceChange<T>>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly IDisposable _subscription;
    private readonly Action<Exception>? _onError;
    private readonly Task _pump;
    private ResourceChangeHandler<T>[] _subscribers = [];
    private int _pending; // a channel of a single reader does not count what it holds

    /// <summary>A relay of an informer's changes.</summary>
    /// <param name="informer">The informer.</param>
    /// <param name="onError">Told of a subscriber that throws. What it throws itself is lost: the relay goes on.</param>
    public ChangeRelay(ResourceInformer<T> informer, Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(informer);
        _onError = onError;
        _pump = Task.Run(PumpAsync);
        _subscription = informer.Subscribe((in ResourceChange<T> change) =>
        {
            Interlocked.Increment(ref _pending);
            if (!_changes.Writer.TryWrite(change))
            {
                Interlocked.Decrement(ref _pending); // disposed
            }
        });
    }

    /// <summary>The changes not every subscriber has had yet, the one being served included.</summary>
    public int Pending => Volatile.Read(ref _pending);

    /// <summary>Receives the changes from now on, on the relay's task.</summary>
    /// <param name="handler">The handler.</param>
    /// <returns>Disposed, the handler receives nothing more.</returns>
    public IDisposable Subscribe(ResourceChangeHandler<T> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_changes)
        {
            _subscribers = [.. _subscribers, handler];
        }
        return new Unsubscribe(this, handler);
    }

    private async Task PumpAsync()
    {
        await foreach (ResourceChange<T> change in _changes.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            foreach (ResourceChangeHandler<T> handler in Volatile.Read(ref _subscribers))
            {
                try
                {
                    handler(in change);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    Report(exception);
                }
            }
            Interlocked.Decrement(ref _pending);
        }
    }

    private void Report(Exception exception)
    {
        try
        {
            _onError?.Invoke(exception);
        }
        catch (Exception reporting) when (reporting is not OutOfMemoryException)
        {
        }
    }

    /// <summary>Stops relaying, after the changes already received.</summary>
    /// <returns>A task.</returns>
    public async ValueTask DisposeAsync()
    {
        _subscription.Dispose();
        _changes.Writer.TryComplete();
        await _pump.ConfigureAwait(false);
    }

    private sealed class Unsubscribe(ChangeRelay<T> relay, ResourceChangeHandler<T> handler) : IDisposable
    {
        public void Dispose()
        {
            lock (relay._changes)
            {
                ResourceChangeHandler<T>[] remaining = [];
                foreach (ResourceChangeHandler<T> subscriber in relay._subscribers)
                {
                    if (subscriber != handler)
                    {
                        remaining = [.. remaining, subscriber];
                    }
                }
                relay._subscribers = remaining;
            }
        }
    }
}

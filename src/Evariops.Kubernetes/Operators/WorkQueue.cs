namespace Evariops.Kubernetes.Operators;

/// <summary>How a <see cref="WorkQueue{TKey}"/> paces its keys.</summary>
public sealed record WorkQueueOptions
{
    /// <summary>The defaults.</summary>
    public static WorkQueueOptions Default { get; } = new();

    /// <summary>The clock of the deadlines, the backoff and the ages.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>The first backoff, doubled at each failure in a row: 2 s, 4 s, 8 s… Default: 1 s.</summary>
    public TimeSpan BaseBackoff { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest backoff. Default: 2 min.</summary>
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The passes a key may run at once before its damping bites (spdk-csi): past it, the key is deferred, never
    /// dropped. 0 turns the damping off. Default: 10.
    /// </summary>
    public int DampingBurst { get; init; } = 10;

    /// <summary>How long one pass of the damping budget takes to come back: the sustained rate of a key. More than zero, unless the damping is off. Default: 1 s.</summary>
    public TimeSpan DampingPeriod { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The source of the backoff's jitter; <see cref="Random.Shared"/> by default.</summary>
    public Random? Random { get; init; }
}

/// <summary>
/// The work queue of a reconciler (PLAN L4, from mssql-operator's, see docs/design.md): one pass in flight per key, a
/// key added during its pass queued again at its end, an urgent lane served first, delayed adds where the earliest
/// deadline wins, backoff with jitter, and a damping budget per key.
/// </summary>
/// <remarks>
/// <para>One entry per known key, kept until <see cref="Forget"/>: adding, taking and finishing a known key allocate
/// nothing (PLAN annex C). The runtime forgets the key of a resource that is gone. Every
/// deadline lives in one heap under one timer (ALLOC-6), capped at <see cref="MaxDelay"/>.</para>
/// <para><see cref="Forget"/> keeps a key that is waiting: a resource deleted, then created again under its name while
/// its pass saw the 404, is not lost.</para>
/// </remarks>
/// <typeparam name="TKey">The key: <see cref="ResourceKey"/>, as a rule.</typeparam>
public sealed class WorkQueue<TKey> : IDisposable
    where TKey : notnull, IEquatable<TKey>
{
    /// <summary>The longest delay: the pass at that horizon computes the real deadline again.</summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromHours(24);

    private readonly Lock _gate = new();
    private readonly Dictionary<TKey, Entry> _entries = [];
    private readonly Queue<TKey> _ready = new();
    private readonly Queue<TKey> _urgent = new();
    private readonly PriorityQueue<TKey, long> _deadlines = new();
    private readonly SemaphoreSlim _available = new(0);
    private readonly TimeProvider _time;
    private readonly ITimer _timer;
    private readonly Random _random;
    private readonly long _dampingPeriod;
    private long _armedAt = long.MaxValue;
    private int _waiting;
    private int _processing;
    private bool _disposed;

    private sealed class Entry
    {
        public bool Dirty;
        public bool Urgent;
        public bool Processing;
        public long WaitingSince;
        public long ProcessingSince;
        public int Failures;
        public long Due;
        public bool DueUrgent;
        public int Tokens = -1;
        public long TokensAt;
        public bool Forgotten;
    }

    /// <summary>Creates an empty queue.</summary>
    /// <param name="options">How the keys are paced.</param>
    public WorkQueue(WorkQueueOptions? options = null)
    {
        Options = options ?? WorkQueueOptions.Default;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Options.BaseBackoff, TimeSpan.Zero, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(Options.MaxBackoff, Options.BaseBackoff, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegative(Options.DampingBurst, nameof(options));
        if (Options.DampingBurst > 0)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Options.DampingPeriod, TimeSpan.Zero, nameof(options));
        }
        _time = Options.TimeProvider;
        _random = Options.Random ?? Random.Shared;
        _dampingPeriod = Math.Max(1, Ticks(Options.DampingPeriod)); // a coarse clock rounds a short one to nothing
        _timer = _time.CreateTimer(static state => ((WorkQueue<TKey>)state!).Fire(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>How the keys are paced.</summary>
    public WorkQueueOptions Options { get; }

    /// <summary>The keys waiting for a worker.</summary>
    public int Depth
    {
        get
        {
            lock (_gate)
            {
                return _waiting;
            }
        }
    }

    /// <summary>The keys whose pass runs.</summary>
    public int InFlight
    {
        get
        {
            lock (_gate)
            {
                return _processing;
            }
        }
    }

    /// <summary>The keys the queue holds something of, waiting or not.</summary>
    internal int Known
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>The keys with a pending deadline (a requeue, a backoff, a resync).</summary>
    public int Scheduled
    {
        get
        {
            lock (_gate)
            {
                int scheduled = 0;
                foreach (Entry entry in _entries.Values)
                {
                    scheduled += entry.Due != 0 ? 1 : 0;
                }
                return scheduled;
            }
        }
    }

    /// <summary>How long the oldest waiting key has waited: the honest measure of saturation.</summary>
    public TimeSpan OldestWaiting => Oldest(processing: false);

    /// <summary>How long the oldest pass in flight has run: a queue drained on time whose workers are stuck on one key shows here.</summary>
    public TimeSpan OldestInFlight => Oldest(processing: true);

    /// <summary>Queues a key now; a key already waiting stays where it is, unless the add is urgent and it was not.</summary>
    /// <param name="key">The key.</param>
    /// <param name="urgent">Served before the keys that are not.</param>
    public void Add(TKey key, bool urgent = false)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                AddLocked(key, urgent);
            }
        }
    }

    /// <summary>
    /// Queues a key after a delay, capped at <see cref="MaxDelay"/>. A key has one pending deadline, and the earliest
    /// wins: a later one is ignored.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="delay">The delay; zero or less queues now.</param>
    /// <param name="urgent">Served before the keys that are not, once due.</param>
    public void AddAfter(TKey key, TimeSpan delay, bool urgent = false)
    {
        if (delay <= TimeSpan.Zero)
        {
            Add(key, urgent);
            return;
        }
        lock (_gate)
        {
            if (!_disposed)
            {
                ScheduleLocked(key, EntryOf(key), _time.GetTimestamp() + Ticks(delay < MaxDelay ? delay : MaxDelay), urgent);
            }
        }
    }

    /// <summary>
    /// Queues a key after a backoff that doubles with its failures in a row, capped at
    /// <see cref="WorkQueueOptions.MaxBackoff"/>, with equal jitter: half the delay, plus a random part of the other half.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <returns>The delay chosen.</returns>
    public TimeSpan AddWithBackoff(TKey key)
    {
        TimeSpan delay;
        lock (_gate)
        {
            if (_disposed)
            {
                return TimeSpan.Zero;
            }
            Entry entry = EntryOf(key);
            entry.Failures = entry.Failures < 30 ? entry.Failures + 1 : 30;
            double full = Math.Min(Options.MaxBackoff.TotalSeconds, Options.BaseBackoff.TotalSeconds * Math.Pow(2, entry.Failures));
            delay = TimeSpan.FromSeconds((full / 2) + (_random.NextDouble() * full / 2));
            ScheduleLocked(key, entry, _time.GetTimestamp() + Ticks(delay), urgent: false);
        }
        return delay;
    }

    /// <summary>Waits for the next key and marks its pass in flight. A key over its damping budget is deferred instead.</summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The key.</returns>
    /// <exception cref="ObjectDisposedException">The queue was disposed.</exception>
    public async ValueTask<TKey> GetAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (TryTake(out TKey? key))
            {
                return key;
            }
            await _available.WaitAsync(cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
            }
            // The permit was this waiter's: give it back to the try above by taking with it.
            if (TryTakeAfterPermit(out key))
            {
                return key;
            }
        }
    }

    /// <summary>Ends a key's pass: queued again if it was added meanwhile; its failures cleared on success.</summary>
    /// <param name="key">The key.</param>
    /// <param name="success">Whether the pass succeeded.</param>
    public void Done(TKey key, bool success)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out Entry? entry) || !entry.Processing)
            {
                return;
            }
            entry.Processing = false;
            _processing--;
            if (success)
            {
                entry.Failures = 0;
            }
            // The entry stays until the key is forgotten: its next pass allocates nothing.
            if (entry.Dirty && !_disposed)
            {
                Enqueue(key, entry.Urgent);
            }
            else if (entry.Forgotten)
            {
                Prune(key, entry);
            }
        }
    }

    /// <summary>
    /// Forgets what the queue knows of a key that is gone: its failures and its pending deadline. A key that waits stays:
    /// it was added again after it went. One whose pass runs, the pass that found it gone as a rule, goes at its end,
    /// unless it was added again meanwhile.
    /// </summary>
    /// <param name="key">The key.</param>
    public void Forget(TKey key)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out Entry? entry))
            {
                entry.Failures = 0;
                entry.Due = 0;
                entry.Tokens = -1;
                entry.Forgotten = true;
                Prune(key, entry);
            }
        }
    }

    /// <summary>Stops the deadlines and wakes the waiters, which see the queue disposed.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }
        _timer.Dispose();
        _available.Release(int.MaxValue / 2);
    }

    /// <summary>Takes a key if one is ready, without waiting; for the deterministic driver of the tests.</summary>
    internal bool TryTake(out TKey key)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // A permit is spent for each key taken: the waiters count the keys that remain.
            while (_available.CurrentCount > 0 && _available.Wait(0))
            {
                if (TakeLocked(out key))
                {
                    return true;
                }
            }
        }
        key = default!;
        return false;
    }

    private bool TryTakeAfterPermit(out TKey key)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (TakeLocked(out key))
            {
                return true;
            }
            // A stale entry, or a key deferred: try the others, spending their permits.
            while (_available.CurrentCount > 0 && _available.Wait(0))
            {
                if (TakeLocked(out key))
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>Takes the next queued key, under the gate; skips the stale entries, defers a key over its budget.</summary>
    private bool TakeLocked(out TKey key)
    {
        while (_urgent.TryDequeue(out key!) || _ready.TryDequeue(out key!))
        {
            if (!_entries.TryGetValue(key, out Entry? entry) || !entry.Dirty || entry.Processing)
            {
                // A key moved to the urgent lane is in both: the second one is stale.
                continue;
            }
            entry.Dirty = false;
            entry.Forgotten = false;
            _waiting--;
            long now = _time.GetTimestamp();
            if (DampingWait(entry, now) is long wait and > 0)
            {
                ScheduleLocked(key, entry, now + wait, entry.Urgent);
                entry.Urgent = false;
                return false;
            }
            entry.Urgent = false;
            entry.Processing = true;
            entry.ProcessingSince = now;
            _processing++;
            return true;
        }
        key = default!;
        return false;
    }

    private void AddLocked(TKey key, bool urgent)
    {
        Entry entry = EntryOf(key);
        if (entry.Dirty)
        {
            if (urgent && !entry.Urgent)
            {
                entry.Urgent = true;
                if (!entry.Processing)
                {
                    Enqueue(key, urgent: true);
                }
            }
            return;
        }
        entry.Dirty = true;
        entry.Urgent = urgent;
        entry.WaitingSince = _time.GetTimestamp();
        _waiting++;
        if (!entry.Processing)
        {
            Enqueue(key, urgent);
        }
    }

    private void Enqueue(TKey key, bool urgent)
    {
        (urgent ? _urgent : _ready).Enqueue(key);
        _available.Release();
    }

    private void ScheduleLocked(TKey key, Entry entry, long due, bool urgent)
    {
        if (entry.Due != 0 && entry.Due <= due)
        {
            entry.DueUrgent |= urgent && entry.Due == due;
            return;
        }
        entry.Due = due;
        entry.DueUrgent = urgent;
        _deadlines.Enqueue(key, due);
        if (due < _armedAt)
        {
            Arm(due);
        }
    }

    private void Fire()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _armedAt = long.MaxValue;
            long now = _time.GetTimestamp();
            while (_deadlines.TryPeek(out TKey? key, out long due) && due <= now)
            {
                _deadlines.Dequeue();
                if (_entries.TryGetValue(key, out Entry? entry) && entry.Due == due)
                {
                    entry.Due = 0;
                    AddLocked(key, entry.DueUrgent);
                }
            }
            if (_deadlines.TryPeek(out _, out long next))
            {
                Arm(next);
            }
        }
    }

    private void Arm(long due)
    {
        _armedAt = due;
        long now = _time.GetTimestamp();
        // Converted by the clock: in nanoseconds, a deadline 15 min 22 s away times the ticks of a second is past a long.
        // At most MaxDelay: a timer refuses more than 49.7 days, which a backoff or a damping period may ask; one that
        // fires before its deadline arms again for what is left.
        TimeSpan wait = due <= now ? TimeSpan.Zero : TimeSpan.FromTicks(Math.Max(1, _time.GetElapsedTime(now, due).Ticks));
        _timer.Change(wait < MaxDelay ? wait : MaxDelay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>How long a key must wait before its pass, in timestamp ticks; 0 to run now. A token bucket per key.</summary>
    private long DampingWait(Entry entry, long now)
    {
        int burst = Options.DampingBurst;
        if (burst == 0)
        {
            return 0;
        }
        if (entry.Tokens < 0)
        {
            entry.Tokens = burst - 1;
            entry.TokensAt = now;
            return 0;
        }
        long refills = (now - entry.TokensAt) / _dampingPeriod;
        if (refills > 0)
        {
            entry.Tokens = (int)Math.Min(burst, entry.Tokens + refills);
            entry.TokensAt += refills * _dampingPeriod;
        }
        if (entry.Tokens > 0)
        {
            entry.Tokens--;
            return 0;
        }
        return _dampingPeriod - (now - entry.TokensAt);
    }

    private Entry EntryOf(TKey key)
    {
        if (!_entries.TryGetValue(key, out Entry? entry))
        {
            entry = new Entry();
            _entries.Add(key, entry);
        }
        return entry;
    }

    /// <summary>Drops a key's entry once nothing about it is pending: no wait, no pass, no deadline, no failure, no budget spent.</summary>
    private void Prune(TKey key, Entry entry)
    {
        if (!entry.Dirty && !entry.Processing && entry.Due == 0 && entry.Failures == 0 && entry.Tokens < 0)
        {
            _entries.Remove(key);
        }
    }

    private TimeSpan Oldest(bool processing)
    {
        lock (_gate)
        {
            long oldest = long.MaxValue;
            foreach (Entry entry in _entries.Values)
            {
                if (processing ? entry.Processing : entry.Dirty && !entry.Processing)
                {
                    long since = processing ? entry.ProcessingSince : entry.WaitingSince;
                    oldest = Math.Min(oldest, since);
                }
            }
            return oldest == long.MaxValue ? TimeSpan.Zero : _time.GetElapsedTime(oldest);
        }
    }

    private long Ticks(TimeSpan span) => (long)(span.Ticks * (_time.TimestampFrequency / (double)TimeSpan.TicksPerSecond));
}

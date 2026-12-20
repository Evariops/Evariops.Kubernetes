namespace Evariops.Kubernetes.Testing;

/// <summary>
/// A clock that moves only when a test moves it (PLAN §6.1: no test waits for the wall clock). Timers, delays and
/// cancellation deadlines built on it fire when <see cref="Advance"/> passes their due time, in order.
/// </summary>
/// <remarks>
/// With <see cref="AutoAdvance"/>, the clock jumps by itself to each timer as it is armed: code that waits (a backoff,
/// a retry after) runs at once, while every duration it observes stays exact. It replaces
/// <c>Microsoft.Extensions.TimeProvider.Testing</c>, which the packages do not depend on (PLAN §4.4).
/// </remarks>
public sealed class ManualTimeProvider : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now;
    private long _sequence;

    /// <summary>A clock at the given instant.</summary>
    /// <param name="start">The start; 2026-01-01T00:00:00Z by default.</param>
    public ManualTimeProvider(DateTimeOffset? start = null) => _now = start ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Whether the clock jumps by itself to each timer as it is armed.</summary>
    public bool AutoAdvance { get; set; }

    /// <inheritdoc/>
    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _now;
        }
    }

    /// <summary>
    /// The timers armed now. A test waits for the code it drives to arm its timer before it moves the clock: moved
    /// before, the clock would pass a timer not yet armed, and the code would wait for the next move.
    /// </summary>
    public int ArmedTimers
    {
        get
        {
            lock (_lock)
            {
                return _timers.Count;
            }
        }
    }

    /// <inheritdoc/>
    public override long GetTimestamp() => GetUtcNow().UtcTicks;

    /// <inheritdoc/>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <inheritdoc/>
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    /// <summary>Moves the clock forward, firing the timers that fall due, in the order of their due times.</summary>
    /// <param name="delta">How far.</param>
    public void Advance(TimeSpan delta)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delta, TimeSpan.Zero);
        DateTimeOffset target;
        lock (_lock)
        {
            target = _now + delta;
        }
        while (true)
        {
            ManualTimer? next = null;
            lock (_lock)
            {
                foreach (ManualTimer timer in _timers)
                {
                    if (timer.Due <= target && (next is null || timer.Due < next.Due || (timer.Due == next.Due && timer.Sequence < next.Sequence)))
                    {
                        next = timer;
                    }
                }
                if (next is null)
                {
                    // Never backwards: with AutoAdvance, another advance may have gone further meanwhile.
                    if (target > _now)
                    {
                        _now = target;
                    }
                    return;
                }
                if (next.Due > _now)
                {
                    _now = next.Due;
                }
                if (next.Period is { } period)
                {
                    next.Due = _now + period;
                    next.Sequence = ++_sequence;
                }
                else
                {
                    _timers.Remove(next);
                }
            }
            next.Fire();
        }
    }

    /// <summary>Sets the clock, forward only.</summary>
    /// <param name="value">The new instant.</param>
    public void SetUtcNow(DateTimeOffset value)
    {
        TimeSpan delta;
        lock (_lock)
        {
            delta = value - _now;
        }
        Advance(delta);
    }

    /// <inheritdoc/>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    private void Schedule(ManualTimer timer, TimeSpan dueTime, TimeSpan period)
    {
        bool autoAdvance;
        lock (_lock)
        {
            _timers.Remove(timer);
            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                return;
            }
            timer.Due = _now + dueTime;
            timer.Period = period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero ? null : period;
            timer.Sequence = ++_sequence;
            _timers.Add(timer);
            autoAdvance = AutoAdvance;
        }
        if (autoAdvance)
        {
            // From the thread pool, so that the code arming the timer is not re-entered.
            ThreadPool.QueueUserWorkItem(static state =>
            {
                var (clock, armed) = ((ManualTimeProvider, ManualTimer))state!;
                TimeSpan wait;
                lock (clock._lock)
                {
                    if (!clock._timers.Contains(armed))
                    {
                        return;
                    }
                    wait = armed.Due - clock._now;
                }
                clock.Advance(wait > TimeSpan.Zero ? wait : TimeSpan.Zero);
            }, (this, timer));
        }
    }

    private void Unschedule(ManualTimer timer)
    {
        lock (_lock)
        {
            _timers.Remove(timer);
        }
    }

    private sealed class ManualTimer(ManualTimeProvider clock, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset Due { get; set; }

        public TimeSpan? Period { get; set; }

        public long Sequence { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            clock.Schedule(this, dueTime, period);
            return true;
        }

        public void Fire() => callback(state);

        public void Dispose() => clock.Unschedule(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }
    }
}

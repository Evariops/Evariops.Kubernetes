using System.Collections.Concurrent;

namespace Evariops.Kubernetes.Operators;

/// <summary>
/// Stops repeating an action that keeps failing, or keeps answering <see cref="ActionResult.Applied"/> without effect,
/// against the same target (PLAN L5, from spdk). A decision is taken again only while the facts it reads stay the same:
/// the same action dispatched again against the same target is itself the evidence that the last one had no effect.
/// </summary>
/// <remarks>
/// A pair action × target cools down after <see cref="FailureThreshold"/> failures in a row, or
/// <see cref="AppliedThreshold"/> applications in a row within 10 minutes of each other; the cooldown starts at 30 s
/// and doubles at each probe that brakes again, up to 5 minutes. Once it ends, exactly one probe goes through. A history
/// recorded against another process of the target (its incarnation: a pod's uid, an agent's boot id) is forgotten: a
/// target back from a restart is not the one that failed. A pair idle for an hour is forgotten.
/// </remarks>
public sealed class FutileActionBreaker
{
    /// <summary>The failures in a row that cool a pair down.</summary>
    public const int FailureThreshold = 3;

    /// <summary>The applications in a row that cool a pair down: higher, since a repeat or two is observation lag.</summary>
    public const int AppliedThreshold = 8;

    private static readonly TimeSpan AppliedRepeatWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan InitialCooldown = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxCooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan IdleTtl = TimeSpan.FromHours(1);
    private static readonly TimeSpan SweepPeriod = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, State> _state = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    // Every time here is on the monotonic clock, from _origin: a step of the wall clock neither stretches a cooldown nor
    // ends it early.
    private readonly long _origin;
    private long _lastSweep;

    /// <summary>A breaker.</summary>
    /// <param name="time">The clock; the system's by default.</param>
    public FutileActionBreaker(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _origin = _time.GetTimestamp();
    }

    private TimeSpan Now => _time.GetElapsedTime(_origin);

    /// <summary>How many pairs are tracked.</summary>
    public int Tracked => _state.Count;

    /// <summary>The identity of a pair: two targets failing the same way are two problems, and do not brake each other.</summary>
    /// <param name="action">The action.</param>
    /// <param name="target">The target.</param>
    /// <returns>The pair's key.</returns>
    public static string KeyFor(string action, string target) => string.Concat(action, "|", target);

    private sealed record State(int Failures, int Applied, TimeSpan? LastApplied, TimeSpan? CoolingUntil, TimeSpan Cooldown, string? Reason)
    {
        public TimeSpan Touched { get; init; }

        public string? Incarnation { get; init; }

        public bool AgainstAnother(string? incarnation) => incarnation is not null && !string.Equals(Incarnation, incarnation, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether the pair cools down: the caller says so, as a named refusal, not as a success nor a silent skip. Once the
    /// cooldown ends, this lets one probe through.
    /// </summary>
    /// <param name="pair">The pair (<see cref="KeyFor"/>).</param>
    /// <param name="incarnation">The target's process, when known: another one's history is forgotten.</param>
    /// <returns>Whether it cools down.</returns>
    public bool IsCoolingDown(string pair, string? incarnation = null)
    {
        TimeSpan now = Now;
        Sweep(now);
        if (!_state.TryGetValue(pair, out State? state))
        {
            return false;
        }
        if (state.AgainstAnother(incarnation))
        {
            _state.TryRemove(new KeyValuePair<string, State>(pair, state));
            return false;
        }
        if (state.CoolingUntil is not { } until)
        {
            return false;
        }
        if (now < until)
        {
            return true;
        }
        // One probe: written over the state read only, so that a record landing in between wins.
        _state.TryUpdate(pair, state with { CoolingUntil = null, Touched = now }, state);
        return false;
    }

    /// <summary>How long the pair still cools down; <see langword="null"/> when it does not. Nothing in the world marks the end: a caller that wants the probe then schedules it.</summary>
    /// <param name="pair">The pair.</param>
    /// <returns>The time left, or <see langword="null"/>.</returns>
    public TimeSpan? CooldownRemaining(string pair)
    {
        TimeSpan now = Now;
        return _state.TryGetValue(pair, out State? state) && state.CoolingUntil is { } until && until > now ? until - now : null;
    }

    /// <summary>Why the pair braked last, for the log of the refusal.</summary>
    /// <param name="pair">The pair.</param>
    /// <returns>The reason, or <see langword="null"/>.</returns>
    public string? LastReason(string pair) => _state.TryGetValue(pair, out State? state) ? state.Reason : null;

    /// <summary>The action was applied: the failures are forgiven, but a streak of applications without effect brakes.</summary>
    /// <param name="pair">The pair.</param>
    /// <param name="incarnation">The target's process, when known.</param>
    public void RecordApplied(string pair, string? incarnation = null)
    {
        TimeSpan now = Now;
        Sweep(now);
        _state.AddOrUpdate(pair,
            static (_, a) => new State(0, 1, a.Now, null, InitialCooldown, null) { Touched = a.Now, Incarnation = a.Incarnation },
            static (_, previous, a) =>
            {
                if (previous.AgainstAnother(a.Incarnation))
                {
                    return new State(0, 1, a.Now, null, InitialCooldown, null) { Touched = a.Now, Incarnation = a.Incarnation };
                }
                int applied = previous.LastApplied is { } last && a.Now - last <= AppliedRepeatWindow ? previous.Applied + 1 : 1;
                string? against = a.Incarnation ?? previous.Incarnation;
                if (applied < AppliedThreshold)
                {
                    return new State(0, applied, a.Now, null, InitialCooldown, null) { Touched = a.Now, Incarnation = against };
                }
                // A probe after a cooldown that has no effect either doubles the next one.
                TimeSpan cooldown = previous.CoolingUntil is null && previous.Applied >= AppliedThreshold
                    ? TimeSpan.FromTicks(Math.Min(previous.Cooldown.Ticks * 2, MaxCooldown.Ticks))
                    : previous.Cooldown;
                return new State(0, applied, a.Now, a.Now + cooldown, cooldown, "Applied repeatedly with no observable effect")
                {
                    Touched = a.Now,
                    Incarnation = against,
                };
            },
            (Now: now, Incarnation: incarnation));
    }

    /// <summary>The action failed: three in a row brake.</summary>
    /// <param name="pair">The pair.</param>
    /// <param name="reason">Why, for the log of the refusal.</param>
    /// <param name="maxCooldown">A cap below 5 minutes, for an action whose wait costs more than its futile tries.</param>
    /// <param name="incarnation">The target's process, when known.</param>
    public void RecordFailure(string pair, string? reason = null, TimeSpan? maxCooldown = null, string? incarnation = null)
    {
        TimeSpan now = Now;
        Sweep(now);
        TimeSpan cap = maxCooldown is { } m && m < MaxCooldown ? m : MaxCooldown;
        TimeSpan initial = InitialCooldown < cap ? InitialCooldown : cap;
        _state.AddOrUpdate(pair,
            static (_, a) => new State(1, 0, null, null, a.Initial, a.Reason) { Touched = a.Now, Incarnation = a.Incarnation },
            static (_, previous, a) =>
            {
                if (previous.AgainstAnother(a.Incarnation))
                {
                    return new State(1, 0, null, null, a.Initial, a.Reason) { Touched = a.Now, Incarnation = a.Incarnation };
                }
                // A failure breaks a streak of applications: the world answered otherwise.
                int failures = previous.Failures + 1;
                string? against = a.Incarnation ?? previous.Incarnation;
                if (failures < FailureThreshold)
                {
                    return previous with { Failures = failures, Applied = 0, LastApplied = null, Reason = a.Reason ?? previous.Reason, Touched = a.Now, Incarnation = against };
                }
                TimeSpan cooldown = previous.CoolingUntil is null && previous.Failures >= FailureThreshold
                    ? TimeSpan.FromTicks(Math.Min(previous.Cooldown.Ticks * 2, a.Cap.Ticks))
                    : TimeSpan.FromTicks(Math.Min(previous.Cooldown.Ticks, a.Cap.Ticks));
                return new State(failures, 0, null, a.Now + cooldown, cooldown, a.Reason ?? previous.Reason) { Touched = a.Now, Incarnation = against };
            },
            (Now: now, Incarnation: incarnation, Reason: reason, Initial: initial, Cap: cap));
    }

    private void Sweep(TimeSpan now)
    {
        long last = Interlocked.Read(ref _lastSweep);
        if (now.Ticks - last < SweepPeriod.Ticks || Interlocked.CompareExchange(ref _lastSweep, now.Ticks, last) != last)
        {
            return;
        }
        foreach (KeyValuePair<string, State> entry in _state)
        {
            State state = entry.Value;
            if ((state.CoolingUntil is null || state.CoolingUntil < now) && now - state.Touched >= IdleTtl)
            {
                _state.TryRemove(entry);
            }
        }
    }
}

/// <summary>
/// Starts work a pass does not wait for (a drain, a restart, a reconstruction), once per key in flight (PLAN L5, from
/// spdk): the level-triggered reconciler reads its outcome in the facts of a later pass. Its exceptions are observed
/// here, not lost in a discarded task: a cancellation is a stop, anything else goes to the error handler.
/// </summary>
/// <typeparam name="TKey">What identifies the work.</typeparam>
public sealed class FireAndForget<TKey>
    where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, Task> _inFlight;
    private readonly Action<TKey, Exception> _onError;

    /// <summary>A dispatcher.</summary>
    /// <param name="onError">Told of a work that threw.</param>
    /// <param name="comparer">Compares the keys.</param>
    public FireAndForget(Action<TKey, Exception> onError, IEqualityComparer<TKey>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(onError);
        _onError = onError;
        _inFlight = new ConcurrentDictionary<TKey, Task>(comparer);
    }

    /// <summary>The works in flight.</summary>
    public int InFlight => _inFlight.Count;

    /// <summary>Whether a work of this key runs.</summary>
    /// <param name="key">The key.</param>
    /// <returns>Whether it runs.</returns>
    public bool IsInFlight(TKey key) => _inFlight.ContainsKey(key);

    /// <summary>Starts a work unless one of the same key runs.</summary>
    /// <param name="key">The key.</param>
    /// <param name="work">The work.</param>
    /// <param name="cancellationToken">Stops it: the process stops.</param>
    /// <returns>Whether this call started it.</returns>
    public bool TryDispatch(TKey key, Func<CancellationToken, Task> work, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_inFlight.TryAdd(key, gate.Task))
        {
            return false;
        }
        _ = RunAsync(key, work, gate, cancellationToken);
        return true;
    }

    /// <summary>Waits for the works in flight: a test's, or a stop's.</summary>
    /// <returns>A task.</returns>
    public Task WhenIdleAsync() => Task.WhenAll(_inFlight.Values);

    private async Task RunAsync(TKey key, Func<CancellationToken, Task> work, TaskCompletionSource gate, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Yield();
            await work(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A stop: the reconciler dispatches it again at its next pass.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _onError(key, exception);
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
            gate.TrySetResult();
        }
    }
}

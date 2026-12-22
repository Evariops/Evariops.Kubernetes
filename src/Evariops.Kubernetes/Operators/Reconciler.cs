using System.Collections.Concurrent;
using System.Diagnostics;
using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Internal;

namespace Evariops.Kubernetes.Operators;

/// <summary>Wakes a key, for a cause, in a trace context (default: none).</summary>
/// <typeparam name="TKey">The key.</typeparam>
/// <param name="key">The key.</param>
/// <param name="cause">Why.</param>
/// <param name="context">The operation the cause belongs to; the pass continues it.</param>
public delegate void Wake<in TKey>(TKey key, EdgeCause cause, ActivityContext context);

/// <summary>
/// A source of wakes (PLAN L5): a cache's changes, a resync, an agent's stream. The reconciler coalesces them per key,
/// so a source wakes freely; a source that loses a wake is caught by the resync.
/// </summary>
/// <typeparam name="TKey">The key.</typeparam>
public interface IEdgeSource<TKey>
{
    /// <summary>Starts waking keys.</summary>
    /// <param name="wake">What wakes a key.</param>
    /// <returns>Disposed, the source stops.</returns>
    IDisposable Subscribe(Wake<TKey> wake);
}

/// <summary>A reconciler, as a host runs it, whatever its types (<see cref="Reconciler{TKey, TObs, TAction, TBlocker}"/>).</summary>
public interface IReconciler
{
    /// <summary>Its name.</summary>
    string Name { get; }

    /// <summary>Runs its workers and its sources until cancelled.</summary>
    /// <param name="cancellationToken">Stops it.</param>
    /// <returns>A task that completes once stopped.</returns>
    Task RunAsync(CancellationToken cancellationToken = default);

    /// <summary>Its liveness: its oldest pass in flight, and its oldest key waiting.</summary>
    /// <param name="stuckAfter">How long a pass may run: by default a minute past its timeout, a pass that ignores its cancellation.</param>
    /// <param name="backlogAfter">How long a key may wait: 5 minutes by default.</param>
    /// <returns>The probe.</returns>
    IProbe LivenessProbe(TimeSpan? stuckAfter = null, TimeSpan? backlogAfter = null);
}

/// <summary>How a <see cref="Reconciler{TKey, TObs, TAction, TBlocker}"/> runs.</summary>
public sealed record ReconcilerOptions
{
    /// <summary>The defaults.</summary>
    public static ReconcilerOptions Default { get; } = new();

    /// <summary>The passes run at once, on different keys: 4 by default.</summary>
    public int Workers { get; init; } = 4;

    /// <summary>The leadership the passes run under: a follower keeps its queue warm and runs nothing. None by default.</summary>
    public ILeadership? Leadership { get; init; }

    /// <summary>The clock.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Where the transitions and the failures are logged.</summary>
    public IKubernetesLog Log { get; init; } = NullKubernetesLog.Instance;

    /// <summary>
    /// The passes a key may run at pass speed before its budget bites: 10 by default. A runaway decision, sustained, is
    /// held to one pass per <see cref="DampingPeriod"/>; a burst of real work is not felt.
    /// </summary>
    public int DampingBurst { get; init; } = 10;

    /// <summary>How long a pass of the budget takes to come back: one second by default.</summary>
    public TimeSpan DampingPeriod { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The longest a pass may run: one that hangs is cancelled and tried again, instead of holding its worker. Default:
    /// 10 minutes.
    /// </summary>
    public TimeSpan PassTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>The first retry of a pass that threw, doubled at each failure in a row: one second by default.</summary>
    public TimeSpan RetryBase { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait between two tries of a failing key: 10 seconds by default, under any resync.</summary>
    public TimeSpan RetryMax { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>A failure that lasts is logged with its exception again every this many passes: 30 by default.</summary>
    public int LogFailureEvery { get; init; } = 30;

    /// <summary>
    /// The entries kept in each key's trace: 32 by default. Passes in a row with the same cause that do
    /// nothing for the same reason are one entry, so that a key at rest costs a few hundred bytes and its last transitions
    /// stay in sight.
    /// </summary>
    public int TraceDepth { get; init; } = 32;

    /// <summary>
    /// The identical passes in a row that do nothing for a blocker that is not settled, after which the blockage is
    /// logged as a warning: 20 by default. A stable state is silent; a blockage that lasts is not.
    /// </summary>
    public int StuckAfter { get; init; } = 20;

    /// <summary>A key with no pass for this long is forgotten: its trace, its budget, its failures. 6 hours by default.</summary>
    public TimeSpan ForgetAfter { get; init; } = TimeSpan.FromHours(6);
}

/// <summary>
/// The Observe → Decide → Act → Publish engine (PLAN L5, from spdk's <c>ReconcilerHost</c>), on the work queue of L4:
/// one pass in flight per key, the wakes of a key coalesced, the keys in parallel. A pass observes (the only reads),
/// decides (pure: no I/O, no clock, no randomness), acts at most once, and publishes its facts. The leadership is
/// checked again before the action and before the publication, and its end cancels the pass in flight, action included:
/// another process may lead a few seconds later. A pass that runs past its deadline is cancelled too. Only a transition
/// of a key's verdict is logged; a blockage that lasts is logged once, as a warning. A pass that throws comes back after
/// its backoff.
/// </summary>
/// <remarks>
/// A pass that does nothing allocates nothing (PLAN annex C) when its observation and its blocker do not: the per-key
/// state is allocated once, and its trace grows with its transitions.
/// </remarks>
/// <typeparam name="TKey">The key: what a pass is about.</typeparam>
/// <typeparam name="TObs">What a pass observes.</typeparam>
/// <typeparam name="TAction">The actions.</typeparam>
/// <typeparam name="TBlocker">The reasons to do nothing.</typeparam>
public abstract class Reconciler<TKey, TObs, TAction, TBlocker> : IReconciler, IQueueGauge
    where TKey : notnull, IEquatable<TKey>
{
    private static readonly TimeSpan SweepPeriod = TimeSpan.FromMinutes(10);
    private static readonly int Causes = Enum.GetValues<EdgeCause>().Length;

    private readonly ConcurrentDictionary<TKey, KeyState> _keys = new();
    private readonly Progress _progress;
    private readonly long[] _passesByCause = new long[Causes];
    private readonly List<IEdgeSource<TKey>> _sources = [];
    private readonly TimeProvider _time;
    private readonly KubernetesLog _log;
    private readonly Wake<TKey> _wake;
    private long _lastSweep;
    private int _running;

    /// <summary>A reconciler.</summary>
    /// <param name="name">Its name, in the logs, the spans and the gauges: <c>ReplicaSync</c>.</param>
    /// <param name="options">How it runs.</param>
    protected Reconciler(string name, ReconcilerOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Name = name;
        Options = options ?? ReconcilerOptions.Default;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Options.PassTimeout, TimeSpan.Zero, nameof(options));
        _time = Options.TimeProvider;
        _progress = new Progress(_time);
        _log = new KubernetesLog(Options.Log, "Evariops.Kubernetes.Reconcilers");
        _lastSweep = _time.GetTimestamp();
        Queue = new WorkQueue<TKey>(new WorkQueueOptions
        {
            TimeProvider = _time,
            BaseBackoff = Options.RetryBase / 2,
            MaxBackoff = Options.RetryMax,
            DampingBurst = Options.DampingBurst,
            DampingPeriod = Options.DampingPeriod,
        });
        _wake = Requeue;
    }

    /// <summary>The reconciler's name.</summary>
    public string Name { get; }

    /// <summary>How it runs.</summary>
    public ReconcilerOptions Options { get; }

    /// <summary>Its queue.</summary>
    public WorkQueue<TKey> Queue { get; }

    /// <summary>How many keys it tracks: their trace, their budget, their failures.</summary>
    public int TrackedKeys => _keys.Count;

    /// <summary>
    /// Wakes a key. The wakes of a key waiting or in its pass coalesce into one pass more: the first cause names the
    /// pass, the first context is its parent, the others its links.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="cause">Why.</param>
    /// <param name="context">The operation the cause belongs to: the current span when left out.</param>
    public void Requeue(TKey key, EdgeCause cause, ActivityContext context = default)
    {
        if (context == default && Activity.Current is { Recorded: true } current)
        {
            context = current.Context;
        }
        Pend(key, cause, context);
        Queue.Add(key);
    }

    /// <summary>Adds a source of wakes, subscribed while the reconciler runs.</summary>
    /// <param name="source">The source.</param>
    /// <returns>This reconciler.</returns>
    public Reconciler<TKey, TObs, TAction, TBlocker> AddSource(IEdgeSource<TKey> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (_sources)
        {
            _sources.Add(source);
        }
        return this;
    }

    /// <summary>The passes run, by cause, since the start: a key woken by its resync alone has edges that do not fire.</summary>
    /// <param name="cause">The cause.</param>
    /// <returns>The count.</returns>
    public long PassesBy(EdgeCause cause) => Interlocked.Read(ref _passesByCause[(int)cause]);

    /// <summary>
    /// The last passes of a key, the oldest first: the on-call tool. Those in a row with the same cause that did
    /// nothing for the same reason are one entry (<see cref="VerdictTraceEntry{TAction, TBlocker}.Passes"/>). Empty for a key that has not run.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <returns>A copy of its trace.</returns>
    public IReadOnlyList<VerdictTraceEntry<TAction, TBlocker>> GetTrace(TKey key)
        => _keys.TryGetValue(key, out KeyState? state) ? state.Trace() : [];

    /// <summary>The liveness probe of this reconciler: its oldest pass in flight, and its oldest key waiting.</summary>
    /// <param name="stuckAfter">How long a pass may run: by default a minute past its timeout, a pass that ignores its cancellation.</param>
    /// <param name="backlogAfter">How long a key may wait: 5 minutes by default.</param>
    /// <returns>The probe, named after the reconciler: <c>replicasync-queue</c>.</returns>
    public IProbe LivenessProbe(TimeSpan? stuckAfter = null, TimeSpan? backlogAfter = null)
        => Probes.Queue(Name.ToLowerInvariant() + "-queue", Queue, stuckAfter ?? Options.PassTimeout + TimeSpan.FromMinutes(1), backlogAfter);

    string IQueueGauge.Kind => Name;

    int IQueueGauge.Depth => Queue.Depth;

    int IQueueGauge.InFlight => Queue.InFlight;

    TimeSpan IQueueGauge.OldestWaiting => Queue.OldestWaiting;

    TimeSpan IQueueGauge.OldestInFlight => Queue.OldestInFlight;

    TimeSpan? IQueueGauge.SinceSuccess => _keys.IsEmpty || Options.Leadership is { IsLeader: false } ? null : _progress.Elapsed;

    /// <summary>
    /// Runs the workers and the sources until cancelled. Under a leadership, the workers wait while this process does
    /// not lead; the sources run anyway, and the queue stays warm for the takeover.
    /// </summary>
    /// <param name="cancellationToken">Stops it.</param>
    /// <returns>A task that completes once stopped.</returns>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
        {
            throw new InvalidOperationException("A reconciler runs once.");
        }
        OperatorTelemetry.Track(this);
        var subscriptions = new List<IDisposable>();
        try
        {
            lock (_sources)
            {
                foreach (IEdgeSource<TKey> source in _sources)
                {
                    subscriptions.Add(source.Subscribe(_wake));
                }
            }
            _log.Information($"The reconciler {Name} runs, {Options.Workers} workers.");
            _progress.Mark();
            var workers = new Task[Options.Workers];
            for (int i = 0; i < workers.Length; i++)
            {
                workers[i] = WorkerAsync(cancellationToken);
            }
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            foreach (IDisposable subscription in subscriptions)
            {
                subscription.Dispose();
            }
            _progress.Stop();
            OperatorTelemetry.Untrack(this);
        }
    }

    private async Task WorkerAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        ILeadership? leadership = Options.Leadership;
        var deadline = new CallDeadline(Options.PassTimeout, _time);
        // One source per leadership, not per pass: a pass that does nothing allocates nothing.
        CancellationTokenSource? term = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TKey key;
                try
                {
                    if (leadership is not null && (term is null || term.IsCancellationRequested || !leadership.IsLeader))
                    {
                        (_, CancellationToken ended) = await NextLeadership.WaitAsync(leadership, cancellationToken).ConfigureAwait(false);
                        term?.Dispose();
                        term = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ended);
                        _progress.Mark();
                    }
                    key = await Queue.GetAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
                {
                    return;
                }
                if (leadership is { IsLeader: false })
                {
                    // Lost since the wait: the key waits for the next leadership, its cause kept.
                    Queue.Done(key, success: true);
                    Queue.Add(key);
                    continue;
                }
                try
                {
                    await PassAsync(key, term?.Token ?? cancellationToken, cancellationToken, deadline).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }
        finally
        {
            term?.Dispose();
        }
    }

    /// <summary>One pass of a key taken from the queue, and its end in the queue: a retry after a failure, its verdict's requeue.</summary>
    internal Task PassAsync(TKey key, CancellationToken cancellationToken) => PassAsync(key, cancellationToken, cancellationToken, null);

    private async Task PassAsync(TKey key, CancellationToken leading, CancellationToken cancellationToken, CallDeadline? deadline)
    {
        KeyState state = StateOf(key);
        (EdgeCause cause, ActivityContext parent, List<ActivityLink>? links) = state.Take();
        Interlocked.Increment(ref _passesByCause[(int)cause]);
        bool success = false;
        bool held = false;
        TimeSpan? requeue = null;
        CancellationToken bounded = deadline?.Start(leading) ?? leading;
        using Activity? pass = KubernetesTelemetry.ActivitySource.HasListeners()
            ? KubernetesTelemetry.ActivitySource.StartActivity(ActivityKind.Internal, Parent(key, parent, ref links), name: "reconcile " + Name, links: links)
            : null;
        if (pass is not null)
        {
            pass.SetTag("k8s.reconcile.key", KeyText(key));
            pass.SetTag("k8s.reconcile.cause", cause.ToString());
        }
        try
        {
            (requeue, held) = await BodyAsync(key, state, cause, pass, bounded).ConfigureAwait(false);
            state.Failures = 0;
            success = true;
            _progress.Mark();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Queue.Done(key, success: false);
            throw;
        }
        catch (OperationCanceledException) when (leading.IsCancellationRequested)
        {
            // The leadership ended under the pass. What its action did is unknown: the next leader observes it.
            state.Record(new VerdictTraceEntry<TAction, TBlocker>(_time.GetUtcNow(), cause, null, null, PassNote.LeadershipLost, null, null));
            success = true;
            held = true;
        }
        catch (Exception thrown) when (thrown is not OutOfMemoryException)
        {
            Exception exception = thrown is OperationCanceledException && bounded.IsCancellationRequested
                ? new TimeoutException($"The pass ran past its {Options.PassTimeout.TotalSeconds:0.###} s and was cancelled.", thrown)
                : thrown;
            int failures = ++state.Failures;
            if (failures == 1 || failures % Options.LogFailureEvery == 0)
            {
                _log.Warning($"The pass of {Name}[{KeyText(key)}] failed ({failures} in a row): retried after a backoff.", exception);
            }
            state.Record(new VerdictTraceEntry<TAction, TBlocker>(_time.GetUtcNow(), cause, null, null, PassNote.Failed, null, exception));
            pass?.SetStatus(ActivityStatusCode.Error, exception.Message);
            pass?.AddException(exception);
        }
        finally
        {
            deadline?.Stop();
        }
        Queue.Done(key, success);
        if (!success)
        {
            Pend(key, EdgeCause.Retry, pass?.Context ?? default, link: true);
            Queue.AddWithBackoff(key);
        }
        else if (held)
        {
            Queue.Add(key);
        }
        else if (requeue is { } delay)
        {
            Pend(key, EdgeCause.Scheduled, default);
            Queue.AddAfter(key, delay);
        }
        Sweep();
    }

    private async ValueTask<(TimeSpan? Requeue, bool Held)> BodyAsync(TKey key, KeyState state, EdgeCause cause, Activity? pass, CancellationToken cancellationToken)
    {
        TObs observation;
        using (StartStep(pass, "observe"))
        {
            observation = await ObserveAsync(key, cancellationToken).ConfigureAwait(false);
        }
        Verdict<TAction, TBlocker> verdict = Decide(in observation);
        // The premises before the action: what the verdict was taken on, not the world it left.
        string? premises = DescribeObservation(in observation);
        if (pass is not null)
        {
            pass.SetTag("k8s.reconcile.verdict", verdict.ToString());
            if (premises is not null)
            {
                pass.SetTag("k8s.reconcile.premises", premises);
            }
        }
        ILeadership? leadership = Options.Leadership;
        ActionResult? result = null;
        if (verdict.IsAct)
        {
            if (leadership is { IsLeader: false })
            {
                state.Record(new VerdictTraceEntry<TAction, TBlocker>(_time.GetUtcNow(), cause, verdict, null, PassNote.LeadershipLostBeforeAct, premises, null));
                return (null, true);
            }
            using (StartStep(pass, "act"))
            {
                result = await ActAsync(key, verdict.Action!, cancellationToken).ConfigureAwait(false);
            }
            pass?.SetTag("k8s.reconcile.result", result.ToString());
        }
        if (leadership is { IsLeader: false })
        {
            state.Record(new VerdictTraceEntry<TAction, TBlocker>(_time.GetUtcNow(), cause, verdict, result, PassNote.LeadershipLostBeforePublish, premises, null));
            return (null, true);
        }
        using (StartStep(pass, "publish"))
        {
            await PublishAsync(key, observation, verdict, result, cancellationToken).ConfigureAwait(false);
        }
        state.Record(new VerdictTraceEntry<TAction, TBlocker>(_time.GetUtcNow(), cause, verdict, result, PassNote.None, premises, null));
        Speak(key, state, cause, verdict, result, premises);
        return (verdict.RequeueAfter, false);
    }

    /// <summary>
    /// Two opposed rules: only a transition speaks, so a stable state costs no line; a blockage that lasts speaks once,
    /// as a warning, since a stable blockage would otherwise stay silent.
    /// </summary>
    private void Speak(TKey key, KeyState state, EdgeCause cause, Verdict<TAction, TBlocker> verdict, ActionResult? result, string? premises)
    {
        if (!state.HasSpoken || !state.LastSpoken.Equals(verdict))
        {
            state.HasSpoken = true;
            state.LastSpoken = verdict;
            state.Streak = 0;
            _log.Information($"{Name}[{KeyText(key)}] {cause} → {verdict}{(result is null ? "" : " [" + result + "]")}{(premises is null ? "" : " on " + premises)}");
            return;
        }
        if (result is not null || verdict.IsAct || IsSettled(verdict.Blocker!))
        {
            return;
        }
        if (++state.Streak == Options.StuckAfter)
        {
            _log.Warning($"{Name}[{KeyText(key)}] stuck on {verdict} for {state.Streak} passes in a row{(premises is null ? "" : " on " + premises)}: decidable, and nothing moves.");
        }
    }

    private static Activity? StartStep(Activity? pass, string step)
        => pass is null ? null : KubernetesTelemetry.ActivitySource.StartActivity(step, ActivityKind.Internal);

    /// <summary>The pass's parent: the long operation its key is in, when there is one, the cause then a link; else its first cause.</summary>
    private ActivityContext Parent(TKey key, ActivityContext cause, ref List<ActivityLink>? links)
    {
        ActivityContext operation = OperationOf(key);
        if (operation == default)
        {
            return cause;
        }
        if (cause != default)
        {
            (links ??= []).Insert(0, new ActivityLink(cause));
        }
        return operation;
    }

    private void Pend(TKey key, EdgeCause cause, ActivityContext context, bool link = false)
        => StateOf(key).Pend(cause, context, link);

    private KeyState StateOf(TKey key)
        => _keys.TryGetValue(key, out KeyState? state) ? state : _keys.GetOrAdd(key, static (_, depth) => new KeyState(depth), Options.TraceDepth);

    /// <summary>Forgets the keys idle for <see cref="ReconcilerOptions.ForgetAfter"/>, at most once every 10 minutes.</summary>
    internal void Sweep()
    {
        long now = _time.GetTimestamp();
        long last = Interlocked.Read(ref _lastSweep);
        if (_time.GetElapsedTime(last, now) < SweepPeriod || Interlocked.CompareExchange(ref _lastSweep, now, last) != last)
        {
            return;
        }
        foreach (KeyValuePair<TKey, KeyState> pair in _keys)
        {
            if (pair.Value.IsIdle(_time.GetUtcNow().UtcTicks, Options.ForgetAfter))
            {
                _keys.TryRemove(pair);
                Queue.Forget(pair.Key);
            }
        }
    }

    /// <summary>The fresh reads of a pass: its only I/O before the action.</summary>
    /// <param name="key">The key.</param>
    /// <param name="cancellationToken">Cancels the pass.</param>
    /// <returns>What it observed.</returns>
    protected abstract ValueTask<TObs> ObserveAsync(TKey key, CancellationToken cancellationToken);

    /// <summary>Decides, from the observation alone: no I/O, no clock, no randomness, no configuration read. Delegate to a static pure function, tested alone.</summary>
    /// <param name="observation">What the pass observed.</param>
    /// <returns>The verdict.</returns>
    protected abstract Verdict<TAction, TBlocker> Decide(in TObs observation);

    /// <summary>Takes the one action of the pass: idempotent, or guarded. A modelled refusal is a result, not an exception.</summary>
    /// <param name="key">The key.</param>
    /// <param name="action">The action.</param>
    /// <param name="cancellationToken">Cancels the pass.</param>
    /// <returns>What it did.</returns>
    protected abstract ValueTask<ActionResult> ActAsync(TKey key, TAction action, CancellationToken cancellationToken);

    /// <summary>Publishes the pass's facts: a status, a condition, an Event. Nothing by default.</summary>
    /// <param name="key">The key.</param>
    /// <param name="observation">What the pass observed.</param>
    /// <param name="verdict">What it decided.</param>
    /// <param name="result">What its action did; <see langword="null"/> without action.</param>
    /// <param name="cancellationToken">Cancels the pass.</param>
    /// <returns>A task.</returns>
    protected virtual ValueTask PublishAsync(TKey key, TObs observation, Verdict<TAction, TBlocker> verdict, ActionResult? result, CancellationToken cancellationToken)
        => default;

    /// <summary>
    /// Whether a blocker is a state of rest (in sync, leaving) rather than a wait on something: a key at rest stays so
    /// without end, and is never called stuck.
    /// </summary>
    /// <param name="blocker">The blocker.</param>
    /// <returns>Whether it is a state of rest.</returns>
    protected abstract bool IsSettled(TBlocker blocker);

    /// <summary>
    /// The facts a verdict was taken on, in one line, for the trace and the logs: a projection of the observation, never
    /// a new read. <see langword="null"/> by default.
    /// </summary>
    /// <param name="observation">What the pass observed.</param>
    /// <returns>The summary, or <see langword="null"/>.</returns>
    protected virtual string? DescribeObservation(in TObs observation) => null;

    /// <summary>
    /// The long operation the key's subject is in (a rollout, a maintenance round), read from a cache: a pass that works
    /// for it is its child, and links the cause that woke it. None by default.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <returns>The operation's context, or none.</returns>
    protected virtual ActivityContext OperationOf(TKey key) => default;

    /// <summary>The key in the logs and the spans: its <c>ToString()</c> by default.</summary>
    /// <param name="key">The key.</param>
    /// <returns>The text.</returns>
    protected virtual string KeyText(TKey key) => key.ToString() ?? "";

    /// <summary>A key's state: its pending wake, its trace, what it said last, its failures. Allocated once per key.</summary>
    private sealed class KeyState(int depth)
    {
        private const int MaxLinks = 8;

        private readonly Lock _gate = new();
        private readonly int _depth = Math.Max(1, depth);
        private VerdictTraceEntry<TAction, TBlocker>[] _ring = [];
        private int _next;
        private int _count;
        private EdgeCause? _cause;
        private EdgeCause _lastCause = EdgeCause.Changed;
        private ActivityContext _parent;
        private List<ActivityLink>? _links;
        private bool _pending;
        private long _lastPass;

        public bool HasSpoken;
        public Verdict<TAction, TBlocker> LastSpoken;
        public int Streak;
        public int Failures;

        public void Pend(EdgeCause cause, ActivityContext context, bool link)
        {
            lock (_gate)
            {
                _pending = true;
                _cause ??= cause;
                if (context == default)
                {
                    return;
                }
                if (!link && _parent == default)
                {
                    _parent = context;
                }
                else if ((_links?.Count ?? 0) < MaxLinks)
                {
                    (_links ??= []).Add(new ActivityLink(context));
                }
            }
        }

        /// <summary>The wake of the pass that starts: its cause (the last one when the wakes came during the previous pass), its parent, its links.</summary>
        public (EdgeCause Cause, ActivityContext Parent, List<ActivityLink>? Links) Take()
        {
            lock (_gate)
            {
                EdgeCause cause = _cause ?? _lastCause;
                (ActivityContext parent, List<ActivityLink>? links) = (_parent, _links);
                _lastCause = cause;
                _cause = null;
                _parent = default;
                _links = null;
                _pending = false;
                return (cause, parent, links);
            }
        }

        public void Record(in VerdictTraceEntry<TAction, TBlocker> entry)
        {
            lock (_gate)
            {
                _lastPass = entry.At.UtcTicks;
                if (_count > 0)
                {
                    ref VerdictTraceEntry<TAction, TBlocker> last = ref _ring[(_next - 1 + _ring.Length) % _ring.Length];
                    if (last.IsSameRest(entry))
                    {
                        last = entry with { Passes = last.Passes + 1 };
                        return;
                    }
                }
                if (_count == _ring.Length && _count < _depth)
                {
                    // Not wrapped yet: the ring grows with what the key goes through, up to its depth.
                    Array.Resize(ref _ring, Math.Min(_depth, Math.Max(4, _count * 2)));
                    _next = _count;
                }
                _ring[_next] = entry;
                _next = (_next + 1) % _ring.Length;
                _count = Math.Min(_count + 1, _ring.Length);
            }
        }

        public VerdictTraceEntry<TAction, TBlocker>[] Trace()
        {
            lock (_gate)
            {
                if (_count == 0)
                {
                    // Known, and its first pass not ended: no ring yet.
                    return [];
                }
                var trace = new VerdictTraceEntry<TAction, TBlocker>[_count];
                int start = (_next - _count + _ring.Length) % _ring.Length;
                for (int i = 0; i < _count; i++)
                {
                    trace[i] = _ring[(start + i) % _ring.Length];
                }
                return trace;
            }
        }

        public bool IsIdle(long now, TimeSpan forgetAfter)
        {
            lock (_gate)
            {
                return !_pending && _count > 0 && now - _lastPass >= forgetAfter.Ticks;
            }
        }
    }
}

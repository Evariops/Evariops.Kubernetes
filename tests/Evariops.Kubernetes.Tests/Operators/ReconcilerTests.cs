using System.Collections.Concurrent;
using System.Diagnostics;
using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Operators;

/// <summary>The Observe → Decide → Act → Publish engine (PLAN L5), with the semantics of spdk's reconciler tests.</summary>
[Collection(nameof(ProcessTelemetry))]
public sealed class ReconcilerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public enum Blocker
    {
        Synced,
        Waiting,
    }

    public sealed record Push(int To);

    public readonly record struct Seen(int Value, int Wanted, bool Blocked, TimeSpan? Again);

    /// <summary>Pushes each key's value to the wanted one, one step per pass.</summary>
    private sealed class Pusher(ReconcilerOptions options) : Reconciler<string, Seen, Push, Blocker>("Pusher", options)
    {
        public ConcurrentDictionary<string, int> World { get; } = new();

        public ConcurrentDictionary<string, int> Wanted { get; } = new();

        public ConcurrentQueue<string> Acted { get; } = new();

        public ConcurrentQueue<string> Published { get; } = new();

        public bool Blocked { get; set; }

        public TimeSpan? Again { get; set; }

        public Exception? Throw { get; set; }

        public Action<string>? DuringObserve { get; set; }

        public Action<string>? DuringAct { get; set; }

        /// <summary>An action that lasts until it is cancelled, when set.</summary>
        public TaskCompletionSource? Hanging { get; set; }

        public ActivityContext Operation { get; set; }

        protected override ValueTask<Seen> ObserveAsync(string key, CancellationToken cancellationToken)
        {
            DuringObserve?.Invoke(key);
            if (Throw is { } exception)
            {
                throw exception;
            }
            return new(new Seen(World.GetValueOrDefault(key), Wanted.GetValueOrDefault(key), Blocked, Again));
        }

        protected override Verdict<Push, Blocker> Decide(in Seen observation)
            => observation.Blocked ? Verdict<Push, Blocker>.NoOp(Blocker.Waiting, "the gate", observation.Again)
                : observation.Value == observation.Wanted ? Verdict<Push, Blocker>.NoOp(Blocker.Synced, requeueAfter: observation.Again)
                : Verdict<Push, Blocker>.Act(new Push(observation.Wanted));

        protected override async ValueTask<ActionResult> ActAsync(string key, Push action, CancellationToken cancellationToken)
        {
            DuringAct?.Invoke(key);
            if (Hanging is { } hanging)
            {
                hanging.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, Options.TimeProvider, cancellationToken);
            }
            World[key] = action.To;
            Acted.Enqueue(key);
            return ActionResult.Applied;
        }

        protected override ValueTask PublishAsync(string key, Seen observation, Verdict<Push, Blocker> verdict, ActionResult? result, CancellationToken cancellationToken)
        {
            Published.Enqueue(key);
            return default;
        }

        protected override bool IsSettled(Blocker blocker) => blocker == Blocker.Synced;

        protected override string? DescribeObservation(in Seen observation) => $"value={observation.Value} wanted={observation.Wanted}";

        protected override ActivityContext OperationOf(string key) => Operation;
    }

    private sealed class Captured : IKubernetesLog
    {
        public ConcurrentQueue<(KubernetesLogLevel Level, string Message, Exception? Exception)> Lines { get; } = new();

        public bool IsEnabled(KubernetesLogLevel level) => true;

        public void Write(KubernetesLogLevel level, string category, string message, Exception? exception) => Lines.Enqueue((level, message, exception));
    }

    private static ReconcilerOptions Options(ManualTimeProvider? time = null, IKubernetesLog? log = null) => new()
    {
        TimeProvider = time ?? new ManualTimeProvider(),
        Log = log ?? NullKubernetesLog.Instance,
        DampingBurst = 0,
    };

    /// <summary>Takes the key from the queue and runs its pass, as a worker does.</summary>
    private static async Task PassAsync(Pusher pusher, string key)
    {
        Assert.True(pusher.Queue.TryTake(out string taken));
        Assert.Equal(key, taken);
        await pusher.PassAsync(taken, Ct);
    }

    [Fact]
    public async Task A_pass_acts_once_publishes_and_the_next_one_finds_the_key_in_sync()
    {
        var pusher = new Pusher(Options());
        pusher.Wanted["a"] = 3;

        pusher.Requeue("a", EdgeCause.Changed);
        await PassAsync(pusher, "a");
        Assert.Equal(["a"], pusher.Acted);
        Assert.Equal(["a"], pusher.Published);
        pusher.Requeue("a", EdgeCause.SelfAction);
        await PassAsync(pusher, "a");

        Assert.Single(pusher.Acted);
        IReadOnlyList<VerdictTraceEntry<Push, Blocker>> trace = pusher.GetTrace("a");
        Assert.Equal(Verdict<Push, Blocker>.Act(new Push(3)), trace[0].Verdict);
        Assert.Equal((ActionResult.Applied, "value=0 wanted=3"), (trace[0].Result!.Value, trace[0].Observation));
        Assert.Equal(Verdict<Push, Blocker>.NoOp(Blocker.Synced), trace[1].Verdict);
        Assert.Equal((EdgeCause.Changed, EdgeCause.SelfAction), (trace[0].Cause, trace[1].Cause));
        Assert.Equal((1, 1), (pusher.PassesBy(EdgeCause.Changed), pusher.PassesBy(EdgeCause.SelfAction)));
    }

    [Fact]
    public async Task The_wakes_during_a_pass_make_one_pass_more_named_by_the_first()
    {
        var pusher = new Pusher(Options());
        pusher.DuringObserve = key =>
        {
            pusher.DuringObserve = null;
            pusher.Requeue(key, EdgeCause.External);
            pusher.Requeue(key, EdgeCause.Resync);
            pusher.Requeue(key, EdgeCause.Changed);
        };

        pusher.Requeue("a", EdgeCause.Changed);
        await PassAsync(pusher, "a");

        Assert.Equal(1, pusher.Queue.Depth);
        await PassAsync(pusher, "a");
        Assert.Equal(0, pusher.Queue.Depth);
        Assert.Equal([EdgeCause.Changed, EdgeCause.External], pusher.GetTrace("a").Select(e => e.Cause));
    }

    [Fact]
    public async Task Only_a_transition_is_logged_and_a_lasting_blockage_once_as_a_warning()
    {
        var log = new Captured();
        var pusher = new Pusher(Options(log: log) with { StuckAfter = 3 }) { Blocked = true };

        for (int i = 0; i < 8; i++)
        {
            pusher.Requeue("a", EdgeCause.Resync);
            await PassAsync(pusher, "a");
        }

        (KubernetesLogLevel Level, string Message, Exception? _)[] lines = [.. log.Lines.Where(l => l.Message.StartsWith("Pusher[", StringComparison.Ordinal))];
        Assert.Equal(2, lines.Length);
        Assert.Equal((KubernetesLogLevel.Information, "Pusher[a] Resync → NoOp(Waiting: the gate) on value=0 wanted=0"), (lines[0].Level, lines[0].Message));
        Assert.Equal(KubernetesLogLevel.Warning, lines[1].Level);
        Assert.Contains("stuck on NoOp(Waiting: the gate) for 3 passes", lines[1].Message, StringComparison.Ordinal);

        // A state of rest is not a blockage: it speaks once, and never as stuck.
        pusher.Blocked = false;
        for (int i = 0; i < 8; i++)
        {
            pusher.Requeue("a", EdgeCause.Resync);
            await PassAsync(pusher, "a");
        }
        Assert.Equal(3, log.Lines.Count(l => l.Message.StartsWith("Pusher[", StringComparison.Ordinal)));
        Assert.Equal(KubernetesLogLevel.Information, log.Lines.Last().Level);
    }

    [Fact]
    public async Task A_leadership_lost_during_the_pass_neither_acts_nor_publishes()
    {
        var leadership = new FakeLeadership();
        leadership.Grant();
        var pusher = new Pusher(Options() with { Leadership = leadership });
        pusher.Wanted["a"] = 1;
        pusher.DuringObserve = _ => leadership.Revoke();

        pusher.Requeue("a", EdgeCause.Changed);
        await PassAsync(pusher, "a");

        Assert.Empty(pusher.Acted);
        Assert.Empty(pusher.Published);
        Assert.Equal(PassNote.LeadershipLostBeforeAct, pusher.GetTrace("a")[0].Note);
        // The key waits for the next leadership.
        Assert.Equal(1, pusher.Queue.Depth);

        // Lost during the action: done, and not published.
        leadership.Grant();
        pusher.DuringObserve = null;
        pusher.DuringAct = _ => leadership.Revoke();
        await PassAsync(pusher, "a");
        Assert.Equal(["a"], pusher.Acted);
        Assert.Empty(pusher.Published);
        Assert.Equal(PassNote.LeadershipLostBeforePublish, pusher.GetTrace("a")[1].Note);
    }

    [Fact]
    public async Task A_leader_throughout_acts_and_publishes()
    {
        var leadership = new FakeLeadership();
        leadership.Grant();
        var pusher = new Pusher(Options() with { Leadership = leadership });
        pusher.Wanted["a"] = 1;

        pusher.Requeue("a", EdgeCause.Changed);
        await PassAsync(pusher, "a");

        Assert.Equal(["a"], pusher.Acted);
        Assert.Equal(["a"], pusher.Published);
        Assert.Equal(PassNote.None, pusher.GetTrace("a")[0].Note);
    }

    [Fact]
    public async Task A_standby_keeps_its_keys_and_runs_them_when_it_leads()
    {
        var leadership = new FakeLeadership();
        var pusher = new Pusher(new ReconcilerOptions { Leadership = leadership, DampingBurst = 0 });
        pusher.Wanted["a"] = 1;
        pusher.Wanted["b"] = 2;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = pusher.RunAsync(stop.Token);

        pusher.Requeue("a", EdgeCause.Changed);
        pusher.Requeue("b", EdgeCause.Changed);
        await Task.Delay(100, Ct);
        Assert.Empty(pusher.Acted);
        Assert.Equal(2, pusher.Queue.Depth);

        leadership.Grant();
        for (int i = 0; i < 200 && pusher.Acted.Count < 2; i++)
        {
            await Task.Delay(10, Ct);
        }
        Assert.Equal(["a", "b"], pusher.Acted.Order());
        await stop.CancelAsync();
        await run;
    }

    // Another process leads once the lease has expired: an action still running then is a second writer.
    [Fact]
    public async Task The_end_of_the_leadership_cancels_the_action_in_flight_and_the_key_waits_for_the_next_one()
    {
        var leadership = new FakeLeadership();
        leadership.Grant();
        var hanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pusher = new Pusher(new ReconcilerOptions { Leadership = leadership, DampingBurst = 0 }) { Hanging = hanging };
        pusher.Wanted["a"] = 1;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = pusher.RunAsync(stop.Token);
        pusher.Requeue("a", EdgeCause.Changed);
        await hanging.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        leadership.Revoke();

        await UntilAsync(() => pusher.Queue is { InFlight: 0, Depth: 1 });
        Assert.Equal(PassNote.LeadershipLost, Assert.Single(pusher.GetTrace("a")).Note);
        Assert.Empty(pusher.Acted);

        // The same reconciler under the next leadership: a fresh token, and the key it kept.
        pusher.Hanging = null;
        leadership.Grant();
        await UntilAsync(() => !pusher.Published.IsEmpty);
        Assert.Equal(["a"], pusher.Acted);
        await stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task A_pass_that_hangs_is_cancelled_at_its_timeout_and_tried_again()
    {
        var log = new Captured();
        var hanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pusher = new Pusher(new ReconcilerOptions
        {
            Log = log,
            Workers = 1,
            DampingBurst = 0,
            PassTimeout = TimeSpan.FromMilliseconds(50),
            RetryBase = TimeSpan.FromMilliseconds(10),
        })
        { Hanging = hanging };
        pusher.Wanted["a"] = 1;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = pusher.RunAsync(stop.Token);
        pusher.Requeue("a", EdgeCause.Changed);
        await hanging.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await UntilAsync(() => pusher.GetTrace("a").Count > 0);
        pusher.Hanging = null;

        await UntilAsync(() => !pusher.Published.IsEmpty);

        VerdictTraceEntry<Push, Blocker> first = pusher.GetTrace("a")[0];
        Assert.Equal(PassNote.Failed, first.Note);
        Assert.IsType<TimeoutException>(first.Failure);
        Assert.Contains(log.Lines, line => line.Exception is TimeoutException && line.Message.Contains("Pusher[a] failed", StringComparison.Ordinal));
        await stop.CancelAsync();
        await run;
        Assert.Throws<ArgumentOutOfRangeException>(() => new Pusher(new ReconcilerOptions { PassTimeout = TimeSpan.Zero }));
    }

    // The elector of a process leads once: after its loss, its wait for a leadership must not make the workers spin.
    [Fact]
    public async Task The_workers_rest_once_the_elector_has_lost()
    {
        using var server = new FakeApiServer { BookmarkInterval = null };
        using KubernetesApi api = server.CreateClient(o => o with { TimeProvider = TimeProvider.System });
        using var elector = new LeaderElector(api, new LeaderElectorOptions
        {
            LeaseName = "tests",
            Namespace = "ops",
            Identity = "a",
            LeaseDuration = TimeSpan.FromSeconds(2),
            RetryPeriod = TimeSpan.FromMilliseconds(100),
            ClockSkewMargin = TimeSpan.FromMilliseconds(200),
            ExitDelay = TimeSpan.Zero,
        });
        var leadership = new CountedLeadership(elector);
        var pusher = new Pusher(new ReconcilerOptions { Leadership = leadership, DampingBurst = 0 });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = pusher.RunAsync(stop.Token);
        Task electing = elector.RunAsync(stop.Token);
        pusher.Requeue("a", EdgeCause.Changed);
        await UntilAsync(() => !pusher.Published.IsEmpty);

        await api.DeleteAsync<V1Lease>("ops", "tests", cancellationToken: Ct);
        await Assert.ThrowsAsync<LeadershipLostException>(() => electing.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        for (int i = 0; i < 8; i++)
        {
            pusher.Requeue("k" + i, EdgeCause.Changed);
        }
        await Task.Delay(500, Ct);

        // Four workers, each at rest after a few looks.
        Assert.InRange(leadership.Waits, 1, 60);
        Assert.Equal(8, pusher.Queue.Depth);
        await stop.CancelAsync();
        await run;
    }

    private sealed class CountedLeadership(ILeadership inner) : ILeadership
    {
        private int _waits;

        public int Waits => Volatile.Read(ref _waits);

        public bool IsLeader => inner.IsLeader;

        public LeadershipTerm? Term => inner.Term;

        public DateTimeOffset? LeaderSince => inner.LeaderSince;

        public CancellationToken LeadershipEnded => inner.LeadershipEnded;

        public Task WaitForLeadershipAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _waits);
            return inner.WaitForLeadershipAsync(cancellationToken);
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        long deadline = Environment.TickCount64 + 10_000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < deadline, "the condition never held");
            await Task.Delay(5, Ct);
        }
    }

    // 3.5 KB a key, whatever it lived: 67 MiB for 20,000 volumes at rest.
    [Fact]
    public async Task The_passes_of_a_key_at_rest_are_one_entry_of_its_trace()
    {
        var pusher = new Pusher(Options() with { TraceDepth = 6 });
        pusher.Wanted["a"] = 1;
        for (int i = 0; i < 20; i++)
        {
            pusher.Requeue("a", EdgeCause.Resync);
            await PassAsync(pusher, "a");
        }

        IReadOnlyList<VerdictTraceEntry<Push, Blocker>> trace = pusher.GetTrace("a");
        Assert.Equal([1, 19], trace.Select(e => e.Passes));
        Assert.Equal([true, false], trace.Select(e => e.Verdict!.Value.IsAct));

        // The ring grows, then turns, in order; a rest after an action is a new entry.
        for (int wanted = 2; wanted < 9; wanted++)
        {
            pusher.Wanted["a"] = wanted;
            pusher.Requeue("a", EdgeCause.Changed);
            await PassAsync(pusher, "a");
            pusher.Requeue("a", EdgeCause.Resync);
            await PassAsync(pusher, "a");
        }
        trace = pusher.GetTrace("a");
        Assert.Equal([new Push(6), null, new Push(7), null, new Push(8), null], trace.Select(e => e.Verdict!.Value.Action));
        Assert.All(trace, e => Assert.Equal(1, e.Passes));
    }

    [Fact]
    public async Task A_failed_pass_is_logged_with_its_exception_and_retried_after_its_backoff()
    {
        var time = new ManualTimeProvider();
        var log = new Captured();
        var pusher = new Pusher(Options(time, log) with { LogFailureEvery = 3 }) { Throw = new InvalidOperationException("the agent is gone") };

        pusher.Requeue("a", EdgeCause.Changed);
        await PassAsync(pusher, "a");

        (KubernetesLogLevel level, string message, Exception? exception) = Assert.Single(log.Lines, l => l.Level == KubernetesLogLevel.Warning);
        Assert.Contains("Pusher[a] failed (1 in a row)", message, StringComparison.Ordinal);
        Assert.Same(pusher.Throw, exception);
        Assert.Equal(PassNote.Failed, pusher.GetTrace("a")[0].Note);
        Assert.Same(pusher.Throw, pusher.GetTrace("a")[0].Failure);
        Assert.Equal((0, 1), (pusher.Queue.Depth, pusher.Queue.Scheduled));

        // The retry comes after its backoff (between half the base and the base), named so.
        time.Advance(TimeSpan.FromSeconds(1));
        await PassAsync(pusher, "a");
        Assert.Equal(EdgeCause.Retry, pusher.GetTrace("a")[1].Cause);
        time.Advance(TimeSpan.FromSeconds(2));
        await PassAsync(pusher, "a");
        // Logged at the first failure, then every third.
        Assert.Equal(2, log.Lines.Count(l => l.Level == KubernetesLogLevel.Warning));
        Assert.Equal(TimeSpan.FromSeconds(10), pusher.Queue.Options.MaxBackoff);

        // A pass that succeeds clears the failures.
        pusher.Throw = null;
        time.Advance(TimeSpan.FromSeconds(4));
        await PassAsync(pusher, "a");
        Assert.Equal((0, 0), (pusher.Queue.Depth, pusher.Queue.Scheduled));
    }

    [Fact]
    public async Task A_verdict_that_asks_to_look_again_wakes_the_key_on_time()
    {
        var time = new ManualTimeProvider();
        var pusher = new Pusher(Options(time)) { Blocked = true, Again = TimeSpan.FromSeconds(30) };

        pusher.Requeue("a", EdgeCause.Changed);
        await PassAsync(pusher, "a");
        time.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(0, pusher.Queue.Depth);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, pusher.Queue.Depth);
        await PassAsync(pusher, "a");

        Assert.Equal(EdgeCause.Scheduled, pusher.GetTrace("a")[1].Cause);
    }

    [Fact]
    public async Task A_key_with_no_pass_for_long_is_forgotten_and_the_trace_keeps_the_last_passes()
    {
        var time = new ManualTimeProvider();
        var pusher = new Pusher(Options(time) with { TraceDepth = 4 });
        for (int i = 0; i < 6; i++)
        {
            pusher.Wanted["a"] = i;
            pusher.Requeue("a", EdgeCause.Changed);
            await PassAsync(pusher, "a");
        }
        Assert.Equal([new Push(2), new Push(3), new Push(4), new Push(5)], pusher.GetTrace("a").Select(e => e.Verdict!.Value.Action));

        time.Advance(TimeSpan.FromHours(6) + TimeSpan.FromMinutes(10));
        pusher.Requeue("b", EdgeCause.Changed);
        await PassAsync(pusher, "b");

        Assert.Equal(1, pusher.TrackedKeys);
        Assert.Empty(pusher.GetTrace("a"));
    }

    [Fact]
    public async Task A_pass_continues_the_cause_that_woke_it_with_its_steps_under_it()
    {
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == KubernetesTelemetry.ActivitySource.Name,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);
        var pusher = new Pusher(Options());
        pusher.Wanted["a"] = 1;
        var cause = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);

        pusher.Requeue("a", EdgeCause.External, cause);
        await PassAsync(pusher, "a");

        Activity pass = Assert.Single(spans, s => s.DisplayName == "reconcile Pusher" && s.TraceId == cause.TraceId);
        Assert.Equal(cause.SpanId, pass.ParentSpanId);
        Assert.Equal(("External", "Act(Push { To = 1 })"), ((string?)pass.GetTagItem("k8s.reconcile.cause"), (string?)pass.GetTagItem("k8s.reconcile.verdict")));
        Assert.Equal(["observe", "act", "publish"], spans.Where(s => s.ParentSpanId == pass.SpanId).Select(s => s.DisplayName));

        // A key in a long operation: the pass is its child, and links its cause.
        var operation = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        pusher.Operation = operation;
        pusher.Requeue("a", EdgeCause.External, cause);
        await PassAsync(pusher, "a");
        Activity child = Assert.Single(spans, s => s.DisplayName == "reconcile Pusher" && s.TraceId == operation.TraceId);
        Assert.Equal(operation.SpanId, child.ParentSpanId);
        Assert.Equal(cause.SpanId, Assert.Single(child.Links).Context.SpanId);

        // Without a cause, a root.
        pusher.Operation = default;
        pusher.Requeue("a", EdgeCause.Resync);
        await PassAsync(pusher, "a");
        Assert.Contains(spans, s => s.DisplayName == "reconcile Pusher" && s.ParentSpanId == default && (string?)s.GetTagItem("k8s.reconcile.cause") == "Resync");
    }

    [Fact]
    public void Verdicts_compare_by_what_they_say()
    {
        Assert.Equal(Verdict<Push, Blocker>.NoOp(Blocker.Waiting, "x"), Verdict<Push, Blocker>.NoOp(Blocker.Waiting, "x", TimeSpan.FromSeconds(3)));
        Assert.NotEqual(Verdict<Push, Blocker>.NoOp(Blocker.Waiting, "x"), Verdict<Push, Blocker>.NoOp(Blocker.Waiting, "y"));
        Assert.NotEqual(Verdict<Push, Blocker>.NoOp(Blocker.Synced), Verdict<Push, Blocker>.NoOp(Blocker.Waiting));
        Assert.Equal(Verdict<Push, Blocker>.Act(new Push(1)), Verdict<Push, Blocker>.Act(new Push(1)));
        Assert.NotEqual(Verdict<Push, Blocker>.Act(new Push(1)), Verdict<Push, Blocker>.Act(new Push(2)));
        Assert.Equal("NoOp(Waiting: x)", Verdict<Push, Blocker>.NoOp(Blocker.Waiting, "x").ToString());
    }
}

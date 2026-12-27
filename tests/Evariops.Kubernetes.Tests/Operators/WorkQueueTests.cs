using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Operators;

public sealed class WorkQueueTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WorkQueue<int> Queue(ManualTimeProvider time, int damping = 0, int seed = 0) => new(new WorkQueueOptions
    {
        TimeProvider = time,
        DampingBurst = damping,
        Random = new Random(seed),
    });

    private static int Take(WorkQueue<int> queue)
    {
        Assert.True(queue.TryTake(out int key), "a key ready");
        return key;
    }

    [Fact]
    public void A_backoff_past_what_a_timer_takes_is_armed_in_steps()
    {
        // A system timer refuses more than 49.7 days: the queue arms for a day at most, and again for what is left.
        using var queue = new WorkQueue<string>(new WorkQueueOptions { BaseBackoff = TimeSpan.FromDays(60), MaxBackoff = TimeSpan.FromDays(60) });
        TimeSpan delay = queue.AddWithBackoff("a");
        Assert.InRange(delay, TimeSpan.FromDays(30), TimeSpan.FromDays(60));
        Assert.Equal((0, 1), (queue.Depth, queue.Scheduled));
    }

    [Fact]
    public void A_key_added_twice_waits_once_and_its_pass_runs_alone()
    {
        var time = new ManualTimeProvider();
        using WorkQueue<int> queue = Queue(time);
        queue.Add(1);
        queue.Add(1);
        Assert.Equal(1, queue.Depth);

        Assert.Equal(1, Take(queue));
        queue.Add(1);
        Assert.False(queue.TryTake(out _));
        Assert.Equal(1, queue.InFlight);

        queue.Done(1, success: true);
        Assert.Equal(1, Take(queue));
        queue.Done(1, success: true);
        Assert.False(queue.TryTake(out _));
    }

    [Fact]
    public void The_urgent_lane_is_served_first_and_an_urgent_add_moves_a_key_ahead()
    {
        var time = new ManualTimeProvider();
        using WorkQueue<int> queue = Queue(time);
        queue.Add(1);
        queue.Add(2);
        queue.Add(3);
        queue.Add(3, urgent: true);

        Assert.Equal([3, 1, 2], new[] { Take(queue), Take(queue), Take(queue) });
    }

    [Fact]
    public void The_earliest_deadline_wins_and_a_delay_is_capped_at_a_day()
    {
        var time = new ManualTimeProvider();
        using WorkQueue<int> queue = Queue(time);
        queue.AddAfter(1, TimeSpan.FromSeconds(30));
        queue.AddAfter(1, TimeSpan.FromSeconds(10));
        queue.AddAfter(1, TimeSpan.FromSeconds(20));
        queue.AddAfter(2, TimeSpan.FromDays(90));
        Assert.Equal(2, queue.Scheduled);

        time.Advance(TimeSpan.FromSeconds(9.999));
        Assert.False(queue.TryTake(out _));
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, Take(queue));
        queue.Done(1, true);
        // The later deadlines of key 1 were dropped with the earliest.
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.False(queue.TryTake(out _));

        time.Advance(TimeSpan.FromHours(24));
        Assert.Equal(2, Take(queue));
        Assert.Equal(0, queue.Scheduled);
    }

    // In nanoseconds, the conversion to ticks overflowed past 15 min 22 s: the timer fired at once, again and again until the deadline came near.
    [Theory]
    [InlineData(5)]
    [InlineData(16)]
    [InlineData(60)]
    [InlineData(24 * 60)]
    public void A_far_deadline_arms_the_timer_once_on_a_clock_that_counts_nanoseconds(int minutes)
    {
        var time = new ManualTimeProvider();
        var clock = new NanosecondClock(time);
        using var queue = new WorkQueue<int>(new WorkQueueOptions { TimeProvider = clock, DampingBurst = 0 });
        TimeSpan delay = TimeSpan.FromMinutes(minutes);

        queue.AddAfter(1, delay);

        Assert.Equal([delay], clock.Armed);
        time.Advance(delay - TimeSpan.FromTicks(1));
        Assert.False(queue.TryTake(out _));
        time.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(1, Take(queue));
        Assert.Equal([delay], clock.Armed);
    }

    /// <summary>A manual clock whose timestamps count nanoseconds, as those of Linux and macOS do, and what its timers are armed for.</summary>
    private sealed class NanosecondClock(ManualTimeProvider inner) : TimeProvider
    {
        private readonly DateTimeOffset _start = inner.GetUtcNow();

        public List<TimeSpan> Armed { get; } = [];

        public override long TimestampFrequency => 1_000_000_000;

        public override long GetTimestamp() => (inner.GetUtcNow() - _start).Ticks * TimeSpan.NanosecondsPerTick;

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => new Timer(this, inner.CreateTimer(callback, state, dueTime, period));

        private sealed class Timer(NanosecondClock clock, ITimer timer) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                clock.Armed.Add(dueTime);
                return timer.Change(dueTime, period);
            }

            public void Dispose() => timer.Dispose();

            public ValueTask DisposeAsync() => timer.DisposeAsync();
        }
    }

    // A null period divided by zero at the first return of a key: the worker that took it died.
    [Fact]
    public void A_damping_needs_a_period()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new WorkQueue<int>(new WorkQueueOptions { DampingPeriod = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WorkQueue<int>(new WorkQueueOptions { DampingPeriod = TimeSpan.FromSeconds(-1) }));

        // Without damping, the period says nothing.
        using var queue = new WorkQueue<int>(new WorkQueueOptions { DampingBurst = 0, DampingPeriod = TimeSpan.Zero });
        queue.Add(1);
        Assert.Equal(1, Take(queue));
    }

    [Fact]
    public void The_backoff_doubles_with_equal_jitter_and_resets_on_success()
    {
        var time = new ManualTimeProvider();
        using WorkQueue<int> queue = Queue(time, seed: 42);
        for (int failures = 1; failures <= 10; failures++)
        {
            TimeSpan delay = queue.AddWithBackoff(1);
            double full = Math.Min(120, Math.Pow(2, failures));
            Assert.InRange(delay.TotalSeconds, full / 2, full);
            time.Advance(delay);
            Assert.Equal(1, Take(queue));
            queue.Done(1, success: false);
        }
        queue.Add(1);
        Assert.Equal(1, Take(queue));
        queue.Done(1, success: true);
        Assert.InRange(queue.AddWithBackoff(1).TotalSeconds, 1, 2);
    }

    [Fact]
    public void Forget_drops_the_failures_and_the_deadline_and_keeps_a_waiting_key()
    {
        var time = new ManualTimeProvider();
        using WorkQueue<int> queue = Queue(time);
        Assert.Equal(1, Take(Add(queue, 1)));
        queue.AddWithBackoff(1);
        // The resource was deleted, and created again under its name while its pass saw the 404.
        queue.Add(1);
        queue.Forget(1);
        queue.Done(1, success: true);

        Assert.Equal(1, Take(queue));
        queue.Done(1, true);
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.False(queue.TryTake(out _));
        Assert.Equal(0, queue.Scheduled);
    }

    // The pass that finds a resource gone forgets its key while it runs: every resource ever deleted stayed in memory.
    [Fact]
    public void A_key_forgotten_during_its_pass_goes_at_its_end_unless_it_came_back()
    {
        using WorkQueue<int> queue = Queue(new ManualTimeProvider());
        for (int key = 0; key < 100; key++)
        {
            Assert.Equal(key, Take(Add(queue, key)));
            queue.Forget(key);
            Assert.Equal(1, queue.InFlight);
            queue.Done(key, success: true);
        }
        Assert.Equal(0, queue.Known);

        // Added, or put off, after it was forgotten: it is known again.
        Take(Add(queue, 1));
        queue.Forget(1);
        queue.Add(1);
        queue.Done(1, success: true);
        Assert.Equal(1, Take(queue));
        queue.AddAfter(1, TimeSpan.FromMinutes(1));
        queue.Done(1, success: true);
        Assert.Equal((1, 1), (queue.Known, queue.Scheduled));
    }

    [Fact]
    public void A_key_over_its_damping_budget_is_deferred_not_dropped()
    {
        var time = new ManualTimeProvider();
        using WorkQueue<int> queue = Queue(time, damping: 3);
        for (int pass = 0; pass < 3; pass++)
        {
            queue.Add(1);
            Assert.Equal(1, Take(queue));
            queue.Done(1, true);
        }
        queue.Add(1);
        queue.Add(2);

        // Key 1 spent its three passes: deferred for a second; key 2 runs.
        Assert.Equal(2, Take(queue));
        Assert.False(queue.TryTake(out _));
        Assert.Equal(1, queue.Scheduled);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, Take(queue));
    }

    [Fact]
    public void The_probes_tell_the_waiting_and_the_passes_in_flight()
    {
        var time = new ManualTimeProvider();
        using WorkQueue<int> queue = Queue(time);
        queue.Add(1);
        time.Advance(TimeSpan.FromSeconds(5));
        queue.Add(2);
        Assert.Equal(TimeSpan.FromSeconds(5), queue.OldestWaiting);
        Assert.Equal(TimeSpan.Zero, queue.OldestInFlight);

        Take(queue);
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(TimeSpan.FromSeconds(3), queue.OldestWaiting);
        Assert.Equal(TimeSpan.FromSeconds(3), queue.OldestInFlight);
    }

    [Fact]
    public async Task A_waiting_worker_is_woken_by_an_add_and_by_the_dispose()
    {
        using var queue = new WorkQueue<int>();
        ValueTask<int> waiting = queue.GetAsync(Ct);
        Assert.False(waiting.IsCompleted);
        queue.Add(7);
        Assert.Equal(7, await waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct));

        Task<int> second = queue.GetAsync(Ct).AsTask();
        queue.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => second.WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    [Fact]
    public async Task Many_workers_never_run_one_key_twice_at_once()
    {
        using var queue = new WorkQueue<int>(new WorkQueueOptions { DampingBurst = 0 });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = new int[8];
        int passes = 0;
        int overlaps = 0;
        Task[] workers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                int key;
                try
                {
                    key = await queue.GetAsync(stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                if (Interlocked.Increment(ref running[key]) > 1)
                {
                    Interlocked.Increment(ref overlaps);
                }
                await Task.Yield();
                Interlocked.Decrement(ref running[key]);
                Interlocked.Increment(ref passes);
                queue.Done(key, true);
            }
        }, Ct)).ToArray();
        for (int i = 0; i < 20_000; i++)
        {
            queue.Add(i % 8, urgent: i % 5 == 0);
        }
        while (queue.Depth > 0 || queue.InFlight > 0)
        {
            await Task.Delay(5, Ct);
        }
        await stop.CancelAsync();
        await Task.WhenAll(workers);

        Assert.Equal(0, overlaps);
        Assert.True(passes >= 8);
    }

    [Fact]
    public void A_model_of_the_queue_agrees_with_it_over_seeded_schedules()
    {
        for (int seed = 0; seed < 200; seed++)
        {
            try
            {
                RunModel(seed);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new InvalidOperationException($"Seed {seed}: {exception.Message}", exception);
            }
        }
    }

    private static WorkQueue<int> Add(WorkQueue<int> queue, int key)
    {
        queue.Add(key);
        return queue;
    }

    private sealed class ModelKey
    {
        public bool Dirty;
        public bool Urgent;
        public bool Processing;
        public long Due;
        public bool DueUrgent;
        public int Failures;
    }

    /// <summary>The queue against a reference model, one operation at a time: what waits, what runs, what is due.</summary>
    private static void RunModel(int seed)
    {
        var random = new Random(seed);
        var time = new ManualTimeProvider();
        using WorkQueue<int> queue = Queue(time, seed: seed);
        var model = new Dictionary<int, ModelKey>();
        ModelKey Of(int key) => model.TryGetValue(key, out ModelKey? entry) ? entry : model[key] = new ModelKey();
        long Now() => time.GetTimestamp();
        void ModelAdd(int key, bool urgent)
        {
            ModelKey entry = Of(key);
            if (entry.Dirty)
            {
                entry.Urgent |= urgent;
                return;
            }
            entry.Dirty = true;
            entry.Urgent = urgent;
        }
        void ModelSchedule(int key, long due, bool urgent)
        {
            ModelKey entry = Of(key);
            if (entry.Due != 0 && entry.Due <= due)
            {
                entry.DueUrgent |= urgent && entry.Due == due;
                return;
            }
            entry.Due = due;
            entry.DueUrgent = urgent;
        }

        for (int step = 0; step < 2000; step++)
        {
            int key = random.Next(10);
            switch (random.Next(9))
            {
                case 0 or 1:
                {
                    bool urgent = random.Next(4) == 0;
                    queue.Add(key, urgent);
                    ModelAdd(key, urgent);
                    break;
                }
                case 2:
                {
                    TimeSpan delay = TimeSpan.FromMilliseconds(random.Next(-100, 5000));
                    bool urgent = random.Next(4) == 0;
                    queue.AddAfter(key, delay, urgent);
                    if (delay <= TimeSpan.Zero)
                    {
                        ModelAdd(key, urgent);
                    }
                    else
                    {
                        ModelSchedule(key, Now() + delay.Ticks, urgent);
                    }
                    break;
                }
                case 3:
                {
                    ModelKey entry = Of(key);
                    entry.Failures = Math.Min(30, entry.Failures + 1);
                    double full = Math.Min(120, Math.Pow(2, entry.Failures));
                    TimeSpan delay = queue.AddWithBackoff(key);
                    if (delay.TotalSeconds < full / 2 || delay.TotalSeconds > full)
                    {
                        throw new InvalidOperationException($"step {step}: backoff {delay} outside [{full / 2}, {full}] s");
                    }
                    ModelSchedule(key, Now() + delay.Ticks, urgent: false);
                    break;
                }
                case 4 or 5:
                {
                    bool anyUrgent = false;
                    bool any = false;
                    foreach (ModelKey entry in model.Values)
                    {
                        if (entry.Dirty && !entry.Processing)
                        {
                            any = true;
                            anyUrgent |= entry.Urgent;
                        }
                    }
                    bool took = queue.TryTake(out int taken);
                    if (took != any)
                    {
                        throw new InvalidOperationException($"step {step}: took {took}, the model has waiting keys: {any}");
                    }
                    if (took)
                    {
                        ModelKey entry = Of(taken);
                        if (!entry.Dirty || entry.Processing)
                        {
                            throw new InvalidOperationException($"step {step}: took {taken}, which does not wait");
                        }
                        if (anyUrgent && !entry.Urgent)
                        {
                            throw new InvalidOperationException($"step {step}: took {taken} before an urgent key");
                        }
                        entry.Dirty = false;
                        entry.Urgent = false;
                        entry.Processing = true;
                    }
                    break;
                }
                case 6:
                {
                    bool success = random.Next(2) == 0;
                    queue.Done(key, success);
                    ModelKey entry = Of(key);
                    if (entry.Processing)
                    {
                        entry.Processing = false;
                        if (success)
                        {
                            entry.Failures = 0;
                        }
                    }
                    break;
                }
                case 7:
                {
                    queue.Forget(key);
                    ModelKey entry = Of(key);
                    entry.Failures = 0;
                    entry.Due = 0;
                    break;
                }
                default:
                {
                    time.Advance(TimeSpan.FromMilliseconds(random.Next(0, 3000)));
                    long now = Now();
                    foreach (KeyValuePair<int, ModelKey> pair in model)
                    {
                        if (pair.Value.Due != 0 && pair.Value.Due <= now)
                        {
                            pair.Value.Due = 0;
                            ModelAdd(pair.Key, pair.Value.DueUrgent);
                        }
                    }
                    break;
                }
            }

            int waiting = 0;
            int processing = 0;
            int scheduled = 0;
            foreach (ModelKey entry in model.Values)
            {
                waiting += entry.Dirty && !entry.Processing ? 1 : 0;
                processing += entry.Processing ? 1 : 0;
                scheduled += entry.Due != 0 ? 1 : 0;
            }
            // A key added during its pass waits too, for the queue: it counts in the depth.
            int dirty = 0;
            foreach (ModelKey entry in model.Values)
            {
                dirty += entry.Dirty ? 1 : 0;
            }
            if (queue.Depth != dirty || queue.InFlight != processing || queue.Scheduled != scheduled)
            {
                throw new InvalidOperationException(
                    $"step {step}: depth {queue.Depth}/{dirty}, in flight {queue.InFlight}/{processing}, scheduled {queue.Scheduled}/{scheduled} (queue/model)");
            }
        }
    }
}

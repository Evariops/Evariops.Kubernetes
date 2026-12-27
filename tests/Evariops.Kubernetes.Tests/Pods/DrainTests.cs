using Evariops.Kubernetes.Pods;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Pods;

/// <summary>The drain of a pod that stops (PLAN L7).</summary>
public sealed class DrainTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_drain_waits_for_the_requests_in_flight_and_refuses_the_new_ones()
    {
        using var coordinator = new DrainCoordinator();
        DrainTicket first = coordinator.Enter();
        DrainTicket second = coordinator.Enter();
        Assert.True(first.Admitted && second.Admitted);
        Assert.False(coordinator.IsDraining);

        Task<DrainResult> drain = coordinator.DrainAsync(Ct);
        await Wait.Until(() => coordinator.IsRefusing);
        Assert.True(coordinator.IsDraining);
        using (DrainTicket late = coordinator.Enter())
        {
            Assert.False(late.Admitted);
        }
        Assert.Equal(2, coordinator.InFlight);
        first.Dispose();
        await Task.Delay(20, Ct);
        Assert.False(drain.IsCompleted);
        second.Dispose();

        DrainResult result = await drain;
        Assert.Equal((true, 0), (result.Complete, result.InFlight));
        // One drain: a second call waits for the same.
        Assert.Same(result, await coordinator.DrainAsync(Ct));
    }

    [Fact]
    public async Task A_ticket_disposed_twice_or_by_a_copy_ends_its_request_once()
    {
        using var coordinator = new DrainCoordinator();
        DrainTicket first = coordinator.Enter();
        DrainTicket second = coordinator.Enter();
        DrainTicket copy = first;
        first.Dispose();
        first.Dispose();
        copy.Dispose();
        Assert.Equal(1, coordinator.InFlight);
        Assert.NotEqual(first, second);

        Task<DrainResult> drain = coordinator.DrainAsync(Ct);
        await Wait.Until(() => coordinator.IsRefusing);
        await Task.Delay(20, Ct);
        Assert.False(drain.IsCompleted);
        second.Dispose();
        Assert.True((await drain).Complete);
    }

    [Fact]
    public async Task During_the_endpoints_propagation_the_readiness_is_down_and_the_requests_still_served()
    {
        var time = new ManualTimeProvider();
        using var coordinator = new DrainCoordinator(new DrainOptions { EndpointPropagation = TimeSpan.FromSeconds(5), Time = time });

        Task<DrainResult> drain = coordinator.DrainAsync(Ct);
        Assert.True(coordinator.IsDraining);
        Assert.False(coordinator.IsRefusing);
        DrainTicket during = coordinator.Enter();
        Assert.True(during.Admitted);
        time.Advance(TimeSpan.FromSeconds(4.9));
        Assert.False(coordinator.IsRefusing);
        Assert.False(coordinator.Abandoned.IsCancellationRequested);

        time.Advance(TimeSpan.FromSeconds(0.1));
        await Wait.Until(() => coordinator.IsRefusing);
        Assert.True(coordinator.Abandoned.IsCancellationRequested);
        using (DrainTicket after = coordinator.Enter())
        {
            Assert.False(after.Admitted);
        }
        during.Dispose();

        DrainResult result = await drain;
        Assert.Equal((true, 0, TimeSpan.FromSeconds(5)), (result.Complete, result.InFlight, result.Elapsed));
    }

    [Fact]
    public async Task A_request_that_never_ends_holds_the_drain_until_its_timeout()
    {
        var time = new ManualTimeProvider();
        using var coordinator = new DrainCoordinator(new DrainOptions { Timeout = TimeSpan.FromSeconds(20), Time = time });
        DrainTicket stuck = coordinator.Enter();

        Task<DrainResult> drain = coordinator.DrainAsync(Ct);
        await Wait.Until(() => time.ArmedTimers > 0);
        time.Advance(TimeSpan.FromSeconds(19));
        await Task.Delay(20, Ct);
        Assert.False(drain.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));

        DrainResult result = await drain;
        Assert.Equal((false, 1), (result.Complete, result.InFlight));
        stuck.Dispose();
        Assert.Equal(0, coordinator.InFlight);
    }

    [Fact]
    public async Task The_work_that_can_be_redone_is_abandoned_and_not_waited_for()
    {
        using var coordinator = new DrainCoordinator();
        DrainTicket request = coordinator.Enter();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> work = coordinator.AbandonOnDrainAsync(async ct =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return 1;
        }, Ct);
        await started.Task;

        Task<DrainResult> drain = coordinator.DrainAsync(Ct);
        await Assert.ThrowsAsync<DrainingException>(() => work);
        request.Dispose();
        Assert.True((await drain).Complete);

        // The caller's own cancellation stays a cancellation.
        using var other = new DrainCoordinator();
        using var cancel = new CancellationTokenSource();
        Task<int> cancelled = other.AbandonOnDrainAsync(async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 1;
        }, cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
    }

    [Fact]
    public async Task A_waiter_that_gives_up_does_not_stop_the_drain()
    {
        using var coordinator = new DrainCoordinator();
        DrainTicket request = coordinator.Enter();
        using var cancel = new CancellationTokenSource();

        Task<DrainResult> waiting = coordinator.DrainAsync(cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.True(coordinator.IsRefusing);
        request.Dispose();

        Assert.True((await coordinator.DrainAsync(Ct)).Complete);
    }

    [Fact]
    public async Task No_request_is_admitted_after_the_drain_saw_none_in_flight()
    {
        // A request ending as the drain begins once signalled "empty" on a zero gone stale, while a request admitted in
        // between was still in flight. Measured on 4 cores before the fix: 1 run in 40 failed at 50 rounds, 5 runs in 5 at
        // 2,000. 200 rounds keep the test to a few seconds.
        for (int round = 0; round < 200; round++)
        {
            using var coordinator = new DrainCoordinator();
            int drained = 0;
            int late = 0;
            using var stop = new CancellationTokenSource();
            var workers = new Task[4];
            for (int i = 0; i < workers.Length; i++)
            {
                workers[i] = Task.Run(() =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        using DrainTicket ticket = coordinator.Enter();
                        if (ticket.Admitted && Volatile.Read(ref drained) == 1)
                        {
                            Interlocked.Increment(ref late);
                        }
                    }
                }, Ct);
            }
            await Task.Delay(1, Ct);

            DrainResult result = await coordinator.DrainAsync(Ct);
            Volatile.Write(ref drained, 1);
            await Task.Delay(5, Ct);
            await stop.CancelAsync();
            await Task.WhenAll(workers);

            Assert.True(result.Complete);
            Assert.Equal(0, late);
            Assert.Equal(0, coordinator.InFlight);
        }
    }
}

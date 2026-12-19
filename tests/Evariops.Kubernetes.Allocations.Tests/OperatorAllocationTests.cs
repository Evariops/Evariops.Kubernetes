using Evariops.Kubernetes.Operators;

namespace Evariops.Kubernetes.Allocations.Tests;

/// <summary>The engine's budgets (annex C).</summary>
public sealed class OperatorAllocationTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public void A_known_key_is_added_taken_and_done_without_allocating(int damping)
    {
        using var queue = new WorkQueue<ResourceKey>(new WorkQueueOptions { DampingBurst = damping, DampingPeriod = TimeSpan.FromTicks(1) });
        var key = new ResourceKey("shop", "web");

        long bytes = Measure.Bytes(() =>
        {
            queue.Add(key);
            Measure.Synchronously(queue.GetAsync());
            queue.Done(key, success: true);
        });

        Measure.Report($"WorkQueue add, take, done of a known key (damping {damping}): {bytes} B");
        Assert.Equal(0, bytes);
    }

    [Fact]
    public void A_deadline_that_replaces_another_allocates_nothing()
    {
        using var queue = new WorkQueue<ResourceKey>();
        var key = new ResourceKey("shop", "web");
        long delay = 0;

        long bytes = Measure.Bytes(() =>
        {
            // Each one earlier than the last: the deadline is replaced, the timer moved.
            queue.AddAfter(key, TimeSpan.FromHours(23) - TimeSpan.FromTicks(++delay));
        });

        Measure.Report($"WorkQueue AddAfter that moves a deadline: {bytes} B");
        Assert.Equal(0, bytes);
    }
}

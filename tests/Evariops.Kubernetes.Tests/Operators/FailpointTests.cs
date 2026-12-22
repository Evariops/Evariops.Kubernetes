using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Operators;

/// <summary>Failpoints: inert by default, armed by a test or a specification (PLAN L4).</summary>
public sealed class FailpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task No_point_does_anything_by_default()
    {
        await Failpoints.None.HitAsync("after-intent", Ct);
        var points = new Failpoints();
        await points.HitAsync("after-intent", Ct);
        Assert.Equal(0, points.Hits("after-intent"));
    }

    [Fact]
    public async Task An_armed_point_throws_waits_or_acts_on_its_nth_hit_only()
    {
        var time = new ManualTimeProvider();
        Failpoints points = Failpoints.Parse("after-intent=throw; api-latency=delay:2000 ;status-409=count:2:throw", time);

        var thrown = await Assert.ThrowsAsync<FailpointException>(async () => await points.HitAsync("after-intent", Ct));
        Assert.Contains("after-intent", thrown.Message, StringComparison.Ordinal);

        ValueTask delayed = points.HitAsync("api-latency", Ct);
        Assert.False(delayed.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(2));
        await delayed;

        await points.HitAsync("status-409", Ct);
        await Assert.ThrowsAsync<FailpointException>(async () => await points.HitAsync("status-409", Ct));
        await points.HitAsync("status-409", Ct);
        Assert.Equal(3, points.Hits("status-409"));

        points.Disarm("after-intent");
        await points.HitAsync("after-intent", Ct);
    }

    [Theory]
    [InlineData("after-intent")]
    [InlineData("=throw")]
    [InlineData("a=crash")]
    [InlineData("a=delay:soon")]
    [InlineData("a=count:0:throw")]
    public void A_specification_that_does_not_read_is_refused(string specification)
        => Assert.Throws<FormatException>(() => Failpoints.Parse(specification));

    private sealed class Idle : IEntityController<Gadget>
    {
        public ValueTask<ReconcileResult> ReconcileAsync(Gadget entity, ReconcileContext context) => new(ReconcileResult.Done);
    }

    [Fact]
    public async Task A_pass_sees_the_runtimes_points()
    {
        using var server = new FakeApiServer();
        using KubernetesApi api = server.CreateClient();
        var points = new Failpoints();
        await using var runtime = new EntityRuntime<Gadget>(api, new Idle(), options: new EntityRuntimeOptions { Failpoints = points });
        Assert.Same(points, runtime.NewContext().Failpoints);
        await using var plain = new EntityRuntime<Gadget>(api, new Idle());
        Assert.Same(Failpoints.None, plain.NewContext().Failpoints);
    }

    private sealed class Hits : IEntityController<Gadget>
    {
        public TaskCompletionSource<IFailpoints> Seen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<ReconcileResult> ReconcileAsync(Gadget entity, ReconcileContext context)
        {
            Seen.TrySetResult(context.Failpoints);
            return new(ReconcileResult.Done);
        }
    }

    [Fact]
    public async Task The_workers_passes_see_the_failpoints_too()
    {
        using var server = new FakeApiServer { BookmarkInterval = null };
        server.Register<Gadget>();
        server.Seed(Gadget.Of("shop", "a"));
        using KubernetesApi api = server.CreateClient(o => o with { TimeProvider = TimeProvider.System });
        var points = new Failpoints();
        var controller = new Hits();
        await using var runtime = new EntityRuntime<Gadget>(api, controller, options: new EntityRuntimeOptions { Failpoints = points });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = runtime.RunAsync(stop.Token);

        Assert.Same(points, await controller.Seen.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await stop.CancelAsync();
        await run;
    }
}

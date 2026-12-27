using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Operators;

/// <summary>The Event recorder against the fake API server (PLAN L4).</summary>
public sealed partial class EventRecorderTests : IDisposable
{
    private const string Ns = "shop";
    private const string Controller = "gadgets.example.com/operator";
    private readonly ManualTimeProvider _time = new();
    private readonly FakeApiServer _server;
    private readonly KubernetesApi _api;

    public EventRecorderTests()
    {
        _server = new FakeApiServer(_time) { BookmarkInterval = null };
        _server.Register<Gadget>();
        // No request deadline on the manual clock: an armed timer is then the recorder's own, which the tests wait for.
        _api = _server.CreateClient(o => o with { ReadRetries = 0, RequestTimeout = Timeout.InfiniteTimeSpan });
    }

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private EventRecorder Recorder(Func<EventRecorderOptions, EventRecorderOptions>? configure = null)
    {
        var options = new EventRecorderOptions { ReportingController = Controller, ReportingInstance = "gadgets-0" };
        return new EventRecorder(_api, configure?.Invoke(options) ?? options);
    }

    private async Task<Gadget> GadgetAsync(string name = "a") => await _api.CreateAsync(Gadget.Of(Ns, name), cancellationToken: Ct);

    private async Task<List<Eventsv1Event>> EventsAsync(string ns = Ns) => [.. (await _api.ListAsync<Eventsv1Event>(ns, cancellationToken: Ct)).Items];

    private int Writes(string verb) => _server.Writes.Count(w => w.Resource == "events" && w.Verb == verb);

    [GeneratedRegex("^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*$")]
    private static partial Regex DnsSubdomain();

    [Fact]
    public async Task An_event_names_its_object_and_its_controller_under_a_deterministic_name()
    {
        Gadget gadget = await GadgetAsync();
        EventRecorder recorder = Recorder();

        recorder.Warning(gadget, "FailoverFailed", "the replica did not answer");
        await recorder.FlushAsync(Ct);

        Eventsv1Event written = Assert.Single(await EventsAsync());
        Assert.Matches("^a\\.[0-9a-f]{16}$", written.Metadata!.Name!);
        Assert.Equal(("Warning", "FailoverFailed", "FailoverFailed", "the replica did not answer"), (written.Type, written.Reason, written.Action, written.Note));
        Assert.Equal((Controller, "gadgets-0"), (written.ReportingController, written.ReportingInstance));
        Assert.Equal((Gadget.Descriptor.ApiVersion, "Gadget", "a", Ns, gadget.Metadata!.Uid), (written.Regarding!.ApiVersion, written.Regarding.Kind,
            written.Regarding.Name, written.Regarding.Namespace, written.Regarding.Uid));
        Assert.Equal(_time.GetUtcNow(), written.EventTime!.Value.Value);
        Assert.Null(written.Series);

        // The same Event from another recorder of the same controller has the same name; another controller's has not.
        Assert.Equal(written.Metadata.Name, EventRecorder.EventName(Key(gadget, EventType.Warning, "FailoverFailed"), Controller));
        Assert.NotEqual(written.Metadata.Name, EventRecorder.EventName(Key(gadget, EventType.Warning, "FailoverFailed"), "other.example.com/operator"));
    }

    private static EventRecorder.EventKey Key(Gadget gadget, EventType type, string reason)
        => new(Gadget.Descriptor.ApiVersion, "Gadget", Ns, gadget.Metadata!.Name!, gadget.Metadata.Uid!, type, reason, reason);

    [Fact]
    public async Task A_repeated_event_raises_its_series()
    {
        Gadget gadget = await GadgetAsync();
        EventRecorder recorder = Recorder();
        recorder.Normal(gadget, "Scaled", "3 replicas");
        await recorder.FlushAsync(Ct);
        DateTimeOffset first = _time.GetUtcNow();

        for (int i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            recorder.Normal(gadget, "Scaled", "3 replicas");
        }
        await recorder.FlushAsync(Ct);

        Eventsv1Event written = Assert.Single(await EventsAsync());
        Assert.Equal(4, written.Series!.Count);
        Assert.Equal(_time.GetUtcNow(), written.Series.LastObservedTime!.Value.Value);
        Assert.Equal(first, written.EventTime!.Value.Value);
        Assert.Equal((1, 1), (Writes("create"), Writes("patch")));
    }

    [Fact]
    public async Task A_new_note_replaces_the_event_and_going_back_continues_the_series()
    {
        Gadget gadget = await GadgetAsync();
        EventRecorder recorder = Recorder();
        recorder.Normal(gadget, "Draining", "512 slots left");
        await recorder.FlushAsync(Ct);

        recorder.Normal(gadget, "Draining", "256 slots left");
        await recorder.FlushAsync(Ct);
        Eventsv1Event replaced = Assert.Single(await EventsAsync());
        Assert.Equal("256 slots left", replaced.Note);
        Assert.Equal(1, Writes("delete"));

        // A note that comes and goes before a write leaves the written Event as it was, one more time.
        recorder.Normal(gadget, "Draining", "128 slots left");
        recorder.Normal(gadget, "Draining", "256 slots left");
        await recorder.FlushAsync(Ct);
        Eventsv1Event continued = Assert.Single(await EventsAsync());
        Assert.Equal(("256 slots left", 2), (continued.Note, continued.Series!.Count));
        Assert.Equal(1, Writes("delete"));
    }

    [Fact]
    public async Task A_restarted_recorder_continues_the_stored_series()
    {
        Gadget gadget = await GadgetAsync();
        EventRecorder before = Recorder();
        before.Normal(gadget, "Scaled", "3 replicas");
        before.Normal(gadget, "Scaled", "3 replicas");
        await before.FlushAsync(Ct);

        EventRecorder after = Recorder(o => o with { ReportingInstance = "gadgets-1" });
        after.Normal(gadget, "Scaled", "3 replicas");
        await after.FlushAsync(Ct);
        Assert.Equal(3, Assert.Single(await EventsAsync()).Series!.Count);

        // Its own occurrences go on from the count found.
        after.Normal(gadget, "Scaled", "3 replicas");
        await after.FlushAsync(Ct);
        Assert.Equal(4, Assert.Single(await EventsAsync()).Series!.Count);
    }

    [Fact]
    public async Task A_cluster_scoped_object_has_its_events_in_default()
    {
        V1Node node = await _api.CreateAsync(new V1Node { Metadata = new V1ObjectMeta { Name = "node-1" } }, cancellationToken: Ct);
        EventRecorder recorder = Recorder();

        recorder.Warning(node, "DiskPressure", "92% used");
        await recorder.FlushAsync(Ct);

        Eventsv1Event written = Assert.Single(await EventsAsync("default"));
        Assert.Equal(("Node", "node-1", null), (written.Regarding!.Kind, written.Regarding.Name, written.Regarding.Namespace));
    }

    [Fact]
    public async Task A_full_queue_drops_normals_first_and_counts_what_it_drops()
    {
        Gadget gadget = await GadgetAsync();
        EventRecorder recorder = Recorder(o => o with { Capacity = 2 });

        recorder.Normal(gadget, "First", "x");
        recorder.Normal(gadget, "Second", "x");
        recorder.Warning(gadget, "Third", "x");  // evicts First
        recorder.Normal(gadget, "Fourth", "x");  // dropped
        Assert.Equal((2, 2L), (recorder.Pending, recorder.Dropped));
        recorder.Warning(gadget, "Fifth", "x");  // evicts Second
        recorder.Warning(gadget, "Sixth", "x");  // nothing left to evict: dropped
        Assert.Equal(4, recorder.Dropped);
        await recorder.FlushAsync(Ct);

        Assert.Equal(["Fifth", "Third"], (await EventsAsync()).Select(e => e.Reason!).Order());
        // A dropped Event is forgotten: recorded again, it is written.
        recorder.Normal(gadget, "First", "x");
        await recorder.FlushAsync(Ct);
        Assert.Contains(await EventsAsync(), e => e.Reason == "First");
    }

    [Fact]
    public async Task A_refused_write_is_dropped_never_thrown()
    {
        Gadget gadget = await GadgetAsync();
        EventRecorder recorder = Recorder();
        _server.Inject(FakeFault.Respond(HttpStatusCode.Forbidden, "POST", "events"));

        recorder.Warning(gadget, "FailoverFailed", "x");
        await recorder.FlushAsync(Ct);
        Assert.Equal(1, recorder.Dropped);
        Assert.Empty(await EventsAsync());

        recorder.Warning(gadget, "FailoverFailed", "x");
        await recorder.FlushAsync(Ct);
        Assert.Single(await EventsAsync());

        // Nor a call without an object.
        recorder.Normal<Gadget>(null!, "Nothing", "x");
        recorder.Normal(new Gadget(), "Nothing", "x");
        Assert.Equal(0, recorder.Pending);
    }

    [Fact]
    public async Task A_repeat_waits_for_its_interval_and_the_stop_writes_what_waits()
    {
        Gadget gadget = await GadgetAsync();
        EventRecorder recorder = Recorder(o => o with { SeriesInterval = TimeSpan.FromSeconds(30) });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = recorder.RunAsync(stop.Token);

        recorder.Normal(gadget, "Scaled", "3 replicas");
        await Wait.Until(() => Writes("create") == 1, "the Event created");
        recorder.Normal(gadget, "Scaled", "3 replicas");
        await Wait.Until(() => _time.ArmedTimers > 0, "the repeat deferred");
        _time.Advance(TimeSpan.FromSeconds(29));
        recorder.Normal(gadget, "Scaled", "3 replicas");
        Assert.Equal(0, Writes("patch"));

        _time.Advance(TimeSpan.FromSeconds(1));
        await Wait.Until(() => Writes("patch") == 1, "the series written once its interval is over");
        Assert.Equal(3, Assert.Single(await EventsAsync()).Series!.Count);

        recorder.Normal(gadget, "Scaled", "3 replicas");
        await stop.CancelAsync();
        await run;
        Assert.Equal(4, Assert.Single(await EventsAsync()).Series!.Count);
        Assert.Equal(0, recorder.Pending);
    }

    [Fact]
    public async Task The_writes_keep_to_their_rate()
    {
        Gadget gadget = await GadgetAsync();
        EventRecorder recorder = Recorder(o => o with { WritesPerSecond = 1, Burst = 1 });
        for (int i = 0; i < 3; i++)
        {
            recorder.Normal(gadget, $"Reason{i}", "x");
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = recorder.RunAsync(stop.Token);

        await Wait.Until(() => Writes("create") == 1 && _time.ArmedTimers > 0, "one written, the next waiting for a token");
        Assert.Equal(1, Writes("create"));
        _time.Advance(TimeSpan.FromSeconds(1));
        await Wait.Until(() => Writes("create") == 2 && _time.ArmedTimers > 0, "the second a second later");
        _time.Advance(TimeSpan.FromSeconds(1));
        await Wait.Until(() => Writes("create") == 3, "the third a second later");

        await stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task A_step_back_of_the_wall_clock_holds_no_event_back()
    {
        Gadget gadget = await GadgetAsync();
        var clock = new SteppedClock(_time);
        using KubernetesApi api = _server.CreateClient(o => o with { ReadRetries = 0, RequestTimeout = Timeout.InfiniteTimeSpan, TimeProvider = clock });
        var recorder = new EventRecorder(api, new EventRecorderOptions { ReportingController = Controller, ReportingInstance = "gadgets-0", WritesPerSecond = 1, Burst = 1 });
        recorder.Normal(gadget, "Before", "x");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = recorder.RunAsync(stop.Token);
        await Wait.Until(() => Writes("create") == 1, "the first written");

        // Ten minutes back on the wall clock: the rate is measured on the monotonic one, which went a second on.
        clock.StepWall(TimeSpan.FromMinutes(-10));
        _time.Advance(TimeSpan.FromSeconds(1));
        recorder.Normal(gadget, "After", "x");
        await Wait.Until(() => Writes("create") == 2, "the second a second later");

        await stop.CancelAsync();
        await run;
    }

    [Theory]
    [InlineData("web", "web")]
    [InlineData("Web_Server", "web-server")]
    [InlineData("system:controller:node", "system-controller-node")]
    [InlineData("a...b", "a.b")]
    [InlineData("-a-.-b-", "a.b")]
    [InlineData("___", "event")]
    public void An_event_name_is_a_dns_subdomain(string objectName, string prefix)
    {
        string name = EventRecorder.EventName(new(Gadget.Descriptor.ApiVersion, "Gadget", Ns, objectName, "u", EventType.Normal, "R", "R"), Controller);

        Assert.StartsWith(prefix + ".", name);
        Assert.Matches(DnsSubdomain(), name);
    }

    [Fact]
    public void A_long_name_and_a_long_note_are_cut_to_their_limits()
    {
        string name = EventRecorder.EventName(new(Gadget.Descriptor.ApiVersion, "Gadget", Ns, new string('a', 240) + ".b", "u", EventType.Normal, "R", "R"), Controller);
        Assert.Equal(253, name.Length);
        Assert.Matches(DnsSubdomain(), name);

        string note = EventRecorder.Truncate(string.Concat(Enumerable.Repeat("é€😀", 200)), 1024);
        Assert.True(Encoding.UTF8.GetByteCount(note) is <= 1024 and > 1010);
        Assert.False(char.IsHighSurrogate(note[^1]));
        Assert.Same("short", EventRecorder.Truncate("short", 1024));
    }
}

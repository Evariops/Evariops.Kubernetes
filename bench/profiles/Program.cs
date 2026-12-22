using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes;
using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Profiles;

// The scenarios of the profiling phase (PLAN LP): profiles <scenario> [operations]. README.md gives each one's command.
// `greetings <kubeconfig> create|update <count>` is not one: it is the load that operator.sh gives samples/AotOperator.
if (args is ["greetings", string kubeconfig, string step, string count])
{
    return await GreetingLoad.RunAsync(kubeconfig, step, int.Parse(count, CultureInfo.InvariantCulture));
}
string scenario = args.Length > 0 ? args[0] : "";
long operations = args.Length > 1 ? long.Parse(args[1], CultureInfo.InvariantCulture) : 0;
long started = Stopwatch.GetTimestamp();
long done = scenario switch
{
    "watch-storm" => await Scenarios.WatchStormAsync(operations > 0 ? operations : 200_000),
    "idle-passes" => await Scenarios.IdlePassesAsync(operations > 0 ? operations : 1_000_000),
    "status-unchanged" => await Scenarios.StatusWritesAsync(operations > 0 ? operations : 200_000, changed: false),
    "status-changed" => await Scenarios.StatusWritesAsync(operations > 0 ? operations : 100_000, changed: true),
    "lease-renewals" => await Scenarios.LeaseRenewalsAsync(operations > 0 ? operations : 100_000),
    "paged-list" => await Scenarios.PagedListAsync(operations > 0 ? operations : 20),
    "events-deduplicated" => await Scenarios.EventsAsync(operations > 0 ? operations : 500_000, distinct: false),
    "events-distinct" => await Scenarios.EventsAsync(operations > 0 ? operations : 100_000, distinct: true),
    _ => -1,
};
if (done < 0)
{
    Console.Error.WriteLine("usage: profiles watch-storm|idle-passes|status-unchanged|status-changed|lease-renewals|paged-list|events-deduplicated|events-distinct [operations]");
    return 2;
}
TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
Console.WriteLine($"{scenario}: {done} operations in {elapsed.TotalMilliseconds:0} ms, {elapsed.TotalMicroseconds / Math.Max(done, 1):0.00} µs each");
return 0;

namespace Evariops.Kubernetes.Profiles
{
    /// <summary>A custom resource with a status, for the status writes.</summary>
    [KubernetesResource(Group = "bench.evariops.io", Version = "v1", Plural = "gadgets")]
    public sealed partial class Gadget : CustomResource<GadgetSpec, GadgetStatus>;

    /// <summary>What a gadget wants.</summary>
    [SimdJsonSerializable]
    public sealed partial class GadgetSpec
    {
        /// <summary>Its size.</summary>
        [JsonPropertyName("size")]
        public int? Size { get; set; }
    }

    /// <summary>What a gadget is.</summary>
    [SimdJsonSerializable]
    public sealed partial class GadgetStatus
    {
        /// <summary>Its phase.</summary>
        [JsonPropertyName("phase")]
        public string? Phase { get; set; }

        /// <summary>The generation it speaks of.</summary>
        [JsonPropertyName("observedGeneration")]
        public long? ObservedGeneration { get; set; }
    }

    /// <summary>samples/AotOperator's greeting, as its load sees it.</summary>
    [KubernetesResource(Group = "samples.evariops.io", Version = "v1", Plural = "greetings")]
    public sealed partial class Greeting : CustomResource<GreetingSpec, GadgetStatus>;

    /// <summary>What to greet with.</summary>
    [SimdJsonSerializable]
    public sealed partial class GreetingSpec
    {
        /// <summary>The message.</summary>
        [JsonPropertyName("message")]
        public string? Message { get; set; }
    }

    /// <summary>The blocker of a reconciler that has nothing to do.</summary>
    public enum Quiet
    {
        /// <summary>Nothing to do.</summary>
        Settled,
    }

    /// <summary>A reconciler whose passes observe from memory and decide nothing: the engine alone.</summary>
    public sealed class IdleReconciler(ReconcilerOptions options) : Reconciler<int, int, int, Quiet>("idle", options)
    {
        protected override ValueTask<int> ObserveAsync(int key, CancellationToken cancellationToken) => new(key);

        // Back at once: the queue never runs dry, no worker waits, and every pass is the engine's.
        protected override Verdict<int, Quiet> Decide(in int observation) => Verdict<int, Quiet>.NoOp(Quiet.Settled, requeueAfter: TimeSpan.Zero);

        protected override ValueTask<ActionResult> ActAsync(int key, int action, CancellationToken cancellationToken) => new(ActionResult.Applied);

        protected override bool IsSettled(Quiet blocker) => true;
    }

    internal static class Scenarios
    {
        private static KubernetesApi Client(HttpMessageHandler handler) => new(new KubernetesApiOptions
        {
            Server = new Uri("https://api.invalid"),
            Handler = handler,
            RateLimit = null,
            Token = new Authentication.StaticTokenSource("token"),
            FieldManager = "profiles",
        });

        /// <summary>A watch storm: 10,000 pods in rotation, an informer with an index and a subscriber. Per: <c>ResourceInformer`1.Upsert</c>.</summary>
        public static async Task<long> WatchStormAsync(long events)
        {
            var handler = new WatchStormHandler(10_000, events);
            using KubernetesApi api = Client(handler);
            long seen = 0;
            var all = new TaskCompletionSource();
            await using ResourceInformer<V1Pod> pods = api.Informer<V1Pod>(new InformerOptions { ListMode = InformerListMode.Paginated });
            pods.AddIndex("node", ResourceIndexers.ByField<V1Pod>(static p => p.Spec?.NodeName));
            using IDisposable subscription = pods.Subscribe((in ResourceChange<V1Pod> _) =>
            {
                if (Interlocked.Increment(ref seen) >= events)
                {
                    all.TrySetResult();
                }
            });
            await all.Task.WaitAsync(TimeSpan.FromMinutes(5));
            return Interlocked.Read(ref seen);
        }

        /// <summary>
        /// Passes that do nothing and ask to come back at once, on 10,000 keys, four workers: the engine's pass and its
        /// requeue, the queue never dry. Per: <c>Reconciler`4.PassAsync</c>.
        /// </summary>
        public static async Task<long> IdlePassesAsync(long passes)
        {
            var reconciler = new IdleReconciler(new ReconcilerOptions { DampingBurst = int.MaxValue, Workers = 4 });
            using var stop = new CancellationTokenSource();
            Task run = reconciler.RunAsync(stop.Token);
            for (int key = 0; key < 10_000; key++)
            {
                reconciler.Requeue(key, EdgeCause.External);
            }
            long total;
            while ((total = reconciler.PassesBy(EdgeCause.External) + reconciler.PassesBy(EdgeCause.Scheduled)) < passes)
            {
                await Task.Delay(10);
            }
            await stop.CancelAsync();
            await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return total;
        }

        /// <summary>Status writes: the same status (no request), or a new one each time (a merge patch). Per: <c>StatusWriter`1.WriteAsync</c>.</summary>
        public static async Task<long> StatusWritesAsync(long writes, bool changed)
        {
            using KubernetesApi api = Client(new StaticHandler(Documents.Gadget));
            var writer = new StatusWriter<Gadget>(api);
            Gadget original = SimdJsonSerializer.Deserialize<Gadget>(Documents.Gadget)!;
            for (long i = 0; i < writes; i++)
            {
                Gadget modified = SimdJsonSerializer.Deserialize<Gadget>(Documents.Gadget)!;
                if (changed)
                {
                    modified.Status!.Phase = (i & 1) == 0 ? "Scaling" : "Ready";
                }
                await writer.WriteAsync(original, modified);
            }
            return writes;
        }

        /// <summary>Renewals of a lease on a resource. Per: <c>ResourceLease.RenewAsync</c>.</summary>
        public static async Task<long> LeaseRenewalsAsync(long renewals)
        {
            using KubernetesApi api = Client(new StaticHandler(Documents.Lease));
            var leases = new LeaseManager(api, new LeaseManagerOptions { Namespace = "ops", Identity = "bench-0" });
            ResourceLease lease = await leases.TryAcquireAsync("gadget-a", TimeSpan.FromSeconds(15))
                ?? throw new InvalidOperationException("The lease was not acquired.");
            for (long i = 0; i < renewals; i++)
            {
                await lease.RenewAsync();
            }
            return renewals;
        }

        /// <summary>Whole lists of 10,000 pods, in pages bounded in bytes. Per: <c>KubernetesApi.ListAllAsync</c>.</summary>
        public static async Task<long> PagedListAsync(long lists)
        {
            var items = new byte[10_000][];
            for (int i = 0; i < items.Length; i++)
            {
                items[i] = Encoding.UTF8.GetBytes(Documents.PodOf(i, 1000 + i));
            }
            using KubernetesApi api = Client(new PagingHandler(items));
            for (long i = 0; i < lists; i++)
            {
                KubernetesList<V1Pod> all = await api.ListAllAsync<V1Pod>();
                if (all.Items.Count != items.Length)
                {
                    throw new InvalidOperationException($"{all.Items.Count} pods listed.");
                }
            }
            return lists;
        }

        /// <summary>Events: the same one again (aggregated, nothing written), or a new one each time (written). Per: <c>EventRecorder.Record</c>.</summary>
        public static async Task<long> EventsAsync(long events, bool distinct)
        {
            using KubernetesApi api = Client(new StaticHandler(Documents.Event, System.Net.HttpStatusCode.Created));
            var recorder = new EventRecorder(api, new EventRecorderOptions
            {
                ReportingController = "bench.evariops.io/profiles",
                ReportingInstance = "bench-0",
                WritesPerSecond = 1_000_000,
                Burst = 1_000_000,
            });
            using var stop = new CancellationTokenSource();
            Task run = recorder.RunAsync(stop.Token);
            V1Pod pod = SimdJsonSerializer.Deserialize<V1Pod>(Encoding.UTF8.GetBytes(Documents.PodOf(0, 1)))!;
            // Distinct: a new reason each time, rendered beforehand, so that each Event is a new one, written.
            string[] reasons = distinct ? [.. Enumerable.Range(0, (int)events).Select(static i => "Reason" + i.ToString(CultureInfo.InvariantCulture))] : ["Scaled"];
            for (long i = 0; i < events; i++)
            {
                recorder.Normal(pod, reasons[distinct ? i : 0], "3 replicas");
                if ((i & 1023) == 0)
                {
                    await Task.Yield();
                }
            }
            await recorder.FlushAsync();
            await stop.CancelAsync();
            await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return events;
        }
    }
}

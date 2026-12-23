using System.Diagnostics;
using System.Diagnostics.Metrics;
using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;

namespace Evariops.Kubernetes.Allocations.Tests;

/// <summary>
/// What a request costs when its answer comes later, as from a network: every method that awaits it goes to the heap,
/// which the synchronous budgets (<see cref="ClientAllocationTests"/>) do not see. In bytes above the handler's own and
/// above the objects read back.
/// </summary>
[Collection(nameof(ProcessWide))]
public sealed class RequestAllocationTests
{
    private static KubernetesApi Client(byte[] body) => new(new KubernetesApiOptions
    {
        Server = new Uri("https://api.invalid"),
        Handler = new YieldingHandler(body),
        RateLimit = null,
        Token = new Authentication.StaticTokenSource("token"),
    });

    private static long Overhead(string what, byte[] body, Func<Task> operation, long objects, int requests = 1)
    {
        var handler = new YieldingHandler(body);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.invalid/");
        byte[] buffer = new byte[16 * 1024];
        long floor = requests * Measure.Awaited(() => handler.FloorAsync(request, buffer));
        long total = Measure.Awaited(operation);
        long overhead = total - floor - objects;
        Measure.Report($"{what}, answered later: {total} B = floor {floor} + objects {objects} + overhead {overhead}");
        return overhead;
    }

    [Theory]
    [InlineData("GET", RequestBudgets.Get)]
    [InlineData("GET metadata", RequestBudgets.GetMetadata)]
    [InlineData("POST", RequestBudgets.Create)]
    [InlineData("PUT", RequestBudgets.Replace)]
    [InlineData("PATCH", RequestBudgets.Patch)]
    [InlineData("APPLY", RequestBudgets.Apply)]
    [InlineData("DELETE", RequestBudgets.Delete)]
    [InlineData("GET then PATCH", RequestBudgets.OptimisticUpdate)]
    public void A_request_costs_the_floor_its_object_and_itself(string verb, long budget)
    {
        byte[] body = ClientAllocationTests.LeaseJson;
        using KubernetesApi api = Client(body);
        long size = ClientAllocationTests.ObjectSize<V1Lease>(body);
        V1Lease lease = Internal.JsonCodec.Deserialize<V1Lease>(body);
        KubernetesPatch patch = KubernetesPatch.FromJson(PatchType.Merge, """{"spec":{"renewTime":"2026-12-19T10:00:20.000000Z"}}""");
        (Func<Task> operation, long objects, int requests) = verb switch
        {
            "GET" => (() => api.GetAsync<V1Lease>("ops", "operator-leader").AsTask(), size, 1),
            "GET metadata" => (() => api.GetMetadataAsync<V1Lease>("ops", "operator-leader").AsTask(), ClientAllocationTests.ObjectSize<V1PartialObjectMetadata>(body), 1),
            "POST" => (() => api.CreateAsync(lease).AsTask(), size, 1),
            "PUT" => (() => api.ReplaceAsync(lease).AsTask(), size, 1),
            "PATCH" => (() => api.PatchAsync<V1Lease>("ops", "operator-leader", patch).AsTask(), size, 1),
            "APPLY" => (() => api.ApplyAsync(lease, "tests").AsTask(), size, 1),
            "DELETE" => (() => api.DeleteAsync<V1Lease>("ops", "operator-leader").AsTask(), 0L, 1),
            // The object read, the copy it changes and the object read back.
            _ => ((Func<Task>)(() => api.OptimisticUpdateAsync<V1Lease>("ops", "operator-leader", static l => l.Spec!.HolderIdentity = "operator-1").AsTask()), 3 * size, 2),
        };

        long overhead = Overhead(verb + " V1Lease", body, operation, objects, requests);

        Assert.InRange(overhead, 0, budget);
    }

    [Fact]
    public void A_renewal_and_a_status_write_cost_their_request_and_themselves()
    {
        byte[] body = ClientAllocationTests.LeaseJson;
        using KubernetesApi api = Client(body);
        using var elector = new LeaderElector(api, new LeaderElectorOptions { LeaseName = "operator-leader", Namespace = "ops", Identity = "operator-0" });
        Later.Complete(elector.TryAcquireAsync(TestContext.Current.CancellationToken));
        Assert.True(elector.IsLeader);
        long renewal = Overhead("Lease renewal", body, () => elector.RenewAsync(CancellationToken.None).AsTask(), ClientAllocationTests.ObjectSize<V1Lease>(body));

        byte[] stored = StatusWriterAllocationTests.StoredDeployment();
        using KubernetesApi deployments = Client(stored);
        var writer = new StatusWriter<V1Deployment>(deployments);
        V1Deployment original = StatusWriterAllocationTests.Deployment();
        // Two statuses in turn: each write has something to say.
        V1Deployment[] modified = [StatusWriterAllocationTests.Deployment(), StatusWriterAllocationTests.Deployment()];
        modified[0].Status!.ReadyReplicas = 1;
        modified[1].Status!.ReadyReplicas = 2;
        int turn = 0;
        long status = Overhead("Status write, changed", stored, () => writer.WriteAsync(original, modified[turn++ & 1]).AsTask(),
            ClientAllocationTests.ObjectSize<V1Deployment>(stored));

        Assert.InRange(renewal, 0, RequestBudgets.Renewal);
        Assert.InRange(status, 0, RequestBudgets.StatusWrite);
    }

    // Asked for by an OpenTelemetry exporter: the activity and the measures of each request.
    [Fact]
    public void A_request_whose_telemetry_is_listened_to_costs_its_activity()
    {
        byte[] body = ClientAllocationTests.LeaseJson;
        using KubernetesApi api = Client(body);
        using var activities = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == Diagnostics.KubernetesTelemetry.Name,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(activities);
        using var meters = new MeterListener();
        meters.InstrumentPublished = static (instrument, listener) =>
        {
            if (instrument.Meter.Name == Diagnostics.KubernetesTelemetry.Name)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meters.SetMeasurementEventCallback<double>(static (_, _, _, _) => { });
        meters.SetMeasurementEventCallback<long>(static (_, _, _, _) => { });
        meters.Start();

        long overhead = Overhead("GET V1Lease, traced and measured", body, () => api.GetAsync<V1Lease>("ops", "operator-leader").AsTask(),
            ClientAllocationTests.ObjectSize<V1Lease>(body));

        Assert.InRange(overhead, 0, RequestBudgets.TracedGet);
    }

    // The worker of a reconciler as it runs: asleep on its queue, woken, its pass, asleep again.
    [Fact]
    public async Task A_worker_that_waits_costs_its_wait()
    {
        var reconciler = new StatusWriterAllocationTests.InSync(new StatusWriterAllocationTests.Listening());
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task running = reconciler.RunAsync(stop.Token);

        long wake = await Measure.EveryThreadAsync(() =>
        {
            int passes = reconciler.Passes;
            reconciler.Queue.Add(1);
            while (reconciler.Passes == passes)
            {
                Thread.Yield();
            }
            Thread.Sleep(1); // back to its wait
            return Task.CompletedTask;
        }, iterations: 1_000, warmup: 200);
        await stop.CancelAsync();
        await running;

        Measure.Report($"Reconciler, a worker that waits, wakes, does nothing and waits again: {wake} B");
        Assert.InRange(wake, 0, RequestBudgets.QueueWake);
    }
}

/// <summary>What a review costs an admission webhook, its answer included (annex C): read, handled, answered.</summary>
public sealed class AdmissionAllocationTests
{
    /// <summary>The creation of a pod of about <paramref name="size"/> bytes.</summary>
    private static byte[] Review(int size)
    {
        string pod = System.Text.Encoding.UTF8.GetString(ClientAllocationTests.PodJson);
        var env = new System.Text.StringBuilder("\"env\":[");
        for (int i = 0; pod.Length + env.Length < size; i++)
        {
            env.Append(i == 0 ? "" : ",").Append("{\"name\":\"VARIABLE_").Append(i).Append("\",\"value\":\"value of the variable ").Append(i).Append("\"}");
        }
        pod = pod.Replace("\"ports\":", env.Append("],\"ports\":").ToString(), StringComparison.Ordinal);
        return System.Text.Encoding.UTF8.GetBytes("""{"apiVersion":"admission.k8s.io/v1","kind":"AdmissionReview","request":{"uid":"u-42","operation":"CREATE","name":"web-0","namespace":"default","object":"""
            + pod + "}}");
    }

    [Theory]
    [InlineData(1_000, AdmissionBudgets.ValidateSmall, AdmissionBudgets.UnchangedSmall, AdmissionBudgets.MutateSmall)]
    [InlineData(50_000, AdmissionBudgets.ValidateLarge, AdmissionBudgets.UnchangedLarge, AdmissionBudgets.MutateLarge)]
    public void A_review_costs_its_objects_and_its_answer(int size, long validateBudget, long unchangedBudget, long mutateBudget)
    {
        byte[] review = Review(size);

        long validate = Measure.Bytes(() => Measure.Synchronously(Admission.AdmissionHandler.ValidateAsync<V1Pod>(review,
            static (_, _) => new(Admission.AdmissionVerdict.Allow()))), iterations: 200, warmup: 20);
        long unchanged = Measure.Bytes(() => Measure.Synchronously(Admission.AdmissionHandler.MutateAsync<V1Pod>(review,
            static (_, _, _) => new(Admission.AdmissionVerdict.Allow()))), iterations: 200, warmup: 20);
        long mutate = Measure.Bytes(() => Measure.Synchronously(Admission.AdmissionHandler.MutateAsync<V1Pod>(review, static (_, pod, _) =>
        {
            pod.Metadata!.Labels!["injected"] = "true";
            return new(Admission.AdmissionVerdict.Allow());
        })), iterations: 200, warmup: 20);

        Measure.Report($"Review of {review.Length} B: validated {validate} B, mutated without a change {unchanged} B, with a label more {mutate} B");
        Assert.InRange(validate, 0, validateBudget);
        Assert.InRange(unchanged, 0, unchangedBudget);
        Assert.InRange(mutate, 0, mutateBudget);
    }
}

/// <summary>
/// The budgets of a request answered later, in bytes above the floor and the objects: 2 to 3 % over what was measured on
/// each framework. .NET 11 suspends the client's methods in the runtime (<c>runtime-async</c>, Directory.Build.targets).
/// </summary>
internal static class RequestBudgets
{
#if NET11_0_OR_GREATER
    public const long Get = 1_930;
    public const long GetMetadata = 1_920;
    public const long Create = 2_080;
    public const long Replace = 2_120;
    public const long Patch = 2_120;
    public const long Apply = 2_470;
    public const long Delete = 1_120;
    public const long OptimisticUpdate = 3_790;
    public const long Renewal = 2_260;
    public const long StatusWrite = 2_830;
    public const long TracedGet = 2_830;
    public const long QueueWake = 620;
#else
    public const long Get = 2_330;
    public const long GetMetadata = 2_330;
    public const long Create = 2_480;
    public const long Replace = 2_530;
    public const long Patch = 2_550;
    public const long Apply = 2_880;
    public const long Delete = 1_350;
    public const long OptimisticUpdate = 4_710;
    public const long Renewal = 2_710;
    public const long StatusWrite = 3_270;
    public const long TracedGet = 3_220;
    public const long QueueWake = 530;
#endif
}

/// <summary>The budgets of a review, in bytes, its objects included: about 5 % over what was measured.</summary>
internal static class AdmissionBudgets
{
    public const long ValidateSmall = 9_300;
    public const long UnchangedSmall = 22_400;
    public const long MutateSmall = 54_700;
    public const long ValidateLarge = 341_000;
    public const long UnchangedLarge = 1_018_000;
    public const long MutateLarge = 2_233_000;
}

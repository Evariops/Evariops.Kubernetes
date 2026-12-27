using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using Evariops.Kubernetes;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

// Endurance <kubeconfig> [objects=10000] [minutes=60] [patches per second=100]
// An informer over N config maps that a writer keeps changing: the process's memory, sampled after full collections,
// must stay flat, and the cache must equal a fresh list at the end. Exit code 0 when both hold.
if (args.Length < 1)
{
    Console.Error.WriteLine("usage: Endurance <kubeconfig> [objects] [minutes] [patches per second]");
    return 2;
}
int objects = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 10_000;
double minutes = args.Length > 2 ? double.Parse(args[2], CultureInfo.InvariantCulture) : 60;
int rate = args.Length > 3 ? int.Parse(args[3], CultureInfo.InvariantCulture) : 100;

KubernetesApiOptions options = Kubeconfig.LoadFile(args[0]).ToOptions() with { RequestTimeout = TimeSpan.FromSeconds(30), RateLimit = null };
// The server tools/apiserver started: its authority lies beside the kubeconfig it wrote.
using (X509Certificate2 authority = X509Certificate2.CreateFromPem(File.ReadAllText(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[0]))!, "pki", "ca.crt"))))
{
    TargetGuard.EnsureLocal(options, authority);
}
using var api = KubernetesApi.Connect(options);
string ns = "endurance-" + Guid.NewGuid().ToString("N")[..8];
await api.CreateAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = ns } });
Console.WriteLine($"creating {objects} config maps in {ns}");
await Parallel.ForEachAsync(Enumerable.Range(0, objects), new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (i, ct) =>
    await api.CreateAsync(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = Name(i), Namespace = ns }, Data = new() { ["v"] = "0" } }, cancellationToken: ct));

await using ResourceInformer<V1ConfigMap> informer = api.Informer<V1ConfigMap>(new InformerOptions { Namespace = ns });
long changes = 0;
using IDisposable subscription = informer.Subscribe((in ResourceChange<V1ConfigMap> _) => Interlocked.Increment(ref changes));
await informer.WaitForSyncAsync().WaitAsync(TimeSpan.FromMinutes(5));
Console.WriteLine($"synced: {informer.Count} objects");

var duration = TimeSpan.FromMinutes(minutes);
var run = Stopwatch.StartNew();
using var stop = new CancellationTokenSource(duration);
long patches = 0;
Task writer = Task.Run(async () =>
{
    var random = new Random(42);
    // Ten batches a second, rate / 10 patches each.
    using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
    try
    {
        while (await tick.WaitForNextTickAsync(stop.Token))
        {
            var batch = new Task[Math.Max(1, rate / 10)];
            for (int b = 0; b < batch.Length; b++)
            {
                string name = Name(random.Next(objects));
                string value = Interlocked.Increment(ref patches).ToString(CultureInfo.InvariantCulture);
                batch[b] = api.PatchAsync<V1ConfigMap>(ns, name, KubernetesPatch.FromJson(PatchType.Merge, "{\"data\":{\"v\":\"" + value + "\"}}"), cancellationToken: stop.Token).AsTask();
            }
            await Task.WhenAll(batch);
        }
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested)
    {
    }
});

var samples = new List<(double Minutes, long Bytes)>();
TimeSpan every = TimeSpan.FromSeconds(Math.Clamp(duration.TotalSeconds / 40, 5, 60));
while (!stop.IsCancellationRequested)
{
    try
    {
        await Task.Delay(every, stop.Token);
    }
    catch (OperationCanceledException)
    {
    }
    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    GC.WaitForPendingFinalizers();
    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    long bytes = GC.GetTotalMemory(forceFullCollection: false);
    samples.Add((run.Elapsed.TotalMinutes, bytes));
    Console.WriteLine($"{run.Elapsed:hh\\:mm\\:ss} heap {bytes / 1024.0 / 1024.0:0.0} MiB, {Interlocked.Read(ref patches)} patches, {Interlocked.Read(ref changes)} changes seen, cache {informer.Count}");
}
await writer;

// The cache against a fresh list, once the last changes have arrived.
await Task.Delay(TimeSpan.FromSeconds(5));
KubernetesList<V1ConfigMap> list = await api.ListAllAsync<V1ConfigMap>(ns);
int wrong = 0;
foreach (V1ConfigMap item in list.Items)
{
    if (!informer.TryGet(ns, item.Metadata!.Name!, out V1ConfigMap? cached) || cached.Metadata!.ResourceVersion != item.Metadata.ResourceVersion)
    {
        wrong++;
    }
}

// Flat memory: the median of the last third against the median of the first third, after the first sample.
static long Median(IEnumerable<long> values)
{
    long[] sorted = [.. values.Order()];
    return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
}
int third = Math.Max(1, (samples.Count - 1) / 3);
long early = Median(samples.Skip(1).Take(third).Select(s => s.Bytes));
long late = Median(samples.Skip(samples.Count - third).Select(s => s.Bytes));
double growth = early == 0 ? 0 : (late - early) / (double)early;
bool flat = growth < 0.10;
Console.WriteLine($"memory: {early / 1048576.0:0.0} MiB -> {late / 1048576.0:0.0} MiB ({growth:+0.0%;-0.0%}), {(flat ? "flat" : "GROWING")}");
Console.WriteLine($"cache: {list.Items.Count - wrong}/{list.Items.Count} objects at the server's version, {(wrong == 0 ? "right" : "WRONG")}");
Console.WriteLine($"{Interlocked.Read(ref patches)} patches, {Interlocked.Read(ref changes)} changes seen in {run.Elapsed:hh\\:mm\\:ss}");
await api.DeleteAsync<V1Namespace>(null, ns);
return flat && wrong == 0 ? 0 : 1;

static string Name(int i) => "cm-" + i.ToString("D5", CultureInfo.InvariantCulture);

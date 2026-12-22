using System.Collections.Concurrent;
using System.Globalization;
using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Contract.Tests;

/// <summary>A server of its own for the chaos tests: they freeze and restart it, which the contract's servers must not see.</summary>
public sealed class ChaosServer : IAsyncLifetime
{
    public RealServer? Server { get; private set; }

    public async ValueTask InitializeAsync()
    {
        if (ApiServers.Versions.Length > 0)
        {
            Server = await RealServer.StartAsync(ApiServers.RepositoryRootPath(), ApiServers.Versions[^1], "chaos");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Server is not null)
        {
            await Server.DisposeAsync();
        }
    }
}

/// <summary>An informer against a real API server that hangs or restarts under its watch (PLAN L2, chaos).</summary>
public sealed class ChaosTests(ChaosServer chaos) : IClassFixture<ChaosServer>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class CapturingLog : IKubernetesLog
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public bool IsEnabled(KubernetesLogLevel level) => true;

        public void Write(KubernetesLogLevel level, string category, string message, Exception? exception) => Lines.Enqueue(message);
    }

    private RealServer Server()
    {
        Assert.SkipWhen(chaos.Server is null, "No real API server (EVARIOPS_K8S_VERSIONS=none).");
        return chaos.Server!;
    }

    private static async Task<string> NamespaceAsync(KubernetesApi api)
    {
        string ns = "chaos-" + Guid.NewGuid().ToString("N")[..10];
        await api.CreateAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = ns } }, cancellationToken: Ct);
        return ns;
    }

    private static Task Eventually(Func<bool> condition, string what, TimeSpan within)
        => Eventually(() => Task.FromResult(condition()), what, within);

    private static async Task Eventually(Func<Task<bool>> condition, string what, TimeSpan within)
    {
        DateTime end = DateTime.UtcNow + within;
        while (!await condition())
        {
            if (DateTime.UtcNow > end)
            {
                Assert.Fail($"Not within {within.TotalSeconds:0} s: {what}.");
            }
            await Task.Delay(100, Ct);
        }
    }

    [Fact]
    public async Task An_informer_carries_on_across_an_api_server_restart()
    {
        RealServer server = Server();
        using var api = KubernetesApi.Connect(server.Options);
        string ns = await NamespaceAsync(api);
        await using ResourceInformer<V1ConfigMap> informer = api.Informer<V1ConfigMap>(new InformerOptions { Namespace = ns });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        await server.RestartApiServerAsync();
        await api.CreateAsync(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "after", Namespace = ns } }, cancellationToken: Ct);
        await Eventually(() => informer.TryGet(ns, "after", out _), "the object created after the restart", TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task A_hung_api_server_is_found_out_by_ping_and_the_informer_recovers()
    {
        RealServer server = Server();
        var log = new CapturingLog();
        // Pings every second, a second to answer: a connection that stops answering is closed in about two.
        using var api = KubernetesApi.Connect(server.Options with
        {
            KeepAlivePingDelay = TimeSpan.FromSeconds(1),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(1),
            RequestTimeout = TimeSpan.FromSeconds(3),
            Log = log,
        });
        string ns = await NamespaceAsync(api);
        await using ResourceInformer<V1ConfigMap> informer = api.Informer<V1ConfigMap>(new InformerOptions { Namespace = ns });
        await informer.WaitForSyncAsync(Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        await server.FreezeAsync();
        try
        {
            await Eventually(() => log.Lines.Any(l => l.Contains($"informer of {V1ConfigMap.Descriptor} failed", StringComparison.Ordinal)),
                "the watch's connection found dead; the log: " + string.Join(" | ", log.Lines), TimeSpan.FromSeconds(15));
        }
        finally
        {
            await server.ThawAsync();
        }
        using var other = KubernetesApi.Connect(server.Options);
        await other.CreateAsync(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "after", Namespace = ns } }, cancellationToken: Ct);
        await Eventually(() => informer.TryGet(ns, "after", out _), "the object created once the server answered again", TimeSpan.FromSeconds(60));
    }

    /// <summary>What a round does to the server.</summary>
    private enum Trouble
    {
        /// <summary>It stops as asked, then starts again.</summary>
        Restart,

        /// <summary>It dies, then starts again.</summary>
        Crash,

        /// <summary>It hangs, for less or more than a lease lasts.</summary>
        Hang,

        /// <summary>
        /// It starts again twice, with writes in between: a watch that missed them asks the last one for a version older
        /// than what it remembers, and is told 410.
        /// </summary>
        TwoRestarts,
    }

    private static int Setting(string name, int otherwise)
        => int.TryParse(Environment.GetEnvironmentVariable(name), CultureInfo.InvariantCulture, out int value) ? value : otherwise;

    /// <summary>
    /// The long chaos (PLAN T7): under a writer that never stops, the server is troubled round after round. After each, the
    /// caches hold what the server lists, one candidate leads, at no time did two, and no term came twice. A pull request
    /// runs a round, the nightly EVARIOPS_CHAOS_ROUNDS; EVARIOPS_CHAOS_SEED runs the rounds of a failure again.
    /// </summary>
    [Fact]
    public async Task Round_after_round_the_caches_end_as_the_list_and_one_candidate_leads()
    {
        RealServer server = Server();
        int rounds = Setting("EVARIOPS_CHAOS_ROUNDS", 1);
        int seed = Setting("EVARIOPS_CHAOS_SEED", Random.Shared.Next());
        var random = new Random(seed);
        ITestOutputHelper output = TestContext.Current.TestOutputHelper!;
        output.WriteLine($"EVARIOPS_CHAOS_SEED={seed}, {rounds} rounds");

        var log = new CapturingLog();
        using var steady = KubernetesApi.Connect(server.Options with { RequestTimeout = TimeSpan.FromSeconds(3) });
        using var api = KubernetesApi.Connect(server.Options with
        {
            KeepAlivePingDelay = TimeSpan.FromSeconds(1),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(1),
            RequestTimeout = TimeSpan.FromSeconds(3),
            Log = log,
        });
        string ns = await NamespaceAsync(steady);
        await using ResourceInformer<V1ConfigMap> streamed = api.Informer<V1ConfigMap>(new InformerOptions { Namespace = ns, ListMode = InformerListMode.Streamed });
        await using ResourceInformer<V1ConfigMap> paged = api.Informer<V1ConfigMap>(new InformerOptions { Namespace = ns, ListMode = InformerListMode.Paginated, PageSize = 7 });

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var writes = new SemaphoreSlim(1);
        var election = new Election(api, ns);
        Task[] actors = [WriteAsync(steady, ns, writes, seed, stop.Token), election.RunAsync("a", stop.Token), election.RunAsync("b", stop.Token), election.WatchAsync(stop.Token)];

        for (int round = 1; round <= rounds; round++)
        {
            Trouble trouble = (Trouble)random.Next(4);
            var hang = TimeSpan.FromMilliseconds(random.Next(1000, 8000));
            output.WriteLine($"{round}: {trouble}{(trouble == Trouble.Hang ? $" {hang.TotalMilliseconds:0} ms" : "")}");
            switch (trouble)
            {
                case Trouble.Restart:
                    await server.RestartApiServerAsync();
                    break;
                case Trouble.Crash:
                    await server.KillAsync();
                    await server.RestartApiServerAsync();
                    break;
                case Trouble.TwoRestarts:
                    await server.RestartApiServerAsync();
                    await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
                    await server.RestartApiServerAsync();
                    break;
                default:
                    await server.FreezeAsync();
                    await Task.Delay(hang, Ct);
                    await server.ThawAsync();
                    break;
            }

            // The writer rests while the caches are compared with the server.
            await writes.WaitAsync(Ct);
            try
            {
                string what = $"round {round} of seed {seed}, {trouble}";
                // Listed again at each look: a write whose caller gave up may still land once the server goes on.
                await Eventually(async () => Same(await StoredAsync(steady, ns), streamed), $"the streamed cache as the list after {what}", TimeSpan.FromSeconds(60));
                await Eventually(async () => Same(await StoredAsync(steady, ns), paged), $"the paginated cache as the list after {what}", TimeSpan.FromSeconds(60));
                await Eventually(() => election.Leads, $"a leader after {what}", TimeSpan.FromSeconds(60));
            }
            finally
            {
                writes.Release();
            }
            Assert.Empty(election.Wrongs);
        }

        await stop.CancelAsync();
        await Task.WhenAll(actors).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Empty(election.Wrongs);
        output.WriteLine($"{election.Terms} terms; {log.Lines.Count(l => l.Contains("410", StringComparison.Ordinal))} lines of the log say 410");
    }

    private static bool Same(Dictionary<string, string> stored, ResourceInformer<V1ConfigMap> informer)
    {
        List<V1ConfigMap> cached = informer.Snapshot();
        return cached.Count == stored.Count && cached.All(m => stored.TryGetValue(m.Metadata!.Name!, out string? version) && version == m.Metadata.ResourceVersion);
    }

    /// <summary>What the server lists, asked again while it does not answer.</summary>
    private static async Task<Dictionary<string, string>> StoredAsync(KubernetesApi api, string ns)
    {
        for (int i = 0; ; i++)
        {
            try
            {
                return (await api.ListAsync<V1ConfigMap>(ns, cancellationToken: Ct)).Items.ToDictionary(m => m.Metadata!.Name!, m => m.Metadata!.ResourceVersion!);
            }
            catch (KubernetesException) when (i < 100)
            {
                await Task.Delay(100, Ct);
            }
        }
    }

    /// <summary>Creates, changes and deletes objects, whatever the server answers.</summary>
    private static async Task WriteAsync(KubernetesApi api, string ns, SemaphoreSlim gate, int seed, CancellationToken stop)
    {
        var random = new Random(seed + 1);
        for (int i = 0; !stop.IsCancellationRequested; i++)
        {
            string name = "map-" + random.Next(30).ToString(CultureInfo.InvariantCulture);
            try
            {
                await gate.WaitAsync(stop);
                try
                {
                    if (random.Next(4) == 0)
                    {
                        await api.DeleteAsync<V1ConfigMap>(ns, name, cancellationToken: stop);
                    }
                    else
                    {
                        await api.ApplyAsync(new V1ConfigMap
                        {
                            Metadata = new V1ObjectMeta { Name = name, Namespace = ns },
                            Data = new() { ["i"] = i.ToString(CultureInfo.InvariantCulture) },
                        }, "chaos", force: true, cancellationToken: stop);
                    }
                }
                finally
                {
                    gate.Release();
                }
                await Task.Delay(10, stop);
            }
            catch (KubernetesException)
            {
                // Its answer is lost, or it was refused: the next write says as much.
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>Two candidates that try again each time they lose the lease, as their restarted pods would, and who leads.</summary>
    private sealed class Election(KubernetesApi api, string ns)
    {
        private readonly ConcurrentDictionary<string, LeaderElector> _candidates = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<long, string> _terms = new();

        public ConcurrentQueue<string> Wrongs { get; } = new();

        public int Terms => _terms.Count;

        public bool Leads => _candidates.Values.Any(c => c.IsLeader);

        public async Task RunAsync(string identity, CancellationToken stop)
        {
            for (int life = 0; !stop.IsCancellationRequested; life++)
            {
                using var elector = new LeaderElector(api, new LeaderElectorOptions
                {
                    LeaseName = "chaos",
                    Namespace = ns,
                    Identity = $"{identity}-{life}",
                    LeaseDuration = TimeSpan.FromSeconds(5),
                    ClockSkewMargin = TimeSpan.FromMilliseconds(500),
                    RetryPeriod = TimeSpan.FromMilliseconds(500),
                    ExitDelay = TimeSpan.FromMilliseconds(100),
                });
                _candidates[identity] = elector;
                try
                {
                    await elector.RunAsync(stop);
                }
                catch (LeadershipLostException)
                {
                    // Its process would end here; the next life is the pod started again.
                }
            }
        }

        /// <summary>Looks at both candidates a hundred times a second.</summary>
        public async Task WatchAsync(CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                foreach ((string identity, LeaderElector elector) in _candidates)
                {
                    if (elector.Term is not { } term)
                    {
                        continue;
                    }
                    string holder = elector.Options.Identity;
                    if (_terms.GetOrAdd(term.Value, holder) is { } first && first != holder)
                    {
                        Wrongs.Enqueue($"the term {term} is of {first} and of {holder}");
                    }
                    foreach ((string rival, LeaderElector other) in _candidates)
                    {
                        // The same term before and after the look at the other: it led all along.
                        if (rival != identity && other.IsLeader && elector.Term == term)
                        {
                            Wrongs.Enqueue($"{holder} and {other.Options.Identity} lead at once");
                        }
                    }
                }
                await Task.Delay(10, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }
}

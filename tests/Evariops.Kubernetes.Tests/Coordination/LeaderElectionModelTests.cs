using System.Globalization;
using System.Net;
using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Coordination;

/// <summary>
/// The model test of PLAN L3: N candidates on one fake API server, each on its own clock, and a schedule drawn from a
/// seed: who acts, when time passes, how far each clock lags (within the clock skew margin), which call loses its
/// request or its answer or meets a 409 or a 500, who pauses, who crashes and restarts, who releases. After each step,
/// never two leaders at once; over the run, never one term taken twice, and terms that only grow.
/// </summary>
/// <remarks>
/// <c>EVARIOPS_MODEL_SEEDS</c> sets the number of seeds: a few hundred in a pull request, 10 000 at night.
/// </remarks>
public sealed class LeaderElectionModelTests
{
    private const string Ns = "ops";
    private const string Lease = "leader";
    private static readonly TimeSpan Skew = TimeSpan.FromSeconds(2);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int Seeds => int.TryParse(Environment.GetEnvironmentVariable("EVARIOPS_MODEL_SEEDS"), NumberStyles.None, CultureInfo.InvariantCulture, out int seeds) ? seeds : 300;

    [Fact]
    public async Task Never_two_leaders_at_once_and_never_one_term_twice()
    {
        var stats = new Stats();
        for (int seed = 0; seed < Seeds; seed++)
        {
            Ct.ThrowIfCancellationRequested();
            try
            {
                await RunAsync(seed, stats);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new InvalidOperationException($"Seed {seed} breaks the model: {exception.Message}", exception);
            }
        }
        // The schedule must exercise what it claims to: takeovers, losses and lost answers.
        Assert.True(stats.Acquisitions > Seeds, $"{stats.Acquisitions} acquisitions");
        Assert.True(stats.Losses > 0, "no loss");
        Assert.True(stats.Faults > Seeds, $"{stats.Faults} faults");
    }

    private sealed class Stats
    {
        public int Acquisitions;
        public int Losses;
        public int Faults;
    }

    private sealed class Candidate(string identity, ManualTimeProvider clock, KubernetesApi api)
    {
        public string Identity { get; } = identity;
        public ManualTimeProvider Clock { get; } = clock;
        public KubernetesApi Api { get; } = api;
        public TimeSpan Lag { get; set; }
        public bool Paused { get; set; }
        public int Incarnation { get; set; }
        public LeaderElector Elector { get; set; } = null!;

        public void Restart()
        {
            Elector?.Dispose();
            Incarnation++;
            Elector = new LeaderElector(Api, new LeaderElectorOptions { LeaseName = Lease, Namespace = Ns, Identity = Identity });
        }
    }

    private static async Task RunAsync(int seed, Stats stats)
    {
        var random = new Random(seed);
        var global = new ManualTimeProvider();
        using var server = new FakeApiServer(global);
        int count = random.Next(2, 6);
        var candidates = new Candidate[count];
        for (int i = 0; i < count; i++)
        {
            var clock = new ManualTimeProvider();
            KubernetesApi api = server.CreateClient(o => o with { TimeProvider = clock, RequestTimeout = Timeout.InfiniteTimeSpan, ReadRetries = 0 });
            candidates[i] = new Candidate("pod-" + i.ToString(CultureInfo.InvariantCulture), clock, api);
            candidates[i].Restart();
        }
        var terms = new Dictionary<long, string>();
        long lastTerm = -1;
        try
        {
            for (int step = 0; step < 300; step++)
            {
                int action = random.Next(100);
                if (action < 50)
                {
                    Candidate candidate = candidates[random.Next(count)];
                    if (candidate.Paused)
                    {
                        continue;
                    }
                    if (candidate.Elector.LeadershipEnded.IsCancellationRequested)
                    {
                        // Fail-stop: the process stopped, and its pod restarts it as a candidate.
                        candidate.Restart();
                    }
                    if (random.Next(100) < 20)
                    {
                        server.Inject(Fault(random));
                        stats.Faults++;
                    }
                    if (candidate.Elector.Holds)
                    {
                        if (await candidate.Elector.RenewAsync(Ct) == RenewOutcome.Lost)
                        {
                            stats.Losses++;
                        }
                    }
                    else if (await candidate.Elector.TryAcquireAsync(Ct))
                    {
                        stats.Acquisitions++;
                        LeadershipTerm term = candidate.Elector.Term ?? throw new InvalidOperationException("a fresh leader without a term");
                        string who = candidate.Identity + "#" + candidate.Incarnation.ToString(CultureInfo.InvariantCulture);
                        if (!terms.TryAdd(term.Value, who))
                        {
                            throw new InvalidOperationException($"step {step}: term {term} taken by {terms[term.Value]} and again by {who}");
                        }
                        if (term.Value <= lastTerm)
                        {
                            throw new InvalidOperationException($"step {step}: term {term} after term {lastTerm}");
                        }
                        lastTerm = term.Value;
                    }
                    candidate.Elector.CheckDeadline();
                }
                else if (action < 80)
                {
                    Advance(global, candidates, TimeSpan.FromMilliseconds(random.Next(0, 3000)), random);
                }
                else if (action < 88)
                {
                    Candidate candidate = candidates[random.Next(count)];
                    candidate.Paused = !candidate.Paused;
                }
                else if (action < 94)
                {
                    // A crash: the process dies, its pod starts another under the same identity.
                    Candidate candidate = candidates[random.Next(count)];
                    candidate.Paused = false;
                    candidate.Restart();
                }
                else if (action < 97)
                {
                    Candidate candidate = candidates[random.Next(count)];
                    if (!candidate.Paused && candidate.Elector.IsLeader)
                    {
                        await candidate.Elector.ReleaseAsync(Ct);
                        candidate.Restart();
                    }
                }
                // Drop a fault no call consumed, so that it does not fire at a later, unrelated step.
                server.ClearFaults();

                int leaders = 0;
                string? names = null;
                foreach (Candidate candidate in candidates)
                {
                    if (candidate.Elector.IsLeader)
                    {
                        leaders++;
                        names = names is null ? candidate.Identity : names + ", " + candidate.Identity;
                    }
                }
                if (leaders > 1)
                {
                    throw new InvalidOperationException($"step {step}: {leaders} leaders at once ({names})");
                }
            }
        }
        finally
        {
            foreach (Candidate candidate in candidates)
            {
                candidate.Elector.Dispose();
                candidate.Api.Dispose();
            }
        }
    }

    /// <summary>
    /// Moves the global clock, and each candidate's clock by the same amount give or take its lag, which stays within the
    /// clock skew margin, and never makes a clock go back.
    /// </summary>
    private static void Advance(ManualTimeProvider global, Candidate[] candidates, TimeSpan delta, Random random)
    {
        global.Advance(delta);
        foreach (Candidate candidate in candidates)
        {
            TimeSpan lag = TimeSpan.FromMilliseconds(random.Next(0, (int)Skew.TotalMilliseconds + 1));
            if (lag > candidate.Lag + delta)
            {
                lag = candidate.Lag + delta;
            }
            candidate.Clock.Advance(delta - (lag - candidate.Lag));
            candidate.Lag = lag;
        }
    }

    private static FakeFault Fault(Random random) => random.Next(6) switch
    {
        0 => FakeFault.LoseResponse("PUT", "leases"),
        1 => FakeFault.LoseResponse("POST", "leases"),
        2 => FakeFault.LoseRequest("PUT", "leases"),
        3 => FakeFault.LoseRequest("GET", "leases"),
        4 => FakeFault.Respond(HttpStatusCode.Conflict, "PUT", "leases"),
        _ => FakeFault.Respond(HttpStatusCode.InternalServerError, "PUT", "leases"),
    };
}

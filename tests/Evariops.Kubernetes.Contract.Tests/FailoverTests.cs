using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Contract.Tests;

/// <summary>
/// Failover between two processes against a real API server, with leases of 2 s (PLAN L3, T4a): the leader is frozen
/// (SIGSTOP), the other takes over, and the old leader, thawed, learns it lost and stops, without acting after its
/// successor started to lead.
/// </summary>
public sealed class FailoverTests(ApiServers servers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_frozen_leader_is_replaced_and_never_acts_once_its_successor_leads()
    {
        Assert.SkipWhen(ApiServers.Versions.Length == 0, "No real API server (EVARIOPS_K8S_VERSIONS=none).");
        Assert.SkipUnless(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "SIGSTOP needs a Unix.");
        RealServer server = servers[ApiServers.Versions[^1]];
        string ns = "failover-" + Guid.NewGuid().ToString("N")[..10];
        using (var api = new KubernetesApi(server.Options))
        {
            await api.CreateAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = ns } }, cancellationToken: Ct);
        }

        using Candidate a = Candidate.Start(server.KubeconfigPath, ns, "pod-a");
        long aLeads = await a.WaitForAsync("LEADING", TimeSpan.FromSeconds(20));
        using Candidate b = Candidate.Start(server.KubeconfigPath, ns, "pod-b");
        // pod-b sees the lease renewed for a while: it waits.
        await Task.Delay(TimeSpan.FromSeconds(1.5), Ct);
        Assert.False(b.Saw("LEADING"), "pod-b leads while pod-a renews");

        long frozenAt = Now();
        await a.SignalAsync("STOP");
        long bLeads = await b.WaitForAsync("LEADING", TimeSpan.FromSeconds(20));
        await Task.Delay(TimeSpan.FromSeconds(0.5), Ct);
        await a.SignalAsync("CONT");

        Assert.Equal(3, await a.WaitForExitAsync(TimeSpan.FromSeconds(20)));
        Assert.True(a.Saw("LOST"), "pod-a says it lost the leadership");
        long lastAct = a.Times("ACT").Max();
        Assert.True(lastAct < bLeads, $"pod-a acted at {lastAct}, after pod-b led at {bLeads}");
        Assert.True(a.Times("ACT").Count() > 10, "pod-a acted while it led");
        Assert.True(b.Times("ACT").Any(t => t > bLeads), "pod-b acts");
        Assert.True(TermOf(b, "LEADING") > TermOf(a, "LEADING"), "pod-b's term is newer");

        long failover = bLeads - frozenAt;
        TestContext.Current.TestOutputHelper?.WriteLine($"Failover with leases of 2 s: {failover} ms from the freeze to the new leader; pod-a led {frozenAt - aLeads} ms.");
        // The candidate waits 2 s of silence from the last renewal it saw, then tries every 200 ms.
        Assert.InRange(failover, 1_500, 4_000);
    }

    private static long Now() => TimeProvider.System.GetUtcNow().ToUnixTimeMilliseconds();

    private static long TermOf(Candidate candidate, string verb)
        => long.Parse(candidate.Lines.First(l => l.StartsWith(verb + " ", StringComparison.Ordinal)).Split(' ')[2], CultureInfo.InvariantCulture);

    /// <summary>A candidate process, and the lines it printed.</summary>
    private sealed class Candidate : IDisposable
    {
        private readonly Process _process;

        private Candidate(Process process)
        {
            _process = process;
            _process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is { } line)
                {
                    Lines.Enqueue(line);
                }
            };
            _process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is { } line)
                {
                    Lines.Enqueue("ERR " + line);
                }
            };
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        public ConcurrentQueue<string> Lines { get; } = new();

        public static Candidate Start(string kubeconfig, string ns, string identity)
        {
            var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.ArgumentList.Add(Path());
            foreach (string argument in new[] { kubeconfig, "test", ns, "leader", identity })
            {
                start.ArgumentList.Add(argument);
            }
            return new Candidate(Process.Start(start)!);
        }

        public bool Saw(string verb) => Lines.Any(l => l.StartsWith(verb + " ", StringComparison.Ordinal));

        public IEnumerable<long> Times(string verb)
            => Lines.Where(l => l.StartsWith(verb + " ", StringComparison.Ordinal)).Select(l => long.Parse(l.Split(' ')[1], CultureInfo.InvariantCulture));

        public async Task<long> WaitForAsync(string verb, TimeSpan within)
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < within)
            {
                if (Times(verb).FirstOrDefault() is var time and > 0)
                {
                    return time;
                }
                if (_process.HasExited)
                {
                    break;
                }
                await Task.Delay(10, Ct);
            }
            throw new TimeoutException($"No {verb} within {within.TotalSeconds} s; the candidate said: {string.Join(" | ", Lines)}");
        }

        public async Task<int> WaitForExitAsync(TimeSpan within)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            limit.CancelAfter(within);
            await _process.WaitForExitAsync(limit.Token);
            return _process.ExitCode;
        }

        public async Task SignalAsync(string signal)
        {
            using Process kill = Process.Start(new ProcessStartInfo("kill", ["-" + signal, _process.Id.ToString(CultureInfo.InvariantCulture)]))!;
            await kill.WaitForExitAsync(Ct);
        }

        public void Dispose()
        {
            if (!_process.HasExited)
            {
                using (Process.Start(new ProcessStartInfo("kill", ["-CONT", _process.Id.ToString(CultureInfo.InvariantCulture)])))
                {
                }
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(5000);
            }
            _process.Dispose();
        }

        private static string Path()
        {
            foreach (AssemblyMetadataAttribute attribute in typeof(FailoverTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            {
                if (attribute.Key == "CandidatePath" && attribute.Value is { } path)
                {
                    return System.IO.Path.GetFullPath(path);
                }
            }
            throw new InvalidOperationException("No CandidatePath in the test assembly's metadata.");
        }
    }
}

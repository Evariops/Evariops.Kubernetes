using System.Globalization;
using Evariops.Kubernetes;
using Evariops.Kubernetes.Coordination;

// Usage: Evariops.Kubernetes.Candidate <kubeconfig> <context> <namespace> <lease> <identity>
// Prints, one line each, with the wall clock in Unix milliseconds:
//   LEADING <ms> <term>    it leads
//   ACT <ms> <term>        it acts under its leadership, every 20 ms
//   LOST <ms> <reason>     it lost the leadership, and exits with 3
if (args.Length != 5)
{
    Console.Error.WriteLine("usage: <kubeconfig> <context> <namespace> <lease> <identity>");
    return 2;
}
KubernetesApiOptions options = Kubeconfig.LoadFile(args[0]).ToOptions(args[1]) with { RequestTimeout = TimeSpan.FromSeconds(5), RateLimit = null };
using var api = new KubernetesApi(options);
using var elector = new LeaderElector(api, new LeaderElectorOptions
{
    Namespace = args[2],
    LeaseName = args[3],
    Identity = args[4],
    // Leases of 2 s (PLAN L3, T4a).
    LeaseDuration = TimeSpan.FromSeconds(2),
    ClockSkewMargin = TimeSpan.FromMilliseconds(250),
    RetryPeriod = TimeSpan.FromMilliseconds(200),
    ExitDelay = TimeSpan.FromMilliseconds(200),
});
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};
Task run = elector.RunAsync(stop.Token);
try
{
    await elector.WaitForLeadershipAsync(stop.Token);
    Say("LEADING", elector.Term.ToString()!);
    while (!elector.LeadershipEnded.IsCancellationRequested)
    {
        // The work checks the leadership before each act, as work under a lease must. The act is dated before the
        // check: a process frozen between the check and the line prints it late, but decided it in time.
        long decided = TimeProvider.System.GetUtcNow().ToUnixTimeMilliseconds();
        if (elector.Term is { } term)
        {
            Say("ACT", term.ToString(), decided);
        }
        await Task.Delay(20, elector.LeadershipEnded).ContinueWith(_ => { }, TaskScheduler.Default);
    }
    await run;
    return 0;
}
catch (LeadershipLostException lost)
{
    Say("LOST", lost.Message);
    return 3;
}
catch (OperationCanceledException)
{
    return 0;
}

static void Say(string verb, string rest, long? at = null)
{
    long ms = at ?? TimeProvider.System.GetUtcNow().ToUnixTimeMilliseconds();
    Console.Out.WriteLine(verb + " " + ms.ToString(CultureInfo.InvariantCulture) + " " + rest);
    Console.Out.Flush();
}

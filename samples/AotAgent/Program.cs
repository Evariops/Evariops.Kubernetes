using System.Diagnostics;
using System.Net;
using Evariops.Kubernetes;
using Evariops.Kubernetes.Contract;
using Evariops.Kubernetes.Models;

// AotAgent <kubeconfig> [context]: the contract suite, published in Native AOT, against the API server of an explicit
// kubeconfig. AotAgent <kubeconfig> <context> --operator <binary>: samples/AotOperator, published, run against it.
// Only a local server: this tool writes, and the ambient kube context is never read.
if (args.Length is < 1 or > 4 or 3 || (args.Length == 4 && args[2] != "--operator"))
{
    Console.Error.WriteLine("usage: AotAgent <kubeconfig> [context] | AotAgent <kubeconfig> <context> --operator <binary>");
    return 2;
}

long started = Stopwatch.GetTimestamp();
KubernetesApiOptions options = Kubeconfig.LoadFile(args[0]).ToOptions(args.Length > 1 ? args[1] : null) with
{
    RequestTimeout = TimeSpan.FromSeconds(30),
    RateLimit = null,
};
string host = options.Server.IdnHost;
if (!(host == "localhost" || (IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? address) && IPAddress.IsLoopback(address))))
{
    Console.Error.WriteLine($"Refusing to run against {options.Server}: AotAgent only talks to a local API server.");
    return 2;
}

using var api = KubernetesApi.Connect(options);
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
CancellationToken ct = timeout.Token;
V1Namespace? system = await api.GetAsync<V1Namespace>(null, "kube-system", ct);
Console.WriteLine($"first request after {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms (kube-system {(system is null ? "missing" : "found")})");

if (args.Length == 4)
{
    return await AotAgent.OperatorSmoke.RunAsync(api, Path.GetFullPath(args[0]), args[1], Path.GetFullPath(args[3]), ct);
}

await WidgetDefinition.InstallAsync(api, ct);
int failed = 0;
foreach (ContractCase contractCase in ContractSuite.All)
{
    string ns = "aot-" + Guid.NewGuid().ToString("N")[..10];
    await api.CreateAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = ns } }, cancellationToken: ct);
    long caseStarted = Stopwatch.GetTimestamp();
    try
    {
        await contractCase.Run(new ContractContext(api, ns, IsReal: true, ct));
        Console.WriteLine($"ok    {contractCase.Name} ({Stopwatch.GetElapsedTime(caseStarted).TotalMilliseconds:0} ms)");
    }
    catch (Exception exception) when (!ct.IsCancellationRequested)
    {
        failed++;
        Console.WriteLine($"FAIL  {contractCase.Name}: {exception.GetType().FullName}: {exception.Message}");
    }
}
Console.WriteLine($"{ContractSuite.All.Count - failed}/{ContractSuite.All.Count} cases passed in {Stopwatch.GetElapsedTime(started).TotalSeconds:0.0} s");
return failed == 0 ? 0 : 1;

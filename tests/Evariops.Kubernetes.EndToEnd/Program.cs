using Evariops.Kubernetes;
using Evariops.Kubernetes.EndToEnd;

// The end-to-end tests (T4b): end-to-end --kubeconfig <file> --context <name> --image <repository:tag> --chart <dir>
// [--work <dir>] [--keep]. The cluster is the one the arguments name, never a default: no ~/.kube/config, no current
// context. tools/e2e/run.sh generates the chart and calls this.
string? kubeconfig = null, context = null, image = null, chart = null, work = null;
bool keep = false;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--kubeconfig" when i + 1 < args.Length: kubeconfig = args[++i]; break;
        case "--context" when i + 1 < args.Length: context = args[++i]; break;
        case "--image" when i + 1 < args.Length: image = args[++i]; break;
        case "--chart" when i + 1 < args.Length: chart = args[++i]; break;
        case "--work" when i + 1 < args.Length: work = args[++i]; break;
        case "--keep": keep = true; break;
        default:
            Console.Error.WriteLine($"unknown argument {args[i]}");
            return 2;
    }
}
if (kubeconfig is null || context is null || image is null || chart is null)
{
    Console.Error.WriteLine("usage: end-to-end --kubeconfig <file> --context <name> --image <repository:tag> --chart <dir> [--work <dir>] [--keep]");
    return 2;
}

KubernetesApiOptions options = Kubeconfig.LoadFile(kubeconfig).ToOptions(context) with
{
    RateLimit = null,
    FieldManager = "evariops-e2e",
    RequestTimeout = TimeSpan.FromSeconds(30),
};
work ??= Directory.CreateTempSubdirectory("evk-e2e-").FullName;
Console.WriteLine($"cluster {options.Server} (context {context}), image {image}, work {work}");
using var api = KubernetesApi.Connect(options);
var run = new EndToEndRun(api, new EndToEndSettings(kubeconfig, context, image, chart, work));
return await run.RunAsync(keep);

using AotOperator;
using Evariops.Kubernetes;
using Evariops.Kubernetes.Generated;
using Evariops.Kubernetes.Hosting;
using Evariops.Kubernetes.Manifests;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Pods;

// The greetings operator: no argument runs it; `generate <dir>` writes its manifests and its chart; `drain [url]` asks
// the operator of the same pod to drain (its preStop hook). The ports and the certificate's folder come from the
// environment, for a test that runs it beside others.
int health = Port("HEALTH_PORT", 8080);
int webhooks = Port("WEBHOOK_PORT", 8443);
string certificates = Environment.GetEnvironmentVariable("WEBHOOK_CERT_DIR") ?? "/etc/webhook/certs";

// No command-line configuration: `generate /tmp/out` is a verb, not a setting.
WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
builder.WebHost.UseOperatorCertificate(certificates, webhooks, health);
builder.Services.AddKubernetes(static _ => Connection());
// The webhooks are behind a Service: the readiness falls 5 s before the pod refuses requests.
builder.Services.AddDrain(new DrainOptions { EndpointPropagation = TimeSpan.FromSeconds(5), Timeout = TimeSpan.FromSeconds(20) });
builder.Services.AddOperator(static o => o
        .FieldManager(GreetingController.FieldManager)
        // The lease lives in the pod's namespace (POD_NAMESPACE), unless LEASE_NAMESPACE says otherwise.
        .LeaderElection("greetings-operator", Environment.GetEnvironmentVariable("LEASE_NAMESPACE"))
        .InstallCrds(CustomResourceDefinitions.All())
        .Manifests("ghcr.io/evariops/greetings-operator:0.1.0", "greetings", static m => m with
        {
            Replicas = 2,
            Executable = "/app/AotOperator",
            CertManager = new CertManagerCertificate(),
            ApiPriority = new ApiPriority(),
        }))
    .AddController<Greeting, GreetingController>()
    // Their metadata is enough to wake the owner: no ConfigMap's data in the cache, whoever wrote it.
    .Owns<PartialObjectMetadata<V1ConfigMap>>()
    // The second model: Observe → Decide → Act, a roster per namespace, woken by the greetings' cache.
    .AddInformer<Greeting>()
    .AddReconciler(static (services, options) =>
    {
        ResourceInformer<Greeting> greetings = services.GetRequiredService<ResourceInformer<Greeting>>();
        greetings.AddIndex(GreetingRoster.ByNamespace, ResourceIndexers.ByField<Greeting>(static g => g.Metadata?.Namespace));
        var roster = new GreetingRoster(services.GetRequiredService<KubernetesApi>(), greetings, options);
        roster.AddSource(new CacheEdgeSource<Greeting, string>(greetings, GreetingRoster.KeysOf));
        return roster;
    })
    .AddValidatingWebhook(static _ => GreetingController.Validate)
    .AddMutatingWebhook(static _ => GreetingController.Default);

await using WebApplication app = builder.Build();
app.UseDrain();
app.MapOperatorEndpoints(health, webhooks);
return await app.RunOperatorAsync(args);

static int Port(string variable, int fallback)
    => int.TryParse(Environment.GetEnvironmentVariable(variable), out int port) ? port : fallback;

// In a pod, the pod's cluster; outside, the kubeconfig named by KUBECONFIG, and nothing else: never ~/.kube/config,
// whose current context may be a cluster this sample has nothing to do in.
static KubernetesApiOptions Connection()
{
    if (Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST") is { Length: > 0 })
    {
        return KubernetesApiOptions.InCluster();
    }
    string kubeconfig = Environment.GetEnvironmentVariable("KUBECONFIG") is { Length: > 0 } path
        ? path
        : throw new InvalidOperationException("Outside a cluster, name the kubeconfig: KUBECONFIG=<file>. The sample never reads ~/.kube/config.");
    return Kubeconfig.LoadFile(kubeconfig).ToOptions(Environment.GetEnvironmentVariable("KUBE_CONTEXT"));
}

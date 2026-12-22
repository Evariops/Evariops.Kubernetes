using System.Globalization;
using System.Text;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Pods;

namespace Evariops.Kubernetes.Manifests;

/// <summary>What the manifests of an operator say about it. Every name comes from the application (PLAN F2).</summary>
public sealed record OperatorManifestOptions
{
    /// <summary>The operator's name: its Deployment, ServiceAccount, roles and bindings.</summary>
    public required string Name { get; init; }

    /// <summary>The namespace it runs in.</summary>
    public required string Namespace { get; init; }

    /// <summary>Its image, with its tag or digest.</summary>
    public required string Image { get; init; }

    /// <summary>The image's pull policy.</summary>
    public string ImagePullPolicy { get; init; } = "IfNotPresent";

    /// <summary>The replicas: more than one with leader election.</summary>
    public int Replicas { get; init; } = 1;

    /// <summary>Its RBAC rules (<see cref="RbacRules"/>).</summary>
    public RbacRules Rbac { get; init; } = new();

    /// <summary>
    /// Whether it acts in every namespace: a ClusterRole. Otherwise a Role in <see cref="Namespace"/>, a ClusterRole for
    /// the cluster-scoped resources alone, and webhooks that only see that namespace; its cluster-scoped objects are then
    /// named <c>&lt;name&gt;-&lt;namespace&gt;</c>, so that two installations in two namespaces never take each other's.
    /// </summary>
    public bool ClusterWide { get; init; } = true;

    /// <summary>The CRDs it owns: <c>CustomResourceDefinitions.All()</c>, which the CRD generator writes.</summary>
    public IReadOnlyList<V1CustomResourceDefinition> CustomResourceDefinitions { get; init; } = [];

    /// <summary>CRDs owned elsewhere that it needs, shipped with it.</summary>
    public IReadOnlyList<V1CustomResourceDefinition> ExternalCustomResourceDefinitions { get; init; } = [];

    /// <summary>Marks the CRDs <c>helm.sh/resource-policy: keep</c>: uninstalling the chart keeps them, and the objects.</summary>
    public bool KeepCustomResourceDefinitions { get; init; }

    /// <summary>The port of its health endpoints.</summary>
    public int HealthPort { get; init; } = 8080;

    /// <summary>The path of its liveness endpoint.</summary>
    public string LivenessPath { get; init; } = "/healthz";

    /// <summary>The path of its readiness endpoint.</summary>
    public string ReadinessPath { get; init; } = "/readyz";

    /// <summary>Labels of every object, beside <c>app.kubernetes.io/name</c>.</summary>
    public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();

    /// <summary>Its requests and limits.</summary>
    public V1ResourceRequirements Resources { get; init; } = new()
    {
        Requests = new() { ["cpu"] = ResourceQuantity.Parse("100m"), ["memory"] = ResourceQuantity.Parse("128Mi") },
        Limits = new() { ["memory"] = ResourceQuantity.Parse("256Mi") },
    };

    /// <summary>Its arguments.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>
    /// Its path in the image, the image's entry point. Given, the container's preStop hook runs it as
    /// <c>&lt;Executable&gt; drain http://127.0.0.1:&lt;HealthPort&gt;/prestop</c>: the drain is asked from inside the pod,
    /// over the loopback, the only caller the preStop endpoint accepts besides the host itself. Without it, no hook: the
    /// drain starts with SIGTERM.
    /// </summary>
    public string? Executable { get; init; }

    /// <summary>How long the pod may take to stop, preStop hook included: above the drain's timeout, with room for the host's own stop.</summary>
    public int TerminationGracePeriodSeconds { get; init; } = 30;

    /// <summary>Its environment, beside the pod's identity.</summary>
    public IReadOnlyList<V1EnvVar> Environment { get; init; } = [];

    /// <summary>The variables the pod's identity is given in, by the downward API (<see cref="PodIdentityVariables"/>).</summary>
    public PodIdentityVariables PodIdentity { get; init; } = new();

    /// <summary>Its priority class, if any.</summary>
    public string? PriorityClassName { get; init; }

    /// <summary>Its admission webhooks: they add a Service, the webhook configurations, and the HTTPS port.</summary>
    public IReadOnlyList<WebhookManifest> Webhooks { get; init; } = [];

    /// <summary>The webhooks' HTTPS port in the container.</summary>
    public int WebhookPort { get; init; } = 8443;

    /// <summary>
    /// The Secret of the webhooks' serving certificate, mounted at <see cref="WebhookCertificateDirectory"/>: its CA goes
    /// in <see cref="CaBundle"/>, or a cert-manager injects it (<see cref="InjectCaFrom"/>).
    /// </summary>
    public string? WebhookCertificateSecret { get; init; }

    /// <summary>Where the serving certificate is mounted: what <c>UseOperatorCertificate</c> reads.</summary>
    public string WebhookCertificateDirectory { get; init; } = "/etc/webhook/certs";

    /// <summary>The CA that signs the serving certificate, PEM, for the API server.</summary>
    public string? CaBundle { get; init; }

    /// <summary>The cert-manager Certificate whose CA is injected: <c>&lt;namespace&gt;/&lt;name&gt;</c>.</summary>
    public string? InjectCaFrom { get; init; }

    /// <summary>
    /// The webhooks' serving certificate issued and renewed by cert-manager (<c>certificates.yaml</c>); <see langword="null"/>
    /// for a certificate the application brings. cert-manager is the cluster's: the manifests only ask it.
    /// </summary>
    public CertManagerCertificate? CertManager { get; init; }

    /// <summary>API Priority and Fairness for the operator's requests (<c>apf.yaml</c>); <see langword="null"/> for none.</summary>
    public ApiPriority? ApiPriority { get; init; }

    /// <summary>
    /// The Secrets the kubelet pulls the image with, by name, in the operator's namespace: an image in a private registry.
    /// The chart's <c>imagePullSecrets</c> value, which defaults to these.
    /// </summary>
    public IReadOnlyList<string> ImagePullSecrets { get; init; } = [];
}

/// <summary>
/// The webhooks' serving certificate, by cert-manager: a CA of the operator's own, signed by a self-signed issuer, which
/// signs the serving certificate written to <see cref="OperatorManifestOptions.WebhookCertificateSecret"/>
/// (<c>&lt;name&gt;-webhooks-tls</c> by default), and which cert-manager injects into the webhook configurations. The CA
/// outlives the certificates it signs: a renewal leaves the <c>caBundle</c> as it is, and the pods still serving the
/// previous certificate, until they reload the new one, stay trusted.
/// </summary>
public sealed record CertManagerCertificate
{
    /// <summary>How long a serving certificate lives: 90 days by default.</summary>
    public TimeSpan Duration { get; init; } = TimeSpan.FromDays(90);

    /// <summary>How long before its end it is renewed: 30 days by default.</summary>
    public TimeSpan RenewBefore { get; init; } = TimeSpan.FromDays(30);

    /// <summary>How long the CA lives: ten years by default.</summary>
    public TimeSpan CaDuration { get; init; } = TimeSpan.FromDays(3650);
}

/// <summary>
/// API Priority and Fairness for the operator's ServiceAccount: a priority level of its own for its requests (reads,
/// writes, leases), which another tenant's load or an event storm does not queue, and a small level for its Events,
/// which refuses rather than queues, so that they are the first to give way.
/// </summary>
public sealed record ApiPriority
{
    /// <summary>The shares of the operator's own level: 40 by default.</summary>
    public int ControlShares { get; init; } = 40;

    /// <summary>The shares of its Events' level: 5 by default.</summary>
    public int EventShares { get; init; } = 5;
}


/// <summary>An admission webhook of the operator, as the API server is told of it.</summary>
/// <param name="Mutating">Whether it mutates.</param>
/// <param name="Path">Its path.</param>
/// <param name="Group">The resource's group.</param>
/// <param name="Version">The resource's version.</param>
/// <param name="Plural">The resource's plural.</param>
public sealed record WebhookManifest(bool Mutating, string Path, string Group, string Version, string Plural)
{
    /// <summary>The operations: <c>CREATE</c>, <c>UPDATE</c>, <c>DELETE</c>, <c>CONNECT</c>.</summary>
    public IReadOnlyList<string> Operations { get; init; } = ["CREATE", "UPDATE"];

    /// <summary><c>Fail</c> or <c>Ignore</c>.</summary>
    public string FailurePolicy { get; init; } = "Fail";

    /// <summary>How long the API server waits, in seconds.</summary>
    public int TimeoutSeconds { get; init; } = 10;
}

/// <summary>
/// The manifests of an operator (PLAN L6): its CRDs, its ServiceAccount, roles and bindings, a hardened Deployment, and a
/// Helm chart of the same. They are written to files, never applied (PLAN F5): the application, or its pipeline, applies
/// them. <see cref="Generate"/> is the <c>generate &lt;dir&gt;</c> command an application gives its users.
/// </summary>
public static class OperatorManifests
{
    private const string ChartReplicas = "987654321";

    /// <summary>
    /// The manifests as files: <c>crds/&lt;name&gt;.yaml</c>, <c>rbac.yaml</c>, <c>deployment.yaml</c>, and what the options
    /// ask for: <c>disruption.yaml</c> with several replicas, <c>webhooks.yaml</c>, <c>certificates.yaml</c>, <c>apf.yaml</c>.
    /// </summary>
    /// <param name="options">The operator.</param>
    /// <returns>Relative path → YAML.</returns>
    public static IReadOnlyDictionary<string, string> Files(OperatorManifestOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (V1CustomResourceDefinition crd in Crds(options))
        {
            files[$"crds/{crd.Metadata!.Name}.yaml"] = YamlWriter.Write(crd);
        }
        files["rbac.yaml"] = YamlWriter.Documents(Rbac(options, options.Namespace));
        files["deployment.yaml"] = YamlWriter.Write(Deployment(options, chart: false));
        if (options.Replicas > 1)
        {
            files["disruption.yaml"] = YamlWriter.Write(DisruptionBudget(options, options.Namespace));
        }
        if (options.Webhooks.Count > 0)
        {
            files["webhooks.yaml"] = YamlWriter.Documents(Webhooks(options, options.Namespace));
            if (options.CertManager is { } certificate)
            {
                files["certificates.yaml"] = YamlWriter.Documents(Certificates(options, certificate, options.Namespace));
            }
        }
        if (options.ApiPriority is { } priority)
        {
            files["apf.yaml"] = YamlWriter.Documents(ApiPriorityAndFairness(options, priority, options.Namespace));
        }
        return files;
    }

    /// <summary>
    /// A Helm chart of the same: <c>Chart.yaml</c>, typed <c>values.yaml</c> (image by tag or digest, replicas, resources, nodeSelector,
    /// tolerations, imagePullSecrets), the CRDs under <c>crds/</c>, the rest under <c>templates/</c>, in the release's namespace.
    /// </summary>
    /// <param name="options">The operator.</param>
    /// <param name="chartVersion">The chart's version.</param>
    /// <param name="appVersion">The application's version: the image's tag by default.</param>
    /// <returns>Relative path → content.</returns>
    public static IReadOnlyDictionary<string, string> HelmChart(OperatorManifestOptions options, string chartVersion = "0.1.0", string? appVersion = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        (string repository, string tag, string digest) = SplitImage(options.Image);
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["Chart.yaml"] = YamlWriter.FromJson(Encoding.UTF8.GetBytes(
                $$"""{"apiVersion":"v2","name":{{Json(options.Name)}},"description":{{Json($"The {options.Name} operator.")}},"type":"application","version":{{Json(chartVersion)}},"appVersion":{{Json(appVersion ?? (tag.Length > 0 ? tag : chartVersion))}}}""")),
        };
        var values = new StringBuilder();
        values.Append("image:\n  repository: ").Append(YamlWriter.Scalar(repository)).Append("\n  tag: ").Append(YamlWriter.Scalar(tag))
            .Append("\n  digest: ").Append(YamlWriter.Scalar(digest))
            .Append("\n  pullPolicy: ").Append(YamlWriter.Scalar(options.ImagePullPolicy)).Append('\n');
        values.Append("replicas: ").Append(options.Replicas.ToString(CultureInfo.InvariantCulture)).Append('\n');
        values.Append("resources:\n").Append(Indent(YamlWriter.Write(options.Resources), 2));
        values.Append("nodeSelector: {}\ntolerations: []\n");
        if (options.ImagePullSecrets.Count == 0)
        {
            values.Append("imagePullSecrets: []\n");
        }
        else
        {
            values.Append("imagePullSecrets:\n");
            foreach (string secret in options.ImagePullSecrets)
            {
                values.Append("  - name: ").Append(YamlWriter.Scalar(secret)).Append('\n');
            }
        }
        files["values.yaml"] = values.ToString();
        foreach (V1CustomResourceDefinition crd in Crds(options))
        {
            files[$"crds/{crd.Metadata!.Name}.yaml"] = YamlWriter.Write(crd);
        }
        files["templates/rbac.yaml"] = Templates(YamlWriter.Documents(Rbac(options, NamespaceSentinel)));
        files["templates/deployment.yaml"] = Templates(YamlWriter.Write(Deployment(options, chart: true)));
        files["templates/disruption.yaml"] = "{{- if gt (int .Values.replicas) 1 }}\n" + Templates(YamlWriter.Write(DisruptionBudget(options, NamespaceSentinel))) + "{{- end }}\n";
        if (options.Webhooks.Count > 0)
        {
            files["templates/webhooks.yaml"] = Templates(YamlWriter.Documents(Webhooks(options, NamespaceSentinel)));
            if (options.CertManager is { } certificate)
            {
                files["templates/certificates.yaml"] = Templates(YamlWriter.Documents(Certificates(options, certificate, NamespaceSentinel)));
            }
        }
        if (options.ApiPriority is { } priority)
        {
            files["templates/apf.yaml"] = Templates(YamlWriter.Documents(ApiPriorityAndFairness(options, priority, NamespaceSentinel)));
        }
        return files;
    }

    /// <summary>
    /// The <c>generate &lt;dir&gt;</c> command: writes the manifests under <c>&lt;dir&gt;/manifests</c> and the chart under
    /// <c>&lt;dir&gt;/chart</c>, and applies nothing (PLAN F5). Call it first in <c>Main</c>.
    /// </summary>
    /// <param name="args">The program's arguments.</param>
    /// <param name="options">The operator.</param>
    /// <returns>The exit code when the arguments ask for it; <see langword="null"/> otherwise, and the program goes on.</returns>
    public static int? Generate(string[] args, OperatorManifestOptions options)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 0 || args[0] != "generate")
        {
            return null;
        }
        if (args.Length != 2)
        {
            Console.Error.WriteLine("usage: generate <directory>");
            return 2;
        }
        Write(Path.Combine(args[1], "manifests"), Files(options));
        Write(Path.Combine(args[1], "chart"), HelmChart(options));
        Console.WriteLine($"Manifests written under {args[1]}.");
        return 0;
    }

    private static void Write(string directory, IReadOnlyDictionary<string, string> files)
    {
        foreach (KeyValuePair<string, string> file in files)
        {
            string path = Path.Combine(directory, file.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file.Value, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
    }

    private static List<V1CustomResourceDefinition> Crds(OperatorManifestOptions options)
    {
        var crds = new List<V1CustomResourceDefinition>();
        List<V1CustomResourceDefinition> all = [.. options.CustomResourceDefinitions, .. options.ExternalCustomResourceDefinitions];
        foreach (V1CustomResourceDefinition crd in all)
        {
            if (options.KeepCustomResourceDefinitions)
            {
                crd.Metadata ??= new V1ObjectMeta();
                crd.Metadata.Annotations ??= [];
                crd.Metadata.Annotations["helm.sh/resource-policy"] = "keep";
            }
            crds.Add(crd);
        }
        return crds;
    }

    // ---- RBAC. ----

    private static List<string> Rbac(OperatorManifestOptions options, string ns)
    {
        Dictionary<string, string> labels = Labels(options);
        var account = new V1ServiceAccount { Metadata = new V1ObjectMeta { Name = options.Name, Namespace = ns, Labels = labels } };
        var subject = new Rbacv1Subject { Kind = "ServiceAccount", Name = options.Name, Namespace = ns };
        var documents = new List<string> { YamlWriter.Write(account) };
        // What holds in one namespace alone: a Role there. A namespaced operator's own Role has those of its namespace.
        foreach ((string? place, IReadOnlyList<V1PolicyRule> rules) in options.Rbac.Places())
        {
            if (place is not null || options.ClusterWide)
            {
                Role(place is null ? options.Name : options.ClusterWide ? options.Name + "-" + place : ClusterScopedName(options, ns), place ?? ns, rules);
            }
        }
        if (options.ClusterWide)
        {
            documents.Add(YamlWriter.Write(new V1ClusterRole { Metadata = new V1ObjectMeta { Name = options.Name, Labels = labels }, Rules = [.. options.Rbac.Everywhere()] }));
            documents.Add(YamlWriter.Write(new V1ClusterRoleBinding
            {
                Metadata = new V1ObjectMeta { Name = options.Name, Labels = labels },
                RoleRef = new V1RoleRef { ApiGroup = "rbac.authorization.k8s.io", Kind = "ClusterRole", Name = options.Name },
                Subjects = [subject],
            }));
            return documents;
        }
        Role(options.Name, ns, options.Rbac.Build(namespacedOnly: true));
        IReadOnlyList<V1PolicyRule> cluster = options.Rbac.Build(clusterScopedOnly: true);
        if (cluster.Count > 0)
        {
            string name = ClusterScopedName(options, ns);
            documents.Add(YamlWriter.Write(new V1ClusterRole { Metadata = new V1ObjectMeta { Name = name, Labels = labels }, Rules = [.. cluster] }));
            documents.Add(YamlWriter.Write(new V1ClusterRoleBinding
            {
                Metadata = new V1ObjectMeta { Name = name, Labels = labels },
                RoleRef = new V1RoleRef { ApiGroup = "rbac.authorization.k8s.io", Kind = "ClusterRole", Name = name },
                Subjects = [subject],
            }));
        }
        return documents;

        void Role(string name, string place, IReadOnlyList<V1PolicyRule> rules)
        {
            documents.Add(YamlWriter.Write(new V1Role { Metadata = new V1ObjectMeta { Name = name, Namespace = place, Labels = labels }, Rules = [.. rules] }));
            documents.Add(YamlWriter.Write(new V1RoleBinding
            {
                Metadata = new V1ObjectMeta { Name = name, Namespace = place, Labels = labels },
                RoleRef = new V1RoleRef { ApiGroup = "rbac.authorization.k8s.io", Kind = "Role", Name = name },
                Subjects = [subject],
            }));
        }
    }

    /// <summary>
    /// The name of a cluster-scoped object: the operator's, with its namespace when it acts there alone. Two installations
    /// of a namespaced operator would otherwise share one ClusterRoleBinding, or one webhook configuration, and the
    /// second would take the first's.
    /// </summary>
    private static string ClusterScopedName(OperatorManifestOptions options, string ns) => options.ClusterWide ? options.Name : options.Name + "-" + ns;

    // ---- The webhooks. ----

    /// <summary>The Service in front of the webhooks, and their configurations; every replica serves them.</summary>
    private static List<string> Webhooks(OperatorManifestOptions options, string ns)
    {
        Dictionary<string, string> labels = Labels(options);
        string service = options.Name + "-webhooks";
        var documents = new List<string>
        {
            YamlWriter.Write(new V1Service
            {
                Metadata = new V1ObjectMeta { Name = service, Namespace = ns, Labels = labels },
                Spec = new V1ServiceSpec
                {
                    Selector = new() { ["app.kubernetes.io/name"] = options.Name },
                    Ports = [new V1ServicePort { Name = "webhooks", Port = 443, TargetPort = new IntOrString("webhooks"), Protocol = "TCP" }],
                },
            }),
        };
        string? injectFrom = options.InjectCaFrom ?? (options.CertManager is null ? null : ns + "/" + service);
        Dictionary<string, string>? annotations = injectFrom is { } from ? new() { ["cert-manager.io/inject-ca-from"] = from } : null;
        byte[]? ca = options.CaBundle is { } pem ? Encoding.UTF8.GetBytes(pem) : null;
        // A namespaced operator answers for its namespace alone: another installation answers for its own.
        V1LabelSelector? namespaces = options.ClusterWide ? null : new V1LabelSelector
        {
            MatchExpressions = [new V1LabelSelectorRequirement { Key = "kubernetes.io/metadata.name", Operator = "In", Values = [ns] }],
        };
        var validating = new List<V1ValidatingWebhook>();
        var mutating = new List<V1MutatingWebhook>();
        foreach (WebhookManifest webhook in options.Webhooks)
        {
            string name = $"{(webhook.Mutating ? "mutate" : "validate")}.{webhook.Plural}.{(webhook.Group.Length == 0 ? "core.k8s.io" : webhook.Group)}";
            var client = new Admissionregistrationv1WebhookClientConfig
            {
                Service = new Admissionregistrationv1ServiceReference { Name = service, Namespace = ns, Path = webhook.Path, Port = 443 },
                CaBundle = ca,
            };
            var rule = new V1RuleWithOperations { ApiGroups = [webhook.Group], ApiVersions = [webhook.Version], Resources = [webhook.Plural], Operations = [.. webhook.Operations] };
            if (webhook.Mutating)
            {
                mutating.Add(new V1MutatingWebhook
                {
                    Name = name, ClientConfig = client, Rules = [rule], NamespaceSelector = namespaces, FailurePolicy = webhook.FailurePolicy, SideEffects = "None",
                    AdmissionReviewVersions = ["v1"], TimeoutSeconds = webhook.TimeoutSeconds, ReinvocationPolicy = "IfNeeded",
                });
            }
            else
            {
                validating.Add(new V1ValidatingWebhook
                {
                    Name = name, ClientConfig = client, Rules = [rule], NamespaceSelector = namespaces, FailurePolicy = webhook.FailurePolicy, SideEffects = "None",
                    AdmissionReviewVersions = ["v1"], TimeoutSeconds = webhook.TimeoutSeconds,
                });
            }
        }
        if (validating.Count > 0)
        {
            documents.Add(YamlWriter.Write(new V1ValidatingWebhookConfiguration
            {
                Metadata = new V1ObjectMeta { Name = ClusterScopedName(options, ns), Labels = labels, Annotations = annotations },
                Webhooks = validating,
            }));
        }
        if (mutating.Count > 0)
        {
            documents.Add(YamlWriter.Write(new V1MutatingWebhookConfiguration
            {
                Metadata = new V1ObjectMeta { Name = ClusterScopedName(options, ns), Labels = labels, Annotations = annotations },
                Webhooks = mutating,
            }));
        }
        return documents;
    }

    /// <summary>The Secret of the webhooks' serving certificate: the application's, or the one cert-manager writes.</summary>
    private static string? WebhookSecret(OperatorManifestOptions options)
        => options.Webhooks.Count == 0 ? null : options.WebhookCertificateSecret ?? (options.CertManager is null ? null : options.Name + "-webhooks-tls");

    // ---- The webhooks' certificate, by cert-manager. ----

    private static List<string> Certificates(OperatorManifestOptions options, CertManagerCertificate certificate, string ns)
    {
        string service = options.Name + "-webhooks";
        string ca = service + "-ca";
        string selfSigned = service + "-selfsigned";
        (string, string)[] common = [("@ns@", Json(ns)), ("@labels@", JsonObject(Labels(options))), ("@selfsigned@", Json(selfSigned)), ("@ca@", Json(ca))];
        return
        [
            Document("""{"apiVersion":"cert-manager.io/v1","kind":"Issuer","metadata":{"name":@selfsigned@,"namespace":@ns@,"labels":@labels@},"spec":{"selfSigned":{}}}""", common),
            Document("""
                {"apiVersion":"cert-manager.io/v1","kind":"Certificate","metadata":{"name":@ca@,"namespace":@ns@,"labels":@labels@},
                 "spec":{"isCA":true,"commonName":@ca@,"secretName":@ca@,"duration":@duration@,"privateKey":{"algorithm":"ECDSA","size":256},
                 "issuerRef":{"name":@selfsigned@,"kind":"Issuer"}}}
                """, [.. common, ("@duration@", Json(GoDuration(certificate.CaDuration)))]),
            Document("""{"apiVersion":"cert-manager.io/v1","kind":"Issuer","metadata":{"name":@ca@,"namespace":@ns@,"labels":@labels@},"spec":{"ca":{"secretName":@ca@}}}""", common),
            Document("""
                {"apiVersion":"cert-manager.io/v1","kind":"Certificate","metadata":{"name":@service@,"namespace":@ns@,"labels":@labels@},
                 "spec":{"secretName":@secret@,"dnsNames":[@dns1@,@dns2@,@dns3@,@dns4@],"duration":@duration@,"renewBefore":@renew@,
                 "privateKey":{"algorithm":"ECDSA","size":256,"rotationPolicy":"Always"},"issuerRef":{"name":@ca@,"kind":"Issuer"}}}
                """,
                [
                    .. common, ("@service@", Json(service)), ("@secret@", Json(WebhookSecret(options)!)),
                    ("@dns1@", Json(service)), ("@dns2@", Json(service + "." + ns)), ("@dns3@", Json(service + "." + ns + ".svc")),
                    ("@dns4@", Json(service + "." + ns + ".svc.cluster.local")),
                    ("@duration@", Json(GoDuration(certificate.Duration))), ("@renew@", Json(GoDuration(certificate.RenewBefore))),
                ]),
        ];
    }

    // ---- API Priority and Fairness. ----

    private const string ServiceAccountSubject = """{"kind":"ServiceAccount","serviceAccount":{"name":@account@,"namespace":@ns@}}""";

    private static List<string> ApiPriorityAndFairness(OperatorManifestOptions options, ApiPriority priority, string ns)
    {
        string name = ClusterScopedName(options, ns);
        (string, string)[] common =
        [
            // The subject first: it holds tokens of its own.
            ("@subject@", ServiceAccountSubject),
            ("@labels@", JsonObject(Labels(options))), ("@control@", Json(name + "-control")), ("@events@", Json(name + "-events")),
            ("@account@", Json(options.Name)), ("@ns@", Json(ns)),
            ("@controlShares@", priority.ControlShares.ToString(CultureInfo.InvariantCulture)),
            ("@eventShares@", priority.EventShares.ToString(CultureInfo.InvariantCulture)),
        ];
        return
        [
            Document("""
                {"apiVersion":"flowcontrol.apiserver.k8s.io/v1","kind":"PriorityLevelConfiguration","metadata":{"name":@control@,"labels":@labels@},
                 "spec":{"type":"Limited","limited":{"nominalConcurrencyShares":@controlShares@,
                 "limitResponse":{"type":"Queue","queuing":{"queues":16,"handSize":4,"queueLengthLimit":50}}}}}
                """, common),
            Document("""
                {"apiVersion":"flowcontrol.apiserver.k8s.io/v1","kind":"PriorityLevelConfiguration","metadata":{"name":@events@,"labels":@labels@},
                 "spec":{"type":"Limited","limited":{"nominalConcurrencyShares":@eventShares@,"limitResponse":{"type":"Reject"}}}}
                """, common),
            // Matched before the control schema (a lower precedence first): its Events go to their own level.
            Document("""
                {"apiVersion":"flowcontrol.apiserver.k8s.io/v1","kind":"FlowSchema","metadata":{"name":@events@,"labels":@labels@},
                 "spec":{"matchingPrecedence":900,"priorityLevelConfiguration":{"name":@events@},"distinguisherMethod":{"type":"ByNamespace"},
                 "rules":[{"subjects":[@subject@],"resourceRules":[{"apiGroups":["events.k8s.io",""],"resources":["events"],"verbs":["*"],"namespaces":["*"]}]}]}}
                """, common),
            Document("""
                {"apiVersion":"flowcontrol.apiserver.k8s.io/v1","kind":"FlowSchema","metadata":{"name":@control@,"labels":@labels@},
                 "spec":{"matchingPrecedence":950,"priorityLevelConfiguration":{"name":@control@},"distinguisherMethod":{"type":"ByNamespace"},
                 "rules":[{"subjects":[@subject@],"resourceRules":[{"apiGroups":["*"],"resources":["*"],"verbs":["*"],"clusterScope":true,"namespaces":["*"]}],
                 "nonResourceRules":[{"verbs":["*"],"nonResourceURLs":["*"]}]}]}}
                """, common),
        ];
    }

    /// <summary>A document from a JSON template, its tokens replaced in order.</summary>
    private static string Document(string template, (string Token, string Value)[] values)
    {
        string json = template;
        foreach ((string token, string value) in values)
        {
            json = json.Replace(token, value, StringComparison.Ordinal);
        }
        return YamlWriter.FromJson(Encoding.UTF8.GetBytes(json));
    }

    private static string JsonObject(Dictionary<string, string> values)
    {
        var json = new StringBuilder("{");
        foreach (KeyValuePair<string, string> pair in values)
        {
            json.Append(json.Length > 1 ? "," : "").Append(Json(pair.Key)).Append(':').Append(Json(pair.Value));
        }
        return json.Append('}').ToString();
    }

    /// <summary>A Go duration, as cert-manager reads one: whole hours, or whole minutes.</summary>
    private static string GoDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.FromMinutes(1))
        {
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "A certificate's duration is a minute at least.");
        }
        return duration.Ticks % TimeSpan.TicksPerHour == 0
            ? ((long)duration.TotalHours).ToString(CultureInfo.InvariantCulture) + "h"
            : ((long)duration.TotalMinutes).ToString(CultureInfo.InvariantCulture) + "m";
    }

    // ---- The Deployment. ----

    // Values the chart replaces with templates: sentinels no manifest holds.
    private const string NamespaceSentinel = "evk-chart-namespace";
    private const string ImageSentinel = "evk-chart-image";
    private const string PullPolicySentinel = "evk-chart-pull-policy";
    private const string ResourcesSentinel = "evk-chart-block-resources";
    private const string NodeSelectorSentinel = "evk-chart-block-nodeSelector";
    private const string TolerationsSentinel = "evk-chart-block-tolerations";
    private const string PullSecretsSentinel = "evk-chart-block-imagePullSecrets";

    /// <summary>
    /// A Deployment hardened by default: not root, no privilege escalation, every capability dropped, a read-only root
    /// file system, the runtime's seccomp profile; its identity by the downward API; its probes on the health port.
    /// </summary>
    private static V1Deployment Deployment(OperatorManifestOptions options, bool chart)
    {
        Dictionary<string, string> selector = new(StringComparer.Ordinal) { ["app.kubernetes.io/name"] = options.Name };
        Dictionary<string, string> labels = Labels(options);
        var environment = new List<V1EnvVar>
        {
            FieldRef(options.PodIdentity.Name, "metadata.name"),
            FieldRef(options.PodIdentity.Namespace, "metadata.namespace"),
            FieldRef(options.PodIdentity.Uid, "metadata.uid"),
            FieldRef(options.PodIdentity.Ip, "status.podIP"),
            FieldRef(options.PodIdentity.NodeName, "spec.nodeName"),
        };
        environment.AddRange(options.Environment);
        var container = new V1Container
        {
            Name = options.Name,
            Image = chart ? ImageSentinel : options.Image,
            ImagePullPolicy = chart ? PullPolicySentinel : options.ImagePullPolicy,
            Args = options.Arguments.Count > 0 ? [.. options.Arguments] : null,
            Env = environment,
            Ports = options.Webhooks.Count > 0
                ? [new V1ContainerPort { Name = "health", ContainerPort = options.HealthPort, Protocol = "TCP" }, new V1ContainerPort { Name = "webhooks", ContainerPort = options.WebhookPort, Protocol = "TCP" }]
                : [new V1ContainerPort { Name = "health", ContainerPort = options.HealthPort, Protocol = "TCP" }],
            VolumeMounts = WebhookSecret(options) is null ? null : [new V1VolumeMount { Name = "webhook-certs", MountPath = options.WebhookCertificateDirectory, ReadOnly = true }],
            Lifecycle = options.Executable is { } executable
                ? new V1Lifecycle
                {
                    PreStop = new V1LifecycleHandler
                    {
                        Exec = new V1ExecAction
                        {
                            Command = [executable, "drain", $"http://127.0.0.1:{options.HealthPort.ToString(CultureInfo.InvariantCulture)}/prestop"],
                        },
                    },
                }
                : null,
            LivenessProbe = Probe(options.LivenessPath, periodSeconds: 10, failureThreshold: 3),
            ReadinessProbe = Probe(options.ReadinessPath, periodSeconds: 5, failureThreshold: 3),
            Resources = chart ? null : options.Resources,
            // The chart's resources come from its values, written in place of this sentinel.
            WorkingDir = chart ? ResourcesSentinel : null,
            SecurityContext = new V1SecurityContext
            {
                AllowPrivilegeEscalation = false,
                ReadOnlyRootFilesystem = true,
                RunAsNonRoot = true,
                Capabilities = new V1Capabilities { Drop = ["ALL"] },
            },
        };
        var pod = new V1PodSpec
        {
            ServiceAccountName = options.Name,
            AutomountServiceAccountToken = true,
            TerminationGracePeriodSeconds = options.TerminationGracePeriodSeconds,
            PriorityClassName = options.PriorityClassName,
            SecurityContext = new V1PodSecurityContext { RunAsNonRoot = true, SeccompProfile = new V1SeccompProfile { Type = "RuntimeDefault" } },
            Containers = [container],
            // A preference: replicas on one node leave together with it.
            TopologySpreadConstraints =
            [
                new V1TopologySpreadConstraint
                {
                    MaxSkew = 1, TopologyKey = "kubernetes.io/hostname", WhenUnsatisfiable = "ScheduleAnyway", LabelSelector = new V1LabelSelector { MatchLabels = selector },
                },
            ],
            Volumes = WebhookSecret(options) is { } secret ? [new V1Volume { Name = "webhook-certs", Secret = new V1SecretVolumeSource { SecretName = secret } }] : null,
            ImagePullSecrets = !chart && options.ImagePullSecrets.Count > 0 ? PullSecrets(options.ImagePullSecrets) : null,
            // The chart's nodeSelector, tolerations and pull secrets come from its values, written in place of these sentinels.
            Hostname = chart ? NodeSelectorSentinel : null,
            Subdomain = chart ? TolerationsSentinel : null,
            SchedulerName = chart ? PullSecretsSentinel : null,
        };
        return new V1Deployment
        {
            Metadata = new V1ObjectMeta { Name = options.Name, Namespace = chart ? NamespaceSentinel : options.Namespace, Labels = labels },
            Spec = new V1DeploymentSpec
            {
                Replicas = chart ? int.Parse(ChartReplicas, CultureInfo.InvariantCulture) : options.Replicas,
                Selector = new V1LabelSelector { MatchLabels = selector },
                Template = new V1PodTemplateSpec { Metadata = new V1ObjectMeta { Labels = labels }, Spec = pod },
            },
        };
    }

    /// <summary>One replica at a time may be evicted: a drain of its nodes leaves one to lead, and to answer the webhooks.</summary>
    private static V1PodDisruptionBudget DisruptionBudget(OperatorManifestOptions options, string ns) => new()
    {
        Metadata = new V1ObjectMeta { Name = options.Name, Namespace = ns, Labels = Labels(options) },
        Spec = new V1PodDisruptionBudgetSpec
        {
            MaxUnavailable = new IntOrString(1),
            Selector = new V1LabelSelector { MatchLabels = new() { ["app.kubernetes.io/name"] = options.Name } },
        },
    };

    private static List<V1LocalObjectReference> PullSecrets(IReadOnlyList<string> names)
    {
        var references = new List<V1LocalObjectReference>(names.Count);
        foreach (string name in names)
        {
            references.Add(new V1LocalObjectReference { Name = name });
        }
        return references;
    }

    private static V1EnvVar FieldRef(string name, string path)
        => new() { Name = name, ValueFrom = new V1EnvVarSource { FieldRef = new V1ObjectFieldSelector { FieldPath = path } } };

    private static V1Probe Probe(string path, int periodSeconds, int failureThreshold) => new()
    {
        HttpGet = new V1HTTPGetAction { Path = path, Port = new IntOrString("health") },
        PeriodSeconds = periodSeconds,
        FailureThreshold = failureThreshold,
    };

    private static Dictionary<string, string> Labels(OperatorManifestOptions options)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["app.kubernetes.io/name"] = options.Name };
        foreach (KeyValuePair<string, string> label in options.Labels)
        {
            labels[label.Key] = label.Value;
        }
        return labels;
    }

    // ---- The chart's templates. ----

    /// <summary>The sentinels of a manifest replaced by the chart's templates.</summary>
    private static string Templates(string yaml)
    {
        var text = new StringBuilder();
        foreach (string line in yaml.Split('\n'))
        {
            int indent = line.Length - line.TrimStart(' ').Length;
            if (line.EndsWith(": " + ResourcesSentinel, StringComparison.Ordinal))
            {
                text.Append(' ', indent).Append("resources:\n").Append(' ', indent + 2)
                    .Append("{{- toYaml .Values.resources | nindent ").Append(indent + 2).Append(" }}\n");
                continue;
            }
            if (line.EndsWith(": " + NodeSelectorSentinel, StringComparison.Ordinal))
            {
                text.Append(' ', indent).Append("{{- with .Values.nodeSelector }}\n").Append(' ', indent).Append("nodeSelector:\n")
                    .Append(' ', indent + 2).Append("{{- toYaml . | nindent ").Append(indent + 2).Append(" }}\n").Append(' ', indent).Append("{{- end }}\n");
                continue;
            }
            if (line.EndsWith(": " + TolerationsSentinel, StringComparison.Ordinal))
            {
                text.Append(' ', indent).Append("{{- with .Values.tolerations }}\n").Append(' ', indent).Append("tolerations:\n")
                    .Append(' ', indent + 2).Append("{{- toYaml . | nindent ").Append(indent + 2).Append(" }}\n").Append(' ', indent).Append("{{- end }}\n");
                continue;
            }
            if (line.EndsWith(": " + PullSecretsSentinel, StringComparison.Ordinal))
            {
                text.Append(' ', indent).Append("{{- with .Values.imagePullSecrets }}\n").Append(' ', indent).Append("imagePullSecrets:\n")
                    .Append(' ', indent + 2).Append("{{- toYaml . | nindent ").Append(indent + 2).Append(" }}\n").Append(' ', indent).Append("{{- end }}\n");
                continue;
            }
            text.Append(line
                .Replace(NamespaceSentinel, "{{ .Release.Namespace }}", StringComparison.Ordinal)
                .Replace(ImageSentinel, ImageTemplate, StringComparison.Ordinal)
                .Replace(PullPolicySentinel, "{{ .Values.image.pullPolicy }}", StringComparison.Ordinal)
                .Replace(ChartReplicas, "{{ .Values.replicas }}", StringComparison.Ordinal)).Append('\n');
        }
        return text.ToString().TrimEnd('\n') + "\n";
    }

    /// <summary>The image, by its digest when it has one: a tag beside it would only be a comment.</summary>
    private const string ImageTemplate =
        "\"{{ .Values.image.repository }}{{ with .Values.image.digest }}@{{ . }}{{ else }}:{{ .Values.image.tag | default .Chart.AppVersion }}{{ end }}\"";

    /// <summary>An image's repository, tag and digest; <c>latest</c> without either, as a registry reads it.</summary>
    internal static (string Repository, string Tag, string Digest) SplitImage(string image)
    {
        int at = image.IndexOf('@', StringComparison.Ordinal);
        string digest = at < 0 ? "" : image[(at + 1)..];
        string named = at < 0 ? image : image[..at];
        int colon = named.LastIndexOf(':');
        return colon > named.LastIndexOf('/')
            ? (named[..colon], named[(colon + 1)..], digest)
            : (named, digest.Length > 0 ? "" : "latest", digest);
    }

    private static string Indent(string yaml, int spaces)
    {
        var text = new StringBuilder();
        foreach (string line in yaml.TrimEnd('\n').Split('\n'))
        {
            text.Append(' ', spaces).Append(line).Append('\n');
        }
        return text.ToString();
    }

    private static string Json(string value)
    {
        var text = new StringBuilder("\"");
        foreach (char c in value)
        {
            text.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                _ => c.ToString(),
            });
        }
        return text.Append('"').ToString();
    }
}

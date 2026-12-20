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

    /// <summary>The manifests as files: <c>crds/&lt;name&gt;.yaml</c>, <c>rbac.yaml</c>, <c>deployment.yaml</c>.</summary>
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
        if (options.Webhooks.Count > 0)
        {
            files["webhooks.yaml"] = YamlWriter.Documents(Webhooks(options, options.Namespace));
        }
        return files;
    }

    /// <summary>
    /// A Helm chart of the same: <c>Chart.yaml</c>, typed <c>values.yaml</c> (image, replicas, resources, nodeSelector,
    /// tolerations), the CRDs under <c>crds/</c>, the rest under <c>templates/</c>, in the release's namespace.
    /// </summary>
    /// <param name="options">The operator.</param>
    /// <param name="chartVersion">The chart's version.</param>
    /// <param name="appVersion">The application's version: the image's tag by default.</param>
    /// <returns>Relative path → content.</returns>
    public static IReadOnlyDictionary<string, string> HelmChart(OperatorManifestOptions options, string chartVersion = "0.1.0", string? appVersion = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        (string repository, string tag) = SplitImage(options.Image);
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["Chart.yaml"] = YamlWriter.FromJson(Encoding.UTF8.GetBytes(
                $$"""{"apiVersion":"v2","name":{{Json(options.Name)}},"description":{{Json($"The {options.Name} operator.")}},"type":"application","version":{{Json(chartVersion)}},"appVersion":{{Json(appVersion ?? tag)}}}""")),
        };
        var values = new StringBuilder();
        values.Append("image:\n  repository: ").Append(YamlWriter.Scalar(repository)).Append("\n  tag: ").Append(YamlWriter.Scalar(tag))
            .Append("\n  pullPolicy: ").Append(YamlWriter.Scalar(options.ImagePullPolicy)).Append('\n');
        values.Append("replicas: ").Append(options.Replicas.ToString(CultureInfo.InvariantCulture)).Append('\n');
        values.Append("resources:\n").Append(Indent(YamlWriter.Write(options.Resources), 2));
        values.Append("nodeSelector: {}\ntolerations: []\n");
        files["values.yaml"] = values.ToString();
        foreach (V1CustomResourceDefinition crd in Crds(options))
        {
            files[$"crds/{crd.Metadata!.Name}.yaml"] = YamlWriter.Write(crd);
        }
        files["templates/rbac.yaml"] = Templates(YamlWriter.Documents(Rbac(options, NamespaceSentinel)));
        files["templates/deployment.yaml"] = Templates(YamlWriter.Write(Deployment(options, chart: true)));
        if (options.Webhooks.Count > 0)
        {
            files["templates/webhooks.yaml"] = Templates(YamlWriter.Documents(Webhooks(options, NamespaceSentinel)));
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
        if (options.ClusterWide)
        {
            documents.Add(YamlWriter.Write(new V1ClusterRole { Metadata = new V1ObjectMeta { Name = options.Name, Labels = labels }, Rules = [.. options.Rbac.Build()] }));
            documents.Add(YamlWriter.Write(new V1ClusterRoleBinding
            {
                Metadata = new V1ObjectMeta { Name = options.Name, Labels = labels },
                RoleRef = new V1RoleRef { ApiGroup = "rbac.authorization.k8s.io", Kind = "ClusterRole", Name = options.Name },
                Subjects = [subject],
            }));
            return documents;
        }
        documents.Add(YamlWriter.Write(new V1Role { Metadata = new V1ObjectMeta { Name = options.Name, Namespace = ns, Labels = labels }, Rules = [.. options.Rbac.Build(namespacedOnly: true)] }));
        documents.Add(YamlWriter.Write(new V1RoleBinding
        {
            Metadata = new V1ObjectMeta { Name = options.Name, Namespace = ns, Labels = labels },
            RoleRef = new V1RoleRef { ApiGroup = "rbac.authorization.k8s.io", Kind = "Role", Name = options.Name },
            Subjects = [subject],
        }));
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
        Dictionary<string, string>? annotations = options.InjectCaFrom is { } from ? new() { ["cert-manager.io/inject-ca-from"] = from } : null;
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

    // ---- The Deployment. ----

    // Values the chart replaces with templates: sentinels no manifest holds.
    private const string NamespaceSentinel = "evk-chart-namespace";
    private const string ImageSentinel = "evk-chart-image";
    private const string PullPolicySentinel = "evk-chart-pull-policy";
    private const string ResourcesSentinel = "evk-chart-block-resources";
    private const string NodeSelectorSentinel = "evk-chart-block-nodeSelector";
    private const string TolerationsSentinel = "evk-chart-block-tolerations";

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
            VolumeMounts = options.WebhookCertificateSecret is null ? null : [new V1VolumeMount { Name = "webhook-certs", MountPath = options.WebhookCertificateDirectory, ReadOnly = true }],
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
            Volumes = options.WebhookCertificateSecret is { } secret ? [new V1Volume { Name = "webhook-certs", Secret = new V1SecretVolumeSource { SecretName = secret } }] : null,
            // The chart's nodeSelector and tolerations come from its values, written in place of these sentinels.
            Hostname = chart ? NodeSelectorSentinel : null,
            Subdomain = chart ? TolerationsSentinel : null,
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
            text.Append(line
                .Replace(NamespaceSentinel, "{{ .Release.Namespace }}", StringComparison.Ordinal)
                .Replace(ImageSentinel, "\"{{ .Values.image.repository }}:{{ .Values.image.tag | default .Chart.AppVersion }}\"", StringComparison.Ordinal)
                .Replace(PullPolicySentinel, "{{ .Values.image.pullPolicy }}", StringComparison.Ordinal)
                .Replace(ChartReplicas, "{{ .Values.replicas }}", StringComparison.Ordinal)).Append('\n');
        }
        return text.ToString().TrimEnd('\n') + "\n";
    }

    private static (string Repository, string Tag) SplitImage(string image)
    {
        int at = image.IndexOf('@', StringComparison.Ordinal);
        if (at >= 0)
        {
            return (image[..at], image[(at + 1)..]);
        }
        int colon = image.LastIndexOf(':');
        return colon > image.LastIndexOf('/') ? (image[..colon], image[(colon + 1)..]) : (image, "latest");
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

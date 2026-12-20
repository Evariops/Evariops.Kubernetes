using System.Net;

namespace Evariops.Kubernetes.Testing;

/// <summary>
/// Keeps a live test suite off clusters nobody named (from Garnet's guard, ledger O-23): <b>the target is explicit, or
/// there is no run.</b> A workstation has many contexts, and the active one is whatever was used last, production
/// included: a suite that followed it would one day act on the wrong cluster.
/// </summary>
/// <remarks>
/// The policy, <see cref="Decide"/>, is a pure function, testable without a cluster. In a pod, the pod's own cluster is
/// the target: its service account reaches nothing else. Elsewhere, a context must be named in a variable the
/// application chooses; with none named the suite skips, and with an unknown one it fails. The active context is never
/// a fallback, and the library imposes no variable name (PLAN §3.1).
/// </remarks>
public static class TargetGuard
{
    /// <summary>What the guard decided.</summary>
    public enum Verdict
    {
        /// <summary>In a pod: the pod's own cluster, through its service account, is the target.</summary>
        InCluster,

        /// <summary>A context was named and the kubeconfig has it.</summary>
        ExplicitContext,

        /// <summary>No context was named: skip rather than guess.</summary>
        Skip,

        /// <summary>A context was named but the kubeconfig does not have it: fail loudly.</summary>
        UnknownContext,
    }

    /// <summary>A verdict, the context it names, and a message that says why.</summary>
    /// <param name="Verdict">The verdict.</param>
    /// <param name="Context">The context, for <see cref="Verdict.ExplicitContext"/>.</param>
    /// <param name="Message">Why: for the test's output, a skip's reason or an exception.</param>
    public readonly record struct Decision(Verdict Verdict, string? Context, string Message)
    {
        /// <summary>Whether the suite has a target.</summary>
        public bool HasTarget => Verdict is Verdict.InCluster or Verdict.ExplicitContext;

        /// <summary>
        /// The arguments that pin a <c>kubectl</c> started by the suite (a port-forward, a debug) to the same target: a
        /// subprocess left to itself follows the active context, which may be another cluster. None in a pod.
        /// </summary>
        /// <returns>The arguments: <c>--kubeconfig</c> when <c>KUBECONFIG</c> names one, and <c>--context</c>.</returns>
        /// <exception cref="InvalidOperationException">The decision has no target; the message says why.</exception>
        public IReadOnlyList<string> KubectlArguments()
        {
            switch (Verdict)
            {
                case Verdict.InCluster:
                    return [];
                case Verdict.ExplicitContext:
                    var arguments = new List<string>();
                    if (Environment.GetEnvironmentVariable("KUBECONFIG") is { Length: > 0 } kubeconfig)
                    {
                        arguments.Add("--kubeconfig");
                        arguments.Add(kubeconfig);
                    }
                    arguments.Add("--context");
                    arguments.Add(Context!);
                    return arguments;
                default:
                    throw new InvalidOperationException(Message);
            }
        }

        /// <summary>The connection to the target.</summary>
        /// <returns>The options.</returns>
        /// <exception cref="InvalidOperationException">The decision has no target; the message says why.</exception>
        public KubernetesApiOptions Options() => Verdict switch
        {
            Verdict.InCluster => KubernetesApiOptions.InCluster(),
            Verdict.ExplicitContext => Kubeconfig.Load().ToOptions(Context),
            _ => throw new InvalidOperationException(Message),
        };
    }

    /// <summary>The whole policy, as a pure function.</summary>
    /// <param name="inCluster">Whether the tests run in a pod with a service account.</param>
    /// <param name="contextVariable">The variable that names the target, for the messages: <c>GARNET_TEST_CONTEXT</c>.</param>
    /// <param name="requestedContext">Its value.</param>
    /// <param name="availableContexts">The contexts of the kubeconfig.</param>
    /// <param name="ambientContext">The active context, for the messages only: it is never the target.</param>
    /// <param name="danger">What the suite does to its target, said in the skip's message: <c>THIS SUITE DELETES PODS.</c></param>
    /// <returns>The decision.</returns>
    public static Decision Decide(bool inCluster, string contextVariable, string? requestedContext, IReadOnlyCollection<string> availableContexts,
        string? ambientContext, string? danger = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(contextVariable);
        ArgumentNullException.ThrowIfNull(availableContexts);
        if (inCluster)
        {
            return new Decision(Verdict.InCluster, null, "Running in-cluster: the pod's own service account is the target.");
        }
        string ambient = string.IsNullOrWhiteSpace(ambientContext) ? "<none>" : ambientContext;
        if (string.IsNullOrWhiteSpace(requestedContext))
        {
            return new Decision(Verdict.Skip, null,
                $"Live-only suite: no {contextVariable} set, so there is no target. "
                + (string.IsNullOrWhiteSpace(danger) ? "" : danger.Trim() + " ")
                + $"It will not fall back to the active context (currently '{ambient}'). "
                + $"Re-run naming the target, e.g. {contextVariable}=kind-e2e dotnet test");
        }
        bool known = false;
        foreach (string available in availableContexts)
        {
            known |= string.Equals(available, requestedContext, StringComparison.Ordinal);
        }
        if (!known)
        {
            string list = availableContexts.Count == 0 ? "<none>" : string.Join(", ", availableContexts);
            return new Decision(Verdict.UnknownContext, requestedContext,
                $"{contextVariable}='{requestedContext}' is not in the kubeconfig. Refusing to run rather than falling back to the "
                + $"active context ('{ambient}'). Contexts available: {list}");
        }
        return new Decision(Verdict.ExplicitContext, requestedContext, $"Targeting context '{requestedContext}' (explicit).");
    }

    /// <summary>
    /// <see cref="Decide"/> on this process's environment: a pod is one with <c>KUBERNETES_SERVICE_HOST</c> and a
    /// mounted token; the kubeconfig (<c>KUBECONFIG</c> or <c>~/.kube/config</c>) is read for its context names alone.
    /// </summary>
    /// <param name="contextVariable">The variable that names the target.</param>
    /// <param name="danger">What the suite does to its target, for the skip's message.</param>
    /// <returns>The decision.</returns>
    public static Decision Resolve(string contextVariable, string? danger = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(contextVariable);
        bool inCluster = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST") is { Length: > 0 }
            && File.Exists(Path.Combine(KubernetesApiOptions.ServiceAccountDirectory, "token"));
        IReadOnlyCollection<string> contexts = [];
        string? ambient = null;
        try
        {
            Kubeconfig kubeconfig = Kubeconfig.Load();
            contexts = [.. kubeconfig.Contexts];
            ambient = kubeconfig.CurrentContext;
        }
        catch (FileNotFoundException)
        {
            // No kubeconfig: no context can be named, and the guard fails closed.
        }
        return Decide(inCluster, contextVariable, Environment.GetEnvironmentVariable(contextVariable), contexts, ambient, danger);
    }

    /// <summary>A client of a context of an explicit kubeconfig file: a target named by its file.</summary>
    /// <param name="kubeconfigPath">The kubeconfig file: never the ambient one.</param>
    /// <param name="context">The context; the file's current one when <see langword="null"/>.</param>
    /// <returns>The client.</returns>
    public static KubernetesApi Connect(string kubeconfigPath, string? context = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(kubeconfigPath);
        return KubernetesApi.Connect(Kubeconfig.LoadFile(kubeconfigPath).ToOptions(context));
    }

    /// <summary>
    /// Throws unless the options point at a local API server (loopback, as envtest's and kind's are) or at the fake:
    /// for suites that start their own server and must touch nothing else.
    /// </summary>
    /// <param name="options">The connection a test is about to use.</param>
    /// <exception cref="InvalidOperationException">The server is not local.</exception>
    public static void EnsureLocal(KubernetesApiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        string host = options.Server.IdnHost;
        bool local = host == FakeApiServer.BaseAddress.IdnHost
            || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? address) && IPAddress.IsLoopback(address));
        if (!local)
        {
            throw new InvalidOperationException($"Refusing to run against {options.Server}: this suite only talks to a local API server or to the fake.");
        }
    }
}

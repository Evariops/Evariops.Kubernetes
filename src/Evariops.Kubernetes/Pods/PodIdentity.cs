namespace Evariops.Kubernetes.Pods;

/// <summary>
/// The names of the environment variables the downward API fills (PLAN L8a, POD-3). The defaults are those every
/// operator of the lineages used; a pod spec that names them otherwise says so here.
/// </summary>
public sealed record PodIdentityVariables
{
    /// <summary>The defaults: <c>POD_NAME</c>, <c>POD_NAMESPACE</c>, <c>POD_IP</c>, <c>NODE_NAME</c>, <c>POD_UID</c>.</summary>
    public static PodIdentityVariables Default { get; } = new();

    /// <summary>The variable of <c>metadata.name</c>.</summary>
    public string Name { get; init; } = "POD_NAME";

    /// <summary>The variable of <c>metadata.namespace</c>.</summary>
    public string Namespace { get; init; } = "POD_NAMESPACE";

    /// <summary>The variable of <c>status.podIP</c>.</summary>
    public string Ip { get; init; } = "POD_IP";

    /// <summary>The variable of <c>spec.nodeName</c>.</summary>
    public string NodeName { get; init; } = "NODE_NAME";

    /// <summary>The variable of <c>metadata.uid</c>.</summary>
    public string Uid { get; init; } = "POD_UID";
}

/// <summary>
/// Who the process's pod is: its name, namespace, IP, node and uid, read once from the downward API (PLAN L8a). Read it
/// at startup and pass it on: nothing here keeps it in a static (PLAN §3.1, F7).
/// </summary>
/// <param name="Name">The pod's name.</param>
/// <param name="Namespace">The pod's namespace.</param>
/// <param name="Ip">The pod's IP, when the downward API gives it.</param>
/// <param name="NodeName">The node's name, when the downward API gives it.</param>
/// <param name="Uid">The pod's uid, when the downward API gives it.</param>
public sealed record PodIdentity(string Name, string Namespace, string? Ip, string? NodeName, string? Uid)
{
    /// <summary>
    /// This pod, and no other of its name before or after it: <c>{name}_{uid}</c>, the identity of a holder of leases
    /// (<see cref="Coordination.LeaderElectorOptions.Identity"/>, <see cref="Coordination.LeaseManagerOptions.Identity"/>,
    /// <see cref="Coordination.ExecutionEpochOptions.Identity"/>). A container restarted in the pod keeps it; a pod
    /// recreated under the same name, as a StatefulSet's is, gets another. <see langword="null"/> when the uid is not
    /// known (<c>POD_UID</c>, from <c>metadata.uid</c>).
    /// </summary>
    public string? Incarnation => Uid is null ? null : Name + "_" + Uid;

    // The pod an identity names: `{name}_{uid}` as Incarnation writes it, else a pod's name. A pod's name holds no '_',
    // a uid is a UUID.
    internal static (string Name, string? Uid) OfHolder(string identity)
    {
        int separator = identity.IndexOf('_', StringComparison.Ordinal);
        return separator > 0 && Guid.TryParse(identity.AsSpan(separator + 1), out _)
            ? (identity[..separator], identity[(separator + 1)..])
            : (identity, null);
    }

    /// <summary>
    /// Reads the identity from the environment. The name falls back to <c>HOSTNAME</c>, which is the pod's name unless the
    /// spec sets a hostname; the namespace falls back to the service account's namespace file. No namespace is assumed
    /// (PLAN §3.1, F4).
    /// </summary>
    /// <param name="variables">The names of the variables; <see cref="PodIdentityVariables.Default"/> by default.</param>
    /// <returns>The identity.</returns>
    /// <exception cref="InvalidOperationException">The name or the namespace cannot be found.</exception>
    public static PodIdentity FromEnvironment(PodIdentityVariables? variables = null)
        => Of(Environment.GetEnvironmentVariable, KubernetesApiOptions.ServiceAccountDirectory, variables ?? PodIdentityVariables.Default)
            ?? throw new InvalidOperationException(
                $"The pod's name and namespace are not known: set {(variables ?? PodIdentityVariables.Default).Name} and " +
                $"{(variables ?? PodIdentityVariables.Default).Namespace} from the downward API (fieldRef metadata.name, metadata.namespace).");

    /// <summary>Reads the identity from the environment; <see langword="null"/> outside a pod.</summary>
    /// <param name="variables">The names of the variables; <see cref="PodIdentityVariables.Default"/> by default.</param>
    /// <returns>The identity, or <see langword="null"/>.</returns>
    public static PodIdentity? TryFromEnvironment(PodIdentityVariables? variables = null)
        => Of(Environment.GetEnvironmentVariable, KubernetesApiOptions.ServiceAccountDirectory, variables ?? PodIdentityVariables.Default);

    internal static PodIdentity? Of(Func<string, string?> variable, string serviceAccountDirectory, PodIdentityVariables names)
    {
        string? name = Value(variable(names.Name)) ?? Value(variable("HOSTNAME"));
        string? ns = Value(variable(names.Namespace)) ?? ReadNamespace(serviceAccountDirectory);
        if (name is null || ns is null)
        {
            return null;
        }
        return new PodIdentity(name, ns, Value(variable(names.Ip)), Value(variable(names.NodeName)), Value(variable(names.Uid)));
    }

    private static string? Value(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string? ReadNamespace(string directory)
    {
        try
        {
            return Value(File.ReadAllText(Path.Combine(directory, "namespace")));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>
/// A pod of a StatefulSet: its set and its ordinal, read from its name (<c>{set}-{ordinal}</c>), and the DNS names a
/// headless service gives it and its peers (PLAN L8a).
/// </summary>
/// <param name="SetName">The StatefulSet's name.</param>
/// <param name="Ordinal">The pod's ordinal.</param>
public readonly record struct StatefulSetOrdinal(string SetName, int Ordinal)
{
    /// <summary>Reads a pod's name as <c>{set}-{ordinal}</c>.</summary>
    /// <param name="podName">The pod's name.</param>
    /// <param name="ordinal">The set and the ordinal.</param>
    /// <returns>Whether the name is a StatefulSet pod's.</returns>
    public static bool TryParse(string? podName, out StatefulSetOrdinal ordinal)
    {
        int dash = podName?.LastIndexOf('-') ?? -1;
        if (dash > 0 && dash < podName!.Length - 1 && int.TryParse(podName.AsSpan(dash + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int value)
            && (podName.Length - dash - 1 == 1 || podName[dash + 1] != '0'))
        {
            ordinal = new StatefulSetOrdinal(podName[..dash], value);
            return true;
        }
        ordinal = default;
        return false;
    }

    /// <summary>The pod's name.</summary>
    public string PodName => PodNameOf(Ordinal);

    /// <summary>The name of the set's pod of another ordinal.</summary>
    /// <param name="ordinal">The ordinal.</param>
    /// <returns>The pod's name.</returns>
    public string PodNameOf(int ordinal) => SetName + "-" + ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The DNS name of the set's pod of an ordinal behind a headless service: <c>{pod}.{service}.{namespace}.svc.{domain}</c>.
    /// </summary>
    /// <param name="ordinal">The ordinal.</param>
    /// <param name="service">The headless service (the set's <c>serviceName</c>).</param>
    /// <param name="ns">The namespace.</param>
    /// <param name="clusterDomain">The cluster's domain.</param>
    /// <returns>The DNS name.</returns>
    public string HeadlessName(int ordinal, string service, string ns, string clusterDomain = "cluster.local")
    {
        ArgumentException.ThrowIfNullOrEmpty(service);
        ArgumentException.ThrowIfNullOrEmpty(ns);
        ArgumentException.ThrowIfNullOrEmpty(clusterDomain);
        return PodNameOf(ordinal) + "." + service + "." + ns + ".svc." + clusterDomain;
    }

    /// <inheritdoc/>
    public override string ToString() => PodName;
}

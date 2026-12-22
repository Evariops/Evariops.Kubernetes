using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Testing;

/// <summary>
/// The names an application declares (PLAN §3.1, F2): its namespaces, the domains of its keys, its field managers and its
/// cluster-scoped objects. Everything it writes in the cluster is named from them.
/// </summary>
public sealed record BoundaryNames
{
    /// <summary>The application, for the messages.</summary>
    public required string Application { get; init; }

    /// <summary>The namespaces it writes in.</summary>
    public IReadOnlyCollection<string> Namespaces { get; init; } = [];

    /// <summary>
    /// The domains of its label, annotation and finalizer keys, and of its Events' reporting controller:
    /// <c>example.com</c> for <c>example.com/paused</c>. Kubernetes' own domains (<c>kubernetes.io</c>, <c>k8s.io</c> and
    /// their subdomains) are always allowed; a key without a domain never is, since it belongs to the cluster's users.
    /// </summary>
    public IReadOnlyCollection<string> Domains { get; init; } = [];

    /// <summary>The field managers of its writes.</summary>
    public IReadOnlyCollection<string> FieldManagers { get; init; } = [];

    /// <summary>The names of its cluster-scoped objects: its CRDs, its cluster roles.</summary>
    public IReadOnlyCollection<string> ClusterObjects { get; init; } = [];
}

/// <summary>
/// The boundary check of PLAN §3.1: what applications wrote in a cluster carries only names they declared. Each object
/// belongs to the application of its namespace, or of its name when it is cluster-scoped, and carries only that
/// application's names: two applications in one cluster do not see each other (F7).
/// </summary>
public static class BoundaryAudit
{
    /// <summary>
    /// The writes a fake API server recorded (<see cref="FakeApiServer.Writes"/>) that fall outside the applications:
    /// in a namespace none declared, on a cluster-scoped object none declared, or under a field manager that is not the
    /// application's. A write without a field manager is one: the API server would name it after the client's
    /// <c>User-Agent</c>.
    /// </summary>
    /// <param name="writes">The writes.</param>
    /// <param name="applications">The applications.</param>
    /// <returns>One line per violation; empty when the boundary holds.</returns>
    public static IReadOnlyList<string> Writes(IEnumerable<FakeWrite> writes, params IReadOnlyList<BoundaryNames> applications)
    {
        ArgumentNullException.ThrowIfNull(writes);
        ArgumentNullException.ThrowIfNull(applications);
        var violations = new List<string>();
        foreach (FakeWrite write in writes)
        {
            string what = $"{write.Verb} {Resource(write.Group, write.Resource)}{(write.Subresource is null ? "" : "/" + write.Subresource)} {(write.Namespace is null ? "" : write.Namespace + "/")}{write.Name}";
            if (OwnerOf(write.Namespace, write.Name, applications) is not { } owner)
            {
                violations.Add(what + ": in no application's " + (write.Namespace is null ? "cluster-scoped names" : "namespaces"));
            }
            else if (write.Verb is "delete" or "deletecollection")
            {
                // A deletion has no field manager.
            }
            else if (write.FieldManager is null)
            {
                violations.Add(what + ": no field manager (the API server names it after the client's User-Agent)");
            }
            else if (!Contains(owner.FieldManagers, write.FieldManager))
            {
                violations.Add($"{what}: field manager '{write.FieldManager}' is not {owner.Application}'s");
            }
        }
        return violations;
    }

    /// <summary>
    /// The objects of a cluster, as listed from a fake or a real API server, that carry a name outside their application:
    /// a label or an annotation key, a finalizer, a field manager of <c>managedFields</c>, an Event's reporting controller.
    /// An object in no application's namespace, or a cluster-scoped one no application declared, is not looked at: list
    /// what the applications own.
    /// </summary>
    /// <param name="objects">The objects.</param>
    /// <param name="applications">The applications.</param>
    /// <returns>One line per violation; empty when the boundary holds.</returns>
    public static IReadOnlyList<string> Objects(IEnumerable<IKubernetesObject> objects, params IReadOnlyList<BoundaryNames> applications)
    {
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(applications);
        var violations = new List<string>();
        foreach (IKubernetesObject resource in objects)
        {
            V1ObjectMeta? metadata = resource.Metadata;
            if (metadata?.Name is not { } name || OwnerOf(metadata.Namespace, name, applications) is not { } owner)
            {
                continue;
            }
            string what = $"{resource.Kind} {(metadata.Namespace is null ? "" : metadata.Namespace + "/")}{name}";
            CheckKeys(violations, what, "label", metadata.Labels?.Keys, owner);
            CheckKeys(violations, what, "annotation", metadata.Annotations?.Keys, owner);
            CheckKeys(violations, what, "finalizer", metadata.Finalizers, owner);
            if (metadata.ManagedFields is { } managed)
            {
                foreach (V1ManagedFieldsEntry entry in managed)
                {
                    if (entry.Manager is { } manager && !Contains(owner.FieldManagers, manager) && !IsKubernetesComponent(manager))
                    {
                        violations.Add($"{what}: field manager '{manager}' is not {owner.Application}'s");
                    }
                }
            }
            string? controller = resource switch
            {
                Eventsv1Event events => events.ReportingController,
                Corev1Event core => core.ReportingComponent,
                _ => null,
            };
            if (controller is not null && !InDomains(controller, owner))
            {
                violations.Add($"{what}: reporting controller '{controller}' is not in {owner.Application}'s domains");
            }
        }
        return violations;
    }

    // Kubernetes' own components write their part of an object: the API server a CRD's conditions.
    private static bool IsKubernetesComponent(string manager)
        => manager is "kube-apiserver" or "kube-controller-manager" or "kube-scheduler" or "kubelet";

    private static void CheckKeys(List<string> violations, string what, string kind, IEnumerable<string>? keys, BoundaryNames owner)
    {
        if (keys is null)
        {
            return;
        }
        foreach (string key in keys)
        {
            if (!InDomains(key, owner))
            {
                violations.Add($"{what}: {kind} '{key}' is not in {owner.Application}'s domains");
            }
        }
    }

    // The domain of a key is what comes before its '/'; Kubernetes' own domains are always allowed.
    private static bool InDomains(string key, BoundaryNames owner)
    {
        int slash = key.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0)
        {
            return false;
        }
        string domain = key[..slash];
        if (IsOrUnder(domain, "kubernetes.io") || IsOrUnder(domain, "k8s.io"))
        {
            return true;
        }
        foreach (string declared in owner.Domains)
        {
            if (IsOrUnder(domain, declared))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsOrUnder(string domain, string parent)
        => domain.Equals(parent, StringComparison.Ordinal) || domain.EndsWith("." + parent, StringComparison.Ordinal);

    private static BoundaryNames? OwnerOf(string? ns, string name, IReadOnlyList<BoundaryNames> applications)
    {
        foreach (BoundaryNames application in applications)
        {
            if (ns is null ? Contains(application.ClusterObjects, name) : Contains(application.Namespaces, ns))
            {
                return application;
            }
        }
        return null;
    }

    private static bool Contains(IReadOnlyCollection<string> values, string value)
    {
        foreach (string candidate in values)
        {
            if (candidate.Equals(value, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static string Resource(string group, string plural) => group.Length == 0 ? plural : plural + "." + group;
}

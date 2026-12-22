using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Manifests;

/// <summary>An access to the API, as RBAC sees it: a verb on a resource, maybe a subresource and a name.</summary>
/// <param name="Verb"><c>get</c>, <c>list</c>, <c>watch</c>, <c>create</c>, <c>update</c>, <c>patch</c>, <c>delete</c>, <c>deletecollection</c>.</param>
/// <param name="Group">The API group; empty for the core group.</param>
/// <param name="Resource">The resource's plural.</param>
/// <param name="Subresource">The subresource: <c>status</c>, <c>scale</c>.</param>
/// <param name="Name">The object's name, for a rule limited to some names.</param>
public readonly record struct ApiAccess(string Verb, string Group, string Resource, string? Subresource = null, string? Name = null)
{
    /// <inheritdoc/>
    public override string ToString()
        => $"{Verb} {(Group.Length == 0 ? "" : Group + "/")}{Resource}{(Subresource is null ? "" : "/" + Subresource)}{(Name is null ? "" : " " + Name)}";
}

/// <summary>
/// The RBAC rules of an application, from what it declares (PLAN L6, F6): the resources it reconciles, watches and owns,
/// its leases, its Events, its CRDs, plus what it adds itself. The rules come out merged and in a stable order.
/// </summary>
public sealed class RbacRules
{
    private static readonly string[] ReadVerbs = ["get", "list", "watch"];
    private static readonly string[] OwnerVerbs = ["get", "list", "watch", "create", "update", "patch", "delete"];

    // (group, resource) → verbs, and whether the resource is cluster-scoped.
    private readonly SortedDictionary<(string Group, string Resource), (SortedSet<string> Verbs, bool Cluster)> _rules = new(Comparer<(string Group, string Resource)>.Create(
        static (a, b) => string.CompareOrdinal(a.Group, b.Group) is var byGroup and not 0 ? byGroup : string.CompareOrdinal(a.Resource, b.Resource)));
    // The rules added with names or URLs, as given, and whether they belong in a ClusterRole.
    private readonly List<(V1PolicyRule Rule, bool Cluster)> _added = [];
    // The rules that hold in one namespace alone; empty for the one the operator runs in.
    private readonly SortedDictionary<string, RbacRules> _places = new(StringComparer.Ordinal);

    /// <summary>A resource the application reconciles: read, updated, its status written, its finalizers set.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <returns>These rules.</returns>
    public RbacRules Reconciles<T>() where T : class, IKubernetesResource<T>
    {
        ResourceDescriptor descriptor = T.Descriptor;
        Add(descriptor, null, ["get", "list", "watch", "update", "patch"]);
        if ((descriptor.Subresources & ResourceSubresources.Status) != 0)
        {
            Add(descriptor, "status", ["get", "update", "patch"]);
        }
        // A finalizer is set through the object itself, but an OwnerReferencesPermissionEnforcement admission checks this.
        return Add(descriptor, "finalizers", ["update"]);
    }

    /// <summary>A resource the application only reads and watches.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <returns>These rules.</returns>
    public RbacRules Watches<T>() where T : class, IKubernetesResource<T> => Add(T.Descriptor, null, ReadVerbs);

    /// <summary>A resource the application creates and deletes: its children.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <returns>These rules.</returns>
    public RbacRules Owns<T>() where T : class, IKubernetesResource<T> => Add(T.Descriptor, null, OwnerVerbs);

    /// <summary>Some verbs on a resource or one of its subresources.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="subresource">The subresource, or <see langword="null"/>.</param>
    /// <param name="verbs">The verbs.</param>
    /// <returns>These rules.</returns>
    public RbacRules Allows<T>(string? subresource, params string[] verbs) where T : class, IKubernetesResource<T> => Add(T.Descriptor, subresource, verbs);

    /// <summary>
    /// Rules that hold in one namespace alone: a Role there and its binding, whatever the operator's scope. The leases, a
    /// Secret of the operator's own: a right on them in every namespace would reach those of the control plane.
    /// </summary>
    /// <param name="ns">The namespace; <see langword="null"/> for the one the operator runs in.</param>
    /// <param name="rules">The rules, on namespaced resources.</param>
    /// <returns>These rules.</returns>
    public RbacRules In(string? ns, Action<RbacRules> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (!_places.TryGetValue(ns ?? "", out RbacRules? place))
        {
            place = new RbacRules();
            _places[ns ?? ""] = place;
        }
        rules(place);
        if (place._places.Count > 0 || place.Build(clusterScopedOnly: true).Count > 0)
        {
            throw new ArgumentException("A Role grants rights on the namespaced resources of its own namespace: these rules hold others.", nameof(rules));
        }
        return this;
    }

    /// <summary>
    /// The Lease of a <c>LeaderElector</c>: created, then read and written by its name, in its namespace alone.
    /// </summary>
    /// <param name="lease">The Lease's name.</param>
    /// <param name="ns">Its namespace; <see langword="null"/> for the one the operator runs in.</param>
    /// <returns>These rules.</returns>
    public RbacRules LeaderElection(string lease, string? ns = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(lease);
        // RBAC cannot limit a creation to a name: the request does not hold it where RBAC looks.
        return In(ns, rules => rules.Add(V1Lease.Descriptor, null, ["create"]).AddNamed(V1Lease.Descriptor, [lease], ["get", "update"]));
    }

    /// <summary>
    /// The leases of a resource lease, a heartbeat or its monitor, an execution epoch (coordination.k8s.io), whatever
    /// their names. Give them in their namespace, <c>In(ns, static r => r.Leases())</c>: everywhere, they are every lease
    /// of the cluster, those that elect its control plane too. A leader election needs less: <see cref="LeaderElection"/>.
    /// </summary>
    /// <returns>These rules.</returns>
    public RbacRules Leases() => Add(V1Lease.Descriptor, null, ["get", "list", "watch", "create", "update", "patch", "delete"]);

    /// <summary>The Events an <c>EventRecorder</c> writes (events.k8s.io).</summary>
    /// <returns>These rules.</returns>
    public RbacRules Events() => Add(Eventsv1Event.Descriptor, null, ["get", "create", "patch", "delete"]);

    /// <summary>
    /// The CRDs a <c>CrdInstaller</c> applies: read and patched by their names, and created. A strong right still: RBAC
    /// cannot limit a creation to a name, so that who may create these may create any the cluster does not have. An
    /// operator whose CRDs are applied with its manifests needs none of it.
    /// </summary>
    /// <param name="names">The CRDs' names: <c>gadgets.example.com</c>.</param>
    /// <returns>These rules.</returns>
    public RbacRules InstallsCrds(params IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (names.Count == 0)
        {
            throw new ArgumentException("The CRDs installed are given by name.", nameof(names));
        }
        return Add(V1CustomResourceDefinition.Descriptor, null, ["create"]).AddNamed(V1CustomResourceDefinition.Descriptor, names, ["get", "patch"]);
    }

    /// <summary>
    /// The identities the application acts as (<c>KubernetesApi.Impersonating</c>): the <c>impersonate</c> verb on these
    /// users and groups alone, in a ClusterRole, the only role that can grant it. Fixed names, one per role of the
    /// application, never its people's own: a grant on every user would let it become any ServiceAccount of the
    /// cluster, which RBAC knows by a user name.
    /// </summary>
    /// <param name="users">The users.</param>
    /// <param name="groups">The groups; none when left out.</param>
    /// <returns>These rules.</returns>
    public RbacRules Impersonates(IReadOnlyList<string> users, IReadOnlyList<string>? groups = null)
    {
        ArgumentNullException.ThrowIfNull(users);
        if (users.Count == 0)
        {
            throw new ArgumentException("Impersonation needs the users it acts as, by name.", nameof(users));
        }
        _added.Add((new V1PolicyRule { ApiGroups = [""], Resources = ["users"], Verbs = ["impersonate"], ResourceNames = [.. users] }, true));
        if (groups is { Count: > 0 })
        {
            _added.Add((new V1PolicyRule { ApiGroups = [""], Resources = ["groups"], Verbs = ["impersonate"], ResourceNames = [.. groups] }, true));
        }
        return this;
    }

    /// <summary>
    /// What a <c>CertificateSigner</c> needs: the requests read, their approval and status written, and the
    /// <c>approve</c> and <c>sign</c> verbs on its signer alone.
    /// </summary>
    /// <param name="signerName">The signer: <c>example.com/agents</c>.</param>
    /// <returns>These rules.</returns>
    public RbacRules SignsCertificates(string signerName)
    {
        ArgumentException.ThrowIfNullOrEmpty(signerName);
        Add(V1CertificateSigningRequest.Descriptor, null, ["get", "list", "watch"]);
        Add(V1CertificateSigningRequest.Descriptor, "approval", ["update"]);
        Add(V1CertificateSigningRequest.Descriptor, "status", ["update"]);
        _added.Add((new V1PolicyRule { ApiGroups = ["certificates.k8s.io"], Resources = ["signers"], ResourceNames = [signerName], Verbs = ["approve", "sign"] }, true));
        return this;
    }

    /// <summary>What a <c>CertificateRequester</c> needs: its requests created, read and deleted.</summary>
    /// <returns>These rules.</returns>
    public RbacRules RequestsCertificates() => Add(V1CertificateSigningRequest.Descriptor, null, ["create", "get", "delete"]);

    /// <summary>A rule the application adds by itself (PLAN F6): merged with the others when it has no names nor URLs.</summary>
    /// <param name="rule">The rule.</param>
    /// <returns>These rules.</returns>
    public RbacRules Add(V1PolicyRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (rule.ResourceNames is { Count: > 0 } || rule.NonResourceURLs is { Count: > 0 } || rule.ApiGroups is null || rule.Resources is null || rule.Verbs is null)
        {
            // A URL is no namespace's: only a ClusterRole may name one.
            _added.Add((rule, rule.NonResourceURLs is { Count: > 0 }));
            return this;
        }
        foreach (string group in rule.ApiGroups)
        {
            foreach (string resource in rule.Resources)
            {
                Entry(group, resource, cluster: false).UnionWith(rule.Verbs);
            }
        }
        return this;
    }

    private RbacRules Add(ResourceDescriptor descriptor, string? subresource, string[] verbs)
    {
        Entry(descriptor.Group, subresource is null ? descriptor.Plural : descriptor.Plural + "/" + subresource, descriptor.Scope == ResourceScope.Cluster).UnionWith(verbs);
        return this;
    }

    private RbacRules AddNamed(ResourceDescriptor descriptor, IReadOnlyList<string> names, string[] verbs)
    {
        _added.Add((new V1PolicyRule { ApiGroups = [descriptor.Group], Resources = [descriptor.Plural], ResourceNames = [.. names], Verbs = [.. verbs] },
            descriptor.Scope == ResourceScope.Cluster));
        return this;
    }

    private SortedSet<string> Entry(string group, string resource, bool cluster)
    {
        if (!_rules.TryGetValue((group, resource), out (SortedSet<string> Verbs, bool Cluster) entry))
        {
            entry = (new SortedSet<string>(StringComparer.Ordinal), cluster);
            _rules[(group, resource)] = entry;
        }
        else if (cluster && !entry.Cluster)
        {
            _rules[(group, resource)] = (entry.Verbs, true);
        }
        return entry.Verbs;
    }

    /// <summary>
    /// The rules: one per API group and set of verbs, resources together, in a stable order; then the rules added with
    /// names or URLs, as given (the impersonation's with the cluster-scoped ones). Without a filter, those of one
    /// namespace (<see cref="In"/>) are among them, for a check of what the application did; the manifests put them in
    /// Roles of their own.
    /// </summary>
    /// <param name="clusterScopedOnly">Only the rules on cluster-scoped resources, for the ClusterRole beside a Role.</param>
    /// <param name="namespacedOnly">Only the rules on namespaced resources, those of the operator's own namespace included, for a Role there.</param>
    /// <returns>The rules.</returns>
    public IReadOnlyList<V1PolicyRule> Build(bool clusterScopedOnly = false, bool namespacedOnly = false)
    {
        if (clusterScopedOnly || _places.Count == 0)
        {
            return Everywhere(clusterScopedOnly, namespacedOnly);
        }
        var merged = new RbacRules();
        merged.Merge(this);
        foreach (KeyValuePair<string, RbacRules> place in _places)
        {
            if (!namespacedOnly || place.Key.Length == 0)
            {
                merged.Merge(place.Value);
            }
        }
        return merged.Everywhere(clusterScopedOnly, namespacedOnly);
    }

    /// <summary>The namespaces with rules of their own, and these rules; <see langword="null"/> for the operator's.</summary>
    internal IEnumerable<(string? Namespace, IReadOnlyList<V1PolicyRule> Rules)> Places()
    {
        foreach (KeyValuePair<string, RbacRules> place in _places)
        {
            yield return (place.Key.Length == 0 ? null : place.Key, place.Value.Build());
        }
    }

    private void Merge(RbacRules other)
    {
        foreach (KeyValuePair<(string Group, string Resource), (SortedSet<string> Verbs, bool Cluster)> rule in other._rules)
        {
            Entry(rule.Key.Group, rule.Key.Resource, rule.Value.Cluster).UnionWith(rule.Value.Verbs);
        }
        _added.AddRange(other._added);
    }

    /// <summary>The rules that hold wherever the operator acts: <see cref="In"/>'s left out.</summary>
    internal IReadOnlyList<V1PolicyRule> Everywhere(bool clusterScopedOnly = false, bool namespacedOnly = false)
    {
        var grouped = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (KeyValuePair<(string Group, string Resource), (SortedSet<string> Verbs, bool Cluster)> rule in _rules)
        {
            if ((clusterScopedOnly && !rule.Value.Cluster) || (namespacedOnly && rule.Value.Cluster))
            {
                continue;
            }
            string key = rule.Key.Group + "\u001f" + string.Join(",", rule.Value.Verbs);
            if (!grouped.TryGetValue(key, out SortedSet<string>? resources))
            {
                resources = new SortedSet<string>(StringComparer.Ordinal);
                grouped[key] = resources;
            }
            resources.Add(rule.Key.Resource);
        }
        var rules = new List<V1PolicyRule>();
        foreach (KeyValuePair<string, SortedSet<string>> rule in grouped)
        {
            string[] parts = rule.Key.Split('\u001f');
            rules.Add(new V1PolicyRule { ApiGroups = [parts[0]], Resources = [.. rule.Value], Verbs = [.. parts[1].Split(',')] });
        }
        foreach ((V1PolicyRule rule, bool cluster) in _added)
        {
            if ((clusterScopedOnly && !cluster) || (namespacedOnly && cluster))
            {
                continue;
            }
            rules.Add(rule);
        }
        return rules;
    }

    /// <summary>Whether the rules allow an access, wildcards and names included.</summary>
    /// <param name="rules">The rules.</param>
    /// <param name="access">The access.</param>
    /// <returns>Whether one rule allows it.</returns>
    public static bool Allow(IReadOnlyList<V1PolicyRule> rules, ApiAccess access)
    {
        ArgumentNullException.ThrowIfNull(rules);
        string resource = access.Subresource is null ? access.Resource : access.Resource + "/" + access.Subresource;
        foreach (V1PolicyRule rule in rules)
        {
            if (Matches(rule.Verbs, access.Verb) && Matches(rule.ApiGroups, access.Group) && MatchesResource(rule.Resources, resource)
                && (rule.ResourceNames is not { Count: > 0 } || (access.Name is not null && rule.ResourceNames.Contains(access.Name))))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The accesses the rules do not allow: compare what the fake API server saw during the application's tests
    /// (<c>FakeApiServer.Accesses</c>) with the rules generated for it.
    /// </summary>
    /// <param name="rules">The rules.</param>
    /// <param name="accesses">The accesses made.</param>
    /// <returns>The accesses refused, each once.</returns>
    public static IReadOnlyList<ApiAccess> Refused(IReadOnlyList<V1PolicyRule> rules, IEnumerable<ApiAccess> accesses)
    {
        ArgumentNullException.ThrowIfNull(accesses);
        var refused = new List<ApiAccess>();
        foreach (ApiAccess access in accesses)
        {
            ApiAccess general = access with { Name = null };
            if (!Allow(rules, access) && !refused.Contains(general))
            {
                refused.Add(general);
            }
        }
        return refused;
    }

    /// <summary>
    /// The rules granted that the rules held do not cover (PLAN L6): an operator that writes Roles holds what they grant,
    /// or the API server refuses them as an escalation.
    /// </summary>
    /// <param name="held">The operator's rules.</param>
    /// <param name="granted">The rules of the Roles it writes.</param>
    /// <returns>The accesses granted but not held.</returns>
    public static IReadOnlyList<ApiAccess> Escalations(IReadOnlyList<V1PolicyRule> held, IReadOnlyList<V1PolicyRule> granted)
    {
        ArgumentNullException.ThrowIfNull(granted);
        var escalations = new List<ApiAccess>();
        foreach (V1PolicyRule rule in granted)
        {
            foreach (string group in rule.ApiGroups ?? [])
            {
                foreach (string resource in rule.Resources ?? [])
                {
                    int slash = resource.IndexOf('/', StringComparison.Ordinal);
                    foreach (string verb in rule.Verbs ?? [])
                    {
                        List<string?> names = rule.ResourceNames is { Count: > 0 } limited ? [.. limited] : [null];
                        foreach (string? name in names)
                        {
                            var access = new ApiAccess(verb, group, slash < 0 ? resource : resource[..slash], slash < 0 ? null : resource[(slash + 1)..], name);
                            if (!Allow(held, access) && !escalations.Contains(access))
                            {
                                escalations.Add(access);
                            }
                        }
                    }
                }
            }
        }
        return escalations;
    }

    private static bool Matches(List<string>? values, string value)
    {
        foreach (string candidate in values ?? [])
        {
            if (candidate == "*" || candidate == value)
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesResource(List<string>? values, string resource)
    {
        foreach (string candidate in values ?? [])
        {
            if (candidate == "*" || candidate == resource
                || (candidate.EndsWith("/*", StringComparison.Ordinal) && resource.StartsWith(candidate[..^1], StringComparison.Ordinal))
                || (candidate.StartsWith("*/", StringComparison.Ordinal) && resource.EndsWith(candidate[1..], StringComparison.Ordinal) && resource.Contains('/', StringComparison.Ordinal)))
            {
                return true;
            }
        }
        return false;
    }
}

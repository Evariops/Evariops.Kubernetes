using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Testing;

/// <summary>
/// Waits of a suite against a real cluster (PLAN L9, from spdk's QA suite): pods ready, a claim bound, a CRD established,
/// an object gone. Each reads again every half second, and a timeout says what it last saw.
/// </summary>
public static class ClusterWaits
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    /// <summary>Waits until an object meets a condition; the object then.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="api">The client.</param>
    /// <param name="ns">The namespace; <see langword="null"/> for a cluster-scoped resource.</param>
    /// <param name="name">The name.</param>
    /// <param name="condition">The condition; given <see langword="null"/> while the object does not exist.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="what">What is waited for, for the timeout's message.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The object, as it met the condition.</returns>
    /// <exception cref="TimeoutException">The condition was not met in time.</exception>
    public static async Task<T?> WaitForAsync<T>(this KubernetesApi api, string? ns, string name, Func<T?, bool> condition, TimeSpan timeout,
        string what, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(condition);
        TimeProvider time = api.Options.TimeProvider;
        long started = time.GetTimestamp();
        T? last;
        while (true)
        {
            last = await api.GetAsync<T>(ns, name, cancellationToken).ConfigureAwait(false);
            if (condition(last))
            {
                return last;
            }
            if (time.GetElapsedTime(started) > timeout)
            {
                break;
            }
            await Task.Delay(Interval, time, cancellationToken).ConfigureAwait(false);
        }
        string seen = last is null ? "absent" : last switch
        {
            V1Pod pod => $"phase {pod.Status?.Phase ?? "none"}, ready {Ready(pod)}",
            V1PersistentVolumeClaim claim => $"phase {claim.Status?.Phase ?? "none"}",
            _ => $"version {last.Metadata?.ResourceVersion}",
        };
        throw new TimeoutException($"{what}: not after {timeout.TotalSeconds:0} s; {T.Descriptor.Kind} {(ns is null ? name : ns + "/" + name)} last seen {seen}.");
    }

    /// <summary>Waits until a pod is ready.</summary>
    /// <param name="api">The client.</param>
    /// <param name="ns">The namespace.</param>
    /// <param name="name">The pod.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The pod.</returns>
    public static async Task<V1Pod> WaitForPodReadyAsync(this KubernetesApi api, string ns, string name, TimeSpan timeout, CancellationToken cancellationToken = default)
        => (await api.WaitForAsync<V1Pod>(ns, name, static pod => pod is not null && Ready(pod), timeout, "pod ready", cancellationToken).ConfigureAwait(false))!;

    /// <summary>Waits until <paramref name="count"/> pods of a selector are ready.</summary>
    /// <param name="api">The client.</param>
    /// <param name="ns">The namespace.</param>
    /// <param name="labelSelector">The selector: <c>app=agent</c>.</param>
    /// <param name="count">How many.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The ready pods.</returns>
    /// <exception cref="TimeoutException">Fewer were ready in time.</exception>
    public static async Task<IReadOnlyList<V1Pod>> WaitForPodsReadyAsync(this KubernetesApi api, string ns, string labelSelector, int count, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(api);
        TimeProvider time = api.Options.TimeProvider;
        long started = time.GetTimestamp();
        var ready = new List<V1Pod>();
        int total;
        while (true)
        {
            KubernetesList<V1Pod> pods = await api.ListAllAsync<V1Pod>(ns, new ListOptions { LabelSelector = labelSelector }, cancellationToken).ConfigureAwait(false);
            ready.Clear();
            foreach (V1Pod pod in pods.Items)
            {
                if (pod.Metadata?.DeletionTimestamp is null && Ready(pod))
                {
                    ready.Add(pod);
                }
            }
            total = pods.Items.Count;
            if (ready.Count >= count)
            {
                return ready;
            }
            if (time.GetElapsedTime(started) > timeout)
            {
                throw new TimeoutException($"{count} pods {labelSelector} ready in {ns}: not after {timeout.TotalSeconds:0} s; {ready.Count} ready of {total}.");
            }
            await Task.Delay(Interval, time, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Waits until a claim is bound.</summary>
    /// <param name="api">The client.</param>
    /// <param name="ns">The namespace.</param>
    /// <param name="name">The claim.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The claim.</returns>
    public static async Task<V1PersistentVolumeClaim> WaitForClaimBoundAsync(this KubernetesApi api, string ns, string name, TimeSpan timeout, CancellationToken cancellationToken = default)
        => (await api.WaitForAsync<V1PersistentVolumeClaim>(ns, name, static claim => claim?.Status?.Phase == "Bound", timeout, "claim bound", cancellationToken).ConfigureAwait(false))!;

    /// <summary>Waits until a CRD is established: its resource served.</summary>
    /// <param name="api">The client.</param>
    /// <param name="name">The CRD: <c>widgets.example.com</c>.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The CRD.</returns>
    public static async Task<V1CustomResourceDefinition> WaitForCrdEstablishedAsync(this KubernetesApi api, string name, TimeSpan timeout, CancellationToken cancellationToken = default)
        => (await api.WaitForAsync<V1CustomResourceDefinition>(null, name, static crd =>
        {
            foreach (V1CustomResourceDefinitionCondition condition in crd?.Status?.Conditions ?? [])
            {
                if (condition is { Type: "Established", Status: "True" })
                {
                    return true;
                }
            }
            return false;
        }, timeout, "CRD established", cancellationToken).ConfigureAwait(false))!;

    /// <summary>Waits until an object is gone: its finalizers done.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="api">The client.</param>
    /// <param name="ns">The namespace; <see langword="null"/> for a cluster-scoped resource.</param>
    /// <param name="name">The name.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>A task.</returns>
    public static Task WaitForDeletionAsync<T>(this KubernetesApi api, string? ns, string name, TimeSpan timeout, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
        => api.WaitForAsync<T>(ns, name, static resource => resource is null, timeout, "deletion", cancellationToken);

    /// <summary>Whether a pod is ready: its <c>Ready</c> condition true.</summary>
    /// <param name="pod">The pod.</param>
    /// <returns>Whether it is ready.</returns>
    public static bool Ready(V1Pod pod)
    {
        ArgumentNullException.ThrowIfNull(pod);
        foreach (V1PodCondition condition in pod.Status?.Conditions ?? [])
        {
            if (condition is { Type: "Ready", Status: "True" })
            {
                return true;
            }
        }
        return false;
    }
}

/// <summary>How a node is drained.</summary>
public sealed record NodeDrainOptions
{
    /// <summary>How long the drain may take, blocked evictions retried: 5 minutes by default.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The wait between two tries of a blocked eviction: 5 seconds by default.</summary>
    public TimeSpan RetryInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The pods' grace period; their own when left out.</summary>
    public long? GracePeriodSeconds { get; init; }
}

/// <summary>
/// The operations of a suite on the nodes of a real cluster (PLAN L9, from spdk's QA suite): cordon, a drain by
/// eviction, as <c>kubectl drain</c> does it (the DaemonSets' pods and the mirror pods stay, a budget is waited for), and
/// a taint that is always taken off.
/// </summary>
public static class ClusterNodes
{
    /// <summary>Marks a node unschedulable.</summary>
    /// <param name="api">The client.</param>
    /// <param name="node">The node.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>A task.</returns>
    public static async Task CordonAsync(this KubernetesApi api, string node, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(api);
        await api.PatchAsync<V1Node>(null, node, KubernetesPatch.FromJson(PatchType.Merge, """{"spec":{"unschedulable":true}}"""), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Marks a node schedulable again.</summary>
    /// <param name="api">The client.</param>
    /// <param name="node">The node.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>A task.</returns>
    public static async Task UncordonAsync(this KubernetesApi api, string node, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(api);
        await api.PatchAsync<V1Node>(null, node, KubernetesPatch.FromJson(PatchType.Merge, """{"spec":{"unschedulable":null}}"""), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Cordons a node and evicts its pods, but the DaemonSets' (which would come back) and the mirror pods (which the
    /// kubelet owns); an eviction a budget blocks is tried again until <see cref="NodeDrainOptions.Timeout"/>.
    /// </summary>
    /// <param name="api">The client.</param>
    /// <param name="node">The node.</param>
    /// <param name="options">How long, how often.</param>
    /// <param name="cancellationToken">Cancels the drain.</param>
    /// <returns>The pods evicted, <c>namespace/name</c>.</returns>
    /// <exception cref="TimeoutException">A budget still blocked an eviction at the end.</exception>
    public static async Task<IReadOnlyList<string>> DrainAsync(this KubernetesApi api, string node, NodeDrainOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(api);
        options ??= new NodeDrainOptions();
        TimeProvider time = api.Options.TimeProvider;
        long started = time.GetTimestamp();
        await api.CordonAsync(node, cancellationToken).ConfigureAwait(false);
        var evicted = new List<string>();
        while (true)
        {
            var blocked = new List<string>();
            KubernetesList<V1Pod> pods = await api.ListAllAsync<V1Pod>(null, new ListOptions { FieldSelector = "spec.nodeName=" + node }, cancellationToken).ConfigureAwait(false);
            foreach (V1Pod pod in pods.Items)
            {
                if (pod.Metadata is not { Namespace: { } ns, Name: { } name } || Stays(pod))
                {
                    continue;
                }
                switch (await api.EvictAsync(ns, name, options.GracePeriodSeconds, cancellationToken).ConfigureAwait(false))
                {
                    case EvictionResult.Evicted:
                        evicted.Add(ns + "/" + name);
                        break;
                    case EvictionResult.Blocked:
                        blocked.Add(ns + "/" + name);
                        break;
                }
            }
            if (blocked.Count == 0)
            {
                return evicted;
            }
            if (time.GetElapsedTime(started) > options.Timeout)
            {
                throw new TimeoutException($"Draining {node}: a disruption budget still blocks {string.Join(", ", blocked)} after {options.Timeout.TotalSeconds:0} s.");
            }
            await Task.Delay(options.RetryInterval, time, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Whether a drain leaves a pod: a DaemonSet's, a mirror pod, ended, or leaving already.</summary>
    private static bool Stays(V1Pod pod)
    {
        if (pod.Metadata!.DeletionTimestamp is not null || pod.Status?.Phase is "Succeeded" or "Failed"
            || pod.Metadata.Annotations?.ContainsKey("kubernetes.io/config.mirror") == true)
        {
            return true;
        }
        foreach (V1OwnerReference owner in pod.Metadata.OwnerReferences ?? [])
        {
            if (owner is { Kind: "DaemonSet", Controller: true })
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Taints a node, and takes the taint off when the guard is disposed, whatever the test did meanwhile: a taint left
    /// behind keeps every later pod off the node. Both writes are guarded by the node's version.
    /// </summary>
    /// <param name="api">The client.</param>
    /// <param name="node">The node.</param>
    /// <param name="taint">The taint.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The guard.</returns>
    public static async Task<IAsyncDisposable> TaintAsync(this KubernetesApi api, string node, V1Taint taint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(taint);
        await ChangeTaintsAsync(api, node, taint, add: true, cancellationToken).ConfigureAwait(false);
        return new TaintGuard(api, node, taint);
    }

    private static async Task ChangeTaintsAsync(KubernetesApi api, string node, V1Taint taint, bool add, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            V1Node current = await api.GetAsync<V1Node>(null, node, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"The node {node} does not exist.");
            current.Spec ??= new V1NodeSpec();
            List<V1Taint> taints = current.Spec.Taints ?? [];
            taints.RemoveAll(t => t.Key == taint.Key && t.Effect == taint.Effect);
            if (add)
            {
                taints.Add(taint);
            }
            current.Spec.Taints = taints.Count == 0 ? null : taints;
            try
            {
                await api.ReplaceAsync(current, cancellationToken: cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (KubernetesApiException exception) when (exception.IsConflict && attempt < 5)
            {
                // The kubelet wrote the node meanwhile: read it again.
            }
        }
    }

    private sealed class TaintGuard(KubernetesApi api, string node, V1Taint taint) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await ChangeTaintsAsync(api, node, taint, add: false, CancellationToken.None).ConfigureAwait(false);
    }
}

/// <summary>Who leads, read from a lease (PLAN L9).</summary>
public static class ClusterLeases
{
    /// <summary>
    /// The pod that holds a lease, in the lease's namespace: its identity is the pod's incarnation, <c>{name}_{uid}</c>, as
    /// the hosted elector writes it, or a pod's name.
    /// </summary>
    /// <param name="api">The client.</param>
    /// <param name="ns">The lease's namespace.</param>
    /// <param name="lease">The lease.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <returns>The pod, or <see langword="null"/> when nobody holds the lease or the pod is gone.</returns>
    public static async Task<V1Pod?> LeaderPodAsync(this KubernetesApi api, string ns, string lease, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(api);
        V1Lease? held = await api.GetAsync<V1Lease>(ns, lease, cancellationToken).ConfigureAwait(false);
        if (held?.Spec?.HolderIdentity is not { Length: > 0 } holder)
        {
            return null;
        }
        (string name, string? uid) = Pods.PodIdentity.OfHolder(holder);
        V1Pod? pod = await api.GetAsync<V1Pod>(ns, name, cancellationToken).ConfigureAwait(false);
        // Another pod under the same name, recreated since: not the holder.
        return uid is null || pod?.Metadata?.Uid == uid ? pod : null;
    }
}

/// <summary>Pods for a suite (PLAN L9): hardened, as a restricted namespace admits them, ended once their command is.</summary>
public static class TestPods
{
    /// <summary>The image of a pod that only waits.</summary>
    public const string PauseImage = "registry.k8s.io/pause:3.10";

    /// <summary>A pod: non-root, no capability, no escalation, a read-only root, the runtime's seccomp profile, never restarted.</summary>
    /// <param name="ns">Its namespace.</param>
    /// <param name="name">Its name.</param>
    /// <param name="image">Its image; one that only waits by default.</param>
    /// <param name="command">Its command; the image's when empty.</param>
    /// <returns>The pod, to change before it is created: its node, its labels, its volumes.</returns>
    public static V1Pod Pod(string ns, string name, string image = PauseImage, params string[] command)
    {
        ArgumentException.ThrowIfNullOrEmpty(ns);
        ArgumentException.ThrowIfNullOrEmpty(name);
        return new V1Pod
        {
            Metadata = new V1ObjectMeta { Name = name, Namespace = ns, Labels = new Dictionary<string, string> { ["app.kubernetes.io/name"] = name } },
            Spec = new V1PodSpec
            {
                RestartPolicy = "Never",
                AutomountServiceAccountToken = false,
                SecurityContext = new V1PodSecurityContext { RunAsNonRoot = true, RunAsUser = 65532, SeccompProfile = new V1SeccompProfile { Type = "RuntimeDefault" } },
                Containers =
                [
                    new V1Container
                    {
                        Name = "main",
                        Image = image,
                        Command = command.Length == 0 ? null : [.. command],
                        SecurityContext = new V1SecurityContext
                        {
                            AllowPrivilegeEscalation = false,
                            ReadOnlyRootFilesystem = true,
                            Capabilities = new V1Capabilities { Drop = ["ALL"] },
                        },
                    },
                ],
            },
        };
    }
}

/// <summary>An Argo CD Application, as much as <see cref="ArgoCdSyncGuard"/> reads of it.</summary>
[KubernetesResource(Group = "argoproj.io", Version = "v1alpha1", Kind = "Application", Plural = "applications", Subresources = ResourceSubresources.None)]
public sealed partial class ArgoCdApplication : CustomResource<ArgoCdApplicationSpec, RawJson>;

/// <summary>The spec of an Argo CD Application: its sync policy alone.</summary>
[SimdJsonSerializable]
public sealed partial class ArgoCdApplicationSpec
{
    /// <summary>The sync policy.</summary>
    [JsonPropertyName("syncPolicy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArgoCdSyncPolicy? SyncPolicy { get; set; }
}

/// <summary>The sync policy of an Argo CD Application: its automated sync, kept as it is.</summary>
[SimdJsonSerializable]
public sealed partial class ArgoCdSyncPolicy
{
    /// <summary>The automated sync; none for a manual one.</summary>
    [JsonPropertyName("automated")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RawJson? Automated { get; set; }
}

/// <summary>
/// Suspends the automated sync of an Argo CD Application for a suite, and restores it as it was (PLAN L9, from spdk's QA
/// suite): Argo CD would undo what the suite writes, or prune its objects. No Application, or a manual one, is nothing
/// to suspend. The suspension is a JSON patch that tests the automated sync it removes; the restore puts back the same.
/// </summary>
public sealed class ArgoCdSyncGuard : IAsyncDisposable
{
    private readonly KubernetesApi _api;
    private RawJson? _saved;

    private ArgoCdSyncGuard(KubernetesApi api, string ns, string application, RawJson? saved)
    {
        _api = api;
        Namespace = ns;
        Application = application;
        _saved = saved;
    }

    /// <summary>The Application's namespace.</summary>
    public string Namespace { get; }

    /// <summary>The Application.</summary>
    public string Application { get; }

    /// <summary>Whether its sync is suspended by this guard, to be restored.</summary>
    public bool Suspended => _saved is not null;

    /// <summary>Suspends the automated sync of an Application.</summary>
    /// <param name="api">The client.</param>
    /// <param name="ns">The Application's namespace: <c>argocd</c>, as a rule.</param>
    /// <param name="application">The Application.</param>
    /// <param name="cancellationToken">Cancels the requests.</param>
    /// <returns>The guard, which restores the sync when disposed.</returns>
    public static async Task<ArgoCdSyncGuard> SuspendAsync(KubernetesApi api, string ns, string application, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgoCdApplication? found;
        try
        {
            found = await api.GetAsync<ArgoCdApplication>(ns, application, cancellationToken).ConfigureAwait(false);
        }
        catch (KubernetesApiException exception) when (exception.IsNotFound)
        {
            // Argo CD is not installed: its resource is not served.
            found = null;
        }
        if (found?.Spec?.SyncPolicy?.Automated is not { } automated)
        {
            return new ArgoCdSyncGuard(api, ns, application, null);
        }
        using var patch = new JsonPatchBuilder();
        patch.Test("/spec/syncPolicy/automated", automated).Remove("/spec/syncPolicy/automated");
        await api.PatchAsync<ArgoCdApplication>(ns, application, patch.Build(), cancellationToken: cancellationToken).ConfigureAwait(false);
        return new ArgoCdSyncGuard(api, ns, application, automated);
    }

    /// <summary>Restores the automated sync as it was.</summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>A task.</returns>
    public async Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _saved, null) is not { } saved)
        {
            return;
        }
        // The suspension took /automated alone out of syncPolicy, which stays: an add puts it back as it was.
        using var patch = new JsonPatchBuilder();
        patch.Add("/spec/syncPolicy/automated", saved);
        await _api.PatchAsync<ArgoCdApplication>(Namespace, Application, patch.Build(), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync() => await ResumeAsync().ConfigureAwait(false);
}

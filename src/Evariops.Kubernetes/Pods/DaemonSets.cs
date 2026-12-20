using System.Collections.Concurrent;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Pods;

/// <summary>Whether a pod, or its node, is on its way out (PLAN L8b, from spdk).</summary>
public static class PodLifecycle
{
    /// <summary>What a kubelet's <c>Ready</c> condition says from the start of its node's graceful shutdown.</summary>
    public const string KubeletShutdownMessage = "node is shutting down";

    /// <summary>
    /// Whether a pod leaves: deleted (an eviction, a drain, a rollout), ended, or marked for a disruption
    /// (<c>DisruptionTarget</c>, set before an eviction or a preemption deletes it).
    /// </summary>
    /// <param name="pod">The pod.</param>
    /// <returns>Whether it leaves.</returns>
    public static bool IsLeaving(V1Pod pod)
    {
        ArgumentNullException.ThrowIfNull(pod);
        if (pod.Metadata?.DeletionTimestamp is not null || pod.Status?.Phase is "Failed" or "Succeeded")
        {
            return true;
        }
        foreach (V1PodCondition condition in pod.Status?.Conditions ?? [])
        {
            if (condition is { Type: "DisruptionTarget", Status: "True" })
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// When the node's graceful shutdown started, as its kubelet says in its <c>Ready</c> condition, before it stops a
    /// pod; <see langword="null"/> when it does not shut down. A condition older than <paramref name="since"/> (the
    /// process's start, as a rule) is a previous boot's: the Node keeps it until its new kubelet posts its status.
    /// </summary>
    /// <param name="node">The node.</param>
    /// <param name="since">The oldest shutdown that counts.</param>
    /// <returns>When it started, or <see langword="null"/>.</returns>
    public static DateTimeOffset? ShutdownSince(V1Node? node, DateTimeOffset since)
    {
        foreach (V1NodeCondition condition in node?.Status?.Conditions ?? [])
        {
            if (condition is { Type: "Ready", Status: "False", Message: { } message, LastTransitionTime: { } at }
                && message.Contains(KubeletShutdownMessage, StringComparison.Ordinal)
                && ((DateTimeOffset)at).AddSeconds(1) > since)
            {
                return at;
            }
        }
        return null;
    }
}

/// <summary>
/// Which pods run their DaemonSet's current revision, by the DaemonSet controller's own rule (PLAN L8b, from spdk): the
/// pod's <c>controller-revision-hash</c> is the one of the DaemonSet's highest-numbered ControllerRevision. The revision
/// of a DaemonSet is kept by its uid and generation, once the controller has observed that generation: a new template
/// moves the generation, and the controller writes its revision only then.
/// </summary>
public sealed class DaemonSetRevisions
{
    /// <summary>The label of a pod and of a ControllerRevision that names the revision.</summary>
    public const string HashLabel = "controller-revision-hash";

    private readonly KubernetesApi _api;
    private readonly ConcurrentDictionary<string, (long Generation, string Hash)> _latest = new(StringComparer.Ordinal);

    /// <summary>The revisions, read through a client.</summary>
    /// <param name="api">A client with the right to list ControllerRevisions.</param>
    public DaemonSetRevisions(KubernetesApi api)
    {
        ArgumentNullException.ThrowIfNull(api);
        _api = api;
    }

    /// <summary>The DaemonSet's current revision; <see langword="null"/> while it is not known (its controller has not written it yet).</summary>
    /// <param name="daemonSet">The DaemonSet, as read.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The revision's hash, or <see langword="null"/>.</returns>
    public async ValueTask<string?> CurrentAsync(V1DaemonSet daemonSet, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(daemonSet);
        if (daemonSet.Metadata is not { Uid: { } uid, Generation: { } generation, Namespace: { } ns })
        {
            return null;
        }
        if (_latest.TryGetValue(uid, out (long Generation, string Hash) known) && known.Generation == generation)
        {
            return known.Hash;
        }
        var selector = new List<string>();
        foreach (KeyValuePair<string, string> label in daemonSet.Spec?.Selector?.MatchLabels ?? [])
        {
            selector.Add(label.Key + "=" + label.Value);
        }
        KubernetesList<V1ControllerRevision> revisions = await _api.ListAllAsync<V1ControllerRevision>(ns,
            new ListOptions { LabelSelector = string.Join(',', selector) }, cancellationToken).ConfigureAwait(false);
        V1ControllerRevision? latest = null;
        foreach (V1ControllerRevision revision in revisions.Items)
        {
            if (OwnedBy(revision, uid) && (latest is null || revision.Revision > latest.Revision))
            {
                latest = revision;
            }
        }
        string? hash = latest?.Metadata?.Labels?.GetValueOrDefault(HashLabel);
        if (hash is not null && daemonSet.Status?.ObservedGeneration is { } observed && observed >= generation)
        {
            _latest[uid] = (generation, hash);
        }
        return hash;
    }

    /// <summary>Whether a pod runs its DaemonSet's current revision; anything not established reads as not current.</summary>
    /// <param name="pod">The pod.</param>
    /// <param name="daemonSet">Its DaemonSet, as read.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Whether it is current.</returns>
    public async ValueTask<bool> IsCurrentAsync(V1Pod pod, V1DaemonSet daemonSet, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pod);
        ArgumentNullException.ThrowIfNull(daemonSet);
        if (daemonSet.Metadata?.Uid is not { } uid || !OwnedBy(pod, uid) || pod.Metadata?.Labels?.GetValueOrDefault(HashLabel) is not { } podHash)
        {
            return false;
        }
        return await CurrentAsync(daemonSet, cancellationToken).ConfigureAwait(false) is { } current && string.Equals(podHash, current, StringComparison.Ordinal);
    }

    private static bool OwnedBy(IKubernetesObject child, string uid)
    {
        foreach (V1OwnerReference owner in child.Metadata?.OwnerReferences ?? [])
        {
            if (owner.Uid == uid)
            {
                return true;
            }
        }
        return false;
    }
}

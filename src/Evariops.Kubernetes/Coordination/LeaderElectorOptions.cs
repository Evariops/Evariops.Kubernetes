namespace Evariops.Kubernetes.Coordination;

/// <summary>
/// The lease a <see cref="LeaderElector"/> contends for, and its timing. The lease's name and namespace, the identity and
/// every label come from the application (PLAN §3.1, F2): the library has no default name of its own.
/// </summary>
public sealed record LeaderElectorOptions
{
    /// <summary>The name of the <c>coordination.k8s.io/v1</c> Lease.</summary>
    public required string LeaseName { get; init; }

    /// <summary>The namespace of the Lease.</summary>
    public required string Namespace { get; init; }

    /// <summary>
    /// The identity this process holds the lease under: its pod's incarnation, <c>{name}_{uid}</c>
    /// (<see cref="Pods.PodIdentity.Incarnation"/>), as a rule. A container restarted in its pod keeps it, and takes the
    /// lease its previous process held at once, as a new term, instead of waiting for it to expire: the kubelet starts a
    /// container once the previous one has stopped. Two live processes must never share one. A pod's name alone is
    /// shared by a StatefulSet's pod and the one recreated after it on another node, which may still run when the first
    /// was deleted by force: the new one would lead beside it.
    /// </summary>
    public required string Identity { get; init; }

    /// <summary>
    /// When this process began. A lease held under <see cref="Identity"/> is taken at once only when it was renewed before:
    /// renewed since, another process holds it under the same identity, and it is waited out like any holder. Default:
    /// when the elector is created.
    /// </summary>
    public DateTimeOffset? IncarnationStartedAt { get; init; }

    /// <summary>
    /// How long a holder may go silent before a candidate takes the lease, measured by each candidate on its own clock
    /// from the last change it observed. Written in whole seconds into the lease. Default: 15 s.
    /// </summary>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The largest difference allowed between the clocks of two candidates over a lease duration: a drift, a paused
    /// virtual machine. Taken twice from the lease duration to give the <see cref="RenewDeadline"/>. Default: 2 s.
    /// </summary>
    public TimeSpan ClockSkewMargin { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How often the leader renews, and a candidate tries again. Default: 2 s.
    /// </summary>
    public TimeSpan RetryPeriod { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long the work done under the leadership may go on once <see cref="ILeadership.LeadershipEnded"/> is cancelled,
    /// until it has stopped: the time it takes to watch its token. Default: 1 s.
    /// </summary>
    public TimeSpan ExitDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long after its last renewal the leader keeps leading: <see cref="LeaseDuration"/> less twice
    /// <see cref="ClockSkewMargin"/>, on this process's monotonic clock, from the instant taken before the renewal was
    /// sent. A candidate takes the lease a lease duration after it saw that renewal, so the leader stops first.
    /// </summary>
    public TimeSpan RenewDeadline => LeaseDuration - ClockSkewMargin - ClockSkewMargin;

    /// <summary>The labels of the lease, when this process creates it; none by default.</summary>
    public IReadOnlyDictionary<string, string>? LeaseLabels { get; init; }

    /// <summary>
    /// A label this process puts on its own pod while it leads, so that a Service routes to the leader by label: off by
    /// default (PLAN §3.1, F3).
    /// </summary>
    public LeaderPodLabel? PodLabel { get; init; }
}

/// <summary>
/// The label a leader puts on its own pod (<c>"true"</c>) and takes off when it stops leading. The process takes it off
/// at startup too, before it is a candidate, so that a container restarted in the same pod does not keep a label its
/// previous process left. Needs the right to patch the pod.
/// </summary>
/// <param name="Namespace">The pod's namespace.</param>
/// <param name="PodName">The pod's name.</param>
/// <param name="Key">The label's key, the application's: <c>example.com/leader</c>.</param>
public sealed record LeaderPodLabel(string Namespace, string PodName, string Key);

/// <summary>
/// The timing rule of a lease (PLAN L3, from mssql-operator): a leader that loses its lease must have stopped acting
/// before anyone else can take it.
/// </summary>
public static class LeaseTiming
{
    /// <summary>
    /// Refuses a timing where a leader that lost its lease may still act once another has taken it: it notices the loss at
    /// the latest <paramref name="renewDeadline"/> + <paramref name="retryPeriod"/> after its last renewal, and needs
    /// <paramref name="exitDelay"/> to stop; another candidate takes the lease <paramref name="leaseDuration"/> after
    /// that renewal.
    /// </summary>
    /// <param name="lease">The lease's name, for the message.</param>
    /// <param name="leaseDuration">The lease duration.</param>
    /// <param name="renewDeadline">The renew deadline.</param>
    /// <param name="retryPeriod">The retry period.</param>
    /// <param name="exitDelay">The time the work needs to stop.</param>
    /// <exception cref="ArgumentException">The sum does not stay strictly below the lease duration.</exception>
    public static void EnsureSafe(string lease, TimeSpan leaseDuration, TimeSpan renewDeadline, TimeSpan retryPeriod, TimeSpan exitDelay)
    {
        TimeSpan worst = exitDelay + renewDeadline + retryPeriod;
        if (worst >= leaseDuration)
        {
            throw new ArgumentException(
                $"Lease {lease}: exit delay ({exitDelay.TotalSeconds:0.###} s) + renew deadline ({renewDeadline.TotalSeconds:0.###} s) + " +
                $"retry period ({retryPeriod.TotalSeconds:0.###} s) = {worst.TotalSeconds:0.###} s must stay below the lease duration " +
                $"({leaseDuration.TotalSeconds:0.###} s), or a leader that lost the lease may still act once another has taken it.");
        }
    }
}

/// <summary>
/// This process lost its leadership: another took the lease, it was deleted, or no renewal landed within the renew
/// deadline. The process must stop (PLAN invariant 4): it rejoins as a candidate once restarted.
/// </summary>
public sealed class LeadershipLostException : Exception
{
    /// <summary>Creates the exception.</summary>
    public LeadershipLostException()
        : base("The leadership was lost.")
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">Why.</param>
    public LeadershipLostException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">Why.</param>
    /// <param name="innerException">The cause.</param>
    public LeadershipLostException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

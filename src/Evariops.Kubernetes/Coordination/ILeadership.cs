namespace Evariops.Kubernetes.Coordination;

/// <summary>
/// The leadership of this process, as the code that acts under it sees it: <see cref="LeaderElector"/> in production,
/// <c>FakeLeadership</c> in tests.
/// </summary>
public interface ILeadership
{
    /// <summary>
    /// Whether this process leads now: it holds the lease, and renewed it within its renew deadline. It turns false at
    /// the deadline itself, between two renewals too.
    /// </summary>
    bool IsLeader { get; }

    /// <summary>The fencing token of this leadership; <see langword="null"/> while this process does not lead.</summary>
    LeadershipTerm? Term { get; }

    /// <summary>When this process started to lead, on its clock; <see langword="null"/> while it does not lead.</summary>
    DateTimeOffset? LeaderSince { get; }

    /// <summary>
    /// Cancelled once this process stops leading: it lost the lease, missed its renew deadline, or stopped. Work done
    /// under the leadership watches it.
    /// </summary>
    CancellationToken LeadershipEnded { get; }

    /// <summary>Waits until this process leads.</summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>
    /// A task that completes once this process leads, at once if it does already. It stays pending, until cancelled, for
    /// a process that led and cannot lead again: a <see cref="LeaderElector"/> leads once.
    /// </returns>
    Task WaitForLeadershipAsync(CancellationToken cancellationToken = default);
}

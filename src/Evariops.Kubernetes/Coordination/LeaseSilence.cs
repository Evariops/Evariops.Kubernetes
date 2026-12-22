using System.Collections.Concurrent;

namespace Evariops.Kubernetes.Coordination;

/// <summary>
/// How long a lease has gone unchanged, as this process saw it: on its own monotonic clock, from the last change of the
/// lease's <c>resourceVersion</c> it observed, or from its first sighting (PLAN L3). A holder has expired once its
/// silence reaches the lease's duration.
/// </summary>
/// <remarks>
/// The holder's <c>renewTime</c> is never compared with this process's clock: it was written by another machine's
/// clock, which a skew, a paused virtual machine or an NTP step moves. A lease seen for the first time is waited a full
/// duration, whatever its <c>renewTime</c> says. client-go judges a lease the same way, from the instant it observed
/// the record change.
/// </remarks>
/// <param name="time">The clock the silences are measured on.</param>
public sealed class LeaseSilence(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, Seen> _seen = new(StringComparer.Ordinal);

    private readonly record struct Seen(string Version, long Since);

    /// <summary>The number of leases observed.</summary>
    public int Count => _seen.Count;

    /// <summary>Records the version a read returned, and answers the lease's silence: since its version last changed here, or since it was first seen.</summary>
    /// <param name="lease">The lease's name, or any key that names it in this process.</param>
    /// <param name="version">The <c>resourceVersion</c> the read returned.</param>
    /// <returns>The silence.</returns>
    public TimeSpan Observe(string lease, string? version)
    {
        ArgumentNullException.ThrowIfNull(lease);
        long now = time.GetTimestamp();
        Seen seen = _seen.AddOrUpdate(
            lease,
            static (_, state) => new Seen(state.Version, state.Now),
            static (_, current, state) => current.Version == state.Version ? current : new Seen(state.Version, state.Now),
            (Version: version ?? "", Now: now));
        return time.GetElapsedTime(seen.Since, now);
    }

    /// <summary>Records the observation, and answers whether the holder has been silent for <paramref name="duration"/>.</summary>
    /// <param name="lease">The lease's name.</param>
    /// <param name="version">The <c>resourceVersion</c> the read returned.</param>
    /// <param name="duration">The lease's duration.</param>
    /// <returns>Whether the holder has expired.</returns>
    public bool Expired(string lease, string? version, TimeSpan duration) => Observe(lease, version) >= duration;

    /// <summary>
    /// The lease's silence as last observed, recording nothing: <see langword="null"/> unless its last observation was of
    /// <paramref name="version"/>. A reader holding an older read asks without moving the measure back.
    /// </summary>
    /// <param name="lease">The lease's name.</param>
    /// <param name="version">The version the reader holds.</param>
    /// <returns>The silence, or <see langword="null"/>.</returns>
    public TimeSpan? SilenceAt(string lease, string? version)
        => _seen.TryGetValue(lease, out Seen seen) && seen.Version == (version ?? "") ? time.GetElapsedTime(seen.Since) : null;

    /// <summary>Forgets a lease that was taken, released or deleted.</summary>
    /// <param name="lease">The lease's name.</param>
    public void Forget(string lease) => _seen.TryRemove(lease, out _);
}

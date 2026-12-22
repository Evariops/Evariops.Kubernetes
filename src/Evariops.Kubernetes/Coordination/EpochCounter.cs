using System.Net;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Coordination;

/// <summary>
/// A counter that only grows, kept in the <c>spec.leaseTransitions</c> of a Lease and moved by compare-and-swap under
/// its <c>resourceVersion</c> (PLAN L3, from mssql-operator's operator epoch). Each leadership takes a new value,
/// strictly greater than every value seen: in the counter, and in what the caller found stamped elsewhere. A leader that
/// was paused and comes back carries an older value, which its receivers refuse.
/// </summary>
/// <remarks>The lease's name and namespace come from the application (PLAN §3.1, F2). The lease has no holder.</remarks>
public sealed class EpochCounter
{
    private const int MaxAttempts = 5;

    private readonly KubernetesApi _api;
    private readonly KubernetesLog _log;
    private long _current;

    /// <summary>Creates the counter; nothing is read or written before <see cref="AdvanceAsync"/>.</summary>
    /// <param name="api">The client.</param>
    /// <param name="ns">The namespace of the lease.</param>
    /// <param name="leaseName">The name of the lease.</param>
    public EpochCounter(KubernetesApi api, string ns, string leaseName)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentException.ThrowIfNullOrEmpty(ns);
        ArgumentException.ThrowIfNullOrEmpty(leaseName);
        _api = api.Unthrottled(); // a lease does not wait behind the reads of a busy pass
        Namespace = ns;
        LeaseName = leaseName;
        _log = new KubernetesLog(api.Options.Log, "Evariops.Kubernetes.Coordination");
    }

    /// <summary>The namespace of the lease.</summary>
    public string Namespace { get; }

    /// <summary>The name of the lease.</summary>
    public string LeaseName { get; }

    /// <summary>The value this process took last; 0 before.</summary>
    public long Current => Interlocked.Read(ref _current);

    /// <summary>
    /// Takes a new value: one more than the greater of the counter and <paramref name="seen"/>. A write that loses the
    /// race to another, fails on the server's side or loses its answer is read again and tried again, five times at most: a value whose write
    /// landed without its answer is skipped, which costs nothing to a counter that only grows.
    /// </summary>
    /// <param name="seen">The highest value the caller found stamped elsewhere; 0 when none.</param>
    /// <param name="cancellationToken">Cancels the advance.</param>
    /// <returns>The value taken.</returns>
    /// <exception cref="KubernetesTransportException">The API server gave no answer, five times in a row for a write.</exception>
    /// <exception cref="KubernetesConflictException">Other writers moved the counter five times in a row.</exception>
    /// <exception cref="InvalidOperationException">The counter would exceed the lease's 32-bit field.</exception>
    public async ValueTask<long> AdvanceAsync(long seen = 0, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(seen);
        for (int attempt = 1; ; attempt++)
        {
            V1Lease? lease = await _api.GetAsync<V1Lease>(Namespace, LeaseName, cancellationToken).ConfigureAwait(false);
            long counter = lease?.Spec?.LeaseTransitions ?? 0;
            long next = Math.Max(counter, seen) + 1;
            if (next > int.MaxValue)
            {
                throw new InvalidOperationException($"The counter of the lease {Namespace}/{LeaseName} would exceed {int.MaxValue}.");
            }
            try
            {
                if (lease is null)
                {
                    var created = new V1Lease
                    {
                        Metadata = new V1ObjectMeta { Name = LeaseName, Namespace = Namespace },
                        Spec = new V1LeaseSpec { LeaseTransitions = (int)next },
                    };
                    if (await _api.CreateIfAbsentAsync(created, null, cancellationToken).ConfigureAwait(false) is null)
                    {
                        throw new KubernetesConflictException($"The lease {Namespace}/{LeaseName} was created by another meanwhile.");
                    }
                }
                else
                {
                    (lease.Spec ??= new V1LeaseSpec()).LeaseTransitions = (int)next;
                    await _api.ReplaceAsync(lease, null, cancellationToken).ConfigureAwait(false);
                }
                Interlocked.Exchange(ref _current, next);
                _log.Information($"The counter of {Namespace}/{LeaseName} is now {next}.");
                return next;
            }
            catch (KubernetesException exception) when (attempt < MaxAttempts && exception is KubernetesTransportException or KubernetesApiException { StatusCode: >= HttpStatusCode.InternalServerError })
            {
                _log.Debug($"The write of the counter of {Namespace}/{LeaseName} failed, or got no answer (attempt {attempt}: {exception.Message}); reading it again.");
                await Task.Delay(Backoff.Delay(attempt, TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(1)), _api.Options.TimeProvider, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (attempt < MaxAttempts && exception is KubernetesConflictException or KubernetesApiException { IsConflict: true })
            {
                _log.Debug($"The counter of {Namespace}/{LeaseName} moved under this process (attempt {attempt}); reading it again.");
            }
            catch (KubernetesApiException exception) when (exception.IsConflict)
            {
                throw new KubernetesConflictException($"The counter of {Namespace}/{LeaseName} moved under this process {MaxAttempts} times in a row.", exception);
            }
        }
    }
}

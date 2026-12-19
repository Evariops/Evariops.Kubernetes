using System.Globalization;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Coordination;

/// <summary>The annotation an <see cref="OperationLock"/> lives in, and how long it lasts.</summary>
public sealed record OperationLockOptions
{
    /// <summary>The annotation's key, the application's: <c>example.com/operation-in-progress</c> (PLAN §3.1, F2).</summary>
    public required string Annotation { get; init; }

    /// <summary>How long a lock lasts without being taken again: a holder that crashed leaves it behind. Default: 10 min.</summary>
    public TimeSpan Ttl { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>The conflicts in a row an acquisition or a release absorbs before it gives up. Default: 5.</summary>
    public int MaxConflicts { get; init; } = 5;
}

/// <summary>Who holds an <see cref="OperationLock"/>, for what, since when.</summary>
/// <param name="Operation">The operation: <c>rolling-update</c>.</param>
/// <param name="Owner">Who does it: a controller, a pod.</param>
/// <param name="AcquiredAt">When it was taken, on the holder's clock.</param>
public readonly record struct OperationLockHolder(string Operation, string Owner, DateTimeOffset AcquiredAt);

/// <summary>What an acquisition did.</summary>
/// <typeparam name="T">The resource.</typeparam>
/// <param name="Acquired">Whether this owner holds the lock now.</param>
/// <param name="Resource">The object as written, or as last read when the lock is another's.</param>
/// <param name="Holder">Who holds the lock now.</param>
public readonly record struct OperationLockResult<T>(bool Acquired, T Resource, OperationLockHolder? Holder);

/// <summary>
/// A lock on one object, in one of its annotations, that coordinates the loops of an operator (PLAN L3, from
/// Garnet.Operator): <c>{operation}:{owner}:{time}</c>, with a time to live.
/// </summary>
/// <remarks>
/// <para>Taking the lock is a test and a set in one write: the decision is made on the object as read, and the
/// annotation written by a merge patch under that object's <c>resourceVersion</c>. A writer that changed the object
/// meanwhile makes it fail with a 409, the object is read again and the decision made again. Without the precondition,
/// two loops could each see the lock free and both take it (GA-9).</para>
/// <para>The time to live compares the holder's clock with this process's: it is meant for minutes, not seconds.</para>
/// </remarks>
public sealed class OperationLock
{
    private readonly KubernetesApi _api;
    private readonly TimeProvider _time;

    /// <summary>Creates the lock's rules; nothing is read or written here.</summary>
    /// <param name="api">The client.</param>
    /// <param name="options">The annotation and the time to live.</param>
    public OperationLock(KubernetesApi api, OperationLockOptions options)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.Annotation, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Ttl, TimeSpan.Zero, nameof(options));
        _api = api;
        _time = api.Options.TimeProvider;
        Options = options;
    }

    /// <summary>The annotation and the time to live.</summary>
    public OperationLockOptions Options { get; }

    /// <summary>The lock an object carries, expired or not; <see langword="null"/> when it carries none, or one that does not read.</summary>
    /// <param name="resource">The object.</param>
    /// <returns>The holder, or <see langword="null"/>.</returns>
    public OperationLockHolder? Read(IKubernetesObject resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (resource.Metadata?.Annotations?.TryGetValue(Options.Annotation, out string? raw) != true || string.IsNullOrEmpty(raw))
        {
            return null;
        }
        // The time holds ':' itself: the first two separate the operation and the owner.
        int first = raw.IndexOf(':');
        int second = first < 0 ? -1 : raw.IndexOf(':', first + 1);
        if (first <= 0 || second <= first + 1
            || !DateTimeOffset.TryParse(raw.AsSpan(second + 1), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset at))
        {
            return null;
        }
        return new OperationLockHolder(raw[..first], raw[(first + 1)..second], at);
    }

    /// <summary>Whether an object carries a lock that has not expired.</summary>
    /// <param name="resource">The object.</param>
    /// <param name="holder">Who holds it.</param>
    /// <returns>Whether the lock is active.</returns>
    public bool IsActive(IKubernetesObject resource, out OperationLockHolder holder)
    {
        if (Read(resource) is { } found && _time.GetUtcNow() - found.AcquiredAt < Options.Ttl)
        {
            holder = found;
            return true;
        }
        holder = default;
        return false;
    }

    /// <summary>
    /// Takes the lock, or takes it again to refresh its time to live. An active lock of another operation or another
    /// owner refuses it, unless <paramref name="preempt"/>: which operation wins is the caller's decision, never the order
    /// of the writes.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="resource">The object, as read: its <c>resourceVersion</c> guards the write.</param>
    /// <param name="operation">The operation; without ':'.</param>
    /// <param name="owner">Who does it; without ':'.</param>
    /// <param name="preempt">Takes the lock even from another active holder.</param>
    /// <param name="cancellationToken">Cancels the acquisition.</param>
    /// <returns>Whether the lock was taken, and the object.</returns>
    /// <exception cref="KubernetesConflictException">The object changed under each try.</exception>
    public async ValueTask<OperationLockResult<T>> AcquireAsync<T>(T resource, string operation, string owner, bool preempt = false, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(resource);
        Check(operation, nameof(operation));
        Check(owner, nameof(owner));
        T current = resource;
        for (int attempt = 0; ; attempt++)
        {
            if (!preempt && IsActive(current, out OperationLockHolder held) && (held.Operation != operation || held.Owner != owner))
            {
                return new OperationLockResult<T>(false, current, held);
            }
            DateTimeOffset now = _time.GetUtcNow();
            string value = operation + ":" + owner + ":" + new KubeTime(now).Value.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            try
            {
                T updated = await _api.PatchAsync<T>(current.Metadata?.Namespace, NameOf(current),
                    MetadataPatch.Annotation(Options.Annotation, value, VersionOf(current)), null, cancellationToken).ConfigureAwait(false);
                return new OperationLockResult<T>(true, updated, Read(updated));
            }
            catch (KubernetesApiException exception) when (exception.IsConflict)
            {
                current = await ReadAgainAsync(current, attempt, exception, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Takes the lock off, if <paramref name="owner"/> holds it; another's lock stays.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="resource">The object, as read.</param>
    /// <param name="owner">The owner that took it.</param>
    /// <param name="cancellationToken">Cancels the release.</param>
    /// <returns>The object, as written or as last read.</returns>
    public async ValueTask<T> ReleaseAsync<T>(T resource, string owner, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(resource);
        Check(owner, nameof(owner));
        T current = resource;
        for (int attempt = 0; ; attempt++)
        {
            if (Read(current) is not { } held || held.Owner != owner)
            {
                return current;
            }
            try
            {
                return await _api.PatchAsync<T>(current.Metadata?.Namespace, NameOf(current),
                    MetadataPatch.Annotation(Options.Annotation, null, VersionOf(current)), null, cancellationToken).ConfigureAwait(false);
            }
            catch (KubernetesApiException exception) when (exception.IsConflict)
            {
                current = await ReadAgainAsync(current, attempt, exception, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async ValueTask<T> ReadAgainAsync<T>(T current, int attempt, KubernetesApiException conflict, CancellationToken cancellationToken)
        where T : class, IKubernetesResource<T>
    {
        if (attempt + 1 >= Options.MaxConflicts)
        {
            throw new KubernetesConflictException($"{T.Descriptor.Kind} {current.Metadata?.Namespace}/{NameOf(current)} changed under {Options.MaxConflicts} tries of its lock.", conflict);
        }
        return await _api.GetAsync<T>(current.Metadata?.Namespace, NameOf(current), cancellationToken).ConfigureAwait(false)
            ?? throw new KubernetesApiException($"{T.Descriptor.Kind} {current.Metadata?.Namespace}/{NameOf(current)} was deleted.",
                System.Net.HttpStatusCode.NotFound, new V1Status { Reason = "NotFound", Code = 404 });
    }

    private static string NameOf(IKubernetesObject resource)
        => resource.Metadata?.Name is { Length: > 0 } name ? name : throw new ArgumentException("The object has no name.", nameof(resource));

    private static string VersionOf(IKubernetesObject resource)
        => resource.Metadata?.ResourceVersion is { Length: > 0 } version
            ? version
            : throw new ArgumentException("The object has no resourceVersion to guard the lock with: pass it as read.", nameof(resource));

    private static void Check(string value, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(value, name);
        if (value.Contains(':', StringComparison.Ordinal))
        {
            throw new ArgumentException("An operation or an owner holds no ':'.", name);
        }
    }
}

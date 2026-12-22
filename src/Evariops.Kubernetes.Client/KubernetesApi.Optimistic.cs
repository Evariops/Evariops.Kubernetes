using Evariops.Kubernetes.Internal;

namespace Evariops.Kubernetes;

public sealed partial class KubernetesApi
{
    /// <summary>The attempts of an optimistic update, when the caller gives none.</summary>
    public const int DefaultOptimisticAttempts = 5;

    /// <summary>
    /// Reads an object, lets <paramref name="mutate"/> change it, and writes the change as a merge patch guarded by the
    /// version it read (PLAN L1.2): the API server refuses it with 409 if the object changed meanwhile, and the whole
    /// cycle starts again from a fresh read, up to <paramref name="maxAttempts"/> times. A change that changes nothing
    /// is not written. What the model does not know stays as stored, in the items of a list that changes too. When the
    /// resource has a status subresource, changes to <c>status</c> are not sent: use
    /// <see cref="OptimisticUpdateStatusAsync"/>.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="ns">The namespace; <see langword="null"/> for a cluster-scoped resource.</param>
    /// <param name="name">The object's name.</param>
    /// <param name="mutate">Changes the object; called again on each attempt, with the object as read then.</param>
    /// <param name="options">The field manager and dry run.</param>
    /// <param name="maxAttempts">How many times to read and write before giving up.</param>
    /// <param name="cancellationToken">Cancels the requests.</param>
    /// <returns>The object as stored; the object as read when nothing changed; <see langword="null"/> when it does not exist.</returns>
    /// <exception cref="KubernetesConflictException">Every attempt met a conflict.</exception>
    /// <exception cref="KubernetesApiException">The API server refused the change for another reason, validation for one.</exception>
    public ValueTask<T?> OptimisticUpdateAsync<T>(string? ns, string name, Action<T> mutate, WriteOptions? options = null,
        int maxAttempts = DefaultOptimisticAttempts, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
        => OptimisticCoreAsync(ns, name, mutate, (T.Descriptor.Subresources & ResourceSubresources.Status) != 0 ? MergeScope.WithoutStatus : MergeScope.All,
            null, options, maxAttempts, cancellationToken);

    /// <summary>
    /// <see cref="OptimisticUpdateAsync"/> for the status subresource: only the changes to <c>status</c> are sent, to
    /// <c>/status</c>, under the same guard.
    /// </summary>
    /// <typeparam name="T">The resource, with a status subresource.</typeparam>
    /// <param name="ns">The namespace; <see langword="null"/> for a cluster-scoped resource.</param>
    /// <param name="name">The object's name.</param>
    /// <param name="mutate">Changes the object's status; called again on each attempt.</param>
    /// <param name="options">The field manager and dry run.</param>
    /// <param name="maxAttempts">How many times to read and write before giving up.</param>
    /// <param name="cancellationToken">Cancels the requests.</param>
    /// <returns>The object as stored; the object as read when nothing changed; <see langword="null"/> when it does not exist.</returns>
    /// <exception cref="KubernetesConflictException">Every attempt met a conflict.</exception>
    public ValueTask<T?> OptimisticUpdateStatusAsync<T>(string? ns, string name, Action<T> mutate, WriteOptions? options = null,
        int maxAttempts = DefaultOptimisticAttempts, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
        => OptimisticCoreAsync(ns, name, mutate, MergeScope.StatusOnly, "status", options, maxAttempts, cancellationToken);

    /// <summary>
    /// Reads an object, lets <paramref name="build"/> write a JSON patch for it, whose <c>test</c> operations hold the
    /// values the patch relies on, and sends it. A conflict (409), or a patch that no longer applies to the object (422
    /// with no cause: a failed <c>test</c>, a missing path), starts again from a fresh read with a fresh patch. A
    /// validation error (422 with its causes) is thrown at once.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="ns">The namespace; <see langword="null"/> for a cluster-scoped resource.</param>
    /// <param name="name">The object's name.</param>
    /// <param name="build">Writes the patch for the object as read; leaves the builder empty when there is nothing to do.
    /// The client owns the builder: it sends and releases it.</param>
    /// <param name="options">The field manager and dry run.</param>
    /// <param name="maxAttempts">How many times to read and write before giving up.</param>
    /// <param name="cancellationToken">Cancels the requests.</param>
    /// <returns>The object as stored; the object as read when there was nothing to do; <see langword="null"/> when it does not exist.</returns>
    /// <exception cref="KubernetesConflictException">Every attempt met a conflict or a patch that no longer applied.</exception>
    public async ValueTask<T?> OptimisticPatchAsync<T>(string? ns, string name, Action<T, JsonPatchBuilder> build, WriteOptions? options = null,
        int maxAttempts = DefaultOptimisticAttempts, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        KubernetesApiException? last = null;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            await ConflictDelayAsync(attempt, cancellationToken).ConfigureAwait(false);
            T? current = await GetAsync<T>(ns, name, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                return null;
            }
            using var patch = new JsonPatchBuilder();
            build(current, patch);
            if (patch.IsEmpty)
            {
                return current;
            }
            try
            {
                return await PatchAsync<T>(ns, name, patch.Written(), options, cancellationToken).ConfigureAwait(false);
            }
            catch (KubernetesApiException exception) when (exception.IsConflict || exception.IsPatchNotApplicable)
            {
                last = exception;
                _log.Debug($"PATCH {T.Descriptor} {ns}/{name}: {(int)exception.StatusCode} on attempt {attempt + 1}, reading it again.");
            }
        }
        throw new KubernetesConflictException(T.Descriptor, ns, name, maxAttempts, last!);
    }

    private async ValueTask<T?> OptimisticCoreAsync<T>(string? ns, string name, Action<T> mutate, MergeScope scope, string? subresource,
        WriteOptions? options, int maxAttempts, CancellationToken cancellationToken)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(mutate);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        KubernetesApiException? last = null;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            await ConflictDelayAsync(attempt, cancellationToken).ConfigureAwait(false);
            T current;
            KubernetesPatch? patch;
            using (PooledBody? body = await ReadObjectAsync<T>(ns, name, cancellationToken).ConfigureAwait(false))
            {
                if (body is not { } stored)
                {
                    return null;
                }
                current = JsonCodec.Deserialize<T>(stored.Span);
                string version = current.Metadata?.ResourceVersion
                    ?? throw new InvalidOperationException($"{T.Descriptor} {ns}/{name} came back without a resourceVersion.");
                using var before = new PooledBufferWriter();
                JsonCodec.Serialize(current, before); // the state as read, captured before the change
                mutate(current);
                using var after = new PooledBufferWriter();
                JsonCodec.Serialize(current, after);
                patch = MergePatch.Diff(before.WrittenSpan, after.WrittenSpan, scope, version, stored.Span);
            }
            if (patch is not { } guarded)
            {
                _log.Debug($"{T.Descriptor} {ns}/{name} is already as wanted: nothing written.");
                return current;
            }
            try
            {
                return await PatchCoreAsync<T>(ns, name, subresource, guarded, options, false, cancellationToken).ConfigureAwait(false);
            }
            catch (KubernetesApiException exception) when (exception.IsConflict)
            {
                last = exception;
                _log.Debug($"PATCH {T.Descriptor} {ns}/{name}: 409 on attempt {attempt + 1}, reading it again.");
            }
        }
        throw new KubernetesConflictException(T.Descriptor, ns, name, maxAttempts, last!);
    }

    // The first attempt goes at once; the next ones wait a little, jittered, so that two writers that keep meeting stop
    // meeting.
    private ValueTask ConflictDelayAsync(int attempt, CancellationToken cancellationToken)
        => attempt == 0
            ? default
            : new ValueTask(Task.Delay(Backoff.Delay(attempt - 1, TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(1)), Options.TimeProvider, cancellationToken));
}

/// <summary>An optimistic update gave up: every attempt met a write that came first.</summary>
public sealed class KubernetesConflictException : KubernetesException
{
    /// <summary>An empty exception.</summary>
    public KubernetesConflictException()
    {
    }

    /// <summary>An exception with a message.</summary>
    /// <param name="message">The message.</param>
    public KubernetesConflictException(string message)
        : base(message)
    {
    }

    /// <summary>An exception with a message and its cause.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The last conflict.</param>
    public KubernetesConflictException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    internal KubernetesConflictException(ResourceDescriptor descriptor, string? ns, string name, int attempts, KubernetesApiException last)
        : base($"{descriptor} {(ns is null ? name : ns + "/" + name)} kept changing: {attempts} attempts met a conflict.", last)
        => Attempts = attempts;

    /// <summary>How many times the update was tried.</summary>
    public int Attempts { get; }
}

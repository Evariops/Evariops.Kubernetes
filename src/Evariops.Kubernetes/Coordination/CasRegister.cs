using Evariops.Kubernetes.Internal;

namespace Evariops.Kubernetes.Coordination;

/// <summary>How a <see cref="CasRegister{TResource, TValue}"/> finds its value in an object, writes it, and numbers it.</summary>
/// <typeparam name="TResource">The object the value lives in.</typeparam>
/// <typeparam name="TValue">The value.</typeparam>
public interface ICasRegisterCodec<TResource, TValue>
{
    /// <summary>The value an object holds.</summary>
    /// <param name="resource">The object, as read.</param>
    /// <returns>The value.</returns>
    /// <exception cref="InvalidDataException">The object holds no value, or one that cannot be read.</exception>
    TValue Read(TResource resource);

    /// <summary>Writes a value into an object: a copy of the one read, whose other fields are kept.</summary>
    /// <param name="resource">The copy.</param>
    /// <param name="value">The value.</param>
    void Write(TResource resource, TValue value);

    /// <summary>The revision of a value: a replace writes the revision after the one it read, and only that one.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The revision.</returns>
    long RevisionOf(TValue value);
}

/// <summary>What a replace did: whether it wrote, and the value the register holds now.</summary>
/// <typeparam name="TValue">The value.</typeparam>
/// <param name="Written">Whether the replace wrote its value.</param>
/// <param name="Current">The value the register holds: the one written, or the newer one that refused it.</param>
public readonly record struct CasResult<TValue>(bool Written, TValue Current);

/// <summary>
/// A compare-and-swap register in one object of the API (PLAN L3, from object-line's anchor): a value with a revision,
/// replaced only by the value of the next revision, by a merge patch under the <c>resourceVersion</c> it was read at.
/// </summary>
/// <remarks>
/// <para>The register remembers the object it last read or wrote. In the steady state, where it is the only writer, a
/// replace is one call. A 409 means the object changed: it is read again, and the replace goes out again if the revision
/// still allows it, a label or an annotation having moved the version alone; otherwise it is refused, with the value now
/// current. Conflicts in a row are bounded.</para>
/// <para>A replace without an answer (a timeout, a lost response, a server error) throws: it may or may not have been
/// applied, the register forgets what it remembered, and the caller reads again (PLAN invariant 3).</para>
/// <para>The value lives outside <c>status</c>, which the main resource does not write when it has a status
/// subresource. Thread-safe.</para>
/// </remarks>
/// <typeparam name="TResource">The object the value lives in.</typeparam>
/// <typeparam name="TValue">The value.</typeparam>
public sealed class CasRegister<TResource, TValue>
    where TResource : class, IKubernetesResource<TResource>
{
    private readonly KubernetesApi _api;
    private readonly ICasRegisterCodec<TResource, TValue> _codec;
    private volatile Seen? _last;

    private sealed record Seen(TResource Resource, TValue Value, string Version);

    /// <summary>Creates the register of an object; nothing is read before the first call.</summary>
    /// <param name="api">The client.</param>
    /// <param name="ns">The object's namespace; <see langword="null"/> for a cluster-scoped resource.</param>
    /// <param name="name">The object's name.</param>
    /// <param name="codec">How the value is read, written and numbered.</param>
    /// <param name="maxConflicts">The conflicts in a row a replace absorbs before it gives up.</param>
    public CasRegister(KubernetesApi api, string? ns, string name, ICasRegisterCodec<TResource, TValue> codec, int maxConflicts = 8)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentOutOfRangeException.ThrowIfNegative(maxConflicts);
        _api = api;
        Namespace = ns;
        Name = name;
        _codec = codec;
        MaxConflicts = maxConflicts;
    }

    /// <summary>The object's namespace.</summary>
    public string? Namespace { get; }

    /// <summary>The object's name.</summary>
    public string Name { get; }

    /// <summary>The conflicts in a row a replace absorbs before it gives up.</summary>
    public int MaxConflicts { get; }

    /// <summary>Reads the value, and remembers it.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The value.</returns>
    /// <exception cref="KubernetesApiException">The object does not exist (404), or the API refused the read.</exception>
    /// <exception cref="InvalidDataException">The object holds no readable value.</exception>
    public async ValueTask<TValue> ReadAsync(CancellationToken cancellationToken = default)
        => (await FetchAsync(cancellationToken).ConfigureAwait(false)).Value;

    /// <summary>Writes the value of the next revision: <paramref name="next"/>, whose revision is one more than the value held.</summary>
    /// <param name="next">The value.</param>
    /// <param name="cancellationToken">Cancels the replace.</param>
    /// <returns>Whether it was written, and the value held now.</returns>
    /// <exception cref="KubernetesConflictException">The object changed under more than <see cref="MaxConflicts"/> replaces in a row.</exception>
    /// <exception cref="KubernetesApiException">The object does not exist, or the API refused the replace.</exception>
    public async ValueTask<CasResult<TValue>> ReplaceAsync(TValue next, CancellationToken cancellationToken = default)
    {
        long target = _codec.RevisionOf(next);
        Seen? seen = _last;
        bool fresh = seen is null;
        seen ??= await FetchAsync(cancellationToken).ConfigureAwait(false);
        for (int conflicts = 0; ;)
        {
            if (_codec.RevisionOf(seen.Value) + 1 != target)
            {
                if (fresh)
                {
                    return new CasResult<TValue>(false, seen.Value);
                }
                // What the register remembers may be behind: ask the object.
                seen = await FetchAsync(cancellationToken).ConfigureAwait(false);
                fresh = true;
                continue;
            }
            KubernetesPatch patch = Patch(seen, next);
            try
            {
                TResource written = await _api.PatchAsync<TResource>(Namespace, Name, patch, null, cancellationToken).ConfigureAwait(false);
                _last = written.Metadata?.ResourceVersion is { } version ? new Seen(written, next, version) : null;
                return new CasResult<TValue>(true, next);
            }
            catch (KubernetesApiException exception) when (exception.IsConflict)
            {
                if (++conflicts > MaxConflicts)
                {
                    Forget(seen);
                    throw new KubernetesConflictException($"{T()} {Namespace}/{Name} changed under {MaxConflicts} replaces in a row.", exception);
                }
                seen = await FetchAsync(cancellationToken).ConfigureAwait(false);
                fresh = true;
            }
            catch
            {
                // Applied or not: the next call reads again.
                Forget(seen);
                throw;
            }
        }
    }

    /// <summary>Creates the object, holding its first value.</summary>
    /// <param name="resource">The object, with its name, namespace and first value.</param>
    /// <param name="cancellationToken">Cancels the creation.</param>
    /// <returns><see langword="true"/> when created; <see langword="false"/> when it already exists.</returns>
    public async ValueTask<bool> CreateAsync(TResource resource, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);
        TResource? created = await _api.CreateIfAbsentAsync(resource, null, cancellationToken).ConfigureAwait(false);
        if (created is null)
        {
            return false;
        }
        _last = created.Metadata?.ResourceVersion is { } version ? new Seen(created, _codec.Read(created), version) : null;
        return true;
    }

    private async ValueTask<Seen> FetchAsync(CancellationToken cancellationToken)
    {
        TResource resource = await _api.GetAsync<TResource>(Namespace, Name, cancellationToken).ConfigureAwait(false)
            ?? throw new KubernetesApiException($"{T()} {Namespace}/{Name} does not exist: the register was not created.",
                System.Net.HttpStatusCode.NotFound, new Models.V1Status { Reason = "NotFound", Code = 404 });
        string version = resource.Metadata?.ResourceVersion
            ?? throw new InvalidDataException($"{T()} {Namespace}/{Name} has no resourceVersion.");
        var seen = new Seen(resource, _codec.Read(resource), version);
        _last = seen;
        return seen;
    }

    /// <summary>The merge patch from the object read to a copy of it holding <paramref name="next"/>, under the version read.</summary>
    private KubernetesPatch Patch(Seen seen, TValue next)
    {
        using var before = new PooledBufferWriter(1024);
        JsonCodec.Serialize(seen.Resource, before);
        TResource copy = JsonCodec.Deserialize<TResource>(before.WrittenSpan)
            ?? throw new InvalidDataException($"{T()} {Namespace}/{Name} does not read back.");
        _codec.Write(copy, next);
        using var after = new PooledBufferWriter(1024);
        JsonCodec.Serialize(copy, after);
        return MergePatch.Diff(before.WrittenSpan, after.WrittenSpan, MergeScope.WithoutStatus, seen.Version)
            ?? throw new InvalidOperationException($"The codec wrote nothing into {T()} {Namespace}/{Name}: a value of a new revision must change the object.");
    }

    private void Forget(Seen seen) => Interlocked.CompareExchange(ref _last, null, seen);

    private static string T() => TResource.Descriptor.Kind;
}

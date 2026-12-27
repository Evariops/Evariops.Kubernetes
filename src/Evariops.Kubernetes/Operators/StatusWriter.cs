using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Internal;

namespace Evariops.Kubernetes.Operators;

/// <summary>How a <see cref="StatusWriter{T}"/> compares and writes a status.</summary>
public sealed record StatusWriterOptions
{
    /// <summary>The defaults: a merge patch under the <c>resourceVersion</c> read.</summary>
    public static StatusWriterOptions Default { get; } = new();

    /// <summary>
    /// The members left out of the status's comparison, at any depth, by their JSON name: a measure that moves at each
    /// pass (a heartbeat, a rate) would otherwise make each pass write, and its own write wake it again. They are written
    /// with the rest when something else changed.
    /// </summary>
    public IReadOnlyCollection<string> ExcludedFromHash { get; init; } = [];

    /// <summary>
    /// The members of <c>status</c> another writer owns (spdk-csi's <c>WithoutOthersFields</c>): never written by this
    /// one, whatever its copy holds, and left out of the comparison, so that the other's writes are not taken for a
    /// conflict.
    /// </summary>
    public IReadOnlyCollection<string> OthersFields { get; init; } = [];

    /// <summary>
    /// When set, the status is written by server-side apply under this field manager, the application's (PLAN F2): the
    /// whole status this writer owns is sent, and a member it stops sending is removed. Otherwise it is a merge patch
    /// of what changed, under the <c>resourceVersion</c> read.
    /// </summary>
    public string? FieldManager { get; init; }

    /// <summary>
    /// With server-side apply, takes over the fields another manager owns, as Kubernetes advises a controller to do for
    /// the status it computes (the default). Without it, a field another manager owns is a conflict.
    /// </summary>
    public bool Force { get; init; } = true;
}

/// <summary>What a status write did.</summary>
public enum StatusWrite
{
    /// <summary>The status was the same: nothing was sent.</summary>
    Skipped,

    /// <summary>The status was written.</summary>
    Written,

    /// <summary>Another wrote the status meanwhile, or owns a field of it: the pass should read it again.</summary>
    Conflict,
}

/// <summary>What a status write did, and the resource as it is now.</summary>
/// <typeparam name="T">The resource.</typeparam>
/// <param name="Outcome">What the write did.</param>
/// <param name="Resource">The resource as written, as stored after a conflict, or as given when nothing was sent.</param>
public readonly record struct StatusWriteResult<T>(StatusWrite Outcome, T Resource);

/// <summary>
/// Writes the status of a resource (PLAN L4, from mssql-operator, Garnet.Operator and spdk-csi): skipped when nothing
/// changed, sent as a merge patch of what changed under the <c>resourceVersion</c> read, or by server-side apply, and
/// written again over a 409 only if the stored status is still the one this process wrote last.
/// </summary>
/// <remarks>
/// <para>A status equal to the stored one is not written, nor the one this process wrote last while it is still what is
/// stored: a controller that writes the same status at each pass would wake itself at each write. One that another writer
/// changed since is written again. What the API server stored is compared with what it stored for the last write, not
/// with what was sent: it may default or drop a member. Conditions keep their <c>lastTransitionTime</c> when they
/// do not change (<see cref="Conditions.Set"/>), so that an unchanged status hashes the same.</para>
/// <para>With a merge patch, a 409 means the resource changed since it was read: an annotation, the spec, another status
/// writer. If the stored status is still the one this process wrote last, nobody else wrote it, and the patch goes again
/// over the new version: the pass is not lost. Otherwise the write reports a conflict, and the pass reads again.</para>
/// <para>Server-side apply is guarded by the same <c>resourceVersion</c>, sent in the configuration applied: on
/// <c>/status</c> the API server ignores a <c>uid</c> that is not the object's (checked on 1.36 to 1.38), and the status
/// computed for a deleted resource would go on the one recreated under its name. A 409 is then handled as for a merge
/// patch. A status first written by another field manager, a merge patch of an earlier version for instance, keeps the
/// members that manager owns when this one stops sending them.</para>
/// <para>An apply cannot empty a map or an object of a custom resource: the API server makes a null of it, which the CRD's
/// schema refuses with a 422. One that lost its last entry is therefore left out of what is applied, and goes from the
/// stored status: a model reads a null there, or its default, not an empty map.</para>
/// </remarks>
/// <typeparam name="T">The resource; it has a status subresource.</typeparam>
public sealed class StatusWriter<T>
    where T : class, IKubernetesResource<T>
{
    private readonly KubernetesApi _api;
    private readonly byte[][] _excluded;
    private readonly byte[][] _others;
    private readonly ConcurrentDictionary<ResourceKey, Written> _written = new();

    /// <summary>Creates a writer.</summary>
    /// <param name="api">The client.</param>
    /// <param name="options">How the status is compared and written.</param>
    /// <exception cref="InvalidOperationException">The resource has no status subresource.</exception>
    public StatusWriter(KubernetesApi api, StatusWriterOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(api);
        if ((T.Descriptor.Subresources & ResourceSubresources.Status) == 0)
        {
            throw new InvalidOperationException($"{T.Descriptor} has no status subresource to write.");
        }
        _api = api;
        Options = options ?? StatusWriterOptions.Default;
        if (Options.FieldManager is { Length: 0 })
        {
            throw new ArgumentException("The field manager is empty.", nameof(options));
        }
        _excluded = Utf8(Options.ExcludedFromHash);
        _others = Utf8(Options.OthersFields);
        StatusWriters<T>.Add(api, this);
    }

    /// <summary>How the status is compared and written.</summary>
    public StatusWriterOptions Options { get; }

    /// <summary>The resources it remembers a write of.</summary>
    internal int Known => _written.Count;

    /// <summary>Writes the status of <paramref name="modified"/> over that of <paramref name="original"/>, as read.</summary>
    /// <param name="original">The resource as read: its status and <c>resourceVersion</c> are the base of the patch.</param>
    /// <param name="modified">A copy with the new status (<see cref="KubernetesResources.DeepCopy{T}"/>); its metadata is not written.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>What the write did.</returns>
    /// <exception cref="ArgumentException">Both are one instance, modified in place: nothing says what changed.</exception>
    public async ValueTask<StatusWriteResult<T>> WriteAsync(T original, T modified, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(modified);
        if (ReferenceEquals(original, modified))
        {
            throw new ArgumentException("The resource as read and the one with the new status are the same instance: write the status in a copy (DeepCopy).", nameof(modified));
        }
        string name = original.Metadata?.Name ?? throw new ArgumentException("The resource has no name.", nameof(original));
        string? ns = original.Metadata.Namespace;
        string uid = original.Metadata.Uid ?? "";
        string? version = original.Metadata.ResourceVersion;
        var key = new ResourceKey(ns, name);

        ulong hash = HashOf(modified);
        T current = original;
        if (_written.TryGetValue(key, out Written last) && last.Uid == uid)
        {
            // The cache can be behind this writer's own last write.
            bool behind = IsOlder(version, last.Version);
            if (last.Hash == hash)
            {
                if (behind || version == last.Version)
                {
                    return new StatusWriteResult<T>(StatusWrite.Skipped, original);
                }
                if (HashOf(original) == last.Stored)
                {
                    // Something else than the status changed.
                    _written[key] = last with { Version = version };
                    return new StatusWriteResult<T>(StatusWrite.Skipped, original);
                }
            }
            if (behind)
            {
                (T? stored, bool ours) = await ReadAgainAsync(key, uid, cancellationToken).ConfigureAwait(false);
                if (!ours)
                {
                    return new StatusWriteResult<T>(StatusWrite.Conflict, stored ?? original);
                }
                current = stored!;
            }
        }

        for (int attempt = 0; ; attempt++)
        {
            if (HashOf(current) == hash)
            {
                Remember(key, uid, hash, hash, current);
                return new StatusWriteResult<T>(StatusWrite.Skipped, current);
            }
            try
            {
                // The write path: the buffers below are pooled, their holders are not, which a request outweighs.
                using var after = new PooledBufferWriter(1024);
                JsonCodec.Serialize(modified, after);
                T written;
                if (Options.FieldManager is { } manager)
                {
                    using var apply = new PooledBufferWriter(after.WrittenCount + 256);
                    WriteApply(after.WrittenSpan, ns, name, current, apply);
                    written = await _api.ApplyStatusPatchAsync<T>(ns, name, new KubernetesPatch(PatchType.Apply, apply.WrittenMemory), manager,
                        Options.Force, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    using var before = new PooledBufferWriter(1024);
                    JsonCodec.Serialize(current, before);
                    KubernetesPatch? patch = MergePatch.Diff(before.WrittenSpan, after.WrittenSpan, MergeScope.StatusOnly, current.Metadata?.ResourceVersion, _others);
                    if (patch is not { } guarded)
                    {
                        Remember(key, uid, hash, HashOf(current), current);
                        return new StatusWriteResult<T>(StatusWrite.Skipped, current);
                    }
                    written = await _api.PatchStatusAsync<T>(ns, name, guarded, null, cancellationToken).ConfigureAwait(false);
                }
                Remember(key, uid, hash, HashOf(written), written);
                return new StatusWriteResult<T>(StatusWrite.Written, written);
            }
            catch (KubernetesApiException exception) when (exception.IsConflict)
            {
                // The resource changed, or, applied without force, another manager owns a field. If the stored status is
                // still the one this process wrote last, nobody else wrote it: the write goes again over the new version.
                (T? stored, bool ours) = await ReadAgainAsync(key, uid, cancellationToken).ConfigureAwait(false);
                if (attempt > 0 || !ours)
                {
                    return new StatusWriteResult<T>(StatusWrite.Conflict, stored ?? current);
                }
                current = stored!;
            }
        }
    }

    /// <summary>
    /// Forgets what was written for a resource that is gone. An <see cref="EntityRuntime{T}"/> of the resource calls it at
    /// the deletion, for the writers over its own client; a writer over another client, or used without such a runtime, is
    /// told by the application.
    /// </summary>
    /// <param name="key">The resource's key.</param>
    public void Forget(ResourceKey key) => _written.TryRemove(key, out _);

    /// <summary>The resource as stored, and whether its status is still the one this process wrote last.</summary>
    private async ValueTask<(T? Stored, bool Ours)> ReadAgainAsync(ResourceKey key, string uid, CancellationToken cancellationToken)
    {
        T? stored = await _api.GetAsync<T>(key.Namespace, key.Name, cancellationToken).ConfigureAwait(false);
        return (stored, stored is not null && (stored.Metadata?.Uid ?? "") == uid && _written.TryGetValue(key, out Written last) && last.Uid == uid
            && HashOf(stored) == last.Stored);
    }

    // A write into a concurrent dictionary allocates its node: an unchanged entry is not written again.
    private void Remember(ResourceKey key, string uid, ulong hash, ulong stored, T resource)
    {
        var written = new Written(uid, hash, stored, resource.Metadata?.ResourceVersion);
        if (!_written.TryGetValue(key, out Written known) || known != written)
        {
            _written[key] = written;
        }
    }

    private static bool IsOlder(string? version, string? than)
        => ulong.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out ulong a)
            && ulong.TryParse(than, NumberStyles.None, CultureInfo.InvariantCulture, out ulong b) && a < b;

    /// <summary>
    /// The configuration applied: apiVersion, kind, name, namespace and the version read, and the status but the others'
    /// members, nor an object that lost its content: the API server refuses an apply that names it empty.
    /// </summary>
    private void WriteApply(ReadOnlySpan<byte> json, string? ns, string name, T current, PooledBufferWriter buffer)
    {
        string? resourceVersion = current.Metadata?.ResourceVersion;
        var writer = new SimdJsonWriter(buffer);
        writer.WriteRaw("{\"apiVersion\":"u8);
        writer.WriteString(T.Descriptor.ApiVersion);
        writer.WriteRaw(",\"kind\":"u8);
        writer.WriteString(T.Descriptor.Kind);
        writer.WriteRaw(",\"metadata\":{\"name\":"u8);
        writer.WriteString(name);
        if (ns is not null)
        {
            writer.WriteRaw(",\"namespace\":"u8);
            writer.WriteString(ns);
        }
        if (resourceVersion is not null)
        {
            writer.WriteRaw(",\"resourceVersion\":"u8);
            writer.WriteString(resourceVersion);
        }
        writer.WriteRaw("}"u8);
        SimdJsonParser parser = RentParser();
        try
        {
            SimdJsonElement root = parser.Parse(json);
            if (root.TryGetProperty("status"u8, out SimdJsonElement status) && status.ValueKind == SimdJsonValueKind.Object)
            {
                if (EmptiedObjects.In(status, _others))
                {
                    using var before = new PooledBufferWriter(1024);
                    JsonCodec.Serialize(current, before);
                    EmptiedObjects.WriteStatus(status, before.WrittenSpan, _others, ref writer);
                    writer.WriteRaw("}"u8);
                    writer.Flush();
                    return;
                }
                writer.WriteRaw(",\"status\":{"u8);
                bool first = true;
                foreach (SimdJsonProperty property in status.EnumerateObject())
                {
                    if (Others(property.Utf8Name) || property.Value.ValueKind is SimdJsonValueKind.Null or SimdJsonValueKind.Undefined)
                    {
                        continue;
                    }
                    if (!first)
                    {
                        writer.WriteRaw(","u8);
                    }
                    first = false;
                    writer.WritePropertyName(property.Utf8Name);
                    property.Value.WriteTo(ref writer);
                }
                writer.WriteRaw("}"u8);
            }
        }
        finally
        {
            ReturnParser(parser);
        }
        writer.WriteRaw("}"u8);
        writer.Flush();
    }

    /// <summary>The last status written: its hash as sent, its hash as the API server stored it, and the version it made.</summary>
    private readonly record struct Written(string Uid, ulong Hash, ulong Stored, string? Version);

    /// <summary>The hash of a resource's status, serialized in a buffer of the thread's.</summary>
    private ulong HashOf(T resource)
    {
        PooledBufferWriter scratch = t_scratch ?? new PooledBufferWriter(4096);
        t_scratch = null;
        scratch.Clear();
        JsonCodec.Serialize(resource, scratch);
        ulong hash = StatusHash(scratch.WrittenSpan);
        if (scratch.WrittenCount <= 128 * 1024)
        {
            t_scratch = scratch;
        }
        else
        {
            scratch.Dispose();
        }
        return hash;
    }

    // One per thread and per resource type, like the parser: the buffer stays from one pass to the next.
    [ThreadStatic]
    private static PooledBufferWriter? t_scratch;

    /// <summary>
    /// The hash of a serialized resource's status, the excluded members left out at any depth and the others' members at
    /// the top; 0 for no status.
    /// </summary>
    internal ulong StatusHash(ReadOnlySpan<byte> json)
    {
        SimdJsonParser parser = RentParser();
        try
        {
            SimdJsonElement root = parser.Parse(json);
            if (!root.TryGetProperty("status"u8, out SimdJsonElement status) || status.ValueKind is SimdJsonValueKind.Null or SimdJsonValueKind.Undefined)
            {
                return 0;
            }
            ulong hash = 14695981039346656037UL;
            Hash(status, top: true, ref hash);
            return hash;
        }
        finally
        {
            ReturnParser(parser);
        }
    }

    // One parser per thread, taken out of its slot while in use: an element is valid until its parser's next parse. A
    // parser grown by a large document is not kept.
    private static SimdJsonParser RentParser()
    {
        SimdJsonParser parser = t_parser ?? new SimdJsonParser();
        t_parser = null;
        return parser;
    }

    private static void ReturnParser(SimdJsonParser parser)
    {
        if (parser.RetainedBytes <= 2L << 20)
        {
            t_parser = parser;
        }
    }

    [ThreadStatic]
    private static SimdJsonParser? t_parser;

    private void Hash(SimdJsonElement value, bool top, ref ulong hash)
    {
        switch (value.ValueKind)
        {
            case SimdJsonValueKind.Object:
                Mix(ref hash, (byte)'{');
                foreach (SimdJsonProperty property in value.EnumerateObject())
                {
                    if (Excluded(property.Utf8Name) || (top && Others(property.Utf8Name))
                        || property.Value.ValueKind is SimdJsonValueKind.Null or SimdJsonValueKind.Undefined)
                    {
                        continue;
                    }
                    MixCounted(ref hash, property.Utf8Name);
                    Mix(ref hash, (byte)':');
                    Hash(property.Value, top: false, ref hash);
                }
                Mix(ref hash, (byte)'}');
                break;
            case SimdJsonValueKind.Array:
                Mix(ref hash, (byte)'[');
                foreach (SimdJsonElement item in value.EnumerateArray())
                {
                    Hash(item, top: false, ref hash);
                    Mix(ref hash, (byte)',');
                }
                Mix(ref hash, (byte)']');
                break;
            case SimdJsonValueKind.String:
                Mix(ref hash, (byte)'"');
                MixCounted(ref hash, value.GetUtf8String());
                break;
            case SimdJsonValueKind.Number:
                Mix(ref hash, (byte)'#');
                Span<byte> number = stackalloc byte[32];
                if (value.NumberType == SimdJsonNumberType.Int64 && value.GetInt64().TryFormat(number, out int written, default, CultureInfo.InvariantCulture))
                {
                    Mix(ref hash, number[..written]);
                }
                else if (value.GetDouble().TryFormat(number, out written, "R", CultureInfo.InvariantCulture))
                {
                    Mix(ref hash, number[..written]);
                }
                break;
            default:
                Mix(ref hash, (byte)value.ValueKind);
                break;
        }
    }

    private bool Excluded(ReadOnlySpan<byte> name) => Contains(_excluded, name);

    private bool Others(ReadOnlySpan<byte> name) => Contains(_others, name);

    private static bool Contains(byte[][] names, ReadOnlySpan<byte> name)
    {
        foreach (byte[] candidate in names)
        {
            if (name.SequenceEqual(candidate))
            {
                return true;
            }
        }
        return false;
    }

    // FNV-1a, 64 bits.
    private static void Mix(ref ulong hash, byte value) => hash = (hash ^ value) * 1099511628211UL;

    // A name or a text, its length first: `{"a":"b:\""}` and `{"a":"b","":""}` are the same bytes without it.
    private static void MixCounted(ref ulong hash, ReadOnlySpan<byte> values)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, values.Length);
        Mix(ref hash, length);
        Mix(ref hash, values);
    }

    private static void Mix(ref ulong hash, ReadOnlySpan<byte> values)
    {
        foreach (byte value in values)
        {
            Mix(ref hash, value);
        }
    }

    private static byte[][] Utf8(IReadOnlyCollection<string> names)
    {
        var encoded = new byte[names.Count][];
        int i = 0;
        foreach (string name in names)
        {
            encoded[i++] = Encoding.UTF8.GetBytes(name);
        }
        return encoded;
    }
}

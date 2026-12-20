using System.Collections.Concurrent;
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
/// <para>A status equal to the stored one, or to the one this process wrote last, is not written: a controller that writes
/// the same status at each pass would wake itself at each write. Conditions keep their <c>lastTransitionTime</c> when they
/// do not change (<see cref="Conditions.Set"/>), so that an unchanged status hashes the same.</para>
/// <para>With a merge patch, a 409 means the resource changed since it was read: an annotation, the spec, another status
/// writer. If the stored status is still the one this process wrote last, nobody else wrote it, and the patch goes again
/// over the new version: the pass is not lost. Otherwise the write reports a conflict, and the pass reads again.</para>
/// <para>Server-side apply is guarded by the same <c>resourceVersion</c>, sent in the configuration applied: on
/// <c>/status</c> the API server ignores a <c>uid</c> that is not the object's (checked on 1.36 to 1.38), and the status
/// computed for a deleted resource would go on the one recreated under its name. A 409 is then handled as for a merge
/// patch. A status first written by another field manager, a merge patch of an earlier version for instance, keeps the
/// members that manager owns when this one stops sending them.</para>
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
    public StatusWriter(KubernetesApi api, StatusWriterOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(api);
        _api = api;
        Options = options ?? StatusWriterOptions.Default;
        if (Options.FieldManager is { Length: 0 })
        {
            throw new ArgumentException("The field manager is empty.", nameof(options));
        }
        _excluded = Utf8(Options.ExcludedFromHash);
        _others = Utf8(Options.OthersFields);
    }

    /// <summary>How the status is compared and written.</summary>
    public StatusWriterOptions Options { get; }

    /// <summary>Writes the status of <paramref name="modified"/> over that of <paramref name="original"/>, as read.</summary>
    /// <param name="original">The resource as read: its status and <c>resourceVersion</c> are the base of the patch.</param>
    /// <param name="modified">A copy with the new status; its metadata is not written.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>What the write did.</returns>
    public async ValueTask<StatusWriteResult<T>> WriteAsync(T original, T modified, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(modified);
        string name = original.Metadata?.Name ?? throw new ArgumentException("The resource has no name.", nameof(original));
        string? ns = original.Metadata.Namespace;
        string uid = original.Metadata.Uid ?? "";
        var key = new ResourceKey(ns, name);

        ulong hash = HashOf(modified);
        if (_written.TryGetValue(key, out Written last) && last.Uid == uid && last.Hash == hash)
        {
            return new StatusWriteResult<T>(StatusWrite.Skipped, original);
        }

        T current = original;
        for (int attempt = 0; ; attempt++)
        {
            if (HashOf(current) == hash)
            {
                Remember(key, uid, hash);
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
                    WriteApply(after.WrittenSpan, ns, name, current.Metadata?.ResourceVersion, apply);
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
                        Remember(key, uid, hash);
                        return new StatusWriteResult<T>(StatusWrite.Skipped, current);
                    }
                    written = await _api.PatchStatusAsync<T>(ns, name, guarded, null, cancellationToken).ConfigureAwait(false);
                }
                Remember(key, uid, hash);
                return new StatusWriteResult<T>(StatusWrite.Written, written);
            }
            catch (KubernetesApiException exception) when (exception.IsConflict)
            {
                // The resource changed, or, applied without force, another manager owns a field. If the stored status is
                // still the one this process wrote last, nobody else wrote it: the write goes again over the new version.
                T? stored = await _api.GetAsync<T>(ns, name, cancellationToken).ConfigureAwait(false);
                if (attempt > 0 || stored is null || stored.Metadata?.Uid != original.Metadata.Uid
                    || !_written.TryGetValue(key, out Written ours) || ours.Uid != uid || HashOf(stored) != ours.Hash)
                {
                    return new StatusWriteResult<T>(StatusWrite.Conflict, stored ?? current);
                }
                current = stored;
            }
        }
    }

    /// <summary>Forgets what was written for a resource that is gone; the runtime calls it at deletion.</summary>
    /// <param name="key">The resource's key.</param>
    public void Forget(ResourceKey key) => _written.TryRemove(key, out _);

    // A write into a concurrent dictionary allocates its node: an unchanged entry is not written again.
    private void Remember(ResourceKey key, string uid, ulong hash)
    {
        if (!_written.TryGetValue(key, out Written known) || known.Hash != hash || known.Uid != uid)
        {
            _written[key] = new Written(uid, hash);
        }
    }

    /// <summary>
    /// The configuration applied: apiVersion, kind, name, namespace and the version read, and the status but the others'
    /// members.
    /// </summary>
    private void WriteApply(ReadOnlySpan<byte> json, string? ns, string name, string? resourceVersion, PooledBufferWriter buffer)
    {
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
        writer.WriteRaw("},\"status\":{"u8);
        SimdJsonParser parser = RentParser();
        try
        {
            SimdJsonElement root = parser.Parse(json);
            if (root.TryGetProperty("status"u8, out SimdJsonElement status) && status.ValueKind == SimdJsonValueKind.Object)
            {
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
            }
        }
        finally
        {
            ReturnParser(parser, json.Length);
        }
        writer.WriteRaw("}}"u8);
        writer.Flush();
    }

    private readonly record struct Written(string Uid, ulong Hash);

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
            ReturnParser(parser, json.Length);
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

    private static void ReturnParser(SimdJsonParser parser, int length)
    {
        if (length <= 128 * 1024)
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
                    Mix(ref hash, property.Utf8Name);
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
                Mix(ref hash, value.GetUtf8String());
                break;
            case SimdJsonValueKind.Number:
                Mix(ref hash, (byte)'#');
                Span<byte> number = stackalloc byte[32];
                if (value.NumberType == SimdJsonNumberType.Int64 && value.GetInt64().TryFormat(number, out int written, default, System.Globalization.CultureInfo.InvariantCulture))
                {
                    Mix(ref hash, number[..written]);
                }
                else if (value.GetDouble().TryFormat(number, out written, "R", System.Globalization.CultureInfo.InvariantCulture))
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

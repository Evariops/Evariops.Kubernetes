using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Internal;

namespace Evariops.Kubernetes;

/// <summary>
/// JSON merge patches (RFC 7386) computed from two states of an object: the values that changed, an explicit
/// <c>null</c> for each field that went away, arrays whole. Both states go through the model's own serializer, so a
/// field the model does not know is absent from both and never touched, but in the items of a list that changed: these
/// two states say nothing of it, and the list is replaced. <see cref="KubernetesApi.OptimisticUpdateAsync"/> keeps it,
/// from the object as it was read.
/// </summary>
/// <remarks>
/// <c>metadata.managedFields</c> and <c>metadata.resourceVersion</c> are not compared: they change on every write and
/// say nothing of what the caller changed. Two states that differ only there give no patch, and no write (PLAN L1.2).
/// </remarks>
public static class MergePatch
{
    [ThreadStatic]
    private static SimdJsonParser? t_before;

    [ThreadStatic]
    private static SimdJsonParser? t_after;

    [ThreadStatic]
    private static SimdJsonParser? t_stored;

    // A parser's buffers grow to about 10 bytes per input byte and stay. The thread keeps its two parsers while they hold
    // 2 MiB together at most (SimdJsonParser.RetainedBytes, FR-1), as SimdJson's static methods keep theirs, and the
    // stored object's while it holds 1 MiB; a bigger diff leaves them to the GC.
    private const long KeptParserBytes = 2L << 20;

    private static ReadOnlySpan<byte> Metadata => "metadata"u8;

    private static ReadOnlySpan<byte> Status => "status"u8;

    /// <summary>The merge patch that turns <paramref name="original"/> into <paramref name="modified"/>.</summary>
    /// <typeparam name="T">The type of the object.</typeparam>
    /// <param name="original">The state before.</param>
    /// <param name="modified">The state after.</param>
    /// <returns>The patch; <see langword="null"/> when the two states are the same.</returns>
    public static KubernetesPatch? Diff<T>(T original, T modified)
        where T : ISimdJsonSerializable<T>
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(modified);
        return Diff(original, modified, MergeScope.All, null);
    }

    /// <summary>
    /// The merge patch that turns <paramref name="original"/> into <paramref name="modified"/>, guarded by the
    /// original's <c>metadata.resourceVersion</c>: the API server applies it only to that version, and answers 409
    /// Conflict when the object changed since.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="original">The state before, as read from the API server.</param>
    /// <param name="modified">The state after.</param>
    /// <returns>The patch; <see langword="null"/> when the two states are the same.</returns>
    /// <exception cref="ArgumentException">The original has no <c>resourceVersion</c>.</exception>
    public static KubernetesPatch? DiffGuarded<T>(T original, T modified)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(modified);
        string version = original.Metadata?.ResourceVersion is { Length: > 0 } rv
            ? rv
            : throw new ArgumentException("The original has no metadata.resourceVersion to guard the patch with.", nameof(original));
        return Diff(original, modified, MergeScope.All, version);
    }

    internal static KubernetesPatch? Diff<T>(T original, T modified, MergeScope scope, string? resourceVersion)
        where T : ISimdJsonSerializable<T>
    {
        using var before = new PooledBufferWriter();
        JsonCodec.Serialize(original, before);
        using var after = new PooledBufferWriter();
        JsonCodec.Serialize(modified, after);
        return Diff(before.WrittenSpan, after.WrittenSpan, scope, resourceVersion);
    }

    // The members of status another writer owns, skipped on both sides by the diff in progress on this thread.
    [ThreadStatic]
    private static byte[][]? t_othersStatus;

    /// <summary>
    /// The diff of two serialized states, the members of <c>status</c> named in <paramref name="othersStatus"/> left out
    /// on both sides: another writer owns them (spdk-csi's <c>WithoutOthersFields</c>).
    /// </summary>
    internal static KubernetesPatch? Diff(ReadOnlySpan<byte> original, ReadOnlySpan<byte> modified, MergeScope scope, string? resourceVersion, byte[][] othersStatus)
    {
        t_othersStatus = othersStatus.Length == 0 ? null : othersStatus;
        try
        {
            return Diff(original, modified, scope, resourceVersion);
        }
        finally
        {
            t_othersStatus = null;
        }
    }

    /// <summary>
    /// The diff of two serialized states; <paramref name="original"/> is usually captured before a change. The object as
    /// the API server sent it, in <paramref name="stored"/>, gives back to the lists what the model does not know.
    /// </summary>
    internal static KubernetesPatch? Diff(ReadOnlySpan<byte> original, ReadOnlySpan<byte> modified, MergeScope scope, string? resourceVersion,
        ReadOnlySpan<byte> stored = default)
    {
        if (original is [(byte)'{', ..] && original.SequenceEqual(modified))
        {
            return null;
        }
        // An element is valid until its parser's next parse: two parsers, one per side, taken out of their slots while
        // in use.
        SimdJsonParser left = t_before ?? new SimdJsonParser();
        SimdJsonParser right = t_after ?? new SimdJsonParser();
        SimdJsonParser? raw = null;
        t_before = t_after = null;
        try
        {
            SimdJsonElement before = left.Parse(original);
            SimdJsonElement after = right.Parse(modified);
            if (before.ValueKind != SimdJsonValueKind.Object || after.ValueKind != SimdJsonValueKind.Object)
            {
                throw new ArgumentException("A merge patch is computed between two objects.");
            }
            if (EquivalentObject(before, after, Level.Root, scope))
            {
                return null;
            }
            SimdJsonElement whole = default;
            if (!stored.IsEmpty)
            {
                raw = t_stored ?? new SimdJsonParser();
                t_stored = null;
                whole = raw.Parse(stored);
            }
            using var output = new PooledBufferWriter(256);
            var writer = new SimdJsonWriter(output);
            writer.WriteStartObject();
            bool first = true;
            WriteObjectDiff(before, after, whole, Level.Root, scope, resourceVersion, ref writer, ref first);
            writer.WriteEndObject();
            writer.Flush();
            return new KubernetesPatch(PatchType.Merge, output.WrittenSpan.ToArray());
        }
        finally
        {
            if (left.RetainedBytes + right.RetainedBytes <= KeptParserBytes)
            {
                t_before = left;
                t_after = right;
            }
            if (raw is not null && raw.RetainedBytes <= KeptParserBytes / 2)
            {
                t_stored = raw;
            }
        }
    }

    /// <summary>Whether two values say the same: a member that is <c>null</c> is one that is not there.</summary>
    internal static bool Equivalent(SimdJsonElement a, SimdJsonElement b) => EquivalentValue(a, b, Level.Other, MergeScope.All);

    private enum Level
    {
        Root,
        Metadata,
        Status,
        Other,
    }

    private static Level Child(Level level, ReadOnlySpan<byte> name)
        => level != Level.Root ? Level.Other : name.SequenceEqual(Metadata) ? Level.Metadata : name.SequenceEqual(Status) ? Level.Status : Level.Other;

    private static bool Skip(Level level, MergeScope scope, ReadOnlySpan<byte> name)
    {
        if (level == Level.Metadata)
        {
            return name.SequenceEqual("managedFields"u8) || name.SequenceEqual("resourceVersion"u8);
        }
        if (level == Level.Status && t_othersStatus is { } others)
        {
            foreach (byte[] other in others)
            {
                if (name.SequenceEqual(other))
                {
                    return true;
                }
            }
            return false;
        }
        if (level == Level.Root)
        {
            return scope switch
            {
                MergeScope.WithoutStatus => name.SequenceEqual(Status),
                MergeScope.StatusOnly => !name.SequenceEqual(Status),
                _ => false,
            };
        }
        return false;
    }

    internal static bool IsAbsent(SimdJsonElement value) => value.ValueKind is SimdJsonValueKind.Null or SimdJsonValueKind.Undefined;

    private static bool EquivalentObject(SimdJsonElement a, SimdJsonElement b, Level level, MergeScope scope)
    {
        SimdJsonObjectEnumerator left = a.EnumerateObject();
        SimdJsonObjectEnumerator right = b.EnumerateObject();
        bool moreLeft, moreRight;
        // The same members in the same order, as one codec writes them: a single walk.
        while ((moreLeft = left.MoveNext()) & (moreRight = right.MoveNext()))
        {
            SimdJsonProperty property = left.Current;
            ReadOnlySpan<byte> name = property.Utf8Name;
            if (!right.Current.NameEquals(name))
            {
                break;
            }
            if (Skip(level, scope, name))
            {
                continue;
            }
            SimdJsonElement value = property.Value;
            SimdJsonElement other = right.Current.Value;
            bool absent = IsAbsent(value);
            if (absent != IsAbsent(other) || (!absent && !EquivalentValue(value, other, Child(level, name), scope)))
            {
                return false;
            }
        }
        // From the first name that differs, each side's members are looked for in the other.
        if (moreLeft)
        {
            var others = new ObjectMembers(b, right, ended: !moreRight);
            SimdJsonObjectEnumerator rest = left;
            do
            {
                SimdJsonProperty property = rest.Current;
                ReadOnlySpan<byte> name = property.Utf8Name;
                if (IsAbsent(property.Value) || Skip(level, scope, name))
                {
                    continue;
                }
                if (!others.TryGet(name, out SimdJsonElement other) || IsAbsent(other) || !EquivalentValue(property.Value, other, Child(level, name), scope))
                {
                    return false;
                }
            }
            while (rest.MoveNext());
        }
        if (moreRight)
        {
            var others = new ObjectMembers(a, left, ended: !moreLeft);
            do
            {
                SimdJsonProperty property = right.Current;
                if (IsAbsent(property.Value) || Skip(level, scope, property.Utf8Name))
                {
                    continue;
                }
                if (!others.TryGet(property.Utf8Name, out SimdJsonElement other) || IsAbsent(other))
                {
                    return false;
                }
            }
            while (right.MoveNext());
        }
        return true;
    }

    private static bool EquivalentValue(SimdJsonElement a, SimdJsonElement b, Level level, MergeScope scope)
    {
        SimdJsonValueKind kind = a.ValueKind;
        if (kind != b.ValueKind)
        {
            return false;
        }
        switch (kind)
        {
            case SimdJsonValueKind.Object:
                return EquivalentObject(a, b, level, scope);
            case SimdJsonValueKind.Array:
                if (a.GetArrayLength() != b.GetArrayLength())
                {
                    return false;
                }
                SimdJsonArrayEnumerator right = b.EnumerateArray();
                foreach (SimdJsonElement left in a.EnumerateArray())
                {
                    right.MoveNext();
                    if (!EquivalentValue(left, right.Current, Level.Other, scope))
                    {
                        return false;
                    }
                }
                return true;
            case SimdJsonValueKind.String:
                return a.GetUtf8String().SequenceEqual(b.GetUtf8String());
            case SimdJsonValueKind.Number:
                return (a.NumberType, b.NumberType) switch
                {
                    (SimdJsonNumberType.Int64, SimdJsonNumberType.Int64) => a.GetInt64() == b.GetInt64(),
                    (SimdJsonNumberType.UInt64, SimdJsonNumberType.UInt64) => a.GetUInt64() == b.GetUInt64(),
                    _ => a.GetDouble() == b.GetDouble(),
                };
            default:
                return true; // true, false, null: the kind says it all
        }
    }

    private static void Separate(ref SimdJsonWriter writer, ref bool first)
    {
        if (!first)
        {
            writer.WriteRaw(","u8);
        }
        first = false;
    }

    private static void WriteObjectDiff(SimdJsonElement a, SimdJsonElement b, SimdJsonElement stored, Level level, MergeScope scope, string? resourceVersion,
        ref SimdJsonWriter writer, ref bool first)
    {
        bool metadataWritten = false;
        var left = new ObjectMembers(a);
        var right = new ObjectMembers(b);
        var asStored = new ObjectMembers(stored);
        foreach (SimdJsonProperty property in a.EnumerateObject())
        {
            if (IsAbsent(property.Value) || Skip(level, scope, property.Utf8Name))
            {
                continue;
            }
            if (!right.TryGet(property.Utf8Name, out SimdJsonElement other) || IsAbsent(other))
            {
                Separate(ref writer, ref first);
                writer.WritePropertyName(property.Utf8Name);
                writer.WriteNull();
            }
        }
        foreach (SimdJsonProperty property in b.EnumerateObject())
        {
            if (IsAbsent(property.Value) || Skip(level, scope, property.Utf8Name))
            {
                continue;
            }
            ReadOnlySpan<byte> name = property.Utf8Name;
            Level child = Child(level, name);
            bool known = left.TryGet(name, out SimdJsonElement previous) && !IsAbsent(previous);
            if (known && EquivalentValue(previous, property.Value, child, scope))
            {
                continue;
            }
            Separate(ref writer, ref first);
            writer.WritePropertyName(name);
            asStored.TryGet(name, out SimdJsonElement raw);
            if (known && previous.ValueKind == SimdJsonValueKind.Object && property.Value.ValueKind == SimdJsonValueKind.Object)
            {
                writer.WriteStartObject();
                bool nestedFirst = true;
                WriteObjectDiff(previous, property.Value, raw, child, scope, child == Level.Metadata ? resourceVersion : null, ref writer, ref nestedFirst);
                writer.WriteEndObject();
            }
            else if (known && raw.ValueKind == SimdJsonValueKind.Array && previous.ValueKind == SimdJsonValueKind.Array && property.Value.ValueKind == SimdJsonValueKind.Array)
            {
                StoredList.Write(ref writer, raw, previous, property.Value);
            }
            else
            {
                property.Value.WriteTo(ref writer);
            }
            metadataWritten |= child == Level.Metadata;
        }
        if (resourceVersion is null)
        {
            return;
        }
        if (level == Level.Metadata)
        {
            // The guard: the API server applies the patch to this version only.
            Separate(ref writer, ref first);
            writer.WritePropertyName("resourceVersion"u8);
            writer.WriteString(resourceVersion);
        }
        else if (level == Level.Root && !metadataWritten)
        {
            Separate(ref writer, ref first);
            writer.WriteRaw("\"metadata\":{\"resourceVersion\":"u8);
            writer.WriteString(resourceVersion);
            writer.WriteRaw("}"u8);
        }
    }
}

/// <summary>Which part of an object a merge patch covers.</summary>
internal enum MergeScope
{
    /// <summary>Everything.</summary>
    All,

    /// <summary>Everything but <c>status</c>, which the main resource ignores when it has a status subresource.</summary>
    WithoutStatus,

    /// <summary><c>status</c> alone, for the status subresource, which ignores the rest.</summary>
    StatusOnly,
}

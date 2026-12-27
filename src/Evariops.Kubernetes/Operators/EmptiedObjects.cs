using System.Runtime.InteropServices;
using Evariops.Formats.SimdJson;

namespace Evariops.Kubernetes.Operators;

/// <summary>
/// The empty objects of a status applied: server-side apply prunes what a manager named before and does not name now, and
/// makes a null of an object it names empty and leaves without a member, which the schema of a custom resource refuses. One
/// that is stored with members is left out of the configuration instead: the API server then removes it. One that is stored
/// empty, or not at all, is written as it is.
/// </summary>
internal static class EmptiedObjects
{
    private const long KeptParserBytes = 1L << 20;

    [ThreadStatic]
    private static SimdJsonParser? t_parser;

    /// <summary>Whether a status has an empty object, at any depth: without one, nothing is to be left out.</summary>
    /// <param name="status">The status.</param>
    /// <param name="others">The members at the top another writer owns, not looked at.</param>
    /// <returns><see langword="true"/> if there is one.</returns>
    public static bool In(SimdJsonElement status, byte[][] others)
    {
        bool isEmpty = true;
        foreach (SimdJsonProperty property in status.EnumerateObject())
        {
            if (IsMember(property, others))
            {
                isEmpty = false;
                if (Holds(property.Value))
                {
                    return true;
                }
            }
        }
        return isEmpty;
    }

    private static bool Holds(SimdJsonElement value)
    {
        if (value.ValueKind == SimdJsonValueKind.Object)
        {
            bool isEmpty = true;
            foreach (SimdJsonProperty property in value.EnumerateObject())
            {
                isEmpty = false;
                if (Holds(property.Value))
                {
                    return true;
                }
            }
            return isEmpty;
        }
        if (value.ValueKind == SimdJsonValueKind.Array)
        {
            foreach (SimdJsonElement item in value.EnumerateArray())
            {
                if (Holds(item))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Writes the status member of a configuration, without the objects that lost their content; nothing if it lost all of its own.</summary>
    /// <param name="status">The status.</param>
    /// <param name="stored">The resource as stored, in JSON.</param>
    /// <param name="others">The members at the top another writer owns, left out.</param>
    /// <param name="writer">The writer, after the metadata.</param>
    public static void WriteStatus(SimdJsonElement status, ReadOnlySpan<byte> stored, byte[][] others, ref SimdJsonWriter writer)
    {
        Shape? before = Stored(stored);
        if (IsEmptied(status, before, others))
        {
            return;
        }
        writer.WriteRaw(",\"status\":"u8);
        Write(status, before, others, ref writer);
    }

    private static Shape? Stored(ReadOnlySpan<byte> stored)
    {
        SimdJsonParser parser = t_parser ?? new SimdJsonParser();
        t_parser = null;
        Shape? shape = null;
        if (parser.Parse(stored).TryGetProperty("status"u8, out SimdJsonElement status))
        {
            shape = new Shape();
            shape.Merge(status);
        }
        if (parser.RetainedBytes <= KeptParserBytes)
        {
            t_parser = parser;
        }
        return shape;
    }

    private static void Write(SimdJsonElement value, Shape? stored, byte[][] others, ref SimdJsonWriter writer)
    {
        bool first = true;
        switch (value.ValueKind)
        {
            case SimdJsonValueKind.Object:
                writer.WriteRaw("{"u8);
                foreach (SimdJsonProperty property in value.EnumerateObject())
                {
                    Shape? before = stored?.Member(property.Utf8Name);
                    if (!IsMember(property, others) || IsEmptied(property.Value, before, []))
                    {
                        continue;
                    }
                    if (!first)
                    {
                        writer.WriteRaw(","u8);
                    }
                    first = false;
                    writer.WritePropertyName(property.Utf8Name);
                    Write(property.Value, before, [], ref writer);
                }
                writer.WriteRaw("}"u8);
                break;
            case SimdJsonValueKind.Array:
                // Which stored item an item is, its keys say, which are not known here: any of them that has the member.
                writer.WriteRaw("["u8);
                foreach (SimdJsonElement item in value.EnumerateArray())
                {
                    if (!first)
                    {
                        writer.WriteRaw(","u8);
                    }
                    first = false;
                    Write(item, stored?.Items, [], ref writer);
                }
                writer.WriteRaw("]"u8);
                break;
            default:
                value.WriteTo(ref writer);
                break;
        }
    }

    /// <summary>Whether nothing would be written of an object stored with members.</summary>
    private static bool IsEmptied(SimdJsonElement value, Shape? stored, byte[][] others)
    {
        if (value.ValueKind != SimdJsonValueKind.Object || stored is not { HasMembers: true })
        {
            return false;
        }
        foreach (SimdJsonProperty property in value.EnumerateObject())
        {
            if (IsMember(property, others) && !IsEmptied(property.Value, stored.Member(property.Utf8Name), []))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsMember(SimdJsonProperty property, byte[][] others)
    {
        if (property.Value.ValueKind is SimdJsonValueKind.Null or SimdJsonValueKind.Undefined)
        {
            return false;
        }
        foreach (byte[] other in others)
        {
            if (property.Utf8Name.SequenceEqual(other))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// What is stored at a path, whatever the items of the lists on its way: read once, where each member of each item of a
    /// status was looked for in every item stored, 33 MB for 400 of them.
    /// </summary>
    private sealed class Shape
    {
        private Dictionary<byte[], Shape>? _members;

        public bool HasMembers => _members is not null;

        /// <summary>Its items', all of them in one.</summary>
        public Shape? Items { get; private set; }

        public Shape? Member(ReadOnlySpan<byte> name)
            => _members is not null && _members.GetAlternateLookup<ReadOnlySpan<byte>>().TryGetValue(name, out Shape? member) ? member : null;

        public void Merge(SimdJsonElement value)
        {
            if (value.ValueKind == SimdJsonValueKind.Object)
            {
                foreach (SimdJsonProperty property in value.EnumerateObject())
                {
                    _members ??= new Dictionary<byte[], Shape>(Utf8Names.Instance);
                    ref Shape? member = ref CollectionsMarshal.GetValueRefOrAddDefault(_members.GetAlternateLookup<ReadOnlySpan<byte>>(), property.Utf8Name, out _);
                    (member ??= new Shape()).Merge(property.Value);
                }
            }
            else if (value.ValueKind == SimdJsonValueKind.Array)
            {
                foreach (SimdJsonElement item in value.EnumerateArray())
                {
                    (Items ??= new Shape()).Merge(item);
                }
            }
        }
    }

    /// <summary>Names in UTF-8, looked up without a copy.</summary>
    private sealed class Utf8Names : IEqualityComparer<byte[]>, IAlternateEqualityComparer<ReadOnlySpan<byte>, byte[]>
    {
        public static readonly Utf8Names Instance = new();

        public byte[] Create(ReadOnlySpan<byte> alternate) => alternate.ToArray();

        public bool Equals(byte[]? x, byte[]? y) => x.AsSpan().SequenceEqual(y);

        public bool Equals(ReadOnlySpan<byte> alternate, byte[] other) => alternate.SequenceEqual(other);

        public int GetHashCode(byte[] name) => GetHashCode(name.AsSpan());

        public int GetHashCode(ReadOnlySpan<byte> name)
        {
            var hash = new HashCode();
            hash.AddBytes(name);
            return hash.ToHashCode();
        }
    }
}

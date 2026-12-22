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
        var parser = new SimdJsonParser();
        List<SimdJsonElement> before = Members([parser.Parse(stored)], "status"u8);
        if (IsEmptied(status, before, others))
        {
            return;
        }
        writer.WriteRaw(",\"status\":"u8);
        Write(status, before, others, ref writer);
    }

    private static void Write(SimdJsonElement value, List<SimdJsonElement> stored, byte[][] others, ref SimdJsonWriter writer)
    {
        bool first = true;
        switch (value.ValueKind)
        {
            case SimdJsonValueKind.Object:
                writer.WriteRaw("{"u8);
                foreach (SimdJsonProperty property in value.EnumerateObject())
                {
                    List<SimdJsonElement> before = Members(stored, property.Utf8Name);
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
                List<SimdJsonElement> items = Items(stored);
                writer.WriteRaw("["u8);
                foreach (SimdJsonElement item in value.EnumerateArray())
                {
                    if (!first)
                    {
                        writer.WriteRaw(","u8);
                    }
                    first = false;
                    Write(item, items, [], ref writer);
                }
                writer.WriteRaw("]"u8);
                break;
            default:
                value.WriteTo(ref writer);
                break;
        }
    }

    /// <summary>Whether nothing would be written of an object stored with members.</summary>
    private static bool IsEmptied(SimdJsonElement value, List<SimdJsonElement> stored, byte[][] others)
    {
        if (value.ValueKind != SimdJsonValueKind.Object || !HasMembers(stored))
        {
            return false;
        }
        foreach (SimdJsonProperty property in value.EnumerateObject())
        {
            if (IsMember(property, others) && !IsEmptied(property.Value, Members(stored, property.Utf8Name), []))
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

    private static bool HasMembers(List<SimdJsonElement> values)
    {
        foreach (SimdJsonElement value in values)
        {
            if (value.ValueKind == SimdJsonValueKind.Object)
            {
                foreach (SimdJsonProperty _ in value.EnumerateObject())
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static List<SimdJsonElement> Members(List<SimdJsonElement> values, ReadOnlySpan<byte> name)
    {
        var members = new List<SimdJsonElement>();
        foreach (SimdJsonElement value in values)
        {
            if (value.ValueKind == SimdJsonValueKind.Object && value.TryGetProperty(name, out SimdJsonElement member))
            {
                members.Add(member);
            }
        }
        return members;
    }

    private static List<SimdJsonElement> Items(List<SimdJsonElement> values)
    {
        var items = new List<SimdJsonElement>();
        foreach (SimdJsonElement value in values)
        {
            if (value.ValueKind == SimdJsonValueKind.Array)
            {
                foreach (SimdJsonElement item in value.EnumerateArray())
                {
                    items.Add(item);
                }
            }
        }
        return items;
    }
}

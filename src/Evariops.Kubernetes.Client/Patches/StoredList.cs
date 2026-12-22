using Evariops.Formats.SimdJson;

namespace Evariops.Kubernetes;

/// <summary>
/// Writes a changed list with what its items hold that the model does not know. A patch replaces a list whole: written
/// from the model alone, a container whose image changes would lose the fields of a newer API server. Each item is found
/// again among those stored, by what it was, by its identity (a name, a port, a path), else by its place.
/// </summary>
internal static class StoredList
{
    // The members that tell an item of a list from the others, those of the API's own lists first (its merge keys).
    private static readonly byte[][] Identities =
    [
        "name"u8.ToArray(), "mountPath"u8.ToArray(), "devicePath"u8.ToArray(), "containerPort"u8.ToArray(), "port"u8.ToArray(),
        "uid"u8.ToArray(), "type"u8.ToArray(), "key"u8.ToArray(), "ip"u8.ToArray(), "topologyKey"u8.ToArray(),
    ];

    /// <summary>Writes the list <paramref name="after"/>.</summary>
    /// <param name="writer">Where it is written.</param>
    /// <param name="stored">The list as the API server sent it.</param>
    /// <param name="before">The same list, through the model.</param>
    /// <param name="after">The list as changed, through the model.</param>
    public static void Write(ref SimdJsonWriter writer, SimdJsonElement stored, SimdJsonElement before, SimdJsonElement after)
    {
        List<SimdJsonElement> raw = Items(stored);
        List<SimdJsonElement> old = Items(before);
        List<SimdJsonElement> items = Items(after);
        if (raw.Count != old.Count)
        {
            after.WriteTo(ref writer); // the model left an item out: which is which cannot be told
            return;
        }
        // What did not change at the start and at the end is as stored; the items between are looked for among theirs.
        int start = 0;
        while (start < old.Count && start < items.Count && MergePatch.Equivalent(old[start], items[start]))
        {
            start++;
        }
        int oldEnd = old.Count;
        int end = items.Count;
        while (oldEnd > start && end > start && MergePatch.Equivalent(old[oldEnd - 1], items[end - 1]))
        {
            oldEnd--;
            end--;
        }
        writer.WriteRaw("["u8);
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0)
            {
                writer.WriteRaw(","u8);
            }
            int at = i < start ? i : i >= end ? i - end + oldEnd : Find(old, start, oldEnd, items, end, i);
            if (at >= 0)
            {
                Value(ref writer, raw[at], old[at], items[i]);
            }
            else
            {
                items[i].WriteTo(ref writer);
            }
        }
        writer.WriteRaw("]"u8);
    }

    private static void Value(ref SimdJsonWriter writer, SimdJsonElement stored, SimdJsonElement before, SimdJsonElement after)
    {
        if (MergePatch.Equivalent(before, after))
        {
            stored.WriteTo(ref writer);
            return;
        }
        SimdJsonValueKind kind = after.ValueKind;
        if (stored.ValueKind != kind || before.ValueKind != kind || kind is not (SimdJsonValueKind.Object or SimdJsonValueKind.Array))
        {
            after.WriteTo(ref writer);
            return;
        }
        if (kind == SimdJsonValueKind.Array)
        {
            Write(ref writer, stored, before, after);
            return;
        }
        writer.WriteRaw("{"u8);
        bool first = true;
        foreach (SimdJsonProperty property in stored.EnumerateObject())
        {
            // Known to neither state: the model does not have it.
            if (!Has(before, property.Utf8Name, out _) && !Has(after, property.Utf8Name, out _))
            {
                Name(ref writer, ref first, property.Utf8Name);
                property.Value.WriteTo(ref writer);
            }
        }
        foreach (SimdJsonProperty property in after.EnumerateObject())
        {
            if (MergePatch.IsAbsent(property.Value))
            {
                continue;
            }
            Name(ref writer, ref first, property.Utf8Name);
            if (Has(stored, property.Utf8Name, out SimdJsonElement raw) && Has(before, property.Utf8Name, out SimdJsonElement old))
            {
                Value(ref writer, raw, old, property.Value);
            }
            else
            {
                property.Value.WriteTo(ref writer);
            }
        }
        writer.WriteRaw("}"u8);
    }

    private static void Name(ref SimdJsonWriter writer, ref bool first, ReadOnlySpan<byte> name)
    {
        if (!first)
        {
            writer.WriteRaw(","u8);
        }
        first = false;
        writer.WritePropertyName(name);
    }

    // The stored item an item was, between two bounds; -1 for a new one.
    private static int Find(List<SimdJsonElement> old, int start, int oldEnd, List<SimdJsonElement> items, int end, int index)
    {
        SimdJsonElement item = items[index];
        if (item.ValueKind != SimdJsonValueKind.Object)
        {
            return -1;
        }
        for (int i = start; i < oldEnd; i++)
        {
            if (MergePatch.Equivalent(old[i], item))
            {
                return i; // moved
            }
        }
        bool unknown = false;
        foreach (byte[] identity in Identities)
        {
            if (!Has(item, identity, out SimdJsonElement value))
            {
                continue;
            }
            int found = Only(old, start, oldEnd, identity, value, out int count);
            if (count == 1 && Only(items, start, end, identity, value, out int same) == index && same == 1)
            {
                return found;
            }
            unknown |= count == 0;
        }
        // Nothing tells it from the others: its place does, as long as the list has as many.
        return !unknown && oldEnd == end ? index : -1;
    }

    private static int Only(List<SimdJsonElement> items, int start, int end, byte[] identity, SimdJsonElement value, out int count)
    {
        int found = -1;
        count = 0;
        for (int i = start; i < end; i++)
        {
            if (Has(items[i], identity, out SimdJsonElement other) && MergePatch.Equivalent(value, other))
            {
                found = i;
                count++;
            }
        }
        return found;
    }

    private static bool Has(SimdJsonElement value, ReadOnlySpan<byte> name, out SimdJsonElement member)
    {
        member = default;
        return value.ValueKind == SimdJsonValueKind.Object && value.TryGetProperty(name, out member) && !MergePatch.IsAbsent(member);
    }

    private static List<SimdJsonElement> Items(SimdJsonElement array)
    {
        var items = new List<SimdJsonElement>(array.GetArrayLength());
        foreach (SimdJsonElement item in array.EnumerateArray())
        {
            items.Add(item);
        }
        return items;
    }
}

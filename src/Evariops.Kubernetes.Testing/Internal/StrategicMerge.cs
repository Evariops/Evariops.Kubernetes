using System.Text.Json.Nodes;

namespace Evariops.Kubernetes.Testing.Internal;

/// <summary>
/// A strategic merge patch, as the API server applies it to its own types: objects merge, a list whose type names a merge
/// key merges by it, the others are replaced, and the directives say the rest: <c>$patch</c> (<c>replace</c>,
/// <c>delete</c>), <c>$retainKeys</c>, <c>$setElementOrder</c> and <c>$deleteFromPrimitiveList</c>.
/// </summary>
internal static class StrategicMerge
{
    private const string Directive = "$patch";
    private const string RetainKeys = "$retainKeys";
    private const string DeleteFrom = "$deleteFromPrimitiveList/";
    private const string ElementOrder = "$setElementOrder/";

    /// <summary>Applies a patch. Throws <see cref="JsonPatchException"/> with the API server's message for one it refuses.</summary>
    /// <param name="stored">The object as stored, left as it is.</param>
    /// <param name="patch">The patch, left as it is.</param>
    /// <param name="schema">The object's schema.</param>
    /// <returns>The object patched.</returns>
    public static JsonObject Apply(JsonObject stored, JsonObject patch, MergeSchema schema)
        => Merge((JsonObject)stored.DeepClone(), (JsonObject)patch.DeepClone(), schema);

    private static JsonObject Merge(JsonObject original, JsonObject patch, MergeSchema schema)
    {
        if (patch[Directive] is { } directive)
        {
            patch.Remove(Directive);
            return (string?)directive switch
            {
                "replace" => patch,
                "delete" => [],
                "merge" => Merge(original, patch, schema),
                var other => throw new JsonPatchException($"unknown patch type found: {other}"),
            };
        }
        if (patch[RetainKeys] is JsonArray retained)
        {
            patch.Remove(RetainKeys);
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonNode? name in retained)
            {
                names.Add((string)name!);
            }
            foreach (KeyValuePair<string, JsonNode?> member in (KeyValuePair<string, JsonNode?>[])[.. original])
            {
                if (!names.Contains(member.Key))
                {
                    original.Remove(member.Key);
                }
            }
        }

        // The lists' own directives, before what the patch says of the lists.
        var orders = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, JsonNode?> member in (KeyValuePair<string, JsonNode?>[])[.. patch])
        {
            if (member.Key.StartsWith(ElementOrder, StringComparison.Ordinal))
            {
                patch.Remove(member.Key);
                orders[member.Key[ElementOrder.Length..]] = member.Value as JsonArray ?? [];
            }
            else if (member.Key.StartsWith(DeleteFrom, StringComparison.Ordinal))
            {
                patch.Remove(member.Key);
                string list = member.Key[DeleteFrom.Length..];
                if (original[list] is JsonArray from)
                {
                    original[list] = Without(from, member.Value as JsonArray ?? []);
                }
            }
        }

        foreach (KeyValuePair<string, JsonNode?> member in (KeyValuePair<string, JsonNode?>[])[.. patch])
        {
            JsonNode? value = member.Value;
            patch.Remove(member.Key);
            MergeSchema inner = schema.Member(member.Key);
            if (value is null)
            {
                original.Remove(member.Key);
            }
            else if (value is JsonObject changes && original[member.Key] is JsonObject current && !inner.IsReplacedByPatch)
            {
                original.Remove(member.Key);
                original[member.Key] = Merge(current, changes, inner);
            }
            else if (value is JsonArray items && original[member.Key] is JsonArray list && inner.PatchKey is { } key)
            {
                original.Remove(member.Key);
                original[member.Key] = MergeList(list, items, key, inner, orders.Remove(member.Key, out JsonArray? order) ? order : null);
            }
            else
            {
                original[member.Key] = Added(value);
            }
        }
        foreach ((string name, JsonArray order) in orders)
        {
            if (original[name] is JsonArray list && schema.Member(name).PatchKey is { } key)
            {
                original.Remove(name);
                original[name] = MergeList(list, [], key, schema.Member(name), order);
            }
        }
        return original;
    }

    /// <summary>
    /// A value the object does not have, or has as something else: an object that says to replace, or to delete, what is not
    /// there leaves nothing, nor does such an item of a list.
    /// </summary>
    private static JsonNode? Added(JsonNode? value)
    {
        if (value is JsonObject members && members[Directive] is not null)
        {
            return new JsonObject();
        }
        if (value is not JsonArray items)
        {
            return Raw(value);
        }
        var list = new JsonArray();
        foreach (JsonNode? item in items)
        {
            if ((item as JsonObject)?[Directive] is null)
            {
                list.Add(Raw(item));
            }
        }
        return list;
    }

    /// <summary>
    /// What an added value holds, as the patch says it, without its nulls: the API server follows no directive there, so
    /// that an item a new container says to delete is added.
    /// </summary>
    private static JsonNode? Raw(JsonNode? value)
    {
        switch (value)
        {
            case JsonObject members:
                var plain = new JsonObject();
                foreach (KeyValuePair<string, JsonNode?> member in members)
                {
                    if (member.Value is not null && !member.Key.StartsWith('$'))
                    {
                        plain[member.Key] = Raw(member.Value);
                    }
                }
                return plain;
            case JsonArray items:
                var list = new JsonArray();
                foreach (JsonNode? item in items)
                {
                    list.Add(Raw(item));
                }
                return list;
            default:
                return value?.DeepClone();
        }
    }

    private static JsonArray MergeList(JsonArray original, JsonArray patch, string key, MergeSchema schema, JsonArray? order)
    {
        var stored = new List<JsonNode?>(original);
        var merged = new List<JsonNode?>(original);
        var named = new List<JsonNode?>();
        if (key.Length == 0)
        {
            foreach (JsonNode? item in patch)
            {
                named.Add(item);
                if (IndexOf(merged, item, key) < 0)
                {
                    merged.Add(item);
                }
            }
        }
        else
        {
            bool replace = false;
            foreach (JsonNode? item in patch)
            {
                if (item is not JsonObject members)
                {
                    throw new JsonPatchException("expected an object in a list merged by " + key);
                }
                switch ((string?)members[Directive])
                {
                    case null:
                        named.Add(item);
                        break;
                    case "replace":
                        replace = true;
                        break;
                    case "delete":
                        if (members[key] is null)
                        {
                            throw new JsonPatchException("delete patch type with no merge key defined");
                        }
                        merged.RemoveAll(o => JsonNode.DeepEquals(KeyOf(o, key), members[key]));
                        break;
                    case var other:
                        throw new JsonPatchException($"unknown patch type found: {other}");
                }
            }
            if (replace)
            {
                merged.Clear();
            }
            foreach (JsonNode? item in named)
            {
                if (KeyOf(item, key) is null)
                {
                    throw new JsonPatchException($"map: {item!.ToJsonString()} does not contain declared merge key: {key}");
                }
                int at = IndexOf(merged, item, key);
                if (at < 0)
                {
                    merged.Add(Raw(item));
                }
                else
                {
                    merged[at] = Merge((JsonObject)merged[at]!.DeepClone(), (JsonObject)item!.DeepClone(), schema.Items);
                }
            }
        }

        if (order is not null)
        {
            // The order names every item of the patch, in the patch's order.
            int last = -1;
            foreach (JsonNode? item in named)
            {
                int at = IndexOf([.. order], item, key);
                if (at <= last)
                {
                    throw new JsonPatchException("The order in patch list doesn't match $setElementOrder list");
                }
                last = at;
            }
        }

        // The items the patch names come in its order, the others in the stored one, interleaved as they are stored.
        List<JsonNode?> asked = order is null ? named : [.. order];
        var ofPatch = new List<JsonNode?>();
        foreach (JsonNode? item in asked)
        {
            if (IndexOf(merged, item, key) is var at and >= 0 && !ofPatch.Contains(merged[at]))
            {
                ofPatch.Add(merged[at]);
            }
        }
        var others = new List<JsonNode?>();
        foreach (JsonNode? item in merged)
        {
            if (!ofPatch.Contains(item))
            {
                others.Add(item);
            }
        }
        var result = new JsonArray();
        int left = 0, right = 0;
        while (left < others.Count || right < ofPatch.Count)
        {
            bool takeOther = right >= ofPatch.Count || left < others.Count
                && IndexOf(stored, others[left], key) is var a and >= 0 && IndexOf(stored, ofPatch[right], key) is var b and >= 0 && a < b;
            result.Add((takeOther ? others[left++] : ofPatch[right++])?.DeepClone());
        }
        return result;
    }

    private static JsonArray Without(JsonArray items, JsonArray gone)
    {
        var left = new JsonArray();
        foreach (JsonNode? item in items)
        {
            bool stays = true;
            foreach (JsonNode? other in gone)
            {
                stays &= !JsonNode.DeepEquals(item, other);
            }
            if (stays)
            {
                left.Add(item?.DeepClone());
            }
        }
        return left;
    }

    private static JsonNode? KeyOf(JsonNode? item, string key) => key.Length == 0 ? item : (item as JsonObject)?[key];

    private static int IndexOf(List<JsonNode?> items, JsonNode? item, string key)
    {
        JsonNode? wanted = KeyOf(item, key);
        for (int i = 0; i < items.Count; i++)
        {
            if (JsonNode.DeepEquals(KeyOf(items[i], key), wanted))
            {
                return i;
            }
        }
        return -1;
    }
}

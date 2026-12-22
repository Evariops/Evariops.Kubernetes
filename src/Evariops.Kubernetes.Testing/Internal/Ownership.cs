using System.Text;
using System.Text.Json.Nodes;

namespace Evariops.Kubernetes.Testing.Internal;

/// <summary>
/// Who owns which field of an object (<c>metadata.managedFields</c>), and what server-side apply does of it, as
/// structured-merge-diff does in the API server: a write takes the fields it changes from the others; an apply takes those
/// of its configuration, conflicts with the owner of one it would change, and removes those it no longer names when nobody
/// else owns them.
/// </summary>
internal sealed class Ownership
{
    /// <summary>The API server's name for who wrote the fields of an object that has no owner recorded, at its first apply.</summary>
    private const string BeforeFirstApply = "before-first-apply";

    private readonly List<Entry> _entries = [];

    private sealed class Entry
    {
        public required string Manager { get; init; }

        public required string Operation { get; init; }

        public required string? Subresource { get; init; }

        public required string ApiVersion { get; set; }

        public required string? Time { get; set; }

        public required FieldSet Fields { get; set; }
    }

    public static Ownership Read(JsonObject? metadata)
    {
        var ownership = new Ownership();
        foreach (JsonNode? node in metadata?["managedFields"] as JsonArray ?? [])
        {
            if (node is JsonObject entry)
            {
                ownership._entries.Add(new Entry
                {
                    Manager = (string?)entry["manager"] ?? "",
                    Operation = (string?)entry["operation"] ?? "",
                    Subresource = (string?)entry["subresource"],
                    ApiVersion = (string?)entry["apiVersion"] ?? "",
                    Time = (string?)entry["time"],
                    Fields = FieldSet.Parse(entry["fieldsV1"] as JsonObject),
                });
            }
        }
        return ownership;
    }

    /// <summary>Writes the owners in an object's metadata.</summary>
    public void Write(JsonObject metadata)
    {
        metadata.Remove("managedFields");
        if (_entries.Count == 0)
        {
            return;
        }
        _entries.Sort(static (a, b) =>
        {
            int order = string.CompareOrdinal(a.Operation, b.Operation);
            order = order != 0 ? order : string.CompareOrdinal(a.Time, b.Time);
            order = order != 0 ? order : string.CompareOrdinal(a.Manager, b.Manager);
            return order != 0 ? order : string.CompareOrdinal(a.Subresource, b.Subresource);
        });
        var fields = new JsonArray();
        foreach (Entry entry in _entries)
        {
            var json = new JsonObject
            {
                ["manager"] = entry.Manager,
                ["operation"] = entry.Operation,
                ["apiVersion"] = entry.ApiVersion,
                ["time"] = entry.Time,
                ["fieldsType"] = "FieldsV1",
                ["fieldsV1"] = entry.Fields.ToJson(),
            };
            if (entry.Subresource is not null)
            {
                json["subresource"] = entry.Subresource;
            }
            fields.Add((JsonNode)json);
        }
        metadata["managedFields"] = fields;
    }

    /// <summary>Whether the owners are the same, whenever they wrote.</summary>
    public bool SameAs(Ownership other)
    {
        if (_entries.Count != other._entries.Count)
        {
            return false;
        }
        foreach (Entry entry in _entries)
        {
            if (other.Find(entry.Manager, entry.Operation, entry.Subresource) is not { } theirs || !entry.Fields.SetEquals(theirs.Fields))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>A write other than an apply: its manager takes what it changed, the others lose it.</summary>
    public void Update(string manager, string? subresource, string apiVersion, FieldChanges changes, string now)
    {
        Entry? mine = Find(manager, "Update", subresource);
        Take(changes, except: mine);
        if (changes.Set.IsEmpty && changes.Removed.IsEmpty)
        {
            return;
        }
        if (mine is null)
        {
            _entries.Add(mine = new Entry { Manager = manager, Operation = "Update", Subresource = subresource, ApiVersion = apiVersion, Time = now, Fields = new FieldSet() });
        }
        mine.Fields.ExceptWith(changes.Removed);
        mine.Fields.UnionWith(changes.Set);
        mine.ApiVersion = apiVersion;
        mine.Time = now;
        if (mine.Fields.IsEmpty)
        {
            _entries.Remove(mine);
        }
    }

    /// <summary>Everything of an object that no one owns yet, before its first apply.</summary>
    public void AdoptUnowned(JsonObject stored, MergeSchema schema, string apiVersion, string? now)
    {
        if (_entries.Count > 0)
        {
            return;
        }
        FieldSet fields = Own(FieldSet.Of(stored, schema), null, statusApart: false);
        if (!fields.IsEmpty)
        {
            _entries.Add(new Entry { Manager = BeforeFirstApply, Operation = "Update", Subresource = null, ApiVersion = apiVersion, Time = now, Fields = fields });
        }
    }

    /// <summary>
    /// Applies a configuration on an object as stored, none when it does not exist yet: the object it makes, and the
    /// conflicts that refuse it. <paramref name="fields"/> are those the configuration names and a writer can own.
    /// </summary>
    public (JsonObject Result, List<Conflict> Conflicts, List<Emptied> Emptied) Apply(JsonObject? stored, JsonObject applied, FieldSet fields, MergeSchema schema,
        string manager, string? subresource, string apiVersion, bool force)
    {
        Entry? mine = Find(manager, "Apply", subresource);
        FieldSet? before = mine?.Fields;
        if (mine is null)
        {
            _entries.Add(mine = new Entry { Manager = manager, Operation = "Apply", Subresource = subresource, ApiVersion = apiVersion, Time = null, Fields = fields });
        }
        mine.Fields = fields;
        mine.ApiVersion = apiVersion;

        var result = (JsonObject)(stored is null ? applied.DeepClone() : Merge(stored, applied, schema)!);
        var emptied = new List<Emptied>();
        if (before is not null)
        {
            result = Prune(result, before, schema, emptied);
        }
        FieldChanges changes = FieldChanges.Between(stored, result, schema);
        var conflicts = new List<Conflict>();
        if (!force)
        {
            foreach (Entry entry in _entries)
            {
                if (entry != mine && entry.Fields.Intersect(changes.Set) is { IsEmpty: false } taken)
                {
                    conflicts.Add(new Conflict(entry.Manager, entry.Operation, entry.Subresource, entry.ApiVersion, entry.Time, taken.Paths()));
                }
            }
        }
        Take(changes, except: mine);
        if (mine.Fields.IsEmpty)
        {
            _entries.Remove(mine);
        }
        return (result, conflicts, emptied);
    }

    /// <summary>Dates the entry of a manager, once something changed.</summary>
    public void Date(string manager, string operation, string? subresource, string now)
    {
        if (Find(manager, operation, subresource) is { } entry)
        {
            entry.Time = now;
        }
    }

    /// <summary>
    /// Of a set of fields, those a writer can own: not the object's identity nor its versions, and the status through its
    /// own endpoint alone.
    /// </summary>
    public static FieldSet Own(FieldSet fields, string? subresource, bool statusApart)
    {
        fields.IsMember = false;
        fields.Remove("f:apiVersion");
        fields.Remove("f:kind");
        if (fields.Find("f:metadata") is { } metadata)
        {
            foreach (string name in (string[])["name", "namespace", "creationTimestamp", "deletionTimestamp", "deletionGracePeriodSeconds", "selfLink", "uid", "generation", "managedFields", "resourceVersion"])
            {
                metadata.Remove("f:" + name);
            }
            metadata.IsMember = false;
            if (metadata.IsEmpty)
            {
                fields.Remove("f:metadata");
            }
        }
        if (subresource is null && statusApart)
        {
            fields.Remove("f:status");
        }
        else if (subresource == "status")
        {
            foreach (string element in (string[])[.. fields.Children.Keys])
            {
                if (element != "f:status")
                {
                    fields.Remove(element);
                }
            }
        }
        return fields;
    }

    private void Take(FieldChanges changes, Entry? except)
    {
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            Entry entry = _entries[i];
            if (entry == except)
            {
                continue;
            }
            entry.Fields.ExceptWith(changes.Set);
            entry.Fields.ExceptWith(changes.Removed);
            if (entry.Fields.IsEmpty)
            {
                _entries.RemoveAt(i);
            }
        }
    }

    private Entry? Find(string manager, string operation, string? subresource)
    {
        foreach (Entry entry in _entries)
        {
            if (entry.Manager == manager && entry.Operation == operation && entry.Subresource == subresource)
            {
                return entry;
            }
        }
        return null;
    }

    /// <summary>The object with the configuration merged in: member by member, item by item where the schema has keys.</summary>
    private static JsonNode? Merge(JsonNode? stored, JsonNode? applied, MergeSchema schema)
    {
        if (applied is JsonObject configuration && stored is JsonObject present && !schema.IsAtomic)
        {
            var merged = (JsonObject)present.DeepClone();
            foreach (KeyValuePair<string, JsonNode?> member in configuration)
            {
                merged[member.Key] = Merge(present[member.Key], member.Value, schema.Member(member.Key));
            }
            return merged;
        }
        if (applied is JsonArray items && stored is JsonArray there && schema.IsAssociative)
        {
            return MergeItems(there, items, schema);
        }
        return applied?.DeepClone();
    }

    /// <summary>
    /// The items of both lists, in the order of the configuration for those it names, the others where they stood: the walk
    /// of structured-merge-diff over the two lists at once.
    /// </summary>
    private static JsonArray MergeItems(JsonArray stored, JsonArray applied, MergeSchema schema)
    {
        SortedDictionary<string, JsonNode?> left = FieldChanges.Keyed(stored, schema);
        SortedDictionary<string, JsonNode?> right = FieldChanges.Keyed(applied, schema);
        var shared = new Queue<string>();
        foreach (JsonNode? item in applied)
        {
            if (left.ContainsKey(schema.ElementOf(item)))
            {
                shared.Enqueue(schema.ElementOf(item));
            }
        }
        string? next = shared.TryDequeue(out string? first) ? first : null;
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var merged = new JsonArray();
        for (int l = 0, r = 0; l < stored.Count || r < applied.Count;)
        {
            if (l < stored.Count)
            {
                string element = schema.ElementOf(stored[l]);
                if (r < applied.Count && element != schema.ElementOf(applied[r]) && right.ContainsKey(element) && next is not null && next != element)
                {
                    l++; // named by both, but another of those comes first in the configuration
                    continue;
                }
                if (!right.ContainsKey(element))
                {
                    merged.Add(stored[l]?.DeepClone());
                    l++;
                    continue;
                }
                if (taken.Contains(element) || r < applied.Count && element == schema.ElementOf(applied[r]))
                {
                    l++;
                }
            }
            if (r < applied.Count)
            {
                string element = schema.ElementOf(applied[r]);
                taken.Add(element);
                merged.Add(Merge(left.TryGetValue(element, out JsonNode? there) ? there : null, right[element], schema.Items));
                r++;
                if (next == element)
                {
                    next = shared.TryDequeue(out string? following) ? following : null;
                }
            }
        }
        return merged;
    }

    /// <summary>
    /// Removes what a manager named before and no one owns now, by the set operations of structured-merge-diff rather than a
    /// shortcut: what they do at the edges, an entry of a map owned in part, an object left empty, is what the API server does.
    /// </summary>
    private JsonObject Prune(JsonObject merged, FieldSet before, MergeSchema schema, List<Emptied> emptied)
    {
        FieldSet last = before.Clone();
        last.InsertDeclared(schema);
        var pruned = (JsonObject?)RemoveItems(merged, last, schema, "", []) ?? [];

        // Back what the others own, and what the new configuration names.
        var managed = new FieldSet();
        foreach (Entry entry in _entries)
        {
            managed.UnionWith(entry.Fields);
        }
        managed.InsertDeclared(schema);
        FieldSet all = Declared(merged, schema);
        FieldSet gone = all.Clone();
        FieldSet kept = Declared(pruned, schema);
        kept.UnionWith(managed);
        gone.ExceptWith(kept);
        pruned = (JsonObject?)RemoveItems(merged, gone, schema, "", []) ?? [];

        // Back what the manager did not name before.
        gone = all;
        gone.ExceptWith(Declared(pruned, schema));
        return (JsonObject?)RemoveItems(merged, gone.Intersect(last), schema, "", emptied) ?? [];
    }

    private static FieldSet Declared(JsonObject value, MergeSchema schema)
    {
        FieldSet fields = FieldSet.Of(value, schema);
        fields.InsertDeclared(schema);
        return fields;
    }

    /// <summary>The value without the fields of a set; nothing when nothing is left of it, which the API server writes as a null.</summary>
    private static JsonNode? RemoveItems(JsonNode? value, FieldSet gone, MergeSchema schema, string path, List<Emptied> emptied)
    {
        if (value is JsonObject members && !schema.IsAtomic)
        {
            var left = new JsonObject();
            foreach (KeyValuePair<string, JsonNode?> member in members)
            {
                FieldSet? inside = gone.Find("f:" + member.Key);
                if (inside is { IsMember: true })
                {
                    continue;
                }
                string at = path.Length == 0 ? member.Key : path + "." + member.Key;
                left[member.Key] = inside is null ? member.Value?.DeepClone() : Inside(member.Value, inside, schema.Member(member.Key), at, emptied);
            }
            return left.Count > 0 ? left : null;
        }
        if (value is JsonArray items && schema.IsAssociative)
        {
            var left = new JsonArray();
            for (int i = 0; i < items.Count; i++)
            {
                FieldSet? inside = gone.Find(schema.ElementOf(items[i]));
                if (inside is { IsMember: true })
                {
                    continue;
                }
                left.Add(inside is null ? items[i]?.DeepClone() : Inside(items[i], inside, schema.Items, $"{path}[{left.Count}]", emptied));
            }
            return left.Count > 0 ? left : null;
        }
        return value is JsonObject or JsonArray ? null : value?.DeepClone();
    }

    private static JsonNode? Inside(JsonNode? value, FieldSet gone, MergeSchema schema, string path, List<Emptied> emptied)
    {
        JsonNode? left = RemoveItems(value, gone, schema, path, emptied);
        if (left is null && value is not null && !schema.IsNullable)
        {
            emptied.Add(new Emptied(path, value is JsonArray ? "array" : "object"));
        }
        return left;
    }

    /// <summary>An object or a list an apply left without a field, while something else keeps it there: a null, which a CRD refuses.</summary>
    internal readonly record struct Emptied(string Path, string Type);

    /// <summary>The fields a manager owns that an apply would change.</summary>
    internal sealed record Conflict(string Manager, string Operation, string? Subresource, string ApiVersion, string? Time, List<string> Fields)
    {
        public string Owner => $"conflict with \"{Manager}\"{(Subresource is null ? "" : $" with subresource \"{Subresource}\"")}"
            + (Operation == "Update" ? $" using {ApiVersion}{(Time is null ? "" : " at " + Time)}" : "");
    }

    /// <summary>The API server's message: <c>Apply failed with 1 conflict: conflict with "kubectl": .spec.replicas</c>.</summary>
    public static string Describe(List<Conflict> conflicts)
    {
        int count = 0;
        foreach (Conflict conflict in conflicts)
        {
            count += conflict.Fields.Count;
        }
        if (count == 1)
        {
            return $"Apply failed with 1 conflict: {conflicts[0].Owner}: {conflicts[0].Fields[0]}";
        }
        var text = new StringBuilder($"Apply failed with {count} conflicts: ");
        for (int i = 0; i < conflicts.Count; i++)
        {
            text.Append(i > 0 ? "\n" : "").Append(conflicts[i].Owner.Replace("conflict with", "conflicts with", StringComparison.Ordinal)).Append(':');
            foreach (string field in conflicts[i].Fields)
            {
                text.Append("\n- ").Append(field);
            }
        }
        return text.ToString();
    }
}

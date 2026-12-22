using System.Text;
using System.Text.Json.Nodes;

namespace Evariops.Kubernetes.Testing.Internal;

/// <summary>
/// A set of fields, as <c>managedFields</c> records them (<c>FieldsV1</c>): a tree of path elements, <c>f:name</c>,
/// <c>k:{"name":"web"}</c>, <c>v:"a"</c>, where a node is a field of the set or only leads to some.
/// </summary>
internal sealed class FieldSet
{
    private readonly SortedDictionary<string, FieldSet> _children = new(StringComparer.Ordinal);

    /// <summary>Whether the field itself is in the set: a value, an item, or an object as such.</summary>
    public bool IsMember { get; set; }

    public bool IsEmpty => !IsMember && _children.Count == 0;

    public IReadOnlyDictionary<string, FieldSet> Children => _children;

    public FieldSet? Find(string element) => _children.TryGetValue(element, out FieldSet? child) ? child : null;

    public void Remove(string element) => _children.Remove(element);

    /// <summary>Adds the field at a path.</summary>
    public void Insert(List<string> path)
    {
        FieldSet node = this;
        foreach (string element in path)
        {
            if (!node._children.TryGetValue(element, out FieldSet? child))
            {
                node._children[element] = child = new FieldSet();
            }
            node = child;
        }
        node.IsMember = true;
    }

    /// <summary>The fields of a value: its scalars, its atomic values, its empty objects, the entries of its maps, the items of its keyed lists.</summary>
    public static FieldSet Of(JsonNode? value, MergeSchema schema)
    {
        var set = new FieldSet();
        set.Collect(value, schema, []);
        return set;
    }

    private void Collect(JsonNode? value, MergeSchema schema, List<string> path)
    {
        switch (value)
        {
            case JsonObject { Count: > 0 } members when !schema.IsAtomic:
                foreach (KeyValuePair<string, JsonNode?> member in members)
                {
                    path.Add("f:" + member.Key);
                    Collect(member.Value, schema.Member(member.Key), path);
                    if (schema.IsEntry(member.Key))
                    {
                        Insert(path);
                    }
                    path.RemoveAt(path.Count - 1);
                }
                break;
            case JsonArray { Count: > 0 } items when schema.IsAssociative:
                foreach (JsonNode? item in items)
                {
                    path.Add(schema.ElementOf(item));
                    Insert(path);
                    if (!schema.IsSet && item is JsonObject)
                    {
                        Collect(item, schema.Items, path);
                    }
                    path.RemoveAt(path.Count - 1);
                }
                break;
            case JsonArray when schema.IsAssociative:
                break; // an empty list says nothing of its items, and is owned by no one
            default:
                Insert(path);
                break;
        }
    }

    public FieldSet Clone()
    {
        var copy = new FieldSet();
        copy.UnionWith(this);
        return copy;
    }

    /// <summary>Makes members of the declared fields the set only goes through: <c>spec</c> with <c>spec.size</c>, not an entry of a map.</summary>
    public void InsertDeclared(MergeSchema schema)
    {
        foreach ((string element, FieldSet child) in _children)
        {
            if (element.StartsWith("f:", StringComparison.Ordinal))
            {
                child.IsMember |= !schema.IsEntry(element[2..]);
                child.InsertDeclared(schema.Member(element[2..]));
            }
            else
            {
                child.InsertDeclared(schema.Items);
            }
        }
    }

    public void UnionWith(FieldSet other)
    {
        IsMember |= other.IsMember;
        foreach ((string element, FieldSet theirs) in other._children)
        {
            if (!_children.TryGetValue(element, out FieldSet? child))
            {
                _children[element] = child = new FieldSet();
            }
            child.UnionWith(theirs);
        }
    }

    public void ExceptWith(FieldSet other)
    {
        IsMember &= !other.IsMember;
        foreach ((string element, FieldSet theirs) in other._children)
        {
            if (_children.TryGetValue(element, out FieldSet? child))
            {
                child.ExceptWith(theirs);
                if (child.IsEmpty)
                {
                    _children.Remove(element);
                }
            }
        }
    }

    public FieldSet Intersect(FieldSet other)
    {
        var both = new FieldSet { IsMember = IsMember && other.IsMember };
        foreach ((string element, FieldSet child) in _children)
        {
            if (other._children.TryGetValue(element, out FieldSet? theirs) && child.Intersect(theirs) is { IsEmpty: false } common)
            {
                both._children[element] = common;
            }
        }
        return both;
    }

    public bool SetEquals(FieldSet other)
    {
        if (IsMember != other.IsMember || _children.Count != other._children.Count)
        {
            return false;
        }
        foreach ((string element, FieldSet child) in _children)
        {
            if (!other._children.TryGetValue(element, out FieldSet? theirs) || !child.SetEquals(theirs))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>The set as <c>fieldsV1</c> writes it.</summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject();
        if (IsMember && _children.Count > 0)
        {
            json["."] = new JsonObject();
        }
        foreach ((string element, FieldSet child) in _children)
        {
            json[element] = child.ToJson();
        }
        return json;
    }

    public static FieldSet Parse(JsonObject? json, bool root = true)
    {
        var set = new FieldSet { IsMember = !root && json is null or { Count: 0 } };
        foreach (KeyValuePair<string, JsonNode?> member in json ?? [])
        {
            if (member.Key == ".")
            {
                set.IsMember = true;
            }
            else
            {
                set._children[member.Key] = Parse(member.Value as JsonObject, root: false);
            }
        }
        return set;
    }

    /// <summary>The paths of the set, as the API server names them in a conflict: <c>.spec.containers[name="web"].image</c>.</summary>
    public List<string> Paths()
    {
        var paths = new List<string>();
        Write(new StringBuilder(), paths);
        return paths;
    }

    private void Write(StringBuilder path, List<string> paths)
    {
        if (IsMember)
        {
            paths.Add(path.ToString());
        }
        foreach ((string element, FieldSet child) in _children)
        {
            int length = path.Length;
            if (element.StartsWith("f:", StringComparison.Ordinal))
            {
                path.Append('.').Append(element, 2, element.Length - 2);
            }
            else if (element.StartsWith("k:", StringComparison.Ordinal))
            {
                path.Append('[');
                bool first = true;
                foreach (KeyValuePair<string, JsonNode?> key in JsonNode.Parse(element[2..])!.AsObject())
                {
                    path.Append(first ? "" : ",").Append(key.Key).Append('=').Append(key.Value?.ToJsonString() ?? "null");
                    first = false;
                }
                path.Append(']');
            }
            else
            {
                path.Append("[=").Append(element, 2, element.Length - 2).Append(']');
            }
            child.Write(path, paths);
            path.Length = length;
        }
    }
}

/// <summary>What changed between two states of an object, field by field.</summary>
internal sealed class FieldChanges
{
    /// <summary>The fields set or changed.</summary>
    public FieldSet Set { get; } = new();

    /// <summary>The fields removed.</summary>
    public FieldSet Removed { get; } = new();

    public static FieldChanges Between(JsonNode? before, JsonNode? after, MergeSchema schema)
    {
        var changes = new FieldChanges();
        changes.Walk(before, after, after is null, schema, []);
        return changes;
    }

    /// <param name="before">The value before.</param>
    /// <param name="after">The value after.</param>
    /// <param name="gone">Whether nothing is there after: a member left null by an apply is there still, and its owners keep it.</param>
    /// <param name="schema">The value's schema.</param>
    /// <param name="path">Where it is.</param>
    private void Walk(JsonNode? before, JsonNode? after, bool gone, MergeSchema schema, List<string> path)
    {
        if (before is null && after is null)
        {
            return;
        }
        if (!schema.IsAtomic && before is null or JsonObject && after is null or JsonObject
            && ((before as JsonObject)?.Count > 0 || (after as JsonObject)?.Count > 0))
        {
            var old = before as JsonObject;
            var now = after as JsonObject;
            foreach (KeyValuePair<string, JsonNode?> member in old ?? [])
            {
                Step("f:" + member.Key, member.Value, now?[member.Key], now?.ContainsKey(member.Key) != true, schema.Member(member.Key), path);
            }
            foreach (KeyValuePair<string, JsonNode?> member in now ?? [])
            {
                if (old?[member.Key] is null)
                {
                    Step("f:" + member.Key, null, member.Value, false, schema.Member(member.Key), path);
                }
            }
        }
        else if (schema.IsAssociative && before is null or JsonArray && after is null or JsonArray
            && ((before as JsonArray)?.Count > 0 || (after as JsonArray)?.Count > 0))
        {
            SortedDictionary<string, JsonNode?> old = Keyed(before as JsonArray, schema);
            SortedDictionary<string, JsonNode?> now = Keyed(after as JsonArray, schema);
            foreach ((string element, JsonNode? item) in old)
            {
                bool stays = now.TryGetValue(element, out JsonNode? kept);
                Step(element, item, kept, !stays, schema.Items, path);
            }
            foreach ((string element, JsonNode? item) in now)
            {
                if (!old.ContainsKey(element))
                {
                    Step(element, null, item, false, schema.Items, path);
                }
            }
        }
        else
        {
            if (gone)
            {
                Removed.Insert(path);
            }
            else if (after is null)
            {
                return;
            }
            else if (before is null || !JsonNode.DeepEquals(before, after))
            {
                Set.Insert(path);
            }
            return;
        }
        // An object or a list that appears, or goes, is a change of its own beside its content's.
        if (before is null)
        {
            Set.Insert(path);
        }
        else if (gone)
        {
            Removed.Insert(path);
        }
    }

    private void Step(string element, JsonNode? before, JsonNode? after, bool gone, MergeSchema schema, List<string> path)
    {
        path.Add(element);
        Walk(before, after, gone, schema, path);
        path.RemoveAt(path.Count - 1);
    }

    internal static SortedDictionary<string, JsonNode?> Keyed(JsonArray? items, MergeSchema schema)
    {
        var keyed = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (JsonNode? item in items ?? [])
        {
            keyed[schema.ElementOf(item)] = item;
        }
        return keyed;
    }
}

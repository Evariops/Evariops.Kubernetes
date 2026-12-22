using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;

namespace Evariops.Kubernetes.Testing.Internal;

/// <summary>
/// How a value is merged and owned (structured merge): an object member by member, a list whole, unless the schema says
/// otherwise — a list keyed by its items' members, a set, an object replaced as a whole.
/// </summary>
internal sealed class MergeSchema
{
    /// <summary>What nothing is known of: objects by member, lists whole.</summary>
    public static readonly MergeSchema Default = new();

    /// <summary>The same in the API's own types, whose rules leave out the members that have none: they are declared all the same.</summary>
    private static readonly MergeSchema Declared = CreateDeclared();

    private static MergeSchema CreateDeclared()
    {
        var schema = new MergeSchema { _isDeclared = true };
        schema.Items = schema;
        return schema;
    }

    /// <summary>A value replaced as a whole.</summary>
    private static readonly MergeSchema Whole = new() { IsAtomic = true };

    private static readonly System.Text.Json.JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly Dictionary<string, MergeSchema> Types = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, MergeSchema> BuiltIn = ReadRules(BuiltInMergeRules.Text);

    private readonly Dictionary<string, MergeSchema> _members = new(StringComparer.Ordinal);
    private MergeSchema? _values; // of a map
    private bool _isDeclared;

    /// <summary>Whether the value is replaced, and owned, as a whole.</summary>
    public bool IsAtomic { get; private init; }

    /// <summary>The members that make the key of a list's items; <see langword="null"/> when it is not such a list.</summary>
    public (string Name, string? Default)[]? Keys { get; private init; }

    /// <summary>Whether a list is a set of scalars.</summary>
    public bool IsSet { get; private init; }

    /// <summary>
    /// The member a strategic merge patch merges a list by; empty for a list of scalars it adds to; <see langword="null"/>
    /// for a list it replaces.
    /// </summary>
    public string? PatchKey { get; private init; }

    /// <summary>Whether a strategic merge patch replaces the object.</summary>
    public bool IsReplacedByPatch { get; private init; }

    /// <summary>Whether an object is a map, whose entries are not declared.</summary>
    public bool IsMap { get; private init; }

    /// <summary>Whether a list is written even when it is empty.</summary>
    public bool IsKeptEmpty { get; private init; }

    /// <summary>Whether a CRD lets the value be null.</summary>
    public bool IsNullable { get; private init; }

    /// <summary>Whether this is one of the API's own types, read without its nulls, rather than a custom resource, which refuses them.</summary>
    public bool IsBuiltIn => _isDeclared;

    /// <summary>The schema of a list's items.</summary>
    public MergeSchema Items { get; private set; } = Whole;

    /// <summary>Whether a list is merged item by item.</summary>
    public bool IsAssociative => Keys is not null || IsSet;

    /// <summary>The schema of a member of an object.</summary>
    public MergeSchema Member(string name)
        => _members.TryGetValue(name, out MergeSchema? member) ? member : _values ?? (_isDeclared ? Declared : Default);

    /// <summary>Whether a member is an entry of a map, owned as such beside its content, rather than a field the type declares.</summary>
    public bool IsEntry(string name) => IsMap || (!_isDeclared && !_members.ContainsKey(name));

    /// <summary>
    /// The schema of a resource: the API's own types, or the one a CRD gave. A resource registered without its CRD has the
    /// metadata of any object, and <c>status.conditions</c> keyed by type, as this library's generator writes them.
    /// </summary>
    public static MergeSchema Of(string resourceId) => BuiltIn.TryGetValue(resourceId, out MergeSchema? schema) ? schema : Unknown;

    private static readonly MergeSchema Unknown = CreateUnknown();

    private static MergeSchema CreateUnknown()
    {
        var status = new MergeSchema();
        status._members["conditions"] = new MergeSchema { Keys = [("type", null)], Items = Default };
        var schema = new MergeSchema();
        schema._members["metadata"] = Types["V1ObjectMeta"];
        schema._members["status"] = status;
        return schema;
    }

    /// <summary>The schema of a version of a CRD, from its <c>openAPIV3Schema</c>.</summary>
    public static MergeSchema OfCustomResource(JsonObject? openApi)
    {
        MergeSchema schema = openApi is null ? new MergeSchema() : FromOpenApi(openApi);
        schema._members["metadata"] = Types["V1ObjectMeta"];
        return schema;
    }

    private static MergeSchema FromOpenApi(JsonObject openApi)
    {
        bool nullable = openApi["nullable"] is JsonValue value && value.TryGetValue(out bool yes) && yes;
        if ((string?)openApi["x-kubernetes-map-type"] == "atomic")
        {
            return Whole;
        }
        if (openApi["items"] is JsonObject items)
        {
            switch ((string?)openApi["x-kubernetes-list-type"])
            {
                case "set":
                    return new MergeSchema { IsSet = true, IsNullable = nullable };
                case "map":
                    var keys = new List<(string, string?)>();
                    foreach (JsonNode? key in openApi["x-kubernetes-list-map-keys"] as JsonArray ?? [])
                    {
                        keys.Add(((string)key!, (items["properties"]?[(string)key!]?["default"] as JsonValue)?.ToString()));
                    }
                    return new MergeSchema { Keys = [.. keys], Items = FromOpenApi(items), IsNullable = nullable };
                default:
                    return Whole;
            }
        }
        var schema = new MergeSchema { IsNullable = nullable };
        foreach (KeyValuePair<string, JsonNode?> property in openApi["properties"] as JsonObject ?? [])
        {
            if (property.Value is JsonObject member)
            {
                schema._members[property.Key] = FromOpenApi(member);
            }
        }
        if (openApi["additionalProperties"] is JsonObject values)
        {
            schema._values = FromOpenApi(values);
        }
        return schema;
    }

    /// <summary>The path element of a list's item, as <c>FieldsV1</c> writes it: <c>k:{"name":"web"}</c>, <c>v:"a"</c>.</summary>
    public string ElementOf(JsonNode? item)
    {
        if (Keys is null)
        {
            return "v:" + (item is null ? "null" : item.ToJsonString(Relaxed));
        }
        var names = new List<(string Name, string? Default)>(Keys);
        names.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        var text = new StringBuilder("k:{");
        foreach ((string name, string? fallback) in names)
        {
            if (text.Length > 3)
            {
                text.Append(',');
            }
            JsonNode? value = item is JsonObject members ? members[name] : null;
            text.Append('"').Append(name).Append("\":").Append((value ?? (fallback is null ? null : JsonValue.Create(fallback)))?.ToJsonString(Relaxed) ?? "null");
        }
        return text.Append('}').ToString();
    }

    // ---- The rules of the API's own types (tools/ModelGenerator). ----

    private static Dictionary<string, MergeSchema> ReadRules(string text)
    {
        var resources = new Dictionary<string, MergeSchema>(StringComparer.Ordinal);
        var lines = new List<string>();
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length > 0)
            {
                lines.Add(line);
            }
        }
        // Every type first: they name each other in any order.
        foreach (string line in lines)
        {
            if (line.IndexOf(' ', StringComparison.Ordinal) is var space and > 0)
            {
                Types[line[..space]] = new MergeSchema { _isDeclared = true, IsAtomic = line.AsSpan(space).StartsWith(" !") };
            }
        }
        foreach (string line in lines)
        {
            string[] parts = line.Split(' ');
            if (parts.Length == 1)
            {
                int arrow = line.IndexOf('>', StringComparison.Ordinal);
                resources[line[..arrow]] = Types[line[(arrow + 1)..]];
                continue;
            }
            for (int i = 1; i < parts.Length; i++)
            {
                if (parts[i] != "!")
                {
                    ReadMember(Types[parts[0]], parts[i]);
                }
            }
        }
        return resources;
    }

    // name[=m:key,key|default|=s|=a][+[key]][~][#][^][*][%][>Type]
    private static void ReadMember(MergeSchema owner, string member)
    {
        int arrow = member.IndexOf('>', StringComparison.Ordinal);
        MergeSchema? type = arrow < 0 ? null : Types[member[(arrow + 1)..]];
        string marks = arrow < 0 ? member : member[..arrow];
        bool Marked(char mark)
        {
            bool found = marks.EndsWith(mark);
            marks = found ? marks[..^1] : marks;
            return found;
        }
        bool isFree = Marked('%'), isRequired = Marked('*'), isMap = Marked('^'), isReplaced = Marked('#');
        _ = Marked('~');
        int plus = marks.IndexOf('+', StringComparison.Ordinal), equal = marks.IndexOf('=', StringComparison.Ordinal);
        string? patchKey = plus < 0 ? null : marks[(plus + 1)..];
        marks = plus < 0 ? marks : marks[..plus];
        string name = equal < 0 ? marks : marks[..equal], rule = equal < 0 ? "" : marks[(equal + 1)..];

        List<(string Name, string? Default)>? keys = null;
        if (rule.StartsWith("m:", StringComparison.Ordinal))
        {
            keys = [];
            foreach (string key in rule[2..].Split(','))
            {
                int bar = key.IndexOf('|', StringComparison.Ordinal);
                keys.Add(bar < 0 ? (key, null) : (key[..bar], key[(bar + 1)..]));
            }
        }
        if (type is not null && rule.Length == 0 && !isMap && !isReplaced && !isRequired)
        {
            owner._members[name] = type;
            return;
        }
        var schema = new MergeSchema
        {
            _isDeclared = !isFree,
            IsAtomic = rule == "a" || isFree || (isReplaced && type?.IsAtomic == true),
            IsSet = rule == "s",
            Keys = keys is null ? null : [.. keys],
            Items = type ?? Declared,
            PatchKey = patchKey is "" && keys is not null ? keys[0].Name : patchKey,
            IsReplacedByPatch = isReplaced,
            IsMap = isMap,
            IsKeptEmpty = isRequired,
            _values = isMap ? type ?? Declared : null,
        };
        if (isReplaced)
        {
            foreach (KeyValuePair<string, MergeSchema> known in type?._members ?? [])
            {
                schema._members[known.Key] = known.Value;
            }
        }
        owner._members[name] = schema;
    }

    /// <summary>
    /// Removes what the API server does not write back of its own types: a null, and a list or a map left empty. In a
    /// custom resource, only the metadata is such a type.
    /// </summary>
    public void RemoveEmpty(JsonObject value)
    {
        foreach (KeyValuePair<string, JsonNode?> member in (KeyValuePair<string, JsonNode?>[])[.. value])
        {
            MergeSchema schema = Member(member.Key);
            if (_isDeclared && !IsMap && (member.Value is null
                || schema._isDeclared && !schema.IsKeptEmpty && (member.Value is JsonArray { Count: 0 } || schema.IsMap && member.Value is JsonObject { Count: 0 })))
            {
                value.Remove(member.Key);
            }
            else if (member.Value is JsonObject members)
            {
                schema.RemoveEmpty(members);
            }
            else if (member.Value is JsonArray items && schema._isDeclared)
            {
                // A list replaced whole has the schema of its items' type for its own.
                MergeSchema type = schema.Items._isDeclared ? schema.Items : schema;
                foreach (JsonNode? item in items)
                {
                    if (item is JsonObject of)
                    {
                        type.RemoveEmpty(of);
                    }
                }
            }
        }
    }
}

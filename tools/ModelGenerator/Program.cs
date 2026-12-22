// Writes the Kubernetes models of Evariops.Kubernetes.Client from the pinned OpenAPI (swagger 2.0) specification.
//
//   dotnet run --project tools/ModelGenerator -- [--check]
//
// The roots are listed in roots.txt; the generator takes them and every type they reference (their transitive
// closure). Each type becomes one file under src/Evariops.Kubernetes.Client/Models/Generated, marked
// [SimdJsonSerializable] so that SimdJson's source generator writes its codec at build time (PLAN D9, L1.3).
//
// Names are KubernetesClient's: the version then the type (V1Pod), and the group in front when two groups share a
// type name across the whole specification (Corev1Event, Eventsv1Event). A type the client models by hand (Time,
// Quantity, IntOrString, free-form JSON) maps to its hand-written counterpart.
//
// It also writes src/Evariops.Kubernetes.Testing/Generated/BuiltInMergeRules.g.cs: how server-side apply merges the lists
// and the maps of those types (x-kubernetes-list-type, -list-map-keys, -map-type), and how a strategic merge patch does
// (x-kubernetes-patch-strategy, -patch-merge-key), which the fake API server follows.
//
// --check writes nothing: it exits with 1 when a generated file is missing, stale or extra (the CI job `generated`).

using System.Globalization;
using System.Text;
using System.Text.Json;

string root = FindRepositoryRoot();
string specPath = Path.Combine(root, "tools", "openapi", "v1.38.0", "swagger.json");
string rootsPath = Path.Combine(root, "tools", "ModelGenerator", "roots.txt");
string modelsDirectory = Path.Combine(root, "src", "Evariops.Kubernetes.Client", "Models", "Generated");
string rulesDirectory = Path.Combine(root, "src", "Evariops.Kubernetes.Testing", "Generated");
bool check = args.Contains("--check");

using JsonDocument spec = JsonDocument.Parse(File.ReadAllBytes(specPath));
JsonElement definitions = spec.RootElement.GetProperty("definitions");

var generator = new Generator(definitions, spec.RootElement.GetProperty("paths"));
string[] roots = File.ReadAllLines(rootsPath)
    .Select(line => line.Trim())
    .Where(line => line.Length > 0 && !line.StartsWith('#'))
    .ToArray();

(string Directory, SortedDictionary<string, string> Files)[] outputs =
[
    (modelsDirectory, generator.Generate(roots)),
    (rulesDirectory, new SortedDictionary<string, string>(StringComparer.Ordinal) { ["BuiltInMergeRules.g.cs"] = generator.EmitMergeRules() }),
];

if (check)
{
    var stale = new List<string>();
    foreach ((string directory, SortedDictionary<string, string> files) in outputs)
    {
        foreach ((string name, string content) in files)
        {
            string path = Path.Combine(directory, name);
            if (!File.Exists(path) || File.ReadAllText(path) != content)
            {
                stale.Add(name);
            }
        }
        stale.AddRange(Extra(directory, files).Select(path => Path.GetFileName(path) + " (extra)"));
    }
    if (stale.Count > 0)
    {
        Console.Error.WriteLine($"{stale.Count} generated file(s) are not up to date; run `dotnet run --project tools/ModelGenerator`:");
        foreach (string name in stale)
        {
            Console.Error.WriteLine("  " + name);
        }
        return 1;
    }
    Console.WriteLine($"{outputs.Sum(o => o.Files.Count)} generated files are up to date.");
    return 0;
}

foreach ((string directory, SortedDictionary<string, string> files) in outputs)
{
    Directory.CreateDirectory(directory);
    foreach (string path in Extra(directory, files))
    {
        File.Delete(path);
    }
    foreach ((string name, string content) in files)
    {
        File.WriteAllText(Path.Combine(directory, name), content);
    }
    Console.WriteLine($"{files.Count} files written to {Path.GetRelativePath(root, directory)}.");
}
return 0;

static string[] Extra(string directory, SortedDictionary<string, string> files)
    => Directory.Exists(directory) ? [.. Directory.GetFiles(directory, "*.g.cs").Where(path => !files.ContainsKey(Path.GetFileName(path)))] : [];

static string FindRepositoryRoot()
{
    string? directory = AppContext.BaseDirectory;
    while (directory is not null && !File.Exists(Path.Combine(directory, "Evariops.Kubernetes.slnx")))
    {
        directory = Path.GetDirectoryName(directory);
    }
    return directory ?? throw new InvalidOperationException("Run the generator from inside the repository.");
}

/// <summary>Turns definitions of the specification into C# sources.</summary>
internal sealed class Generator(JsonElement definitions, JsonElement paths)
{
    // Types modelled by hand in Evariops.Kubernetes.Models: the generator stops at them.
    private static readonly Dictionary<string, (string Name, bool IsValueType)> Special = new()
    {
        ["io.k8s.apimachinery.pkg.util.intstr.IntOrString"] = ("IntOrString", true),
        ["io.k8s.apimachinery.pkg.api.resource.Quantity"] = ("ResourceQuantity", true),
        ["io.k8s.apimachinery.pkg.apis.meta.v1.Time"] = ("KubeTime", true),
        ["io.k8s.apimachinery.pkg.apis.meta.v1.MicroTime"] = ("MicroTime", true),
        ["io.k8s.apimachinery.pkg.runtime.RawExtension"] = ("RawJson", false),
        ["io.k8s.apimachinery.pkg.apis.meta.v1.FieldsV1"] = ("RawJson", false),
        ["io.k8s.apiextensions-apiserver.pkg.apis.apiextensions.v1.JSON"] = ("RawJson", false),
        ["io.k8s.apiextensions-apiserver.pkg.apis.apiextensions.v1.JSONSchemaPropsOrArray"] = ("RawJson", false),
        ["io.k8s.apiextensions-apiserver.pkg.apis.apiextensions.v1.JSONSchemaPropsOrBool"] = ("RawJson", false),
        ["io.k8s.apiextensions-apiserver.pkg.apis.apiextensions.v1.JSONSchemaPropsOrStringArray"] = ("RawJson", false),
    };

    private readonly Dictionary<string, string> _names = NameAll(definitions);
    private readonly Dictionary<(string Group, string Version, string Kind), Resource> _resources = FindResources(paths);

    public SortedDictionary<string, string> Generate(IEnumerable<string> roots)
    {
        var queue = new Queue<string>();
        foreach (string id in roots)
        {
            if (!definitions.TryGetProperty(id, out _))
            {
                throw new InvalidOperationException($"roots.txt names {id}, which the specification does not define.");
            }
            queue.Enqueue(id);
        }
        while (queue.Count > 0)
        {
            string id = queue.Dequeue();
            if (Special.ContainsKey(id) || !_closure.Add(id))
            {
                continue;
            }
            foreach (string reference in References(definitions.GetProperty(id)))
            {
                queue.Enqueue(reference);
            }
        }

        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var resources = new List<string>();
        foreach (string id in _closure)
        {
            string name = _names[id];
            files.Add(name + ".g.cs", Emit(id, name, definitions.GetProperty(id), resources));
        }
        files.Add("BuiltInResources.g.cs", EmitRegistry(resources));
        return files;
    }

    // ---- How server-side apply merges the models: what differs from the default, a map merged by key and a list replaced whole. ----

    /// <summary>
    /// One line per type that has a rule, or leads to one: its name, <c>!</c> when it is replaced as a whole, then its
    /// members, their marks and the type that says more of them, <c>name[=…][+[key]][~][#][^][*][%][&gt;Type]</c>:
    /// <list type="bullet">
    /// <item><c>=m:key,key|default</c> a list merged by keys, <c>=s</c> a set, <c>=a</c> a value replaced as a whole;</item>
    /// <item>in a strategic merge patch, <c>+</c> a list merged by its first key, or by the one named, <c>~</c> an object that
    /// takes the retainKeys directive, <c>#</c> one that is replaced;</item>
    /// <item><c>^</c> a map, <c>*</c> a list written even when it is empty, <c>%</c> JSON of any form.</item>
    /// </list>
    /// The resources come first: <c>/v1/pods&gt;V1Pod</c>.
    /// </summary>
    public string EmitMergeRules()
    {
        // The types that have a rule, then those that lead to one, until no more is found: a type can hold itself.
        var ruled = new HashSet<string>(StringComparer.Ordinal);
        int found;
        do
        {
            found = ruled.Count;
            foreach (string id in _closure)
            {
                if (!Special.ContainsKey(id) && !ruled.Contains(id) && Rules(id, ruled).Contains(' '))
                {
                    ruled.Add(id);
                }
            }
        }
        while (ruled.Count > found);

        var types = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var resources = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (string id in ruled)
        {
            if (SingleGroupVersionKind(definitions.GetProperty(id)) is { } gvk && _resources.TryGetValue(gvk, out Resource? resource))
            {
                resources[$"{gvk.Group}/{gvk.Version}/{resource.Plural}"] = _names[id];
                Reach(id);
            }
        }
        var code = new StringBuilder();
        code.Append("// <auto-generated/>\n");
        code.Append("// Generated by tools/ModelGenerator from the OpenAPI specification of Kubernetes v1.38.0: do not edit.\n");
        code.Append("#nullable enable\n\n");
        code.Append("namespace Evariops.Kubernetes.Testing.Internal;\n\n");
        code.Append("/// <summary>How the API server merges the built-in resources, one line per type; <see cref=\"MergeSchema\"/> reads it.</summary>\n");
        code.Append("internal static class BuiltInMergeRules\n{\n    public const string Text = \"\"\"\n");
        foreach ((string path, string type) in resources)
        {
            code.Append("        ").Append(path).Append('>').Append(type).Append('\n');
        }
        foreach (string line in types.Values)
        {
            code.Append("        ").Append(line).Append('\n');
        }
        code.Append("        \"\"\";\n}\n");
        return code.ToString();

        void Reach(string id)
        {
            if (ruled.Contains(id) && types.TryAdd(_names[id], Rules(id, ruled)))
            {
                foreach (string inner in References(definitions.GetProperty(id)))
                {
                    Reach(inner);
                }
            }
        }
    }

    private readonly SortedSet<string> _closure = new(StringComparer.Ordinal);

    /// <summary>The line of a type, naming those of <paramref name="ruled"/> it leads to; its name alone when it says nothing.</summary>
    private string Rules(string id, HashSet<string> ruled)
    {
        JsonElement type = definitions.GetProperty(id);
        var line = new StringBuilder(_names[id]);
        if (Is(type, "x-kubernetes-map-type", "atomic"))
        {
            line.Append(" !");
        }
        if (type.TryGetProperty("properties", out JsonElement properties))
        {
            foreach (JsonProperty property in properties.EnumerateObject())
            {
                JsonElement schema = property.Value;
                string? inner = References(schema).FirstOrDefault();
                bool isMap = schema.TryGetProperty("additionalProperties", out _);
                bool isRequired = type.TryGetProperty("required", out JsonElement required) && required.EnumerateArray().Any(name => name.GetString() == property.Name);
                string rule = (Is(schema, "x-kubernetes-map-type", "atomic") ? "=a"
                        : Is(schema, "x-kubernetes-list-type", "set") ? "=s"
                        : Is(schema, "x-kubernetes-list-type", "map") ? "=m:" + Keys(schema)
                        : "")
                    + PatchRule(schema)
                    + (isMap ? "^" : "")
                    + (isRequired && schema.TryGetProperty("items", out _) ? "*" : "")
                    + (inner is not null && Special.TryGetValue(inner, out (string Name, bool) special) && special.Name == "RawJson" ? "%" : "")
                    + (inner is not null && ruled.Contains(inner) ? ">" + _names[inner] : "");
                if (rule.Length > 0)
                {
                    line.Append(' ').Append(property.Name).Append(rule);
                }
            }
        }
        return line.ToString();
    }

    private static string PatchRule(JsonElement schema)
    {
        if (!schema.TryGetProperty("x-kubernetes-patch-strategy", out JsonElement strategy))
        {
            return "";
        }
        string[] strategies = strategy.GetString()!.Split(',');
        string key = schema.TryGetProperty("x-kubernetes-patch-merge-key", out JsonElement merged) ? merged.GetString()! : "";
        if (schema.TryGetProperty("x-kubernetes-list-map-keys", out JsonElement keys) && keys[0].GetString() == key)
        {
            key = "";
        }
        return (strategies.Contains("merge") ? "+" + key : "") + (strategies.Contains("retainKeys") ? "~" : "") + (strategies.Contains("replace") ? "#" : "");
    }

    // The specification 2.0 says no default; the only one of a key, in the API's types, is a port's protocol.
    private string Keys(JsonElement list)
    {
        JsonElement item = definitions.GetProperty(References(list.GetProperty("items")).First()).GetProperty("properties");
        return string.Join(',', list.GetProperty("x-kubernetes-list-map-keys").EnumerateArray().Select(key => key.GetString()!).Select(key =>
            item.TryGetProperty(key, out _) && key == "protocol" ? "protocol|TCP" : key));
    }

    private static bool Is(JsonElement schema, string extension, string value)
        => schema.TryGetProperty(extension, out JsonElement found) && found.GetString() == value;

    private static IEnumerable<string> References(JsonElement schema)
    {
        if (schema.TryGetProperty("$ref", out JsonElement reference))
        {
            yield return reference.GetString()!["#/definitions/".Length..];
        }
        foreach (string nested in new[] { "items", "additionalProperties" })
        {
            if (schema.TryGetProperty(nested, out JsonElement child) && child.ValueKind == JsonValueKind.Object)
            {
                foreach (string id in References(child))
                {
                    yield return id;
                }
            }
        }
        if (schema.TryGetProperty("properties", out JsonElement properties))
        {
            foreach (JsonProperty property in properties.EnumerateObject())
            {
                foreach (string id in References(property.Value))
                {
                    yield return id;
                }
            }
        }
    }

    // KubernetesClient's names: V1Pod; Corev1Event when another group also defines Event in the same version.
    private static Dictionary<string, string> NameAll(JsonElement definitions)
    {
        var parts = new Dictionary<string, (string Group, string Version, string Type)>();
        foreach (JsonProperty definition in definitions.EnumerateObject())
        {
            string[] segments = definition.Name.Split('.');
            if (segments.Length < 3)
            {
                continue;
            }
            parts[definition.Name] = (segments[^3], segments[^2], segments[^1]);
        }
        var byShortName = parts.GroupBy(p => Capitalize(p.Value.Version) + p.Value.Type).ToDictionary(g => g.Key, g => g.Count());
        var names = new Dictionary<string, string>();
        foreach ((string id, (string group, string version, string type)) in parts)
        {
            // apimachinery's meta types keep the short name whoever else defines one (V1Condition, which
            // authorization.k8s.io/v1 also defines from 1.38): the applications use them everywhere.
            string shortName = Capitalize(version) + type;
            names[id] = byShortName[shortName] > 1 && group != "meta"
                ? Capitalize(group.Replace("-", "", StringComparison.Ordinal)) + version + type
                : shortName;
        }
        return names;
    }

    private sealed record Resource(string Plural, bool Namespaced, bool HasStatus, bool HasScale);

    // The plural, the scope and the subresources of each kind, from the paths of the API.
    private static Dictionary<(string, string, string), Resource> FindResources(JsonElement paths)
    {
        var kinds = new Dictionary<(string Group, string Version, string Plural), string>();
        var namespaced = new HashSet<(string, string, string)>();
        var subresources = new HashSet<(string, string, string, string)>();
        foreach (JsonProperty path in paths.EnumerateObject())
        {
            if (!TryParsePath(path.Name, out string group, out string version, out bool isNamespaced, out string plural,
                    out bool hasName, out string? subresource))
            {
                continue;
            }
            if (subresource is not null)
            {
                subresources.Add((group, version, plural, subresource));
                continue;
            }
            if (isNamespaced)
            {
                namespaced.Add((group, version, plural));
            }
            foreach (JsonProperty operation in path.Value.EnumerateObject())
            {
                if (operation.Value.ValueKind == JsonValueKind.Object
                    && operation.Value.TryGetProperty("x-kubernetes-group-version-kind", out JsonElement gvk)
                    && gvk.GetProperty("group").GetString() == group && gvk.GetProperty("version").GetString() == version)
                {
                    kinds[(group, version, plural)] = gvk.GetProperty("kind").GetString()!;
                }
            }
            _ = hasName;
        }
        var resources = new Dictionary<(string, string, string), Resource>();
        foreach (((string group, string version, string plural), string kind) in kinds)
        {
            resources[(group, version, kind)] = new Resource(
                plural,
                namespaced.Contains((group, version, plural)),
                subresources.Contains((group, version, plural, "status")),
                subresources.Contains((group, version, plural, "scale")));
        }
        return resources;
    }

    private static bool TryParsePath(string path, out string group, out string version, out bool isNamespaced,
        out string plural, out bool hasName, out string? subresource)
    {
        group = version = plural = "";
        isNamespaced = hasName = false;
        subresource = null;
        string[] segments = path.Trim('/').Split('/');
        int index;
        if (segments.Length >= 3 && segments[0] == "api")
        {
            version = segments[1];
            index = 2;
        }
        else if (segments.Length >= 4 && segments[0] == "apis")
        {
            group = segments[1];
            version = segments[2];
            index = 3;
        }
        else
        {
            return false;
        }
        if (segments[index] == "watch")
        {
            return false;
        }
        if (segments.Length > index + 2 && segments[index] == "namespaces" && segments[index + 1] == "{namespace}")
        {
            isNamespaced = true;
            index += 2;
        }
        plural = segments[index];
        index++;
        if (segments.Length > index)
        {
            hasName = segments[index] == "{name}";
            if (!hasName)
            {
                return false;
            }
            index++;
        }
        if (segments.Length > index)
        {
            subresource = segments[index];
            if (segments.Length > index + 1)
            {
                return false;
            }
        }
        return true;
    }

    // The list of every generated resource's descriptor: what a fake API server or a discovery needs without
    // reflection.
    private static string EmitRegistry(List<string> resources)
    {
        resources.Sort(StringComparer.Ordinal);
        var code = new StringBuilder();
        code.Append("// <auto-generated/>\n");
        code.Append("// Generated by tools/ModelGenerator from the OpenAPI specification of Kubernetes v1.38.0: do not edit.\n");
        code.Append("#nullable enable\n\n");
        code.Append("namespace Evariops.Kubernetes.Models;\n\n");
        code.Append("/// <summary>The descriptors of the resources the generated models cover.</summary>\n");
        code.Append("public static class BuiltInResources\n{\n");
        code.Append("    /// <summary>Every resource of the generated models, by type name.</summary>\n");
        code.Append("    public static IReadOnlyList<ResourceDescriptor> All { get; } =\n    [\n");
        foreach (string resource in resources)
        {
            code.Append("        ").Append(resource).Append(".Descriptor,\n");
        }
        code.Append("    ];\n}\n");
        return code.ToString();
    }

    private string Emit(string id, string name, JsonElement schema, List<string> resources)
    {
        var code = new StringBuilder();
        code.Append("// <auto-generated/>\n");
        code.Append("// Generated by tools/ModelGenerator from the OpenAPI specification of Kubernetes v1.38.0: do not edit.\n");
        code.Append("// ").Append(id).Append('\n');
        code.Append("#nullable enable\n\n");
        code.Append("using System.Text.Json.Serialization;\n");
        code.Append("using Evariops.Formats.SimdJson;\n\n");
        code.Append("namespace Evariops.Kubernetes.Models;\n\n");
        WriteDocumentation(code, "", Description(schema) ?? name);

        (string Group, string Version, string Kind)? gvk = SingleGroupVersionKind(schema);
        bool hasMetadata = schema.TryGetProperty("properties", out JsonElement metadataProperties)
            && metadataProperties.TryGetProperty("metadata", out JsonElement metadata)
            && metadata.TryGetProperty("$ref", out JsonElement metadataReference)
            && metadataReference.GetString() == "#/definitions/io.k8s.apimachinery.pkg.apis.meta.v1.ObjectMeta";
        Resource? resource = gvk is { } g && hasMetadata && _resources.TryGetValue(g, out Resource? found) ? found : null;

        code.Append("[SimdJsonSerializable]\n");
        code.Append("public sealed partial class ").Append(name);
        if (resource is not null)
        {
            code.Append(" : IKubernetesResource<").Append(name).Append('>');
            resources.Add(name);
        }
        else if (gvk is not null && hasMetadata)
        {
            code.Append(" : IKubernetesObject");
        }
        code.Append("\n{\n");

        bool first = true;
        if (resource is not null)
        {
            (string group, string version, string kind) = gvk!.Value;
            code.Append("    /// <summary>The group, version, kind, plural, scope and subresources of ").Append(name).Append(".</summary>\n");
            code.Append("    public static ResourceDescriptor Descriptor { get; } = new(")
                .Append(Literal(group)).Append(", ").Append(Literal(version)).Append(", ").Append(Literal(kind)).Append(", ")
                .Append(Literal(resource.Plural)).Append(", ")
                .Append(resource.Namespaced ? "ResourceScope.Namespaced" : "ResourceScope.Cluster").Append(", ")
                .Append(Subresources(resource)).Append(");\n");
            first = false;
        }

        if (schema.TryGetProperty("properties", out JsonElement properties))
        {
            var required = new HashSet<string>(StringComparer.Ordinal);
            if (schema.TryGetProperty("required", out JsonElement requiredNames))
            {
                foreach (JsonElement requiredName in requiredNames.EnumerateArray())
                {
                    required.Add(requiredName.GetString()!);
                }
            }
            var memberNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in properties.EnumerateObject())
            {
                if (!first)
                {
                    code.Append('\n');
                }
                first = false;
                string memberName = MemberName(property.Name, name, memberNames);
                string type = TypeOf(property.Value) + "?";
                string? description = Description(property.Value);
                if (required.Contains(property.Name))
                {
                    description = description is null ? "Required." : "Required. " + description;
                }
                WriteDocumentation(code, "    ", description ?? memberName);
                code.Append("    [JsonPropertyName(").Append(Literal(property.Name)).Append(")]\n");
                code.Append("    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]\n");
                code.Append("    public ").Append(type).Append(' ').Append(memberName).Append(" { get; set; }");
                if (gvk is { } defaults && property.Name == "apiVersion")
                {
                    code.Append(" = ").Append(Literal(defaults.Group.Length == 0 ? defaults.Version : defaults.Group + "/" + defaults.Version)).Append(';');
                }
                else if (gvk is { } kindDefault && property.Name == "kind")
                {
                    code.Append(" = ").Append(Literal(kindDefault.Kind)).Append(';');
                }
                code.Append('\n');
            }
        }
        code.Append("}\n");
        return code.ToString();
    }

    private static string Subresources(Resource resource) => (resource.HasStatus, resource.HasScale) switch
    {
        (true, true) => "ResourceSubresources.Status | ResourceSubresources.Scale",
        (true, false) => "ResourceSubresources.Status",
        (false, true) => "ResourceSubresources.Scale",
        _ => "ResourceSubresources.None",
    };

    private static (string Group, string Version, string Kind)? SingleGroupVersionKind(JsonElement schema)
    {
        if (!schema.TryGetProperty("x-kubernetes-group-version-kind", out JsonElement list) || list.GetArrayLength() != 1)
        {
            return null;
        }
        JsonElement gvk = list[0];
        return (gvk.GetProperty("group").GetString()!, gvk.GetProperty("version").GetString()!, gvk.GetProperty("kind").GetString()!);
    }

    private string TypeOf(JsonElement schema)
    {
        if (schema.TryGetProperty("$ref", out JsonElement reference))
        {
            string id = reference.GetString()!["#/definitions/".Length..];
            return Special.TryGetValue(id, out (string Name, bool IsValueType) special) ? special.Name : _names[id];
        }
        string? type = schema.TryGetProperty("type", out JsonElement typeElement) ? typeElement.GetString() : null;
        string? format = schema.TryGetProperty("format", out JsonElement formatElement) ? formatElement.GetString() : null;
        return type switch
        {
            "string" => format switch
            {
                "byte" => "byte[]",
                "int-or-string" => "IntOrString",
                "date-time" => "KubeTime",
                _ => "string",
            },
            "integer" => format == "int64" ? "long" : "int",
            "number" => "double",
            "boolean" => "bool",
            "array" => "List<" + TypeOf(schema.GetProperty("items")) + ">",
            "object" when schema.TryGetProperty("additionalProperties", out JsonElement values) && values.ValueKind == JsonValueKind.Object
                => "Dictionary<string, " + TypeOf(values) + ">",
            _ => "RawJson",
        };
    }

    private static string MemberName(string jsonName, string typeName, HashSet<string> taken)
    {
        var name = new StringBuilder();
        foreach (string part in jsonName.Split(['-', '$', '.', '_'], StringSplitOptions.RemoveEmptyEntries))
        {
            name.Append(char.ToUpperInvariant(part[0])).Append(part, 1, part.Length - 1);
        }
        string result = name.ToString();
        if (result == typeName)
        {
            result += "Value";
        }
        while (!taken.Add(result))
        {
            result += "_";
        }
        return result;
    }

    private static string? Description(JsonElement schema)
        => schema.TryGetProperty("description", out JsonElement description) ? description.GetString() : null;

    private static void WriteDocumentation(StringBuilder code, string indent, string text)
    {
        code.Append(indent).Append("/// <summary>\n");
        foreach (string line in text.Replace("\r", "", StringComparison.Ordinal).Split('\n'))
        {
            code.Append(indent).Append("/// ");
            code.Append(line.TrimEnd()
                .Replace("&", "&amp;", StringComparison.Ordinal)
                .Replace("<", "&lt;", StringComparison.Ordinal)
                .Replace(">", "&gt;", StringComparison.Ordinal));
            code.Append('\n');
        }
        code.Append(indent).Append("/// </summary>\n");
    }

    private static string Literal(string value)
    {
        var literal = new StringBuilder("\"");
        foreach (char c in value)
        {
            literal.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                _ => c.ToString(CultureInfo.InvariantCulture),
            });
        }
        return literal.Append('"').ToString();
    }

    private static string Capitalize(string value)
        => value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..];
}

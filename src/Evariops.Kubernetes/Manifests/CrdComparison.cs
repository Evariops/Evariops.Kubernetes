using System.Buffers;
using System.Globalization;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Manifests;

/// <summary>A difference between two manifests, at a JSON path.</summary>
/// <param name="Path">Where: <c>spec.versions[v1].schema.openAPIV3Schema.properties.spec.properties.size.maximum</c>.</param>
/// <param name="Expected">The value on the reference side; <see langword="null"/> when it lacks the member.</param>
/// <param name="Actual">The value on the other side; <see langword="null"/> when it lacks the member.</param>
/// <param name="Why">For a breaking change, why it breaks.</param>
public sealed record ManifestDifference(string Path, string? Expected, string? Actual, string? Why = null)
{
    /// <inheritdoc/>
    public override string ToString()
        => $"{Path}: {Expected ?? "(absent)"} → {Actual ?? "(absent)"}{(Why is null ? "" : " — " + Why)}";
}

/// <summary>What a comparison of manifests leaves out.</summary>
public sealed record ManifestComparisonOptions
{
    /// <summary>The defaults: descriptions compared, metadata reduced to the name.</summary>
    public static ManifestComparisonOptions Default { get; } = new();

    /// <summary>Leaves the descriptions out: a CRD written by hand rarely words them as the code does.</summary>
    public bool IgnoreDescriptions { get; init; }

    /// <summary>
    /// Compares the labels and annotations too. Off by default: a chart's <c>helm.sh/resource-policy</c>, a tool's labels,
    /// are not the schema.
    /// </summary>
    public bool CompareMetadata { get; init; }
}

/// <summary>
/// Compares CRDs, and manifests in general, by meaning (PLAN L6, §7.2): members in any order; <c>required</c>,
/// <c>enum</c> and list-map keys as sets; versions, printer columns and CEL rules matched by their key; numbers by value.
/// The server-side fields (status, uid, managedFields…) are left out.
/// </summary>
public static class CrdComparison
{
    /// <summary>The differences between two CRDs.</summary>
    /// <param name="expected">The reference: the one versioned, or the one generated.</param>
    /// <param name="actual">The other.</param>
    /// <param name="options">What to leave out.</param>
    /// <returns>The differences, empty when they mean the same.</returns>
    public static IReadOnlyList<ManifestDifference> Compare(V1CustomResourceDefinition expected, V1CustomResourceDefinition actual, ManifestComparisonOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);
        return CompareJson(Json(expected), Json(actual), options);
    }

    /// <summary>The differences between two manifests of any kind, as JSON.</summary>
    /// <param name="expected">The reference.</param>
    /// <param name="actual">The other.</param>
    /// <param name="options">What to leave out.</param>
    /// <returns>The differences, empty when they mean the same.</returns>
    public static IReadOnlyList<ManifestDifference> CompareJson(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual, ManifestComparisonOptions? options = null)
    {
        options ??= ManifestComparisonOptions.Default;
        var left = new SimdJsonParser();
        var right = new SimdJsonParser();
        var differences = new List<ManifestDifference>();
        Diff(left.Parse(expected), right.Parse(actual), "", options, differences);
        return differences;
    }

    /// <summary>
    /// The changes from <paramref name="before"/> to <paramref name="after"/> that break what was valid under
    /// <paramref name="before"/>: a served version or a subresource gone, a member removed (its values would be pruned), a
    /// type changed, a member newly required without a default, an enum or a bound narrowed, a new pattern, format or rule,
    /// a default gone or changed (an object that leaves the member out then means something else), another way to merge a
    /// list, the names or the scope changed. A change that only widens is not listed. <c>anyOf</c>, <c>oneOf</c>,
    /// <c>allOf</c> and <c>not</c> are listed when they change, whichever way.
    /// </summary>
    /// <param name="before">The CRD in the cluster, or the last released.</param>
    /// <param name="after">The new one.</param>
    /// <returns>The breaking changes, empty when the new CRD accepts all the old one did.</returns>
    public static IReadOnlyList<ManifestDifference> Breaking(V1CustomResourceDefinition before, V1CustomResourceDefinition after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var changes = new List<ManifestDifference>();
        if (before.Spec?.Group != after.Spec?.Group || before.Spec?.Scope != after.Spec?.Scope
            || before.Spec?.Names?.Kind != after.Spec?.Names?.Kind || before.Spec?.Names?.Plural != after.Spec?.Names?.Plural)
        {
            changes.Add(new ManifestDifference("spec", $"{before.Spec?.Names?.Plural}.{before.Spec?.Group} {before.Spec?.Scope}",
                $"{after.Spec?.Names?.Plural}.{after.Spec?.Group} {after.Spec?.Scope}", "the resource's identity or scope changed"));
            return changes;
        }
        foreach (V1CustomResourceDefinitionVersion version in before.Spec?.Versions ?? [])
        {
            if (version.Served != true)
            {
                continue;
            }
            V1CustomResourceDefinitionVersion? next = null;
            foreach (V1CustomResourceDefinitionVersion candidate in after.Spec?.Versions ?? [])
            {
                if (candidate.Name == version.Name)
                {
                    next = candidate;
                }
            }
            string path = $"spec.versions[{version.Name}]";
            if (next is null || next.Served != true)
            {
                changes.Add(new ManifestDifference(path, "served", next is null ? null : "not served", "a version clients use is no longer served"));
                continue;
            }
            if ((version.Subresources?.Status is null) != (next.Subresources?.Status is null))
            {
                changes.Add(new ManifestDifference(path + ".subresources.status", version.Subresources?.Status is null ? null : "served", next.Subresources?.Status is null ? null : "served",
                    "the status is no longer written where its writers write it"));
            }
            if (version.Subresources?.Scale is not null && next.Subresources?.Scale is null)
            {
                changes.Add(new ManifestDifference(path + ".subresources.scale", "served", null, "the resource can no longer be scaled"));
            }
            Schema(version.Schema?.OpenAPIV3Schema, next.Schema?.OpenAPIV3Schema, path + ".schema.openAPIV3Schema", changes);
        }
        return changes;
    }

    private static void Schema(V1JSONSchemaProps? before, V1JSONSchemaProps? after, string path, List<ManifestDifference> changes)
    {
        if (before is null)
        {
            return;
        }
        if (after is null)
        {
            changes.Add(new ManifestDifference(path, "a schema", null, "the schema is gone"));
            return;
        }
        if (before.XKubernetesPreserveUnknownFields == true && after.XKubernetesPreserveUnknownFields != true)
        {
            changes.Add(new ManifestDifference(path + ".x-kubernetes-preserve-unknown-fields", "true", "false", "unknown members are now pruned"));
        }
        if (before.Type != after.Type && !Widens(before, after))
        {
            changes.Add(new ManifestDifference(path + ".type", before.Type, after.Type, before.Type is null ? "a type now limits the values" : "the type changed"));
            return;
        }
        if (before.Nullable == true && after.Nullable != true)
        {
            changes.Add(new ManifestDifference(path + ".nullable", "true", "false", "a null already stored is refused"));
        }
        if (after.Format is { } format && format != before.Format && (before.Format, format) is not ("int32", "int64") and not ("float", "double"))
        {
            changes.Add(new ManifestDifference(path + ".format", before.Format, format, "a new format may refuse values already stored"));
        }
        if (before.Default is { } given && !Same(given, after.Default))
        {
            changes.Add(new ManifestDifference(path + ".default", Shown(given.ToString()), after.Default is null ? null : Shown(after.Default.ToString()),
                "an object that leaves the member out means something else"));
        }
        if ((before.XKubernetesListType ?? "atomic") != (after.XKubernetesListType ?? "atomic"))
        {
            changes.Add(new ManifestDifference(path + ".x-kubernetes-list-type", before.XKubernetesListType, after.XKubernetesListType,
                after.XKubernetesListType is "map" or "set" ? "the list merges otherwise, and items already stored twice are refused" : "the list merges otherwise"));
        }
        else if (after.XKubernetesListType == "map" && !SameKeys(before.XKubernetesListMapKeys, after.XKubernetesListMapKeys))
        {
            changes.Add(new ManifestDifference(path + ".x-kubernetes-list-map-keys", string.Join(", ", before.XKubernetesListMapKeys ?? []),
                string.Join(", ", after.XKubernetesListMapKeys ?? []), "the items of the list have another key"));
        }
        if ((before.XKubernetesMapType ?? "granular") != (after.XKubernetesMapType ?? "granular"))
        {
            changes.Add(new ManifestDifference(path + ".x-kubernetes-map-type", before.XKubernetesMapType, after.XKubernetesMapType, "the object merges otherwise"));
        }
        if (after.XKubernetesEmbeddedResource == true && before.XKubernetesEmbeddedResource != true)
        {
            changes.Add(new ManifestDifference(path + ".x-kubernetes-embedded-resource", null, "true", "the value must now be a resource, with its apiVersion and kind"));
        }
        Tighter(path + ".maximum", before.Maximum, after.Maximum, lower: true, changes);
        Tighter(path + ".minimum", before.Minimum, after.Minimum, lower: false, changes);
        Tighter(path + ".maxLength", before.MaxLength, after.MaxLength, lower: true, changes);
        Tighter(path + ".minLength", before.MinLength, after.MinLength, lower: false, changes);
        Tighter(path + ".maxItems", before.MaxItems, after.MaxItems, lower: true, changes);
        Tighter(path + ".minItems", before.MinItems, after.MinItems, lower: false, changes);
        Tighter(path + ".maxProperties", before.MaxProperties, after.MaxProperties, lower: true, changes);
        Tighter(path + ".minProperties", before.MinProperties, after.MinProperties, lower: false, changes);
        if (after.ExclusiveMaximum == true && before.ExclusiveMaximum != true && after.Maximum is { } top && top == before.Maximum)
        {
            changes.Add(new ManifestDifference(path + ".exclusiveMaximum", null, "true", "the bound itself is now refused"));
        }
        if (after.ExclusiveMinimum == true && before.ExclusiveMinimum != true && after.Minimum is { } bottom && bottom == before.Minimum)
        {
            changes.Add(new ManifestDifference(path + ".exclusiveMinimum", null, "true", "the bound itself is now refused"));
        }
        if (after.MultipleOf is { } factor && !(before.MultipleOf is { } multiple && multiple % factor == 0))
        {
            changes.Add(new ManifestDifference(path + ".multipleOf", before.MultipleOf?.ToString(CultureInfo.InvariantCulture), factor.ToString(CultureInfo.InvariantCulture),
                "values already stored may not be multiples"));
        }
        if (after.UniqueItems == true && before.UniqueItems != true)
        {
            changes.Add(new ManifestDifference(path + ".uniqueItems", null, "true", "items already stored twice are refused"));
        }
        if (after.XKubernetesIntOrString != true || before.XKubernetesIntOrString == true)
        {
            Alternatives(path + ".anyOf", before.AnyOf, after.AnyOf, changes);
        }
        Alternatives(path + ".oneOf", before.OneOf, after.OneOf, changes);
        Alternatives(path + ".allOf", before.AllOf, after.AllOf, changes);
        Alternatives(path + ".not", before.Not is null ? null : [before.Not], after.Not is null ? null : [after.Not], changes);
        if (after.Pattern is { } pattern && pattern != before.Pattern)
        {
            changes.Add(new ManifestDifference(path + ".pattern", before.Pattern, pattern, "a new pattern may refuse values already stored"));
        }
        if (after.Enum is { } values)
        {
            foreach (RawJson value in before.Enum ?? [])
            {
                if (!Contains(values, value))
                {
                    changes.Add(new ManifestDifference(path + ".enum", value.ToString(), null, "a value of the enum is gone"));
                }
            }
            if (before.Enum is null)
            {
                changes.Add(new ManifestDifference(path + ".enum", null, $"{values.Count} values", "an enum now limits the values"));
            }
        }
        foreach (string required in after.Required ?? [])
        {
            // With a default, an object that leaves the member out is given it before it is checked.
            if (before.Required?.Contains(required) != true
                && !(after.Properties is { } members && members.TryGetValue(required, out V1JSONSchemaProps? member) && member.Default is not null))
            {
                changes.Add(new ManifestDifference(path + ".required", null, required, "a member is newly required"));
            }
        }
        foreach (V1ValidationRule rule in after.XKubernetesValidations ?? [])
        {
            bool known = false;
            foreach (V1ValidationRule old in before.XKubernetesValidations ?? [])
            {
                known |= old.Rule == rule.Rule;
            }
            if (!known)
            {
                changes.Add(new ManifestDifference(path + ".x-kubernetes-validations", null, rule.Rule, "a new rule may refuse objects already stored"));
            }
        }
        foreach (KeyValuePair<string, V1JSONSchemaProps> property in before.Properties ?? [])
        {
            if (after.Properties is null || !after.Properties.TryGetValue(property.Key, out V1JSONSchemaProps? next))
            {
                if (after.XKubernetesPreserveUnknownFields != true)
                {
                    changes.Add(new ManifestDifference(path + ".properties." + property.Key, "a member", null, "a member is removed: its values are pruned"));
                }
                continue;
            }
            Schema(property.Value, next, path + ".properties." + property.Key, changes);
        }
        Schema(before.Items is { } items ? Of(items) : null, after.Items is { } nextItems ? Of(nextItems) : null, path + ".items", changes);
        if (before.AdditionalProperties is { } any && any.ToString() == "true" && after.AdditionalProperties?.ToString() != "true" && after.XKubernetesPreserveUnknownFields != true)
        {
            changes.Add(new ManifestDifference(path + ".additionalProperties", "true", after.AdditionalProperties is null ? null : "a schema", "the values of the map are now checked, or pruned"));
        }
        Schema(before.AdditionalProperties is { } map ? Of(map) : null, after.AdditionalProperties is { } nextMap ? Of(nextMap) : null, path + ".additionalProperties", changes);
    }

    // additionalProperties is a schema or a boolean, items a schema or a list of them: only a schema is compared.
    private static V1JSONSchemaProps? Of(RawJson value)
    {
        try
        {
            return value.As<V1JSONSchemaProps>();
        }
        catch (SimdJsonException)
        {
            return null;
        }
    }

    /// <summary>Whether another type accepts all the first one did.</summary>
    private static bool Widens(V1JSONSchemaProps before, V1JSONSchemaProps after)
        => after.Type is null
            ? after.XKubernetesPreserveUnknownFields == true || (after.XKubernetesIntOrString == true && before.Type is "integer" or "string")
            : before.Type == "integer" && after.Type == "number";

    private static bool Same(RawJson before, RawJson? after) => after is not null && CompareJson(before.Utf8.Span, after.Utf8.Span).Count == 0;

    private static bool SameKeys(List<string>? before, List<string>? after)
    {
        before ??= [];
        after ??= [];
        return before.Count == after.Count && before.TrueForAll(after.Contains);
    }

    private static void Alternatives(string path, List<V1JSONSchemaProps>? before, List<V1JSONSchemaProps>? after, List<ManifestDifference> changes)
    {
        if (after is null)
        {
            return; // no limit any more
        }
        bool same = before is not null && before.Count == after.Count;
        for (int i = 0; same && i < after.Count; i++)
        {
            same = CompareJson(Json(before![i]), Json(after[i]), new ManifestComparisonOptions { IgnoreDescriptions = true }).Count == 0;
        }
        if (!same)
        {
            changes.Add(new ManifestDifference(path, before is null ? null : $"{before.Count} schemas", $"{after.Count} schemas", "it changed, and may refuse values already stored"));
        }
    }

    private static bool Contains(List<RawJson> values, RawJson value)
    {
        foreach (RawJson candidate in values)
        {
            if (candidate.ToString() == value.ToString())
            {
                return true;
            }
        }
        return false;
    }

    private static void Tighter<T>(string path, T? before, T? after, bool lower, List<ManifestDifference> changes)
        where T : struct, IComparable<T>
    {
        if (after is not { } next)
        {
            return;
        }
        if (before is not { } old || (lower ? next.CompareTo(old) < 0 : next.CompareTo(old) > 0))
        {
            changes.Add(new ManifestDifference(path, before?.ToString(), next.ToString(), "a bound is tighter: values already stored may be refused"));
        }
    }

    internal static byte[] Json<T>(T value) where T : ISimdJsonSerializable<T>
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        JsonCodec.Serialize(value, buffer);
        return buffer.WrittenSpan.ToArray();
    }

    // ---- The comparison by meaning. ----

    private static void Diff(SimdJsonElement expected, SimdJsonElement actual, string path, ManifestComparisonOptions options, List<ManifestDifference> differences)
    {
        if (expected.ValueKind == SimdJsonValueKind.Object && actual.ValueKind == SimdJsonValueKind.Object)
        {
            foreach (SimdJsonProperty property in expected.EnumerateObject())
            {
                string child = Child(path, property.Name);
                if (Skipped(child, property.Name, property.Value, options))
                {
                    continue;
                }
                if (actual.TryGetProperty(property.Name, out SimdJsonElement other) && other.ValueKind != SimdJsonValueKind.Null)
                {
                    Diff(property.Value, other, child, options, differences);
                }
                else if (property.Value.ValueKind != SimdJsonValueKind.Null)
                {
                    differences.Add(new ManifestDifference(child, Shown(Text(property.Value)), null));
                }
            }
            foreach (SimdJsonProperty property in actual.EnumerateObject())
            {
                string child = Child(path, property.Name);
                if (!Skipped(child, property.Name, property.Value, options) && property.Value.ValueKind != SimdJsonValueKind.Null
                    && (!expected.TryGetProperty(property.Name, out SimdJsonElement mine) || mine.ValueKind == SimdJsonValueKind.Null))
                {
                    differences.Add(new ManifestDifference(child, null, Shown(Text(property.Value))));
                }
            }
            return;
        }
        if (expected.ValueKind == SimdJsonValueKind.Array && actual.ValueKind == SimdJsonValueKind.Array)
        {
            string name = Last(path);
            if (name is "required" or "enum" or "x-kubernetes-list-map-keys" or "shortNames" or "categories" or "storedVersions")
            {
                Sets(expected, actual, path, differences);
            }
            else if (KeyOf(name) is { } key)
            {
                Keyed(expected, actual, path, key, options, differences);
            }
            else
            {
                Positional(expected, actual, path, options, differences);
            }
            return;
        }
        if (!SameScalar(expected, actual))
        {
            differences.Add(new ManifestDifference(path, Shown(Text(expected)), Shown(Text(actual))));
        }
    }

    private static string? KeyOf(string arrayName) => arrayName switch
    {
        "versions" or "additionalPrinterColumns" or "containers" or "initContainers" or "ports" or "env" or "volumes" => "name",
        "volumeMounts" => "mountPath", // a volume can be mounted twice
        "x-kubernetes-validations" => "rule",
        _ => null,
    };

    private static bool Skipped(string path, string name, SimdJsonElement value, ManifestComparisonOptions options)
    {
        // A text: under properties, a member called description holds a schema.
        if (options.IgnoreDescriptions && name == "description" && value.ValueKind is SimdJsonValueKind.String or SimdJsonValueKind.Null)
        {
            return true;
        }
        if (path is "status" or "metadata.uid" or "metadata.resourceVersion" or "metadata.generation" or "metadata.creationTimestamp"
            or "metadata.managedFields" or "metadata.selfLink")
        {
            return true;
        }
        return !options.CompareMetadata && path is "metadata.labels" or "metadata.annotations";
    }

    private static void Sets(SimdJsonElement expected, SimdJsonElement actual, string path, List<ManifestDifference> differences)
    {
        var mine = new List<string>();
        foreach (SimdJsonElement item in expected.EnumerateArray())
        {
            mine.Add(Text(item));
        }
        var theirs = new List<string>();
        foreach (SimdJsonElement item in actual.EnumerateArray())
        {
            theirs.Add(Text(item));
        }
        foreach (string item in mine)
        {
            if (!theirs.Contains(item))
            {
                differences.Add(new ManifestDifference(path, Shown(item), null));
            }
        }
        foreach (string item in theirs)
        {
            if (!mine.Contains(item))
            {
                differences.Add(new ManifestDifference(path, null, Shown(item)));
            }
        }
    }

    // A key can come more than once, a variable set twice in env for instance: the nth one is compared with the nth one.
    private static void Keyed(SimdJsonElement expected, SimdJsonElement actual, string path, string key, ManifestComparisonOptions options, List<ManifestDifference> differences)
    {
        List<((string Id, int Rank) Key, SimdJsonElement Item)> mine = ByKey(expected, key);
        List<((string Id, int Rank) Key, SimdJsonElement Item)> theirs = ByKey(actual, key);
        var others = new Dictionary<(string Id, int Rank), SimdJsonElement>(theirs.Count);
        foreach (((string Id, int Rank) id, SimdJsonElement item) in theirs)
        {
            others.Add(id, item);
        }
        foreach (((string Id, int Rank) id, SimdJsonElement item) in mine)
        {
            if (others.Remove(id, out SimdJsonElement match))
            {
                Diff(item, match, $"{path}[{Shown(id.Id)}]", options, differences);
            }
            else
            {
                differences.Add(new ManifestDifference($"{path}[{Shown(id.Id)}]", Shown(Text(item)), null));
            }
        }
        foreach (((string Id, int Rank) id, SimdJsonElement item) in theirs)
        {
            if (others.ContainsKey(id))
            {
                differences.Add(new ManifestDifference($"{path}[{Shown(id.Id)}]", null, Shown(Text(item))));
            }
        }
    }

    private static List<((string Id, int Rank) Key, SimdJsonElement Item)> ByKey(SimdJsonElement array, string key)
    {
        var items = new List<((string Id, int Rank) Key, SimdJsonElement Item)>();
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (SimdJsonElement item in array.EnumerateArray())
        {
            string id = KeyText(item, key);
            int rank = ranks.GetValueOrDefault(id);
            ranks[id] = rank + 1;
            items.Add(((id, rank), item));
        }
        return items;
    }

    private static string KeyText(SimdJsonElement item, string key)
        => item.ValueKind == SimdJsonValueKind.Object && item.TryGetProperty(key, out SimdJsonElement value) ? Text(value).Trim('"') : Text(item);

    private static void Positional(SimdJsonElement expected, SimdJsonElement actual, string path, ManifestComparisonOptions options, List<ManifestDifference> differences)
    {
        var mine = new List<SimdJsonElement>();
        foreach (SimdJsonElement item in expected.EnumerateArray())
        {
            mine.Add(item);
        }
        int i = 0;
        foreach (SimdJsonElement item in actual.EnumerateArray())
        {
            if (i < mine.Count)
            {
                Diff(mine[i], item, $"{path}[{i}]", options, differences);
            }
            else
            {
                differences.Add(new ManifestDifference($"{path}[{i}]", null, Shown(Text(item))));
            }
            i++;
        }
        for (; i < mine.Count; i++)
        {
            differences.Add(new ManifestDifference($"{path}[{i}]", Shown(Text(mine[i])), null));
        }
    }

    private static bool SameScalar(SimdJsonElement expected, SimdJsonElement actual)
    {
        if (expected.ValueKind == SimdJsonValueKind.Number && actual.ValueKind == SimdJsonValueKind.Number)
        {
            return expected.GetDouble() == actual.GetDouble();
        }
        return expected.ValueKind == actual.ValueKind && Text(expected) == Text(actual);
    }

    /// <summary>A value for a human: its beginning, when it is long. Never what a comparison reads.</summary>
    private static string Shown(string text) => text.Length > 200 ? string.Concat(text.AsSpan(0, 200), "…") : text;

    private static string Text(SimdJsonElement value)
    {
        var buffer = new ArrayBufferWriter<byte>(64);
        var writer = new SimdJsonWriter(buffer);
        value.WriteTo(ref writer);
        writer.Flush();
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string Child(string path, string name) => path.Length == 0 ? name : path + "." + name;

    private static string Last(string path)
    {
        int dot = path.LastIndexOf('.');
        string last = dot < 0 ? path : path[(dot + 1)..];
        int bracket = last.IndexOf('[', StringComparison.Ordinal);
        return bracket < 0 ? last : last[..bracket];
    }

}

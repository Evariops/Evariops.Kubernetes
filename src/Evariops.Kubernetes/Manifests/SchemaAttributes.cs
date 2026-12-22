namespace Evariops.Kubernetes.Manifests;

// The attributes the CRD schema generator reads at build time (PLAN L6). They do nothing at run time. The generator
// also reads System.ComponentModel.DataAnnotations ([Required], [Range], [MinLength], [MaxLength], [StringLength],
// [RegularExpression], [AllowedValues]) and System.ComponentModel.DescriptionAttribute, so that existing models keep their facets.

/// <summary>
/// Asks the CRD schema generator for the CustomResourceDefinitions of this assembly's <c>[KubernetesResource]</c>
/// classes: the application that owns the CRDs asks, one that only reads someone else's resources does not, and gets
/// neither generated code nor diagnostics (PLAN F3, L6).
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class GenerateCustomResourceDefinitionsAttribute : Attribute;

/// <summary>
/// The resource is not this application's: someone else's CRD (cert-manager's <c>Certificate</c>), or a built-in
/// resource the models do not have. In an assembly that asks for its CRDs, the generator writes none for it, and it is
/// not in <c>CustomResourceDefinitions.All()</c>, which an installer applies.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class NotOwnedAttribute : Attribute;

/// <summary>The string matches this regular expression (<c>pattern</c>, ECMA-262 as the API server reads it).</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class PatternAttribute(string pattern) : Attribute
{
    /// <summary>The regular expression.</summary>
    public string Pattern { get; } = pattern;
}

/// <summary>
/// The string is one of these (<c>enum</c>). For a value the code reads as text: a value that a later version of the CRD
/// adds still reads, where a C# enum would refuse it.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AllowedValuesAttribute(params string[] values) : Attribute
{
    /// <summary>The values.</summary>
    public IReadOnlyList<string> Values { get; } = values;
}

/// <summary>
/// The number lies within these bounds (<c>minimum</c>, <c>maximum</c>). An infinite one is not written:
/// <c>[Range(1, double.PositiveInfinity)]</c> only has a minimum.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class RangeAttribute(double minimum, double maximum) : Attribute
{
    /// <summary>The least value.</summary>
    public double Minimum { get; } = minimum;

    /// <summary>The greatest value.</summary>
    public double Maximum { get; } = maximum;

    /// <summary>Whether the least value itself is refused.</summary>
    public bool ExclusiveMinimum { get; set; }

    /// <summary>Whether the greatest value itself is refused.</summary>
    public bool ExclusiveMaximum { get; set; }
}

/// <summary>
/// The length of a string (<c>minLength</c>, <c>maxLength</c>), of a list (<c>minItems</c>, <c>maxItems</c>) or of a map
/// (<c>minProperties</c>, <c>maxProperties</c>). A bound left at -1 is not written. The API server's CEL cost estimate needs
/// a maximum on the lists and strings that a rule walks.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class LengthAttribute : Attribute
{
    /// <summary>The least length; -1 for none.</summary>
    public int Min { get; set; } = -1;

    /// <summary>The greatest length; -1 for none.</summary>
    public int Max { get; set; } = -1;
}

/// <summary>
/// The member cannot change once set, nor be added or removed: a CEL rule on the enclosing object, where a rule on the
/// member itself would be skipped whenever one of the two versions lacks it.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ImmutableAttribute : Attribute
{
    /// <summary>The message of the refusal; <c>&lt;name&gt; is immutable</c> by default.</summary>
    public string? Reason { get; set; }
}

/// <summary>The member cannot be added nor removed once the object exists; its value may change.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ImmutablePresenceAttribute : Attribute
{
    /// <summary>The message of the refusal; <c>&lt;name&gt; cannot be added or removed</c> by default.</summary>
    public string? Reason { get; set; }
}

/// <summary>A CEL validation rule (<c>x-kubernetes-validations</c>), on the object or on the member it marks.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Property, AllowMultiple = true)]
public sealed class CelRuleAttribute(string rule) : Attribute
{
    /// <summary>The rule: <c>self.minReplicas &lt;= self.replicas</c>; <c>oldSelf</c> makes it a transition rule.</summary>
    public string Rule { get; } = rule;

    /// <summary>The message of the refusal.</summary>
    public string? Message { get; set; }

    /// <summary>A CEL expression that gives the message.</summary>
    public string? MessageExpression { get; set; }

    /// <summary>The reason of the refusal: <c>FieldValueInvalid</c>, <c>FieldValueForbidden</c>, <c>FieldValueRequired</c>, <c>FieldValueDuplicate</c>.</summary>
    public string? Reason { get; set; }

    /// <summary>The path of the field the refusal names, relative to the object: <c>.spec.replicas</c>.</summary>
    public string? FieldPath { get; set; }

    /// <summary>Whether a transition rule also runs when the old value had no such member (<c>optionalOldSelf</c>).</summary>
    public bool OptionalOldSelf { get; set; }
}

/// <summary>
/// The list is a map keyed by these members (<c>x-kubernetes-list-type: map</c>): server-side apply merges its items by
/// key instead of replacing the whole list. The keys become required in the items. A list of <c>V1Condition</c> is one,
/// keyed by <c>type</c>, without the attribute.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ListMapAttribute(params string[] keys) : Attribute
{
    /// <summary>The JSON names of the keys.</summary>
    public IReadOnlyList<string> Keys { get; } = keys;
}

/// <summary>The value is kept as written, whatever its shape (<c>x-kubernetes-preserve-unknown-fields</c>).</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Property)]
public sealed class PreserveUnknownFieldsAttribute : Attribute;

/// <summary>
/// Where the <c>scale</c> subresource reads and writes, on a resource that declares
/// <see cref="ResourceSubresources.Scale"/>. Without the attribute: <c>.spec.replicas</c> and <c>.status.replicas</c>,
/// and no selector.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ScalePathsAttribute : Attribute
{
    /// <summary>The replicas wanted, an integer under <c>.spec</c>.</summary>
    public string SpecReplicas { get; set; } = ".spec.replicas";

    /// <summary>The replicas there are, an integer under <c>.status</c>.</summary>
    public string StatusReplicas { get; set; } = ".status.replicas";

    /// <summary>
    /// The selector of the pods, a string under <c>.status</c> or <c>.spec</c> in the form <c>app=web,tier=front</c>.
    /// A HorizontalPodAutoscaler needs it: it measures the pods it selects.
    /// </summary>
    public string? LabelSelector { get; set; }
}

/// <summary>A column of <c>kubectl get</c> (<c>additionalPrinterColumns</c>), on the resource's class.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public sealed class PrinterColumnAttribute(string name, string jsonPath) : Attribute
{
    /// <summary>The column's header.</summary>
    public string Name { get; } = name;

    /// <summary>The path of the value: <c>.status.phase</c>.</summary>
    public string JsonPath { get; } = jsonPath;

    /// <summary>The type: <c>string</c> (default), <c>integer</c>, <c>number</c>, <c>boolean</c>, <c>date</c>.</summary>
    public string Type { get; set; } = "string";

    /// <summary>The format, for a type that has one: <c>int32</c>, <c>byte</c>…</summary>
    public string? Format { get; set; }

    /// <summary>The description of the column.</summary>
    public string? Description { get; set; }

    /// <summary>0 shows the column always; more, with <c>-o wide</c> only.</summary>
    public int Priority { get; set; }
}

/// <summary>Short names of the resource for <c>kubectl</c>, on the resource's class.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ShortNamesAttribute(params string[] names) : Attribute
{
    /// <summary>The names.</summary>
    public IReadOnlyList<string> Names { get; } = names;
}

/// <summary>Categories of the resource for <c>kubectl get &lt;category&gt;</c>, on the resource's class.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class CategoriesAttribute(params string[] categories) : Attribute
{
    /// <summary>The categories.</summary>
    public IReadOnlyList<string> Categories { get; } = categories;
}

/// <summary>
/// Among the classes of one resource in several versions, the one whose version is stored. A resource with a single
/// version needs none.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class StorageVersionAttribute : Attribute;

/// <summary>A version still served but deprecated: <c>kubectl</c> warns with the message.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class DeprecatedVersionAttribute : Attribute
{
    /// <summary>The warning; the API server's default when left out.</summary>
    public string? Warning { get; set; }
}

/// <summary>
/// The status member is left out of the status writer's comparison (<c>StatusWriterOptions.ExcludedFromHash</c>): a
/// measure that moves at each pass. The generator lists these names in the resource's <c>ExcludedFromStatusHash</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ExcludeFromStatusHashAttribute : Attribute;

using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Manifests;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Contract;

/// <summary>
/// A resource whose schema uses every facet the CRD generator writes: the contract applies its generated CRD to each
/// real API server, which accepts it and enforces it (PLAN L6).
/// </summary>
[KubernetesResource(Group = "contract.evariops.io", Version = "v1", Plural = "sprockets")]
[ShortNames("spk")]
[Categories("contract")]
[PrinterColumn("Phase", ".status.phase")]
[PrinterColumn("Teeth", ".spec.teeth", Type = "integer", Priority = 1, Description = "The number of teeth.")]
public sealed partial class Sprocket : CustomResource<SprocketSpec, SprocketStatus>;

/// <summary>A resource without a status, whose defaults are zeros: what a model says must be told from what it leaves out.</summary>
[KubernetesResource(Group = "contract.evariops.io", Version = "v1", Plural = "cogs")]
public sealed partial class Cog : CustomResource<CogSpec>;

/// <summary>The spec of a cog.</summary>
[SimdJsonSerializable]
public sealed partial class CogSpec
{
    /// <summary>The spare teeth; none unless asked for.</summary>
    [JsonPropertyName("spare")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Spare { get; set; } = 0;

    /// <summary>Whether it is greased; not unless asked for.</summary>
    [JsonPropertyName("greased")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Greased { get; set; } = false;

    /// <summary>What it is for; a null is kept.</summary>
    [JsonPropertyName("purpose")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Purpose { get; set; }
}

/// <summary>How a sprocket is finished.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<Finish>))]
public enum Finish
{
    /// <summary>Plain.</summary>
    Raw,

    /// <summary>Matte.</summary>
    Matte,

    /// <summary>Glossy.</summary>
    [JsonStringEnumMemberName("glossy")]
    Glossy,
}

/// <summary>The spec of a sprocket.</summary>
[SimdJsonSerializable]
[CelRule("!has(self.maxTeeth) || self.teeth <= self.maxTeeth", Message = "teeth exceed maxTeeth")]
public sealed partial class SprocketSpec
{
    /// <summary>The model, set once: a DNS label.</summary>
    [JsonPropertyName("model")]
    [Immutable]
    [Pattern("^[a-z]([-a-z0-9]*[a-z0-9])?$")]
    [Length(Max = 63)]
    public required string Model { get; set; }

    /// <summary>The number of teeth.</summary>
    [JsonPropertyName("teeth")]
    [Range(1, 500)]
    public int Teeth { get; set; } = 12;

    /// <summary>The most teeth this sprocket may have.</summary>
    [JsonPropertyName("maxTeeth")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxTeeth { get; set; }

    /// <summary>The finish.</summary>
    [JsonPropertyName("finish")]
    public Finish Finish { get; set; } = Finish.Matte;

    /// <summary>A port, by number or by name.</summary>
    [JsonPropertyName("port")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IntOrString? Port { get; set; }

    /// <summary>The memory it may use.</summary>
    [JsonPropertyName("memory")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResourceQuantity? Memory { get; set; }

    /// <summary>Free labels.</summary>
    [JsonPropertyName("tags")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [Length(Max = 8)]
    public Dictionary<string, string>? Tags { get; set; }

    /// <summary>The gears, one per name.</summary>
    [JsonPropertyName("gears")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [ListMap("name")]
    [Length(Max = 16)]
    public List<Gear>? Gears { get; set; }

    /// <summary>Anything, kept as written.</summary>
    [JsonPropertyName("extra")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RawJson? Extra { get; set; }
}

/// <summary>A gear.</summary>
[SimdJsonSerializable]
public sealed partial class Gear
{
    /// <summary>Its name, its key in the list.</summary>
    [JsonPropertyName("name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }

    /// <summary>Its ratio.</summary>
    [JsonPropertyName("ratio")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Ratio { get; set; }
}

/// <summary>The status of a sprocket.</summary>
[SimdJsonSerializable]
public sealed partial class SprocketStatus
{
    /// <summary>A phase.</summary>
    [JsonPropertyName("phase")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Phase { get; set; }

    /// <summary>The conditions.</summary>
    [JsonPropertyName("conditions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<V1Condition>? Conditions { get; set; }

    /// <summary>When the sprocket last turned: it moves at each pass.</summary>
    [JsonPropertyName("lastTurn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [ExcludeFromStatusHash]
    public KubeTime? LastTurn { get; set; }
}

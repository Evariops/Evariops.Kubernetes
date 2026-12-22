using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;

[assembly: Evariops.Kubernetes.Manifests.GenerateCustomResourceDefinitions]

namespace Evariops.Kubernetes.Hosting.Tests;

/// <summary>The custom resource of the hosting tests.</summary>
[KubernetesResource(Group = "hosting.evariops.io", Version = "v1", Plural = "things")]
public sealed partial class Thing : CustomResource<ThingSpec, ThingStatus>;

/// <summary>The spec of a thing.</summary>
[SimdJsonSerializable]
public sealed partial class ThingSpec
{
    /// <summary>A size.</summary>
    [JsonPropertyName("size")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Size { get; set; }
}

/// <summary>The status of a thing.</summary>
[SimdJsonSerializable]
public sealed partial class ThingStatus
{
    /// <summary>A phase.</summary>
    [JsonPropertyName("phase")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Phase { get; set; }
}

using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;

namespace Evariops.Kubernetes.Models;

/// <summary>
/// The metadata of an object without the rest of it: what the API server answers when asked for
/// <c>PartialObjectMetadata</c> (<see cref="KubernetesApi.GetMetadataAsync"/>). Written by hand: the OpenAPI
/// specification does not describe it (PLAN annex B, ALLOC-12).
/// </summary>
[SimdJsonSerializable]
public sealed partial class V1PartialObjectMetadata : IKubernetesObject
{
    /// <summary>Always <c>meta.k8s.io/v1</c>.</summary>
    [JsonPropertyName("apiVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ApiVersion { get; set; } = "meta.k8s.io/v1";

    /// <summary>Always <c>PartialObjectMetadata</c>.</summary>
    [JsonPropertyName("kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; set; } = "PartialObjectMetadata";

    /// <summary>The object's metadata.</summary>
    [JsonPropertyName("metadata")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public V1ObjectMeta? Metadata { get; set; }
}

/// <summary>A page of <see cref="V1PartialObjectMetadata"/>: what <see cref="KubernetesApi.ListMetadataAsync"/> returns.</summary>
[SimdJsonSerializable]
public sealed partial class V1PartialObjectMetadataList
{
    /// <summary>Always <c>meta.k8s.io/v1</c>.</summary>
    [JsonPropertyName("apiVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ApiVersion { get; set; } = "meta.k8s.io/v1";

    /// <summary>Always <c>PartialObjectMetadataList</c>.</summary>
    [JsonPropertyName("kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; set; } = "PartialObjectMetadataList";

    /// <summary>The list's version and continue token.</summary>
    [JsonPropertyName("metadata")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public V1ListMeta? Metadata { get; set; }

    /// <summary>The objects' metadata.</summary>
    [JsonPropertyName("items")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<V1PartialObjectMetadata>? Items { get; set; }
}

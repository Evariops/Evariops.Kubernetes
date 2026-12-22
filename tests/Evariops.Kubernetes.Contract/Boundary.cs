using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;

namespace Evariops.Kubernetes.Contract;

/// <summary>The resource of the first operator of the boundary test (PLAN §3.1): its own group.</summary>
[KubernetesResource(Group = "alpha.boundary.test", Version = "v1", Plural = "alphas")]
public sealed partial class Alpha : CustomResource<BoundarySpec, BoundaryStatus>;

/// <summary>The resource of the second operator of the boundary test: another group.</summary>
[KubernetesResource(Group = "beta.boundary.test", Version = "v1", Plural = "betas")]
public sealed partial class Beta : CustomResource<BoundarySpec, BoundaryStatus>;

/// <summary>What an operator of the boundary test writes to its child.</summary>
[SimdJsonSerializable]
public sealed partial class BoundarySpec
{
    /// <summary>The message.</summary>
    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; set; }
}

/// <summary>What an operator of the boundary test did.</summary>
[SimdJsonSerializable]
public sealed partial class BoundaryStatus
{
    /// <summary><c>Written</c> once its child is.</summary>
    [JsonPropertyName("phase")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Phase { get; set; }

    /// <summary>The generation the status speaks of.</summary>
    [JsonPropertyName("observedGeneration")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ObservedGeneration { get; set; }
}

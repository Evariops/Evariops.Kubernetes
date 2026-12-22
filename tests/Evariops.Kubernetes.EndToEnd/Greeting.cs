using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes;

namespace Evariops.Kubernetes.EndToEnd;

/// <summary>samples/AotOperator's greeting, as the end-to-end tests see it.</summary>
[KubernetesResource(Group = "samples.evariops.io", Version = "v1", Plural = "greetings")]
public sealed partial class Greeting : CustomResource<GreetingSpec, GreetingStatus>;

/// <summary>What to greet with.</summary>
[SimdJsonSerializable]
public sealed partial class GreetingSpec
{
    /// <summary>The message.</summary>
    [JsonPropertyName("message")]
    public string? Message { get; set; }

    /// <summary>How many times: the mutating webhook sets one.</summary>
    [JsonPropertyName("times")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Times { get; set; }
}

/// <summary>What the operator did.</summary>
[SimdJsonSerializable]
public sealed partial class GreetingStatus
{
    /// <summary><c>Written</c> once its ConfigMap holds it.</summary>
    [JsonPropertyName("phase")]
    public string? Phase { get; set; }

    /// <summary>The generation it speaks of.</summary>
    [JsonPropertyName("observedGeneration")]
    public long? ObservedGeneration { get; set; }
}

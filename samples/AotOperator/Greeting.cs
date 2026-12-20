using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes;
using Evariops.Kubernetes.Manifests;

// This application owns its CRD: the generator writes it, the operator installs it when it leads.
[assembly: GenerateCustomResourceDefinitions]

namespace AotOperator;

/// <summary>A greeting, written to a ConfigMap of the same name.</summary>
[KubernetesResource(Group = "samples.evariops.io", Version = "v1", Plural = "greetings")]
[PrinterColumn("Phase", ".status.phase")]
public sealed partial class Greeting : CustomResource<GreetingSpec, GreetingStatus>;

/// <summary>What to greet with.</summary>
[SimdJsonSerializable]
public sealed partial class GreetingSpec
{
    /// <summary>The message.</summary>
    [JsonPropertyName("message")]
    [Length(Min = 1, Max = 200)]
    public required string Message { get; set; }

    /// <summary>How many times it is repeated: one when left out.</summary>
    [JsonPropertyName("times")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [Range(1, 10)]
    public int? Times { get; set; }
}

/// <summary>What the operator did.</summary>
[SimdJsonSerializable]
public sealed partial class GreetingStatus
{
    /// <summary><c>Written</c> once the ConfigMap holds the greeting.</summary>
    [JsonPropertyName("phase")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Phase { get; set; }

    /// <summary>The generation the status speaks of.</summary>
    [JsonPropertyName("observedGeneration")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ObservedGeneration { get; set; }
}

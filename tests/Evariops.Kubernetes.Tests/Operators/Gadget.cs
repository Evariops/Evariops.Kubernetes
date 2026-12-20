using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;

// The CRDs of these resources are generated: the tests and the contract apply them (PLAN L6).
[assembly: Evariops.Kubernetes.Manifests.GenerateCustomResourceDefinitions]

namespace Evariops.Kubernetes.Tests.Operators;

/// <summary>The custom resource of the engine's tests: a status subresource, a spec that counts generations, conditions.</summary>
[KubernetesResource(Group = "tests.evariops.io", Version = "v1", Plural = "gadgets", Subresources = ResourceSubresources.Status)]
public sealed partial class Gadget : CustomResource<GadgetSpec, GadgetStatus>, IHasConditions
{
    /// <inheritdoc/>
    public List<V1Condition>? GetConditions(bool create)
    {
        if (create)
        {
            Status ??= new GadgetStatus();
            Status.Conditions ??= [];
        }
        return Status?.Conditions;
    }

    /// <summary>A gadget in a namespace.</summary>
    public static Gadget Of(string ns, string name, int size = 1) => new()
    {
        Metadata = new V1ObjectMeta { Name = name, Namespace = ns },
        Spec = new GadgetSpec { Size = size },
    };
}

/// <summary>The spec of a gadget.</summary>
[SimdJsonSerializable]
public sealed partial class GadgetSpec
{
    /// <summary>A size.</summary>
    [JsonPropertyName("size")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Size { get; set; }
}

/// <summary>The status of a gadget.</summary>
[SimdJsonSerializable]
public sealed partial class GadgetStatus
{
    /// <summary>A phase.</summary>
    [JsonPropertyName("phase")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Phase { get; set; }

    /// <summary>The conditions.</summary>
    [JsonPropertyName("conditions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<V1Condition>? Conditions { get; set; }
}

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

/// <summary>A resource whose model holds a spec, and a size in it, where the object may have none.</summary>
[KubernetesResource(Group = "tests.evariops.io", Version = "v1", Plural = "defaulteds")]
public sealed partial class Defaulted : CustomResource<DefaultedSpec>
{
    /// <summary>With its spec.</summary>
    public Defaulted() => Spec = new DefaultedSpec();
}

/// <summary>A spec with a default.</summary>
[SimdJsonSerializable]
public sealed partial class DefaultedSpec
{
    /// <summary>A size.</summary>
    [JsonPropertyName("size")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Size { get; set; } = 2;

    /// <summary>A color.</summary>
    [JsonPropertyName("color")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Color { get; set; }
}

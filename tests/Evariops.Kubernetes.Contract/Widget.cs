using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Models;

// The CRDs of these resources are generated: the tests and the contract apply them (PLAN L6).
[assembly: Evariops.Kubernetes.Manifests.GenerateCustomResourceDefinitions]

namespace Evariops.Kubernetes.Contract;

/// <summary>
/// The custom resource of the contract: status and scale subresources, a spec that counts generations. It goes through
/// the resource generator (<c>[KubernetesResource]</c>), so that the contract checks the generated descriptor and codec
/// against every real API server.
/// </summary>
[KubernetesResource(Group = "contract.evariops.io", Version = "v1", Plural = "widgets",
    Subresources = ResourceSubresources.Status | ResourceSubresources.Scale)]
public sealed partial class Widget : CustomResource<WidgetSpec, WidgetStatus>, Operators.IHasConditions
{
    /// <inheritdoc/>
    public List<V1Condition>? GetConditions(bool create)
    {
        if (create)
        {
            Status ??= new WidgetStatus();
            Status.Conditions ??= [];
        }
        return Status?.Conditions;
    }
}

/// <summary>The spec of a widget.</summary>
[SimdJsonSerializable]
public sealed partial class WidgetSpec
{
    /// <summary>A size.</summary>
    [JsonPropertyName("size")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Size { get; set; }

    /// <summary>The replica count, which the scale subresource reads and writes.</summary>
    [JsonPropertyName("replicas")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Replicas { get; set; }
}

/// <summary>The status of a widget.</summary>
[SimdJsonSerializable]
public sealed partial class WidgetStatus
{
    /// <summary>The observed replica count.</summary>
    [JsonPropertyName("replicas")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Replicas { get; set; }

    /// <summary>A phase.</summary>
    [JsonPropertyName("phase")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Phase { get; set; }

    /// <summary>A map.</summary>
    [JsonPropertyName("zones")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Zones { get; set; }

    /// <summary>The conditions.</summary>
    [JsonPropertyName("conditions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<V1Condition>? Conditions { get; set; }
}

/// <summary>The CustomResourceDefinition of <see cref="Widget"/>, as the CRD generator writes it, which the harness applies to a real API server.</summary>
public static class WidgetDefinition
{
    /// <summary>Applies the generated CRD and waits until the API server serves it.</summary>
    /// <param name="api">A client with the right to apply CRDs.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>A task.</returns>
    public static async Task InstallAsync(KubernetesApi api, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(api);
        V1CustomResourceDefinition definition = Widget.CustomResourceDefinition();
        await api.ApplyAsync(definition, "contract", force: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        for (int i = 0; i < 300; i++)
        {
            V1CustomResourceDefinition? stored = await api.GetAsync<V1CustomResourceDefinition>(null, definition.Metadata!.Name!, cancellationToken).ConfigureAwait(false);
            foreach (V1CustomResourceDefinitionCondition condition in stored?.Status?.Conditions ?? [])
            {
                if (condition.Type == "Established" && condition.Status == "True")
                {
                    return;
                }
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        throw new InvalidOperationException("The contract's CRD is not established after 30 s.");
    }
}

/// <summary>A FlowSchema, untyped: the models do not have API Priority and Fairness, the manifests write it (PLAN L7).</summary>
[Manifests.NotOwned]
[KubernetesResource(Group = "flowcontrol.apiserver.k8s.io", Version = "v1", Kind = "FlowSchema", Plural = "flowschemas", Scope = ResourceScope.Cluster)]
public sealed partial class FlowSchemaShell : CustomResource<RawJson, RawJson>;

/// <summary>A PriorityLevelConfiguration, untyped.</summary>
[Manifests.NotOwned]
[KubernetesResource(Group = "flowcontrol.apiserver.k8s.io", Version = "v1", Kind = "PriorityLevelConfiguration", Plural = "prioritylevelconfigurations", Scope = ResourceScope.Cluster)]
public sealed partial class PriorityLevelShell : CustomResource<RawJson, RawJson>;

/// <summary>An Ingress of which the model knows the hosts alone, as an old model knows a newer API.</summary>
[Manifests.NotOwned]
[KubernetesResource(Group = "networking.k8s.io", Version = "v1", Kind = "Ingress", Plural = "ingresses")]
public sealed partial class IngressHosts : CustomResource<IngressHostsSpec>;

/// <summary>The spec of an Ingress.</summary>
[SimdJsonSerializable]
public sealed partial class IngressHostsSpec
{
    /// <summary>The rules.</summary>
    [JsonPropertyName("rules")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<IngressHost>? Rules { get; set; }
}

/// <summary>A rule of an Ingress.</summary>
[SimdJsonSerializable]
public sealed partial class IngressHost
{
    /// <summary>The host.</summary>
    [JsonPropertyName("host")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Host { get; set; }
}

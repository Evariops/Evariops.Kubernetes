using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Contract;

/// <summary>
/// The custom resource of the contract: status and scale subresources, a spec that counts generations. It goes through
/// the resource generator (<c>[KubernetesResource]</c>), so that the contract checks the generated descriptor and codec
/// against every real API server.
/// </summary>
[KubernetesResource(Group = "contract.evariops.io", Version = "v1", Plural = "widgets",
    Subresources = ResourceSubresources.Status | ResourceSubresources.Scale)]
public sealed partial class Widget : CustomResource<WidgetSpec, WidgetStatus>;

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
}

/// <summary>The CustomResourceDefinition of <see cref="Widget"/>, which the harness installs on a real API server.</summary>
public static class WidgetDefinition
{
    /// <summary>Creates the CRD, unless it exists, and waits until the API server serves it.</summary>
    /// <param name="api">A client with the right to create CRDs.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>A task.</returns>
    public static async Task InstallAsync(KubernetesApi api, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(api);
        V1CustomResourceDefinition definition = SimdJsonSerializer.Deserialize<V1CustomResourceDefinition>(System.Text.Encoding.UTF8.GetBytes(Json))!;
        await api.CreateIfAbsentAsync(definition, cancellationToken: cancellationToken).ConfigureAwait(false);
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

    /// <summary>The definition, as JSON.</summary>
    public const string Json = """
        {
          "apiVersion": "apiextensions.k8s.io/v1",
          "kind": "CustomResourceDefinition",
          "metadata": { "name": "widgets.contract.evariops.io" },
          "spec": {
            "group": "contract.evariops.io",
            "scope": "Namespaced",
            "names": { "plural": "widgets", "singular": "widget", "kind": "Widget", "listKind": "WidgetList" },
            "versions": [
              {
                "name": "v1",
                "served": true,
                "storage": true,
                "subresources": {
                  "status": {},
                  "scale": { "specReplicasPath": ".spec.replicas", "statusReplicasPath": ".status.replicas" }
                },
                "schema": {
                  "openAPIV3Schema": {
                    "type": "object",
                    "properties": {
                      "spec": { "type": "object", "properties": { "size": { "type": "integer" }, "replicas": { "type": "integer" } } },
                      "status": { "type": "object", "properties": { "replicas": { "type": "integer" }, "phase": { "type": "string" } } }
                    }
                  }
                }
              }
            ]
          }
        }
        """;
}

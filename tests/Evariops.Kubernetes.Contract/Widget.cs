using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Contract;

/// <summary>The custom resource of the contract: status and scale subresources, a spec that counts generations.</summary>
[SimdJsonSerializable]
public sealed partial class Widget : IKubernetesResource<Widget>
{
    /// <summary>The widget's descriptor.</summary>
    public static ResourceDescriptor Descriptor { get; } = new("contract.evariops.io", "v1", "Widget", "widgets",
        ResourceScope.Namespaced, ResourceSubresources.Status | ResourceSubresources.Scale);

    /// <inheritdoc/>
    [JsonPropertyName("apiVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ApiVersion { get; set; } = "contract.evariops.io/v1";

    /// <inheritdoc/>
    [JsonPropertyName("kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; set; } = "Widget";

    /// <inheritdoc/>
    [JsonPropertyName("metadata")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public V1ObjectMeta? Metadata { get; set; }

    /// <summary>What the widget should be.</summary>
    [JsonPropertyName("spec")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WidgetSpec? Spec { get; set; }

    /// <summary>What the widget is.</summary>
    [JsonPropertyName("status")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WidgetStatus? Status { get; set; }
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
}

/// <summary>The CustomResourceDefinition of <see cref="Widget"/>, which the harness installs on a real API server.</summary>
public static class WidgetDefinition
{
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

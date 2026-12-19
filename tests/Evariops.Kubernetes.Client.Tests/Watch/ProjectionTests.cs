using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Client.Tests.Watch;

/// <summary>
/// A projection (PLAN ALLOC-12): the few fields of a Pod an agent reads, under the Pod's descriptor. The reader skips
/// the rest, so a cache of thousands of pods holds names, nodes and phases, not whole pods.
/// </summary>
[SimdJsonSerializable]
public sealed partial class PodPlacement : IKubernetesResource<PodPlacement>
{
    public static ResourceDescriptor Descriptor => V1Pod.Descriptor;

    [JsonPropertyName("apiVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ApiVersion { get; set; }

    [JsonPropertyName("kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; set; }

    [JsonPropertyName("metadata")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public V1ObjectMeta? Metadata { get; set; }

    [JsonPropertyName("spec")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PlacementSpec? Spec { get; set; }
}

[SimdJsonSerializable]
public sealed partial class PlacementSpec
{
    [JsonPropertyName("nodeName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NodeName { get; set; }
}

public sealed class ProjectionTests
{
    [Fact]
    public async Task An_informer_of_a_projection_holds_its_fields_alone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var server = new FakeApiServer();
        server.Seed(new V1Pod
        {
            Metadata = new V1ObjectMeta { Name = "p", Namespace = "default", Labels = new() { ["app"] = "x" } },
            Spec = new V1PodSpec { NodeName = "node-1", Containers = [new V1Container { Name = "main", Image = "registry.example/app:1", Args = ["--a-lot"] }] },
        });
        using KubernetesApi api = server.CreateClient(o => o with { TimeProvider = TimeProvider.System });
        await using ResourceInformer<PodPlacement> informer = api.Informer<PodPlacement>(new InformerOptions { Namespace = "default" });
        informer.AddIndex("node", ResourceIndexers.ByField<PodPlacement>(static pod => pod.Spec?.NodeName));
        await informer.WaitForSyncAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal("p", Assert.Single(informer.GetByIndex("node", "node-1")).Metadata!.Name);
        Assert.True(informer.TryGet("default", "p", out PodPlacement? pod));
        Assert.Equal("x", pod.Metadata!.Labels!["app"]);
    }
}

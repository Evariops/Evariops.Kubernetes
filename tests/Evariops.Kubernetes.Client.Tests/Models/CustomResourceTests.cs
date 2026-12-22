using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Client.Tests.Models;

[KubernetesResource(Group = "tests.evariops.io", Version = "v1alpha1", Plural = "gadgets", Scope = ResourceScope.Cluster)]
public sealed partial class Gadget : CustomResource<GadgetSpec, GadgetStatus>;

[SimdJsonSerializable]
public sealed partial class GadgetSpec
{
    [JsonPropertyName("size")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Size { get; set; }
}

[SimdJsonSerializable]
public sealed partial class GadgetStatus
{
    [JsonPropertyName("ready")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Ready { get; set; }
}

public sealed class CustomResourceTests
{
    [Fact]
    public void The_descriptor_comes_from_the_attribute()
    {
        Assert.Equal("tests.evariops.io/v1alpha1", Gadget.Descriptor.ApiVersion);
        Assert.Equal("Gadget", Gadget.Descriptor.Kind);
        Assert.Equal("gadgets", Gadget.Descriptor.Plural);
        Assert.Equal(ResourceScope.Cluster, Gadget.Descriptor.Scope);
        Assert.Equal(ResourceSubresources.Status, Gadget.Descriptor.Subresources);
    }

    [Fact]
    public void Reading_skips_what_it_does_not_know()
    {
        Gadget gadget = Json.Read<Gadget>("""
            {"apiVersion":"tests.evariops.io/v1alpha1","kind":"Gadget","extra":{"deep":[1,2,{"x":null}]},
             "metadata":{"name":"g","uid":"u"},"spec":{"size":3,"unknown":true},"status":{"ready":true}}
            """);
        Assert.Equal("g", gadget.Metadata?.Name);
        Assert.Equal(3, gadget.Spec?.Size);
        Assert.True(gadget.Status?.Ready);
        Assert.Equal("Gadget", gadget.Kind);
    }

    [Fact]
    public void Writing_fills_the_type_and_leaves_out_what_is_unset()
    {
        var gadget = new Gadget { Metadata = new V1ObjectMeta { Name = "g" }, Spec = new GadgetSpec { Size = 1 } };
        Json.AssertEquivalent("""{"apiVersion":"tests.evariops.io/v1alpha1","kind":"Gadget","metadata":{"name":"g"},"spec":{"size":1}}""", Json.Write(gadget));
        Json.AssertEquivalent("""{"apiVersion":"tests.evariops.io/v1alpha1","kind":"Gadget"}""", Json.Write(new Gadget()));
    }

    [Fact]
    public async Task A_generated_resource_works_against_the_fake()
    {
        using var server = new FakeApiServer();
        server.Register<Gadget>();
        using KubernetesApi api = server.CreateClient();
        CancellationToken ct = TestContext.Current.CancellationToken;
        await api.CreateAsync(new Gadget { Metadata = new V1ObjectMeta { Name = "g" }, Spec = new GadgetSpec { Size = 2 } }, cancellationToken: ct);
        Gadget? updated = await api.OptimisticUpdateStatusAsync<Gadget>(null, "g", g => g.Status = new GadgetStatus { Ready = true }, cancellationToken: ct);
        Assert.True(updated?.Status?.Ready);
        Assert.Equal(2, updated?.Spec?.Size);
        Assert.Single((await api.ListAsync<Gadget>(cancellationToken: ct)).Items);
    }
}

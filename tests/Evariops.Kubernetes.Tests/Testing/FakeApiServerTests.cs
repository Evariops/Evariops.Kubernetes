using Evariops.Kubernetes.Manifests;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;
using Evariops.Kubernetes.Tests.Operators;

namespace Evariops.Kubernetes.Tests.Testing;

/// <summary>The fake API server's garbage collector and its CRDs from manifests (PLAN L9).</summary>
public sealed class FakeApiServerTests : IDisposable
{
    private readonly FakeApiServer _server = new() { BookmarkInterval = null, GarbageCollection = true };
    private readonly KubernetesApi _api;

    public FakeApiServerTests()
    {
        _server.Register<Gadget>();
        _api = _server.CreateClient();
    }

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<V1ConfigMap> ChildAsync(string name, IKubernetesObject owner, IKubernetesObject? second = null, List<string>? finalizers = null)
    {
        var owners = new List<V1OwnerReference> { new() { ApiVersion = "v1", Kind = "Owner", Name = owner.Metadata!.Name!, Uid = owner.Metadata.Uid! } };
        if (second is not null)
        {
            owners.Add(new V1OwnerReference { ApiVersion = "v1", Kind = "Owner", Name = second.Metadata!.Name!, Uid = second.Metadata.Uid! });
        }
        return await _api.CreateAsync(new V1ConfigMap
        {
            Metadata = new V1ObjectMeta { Name = name, Namespace = "shop", OwnerReferences = owners, Finalizers = finalizers },
        }, cancellationToken: Ct);
    }

    [Fact]
    public async Task An_owner_removed_takes_its_dependents_with_it_their_own_finalizers_honoured()
    {
        Gadget gadget = await _api.CreateAsync(new Gadget { Metadata = new V1ObjectMeta { Name = "g", Namespace = "shop" } }, cancellationToken: Ct);
        V1ConfigMap child = await ChildAsync("child", gadget);
        await ChildAsync("grandchild", child);
        await ChildAsync("kept", gadget, finalizers: ["tests.evariops.io/hold"]);

        await _api.DeleteAsync<Gadget>("shop", "g", cancellationToken: Ct);

        Assert.Null(await _api.GetAsync<V1ConfigMap>("shop", "child", Ct));
        Assert.Null(await _api.GetAsync<V1ConfigMap>("shop", "grandchild", Ct));
        V1ConfigMap kept = (await _api.GetAsync<V1ConfigMap>("shop", "kept", Ct))!;
        Assert.NotNull(kept.Metadata!.DeletionTimestamp);
        Assert.Contains(_server.Writes, w => w.Verb == "delete" && w.Name == "child" && w.FieldManager == "garbage-collector");
    }

    [Fact]
    public async Task A_dependent_another_owner_keeps_stays_and_an_orphaning_deletion_unlinks()
    {
        Gadget first = await _api.CreateAsync(new Gadget { Metadata = new V1ObjectMeta { Name = "first", Namespace = "shop" } }, cancellationToken: Ct);
        Gadget second = await _api.CreateAsync(new Gadget { Metadata = new V1ObjectMeta { Name = "second", Namespace = "shop" } }, cancellationToken: Ct);
        await ChildAsync("shared", first, second);
        await ChildAsync("orphan", second);

        await _api.DeleteAsync<Gadget>("shop", "first", cancellationToken: Ct);
        Assert.NotNull(await _api.GetAsync<V1ConfigMap>("shop", "shared", Ct));

        await _api.DeleteAsync<Gadget>("shop", "second", new DeleteOptions { Propagation = PropagationPolicy.Orphan }, Ct);
        V1ConfigMap orphan = (await _api.GetAsync<V1ConfigMap>("shop", "orphan", Ct))!;
        Assert.Empty(orphan.Metadata!.OwnerReferences ?? []);
        V1ConfigMap shared = (await _api.GetAsync<V1ConfigMap>("shop", "shared", Ct))!;
        Assert.Equal(["first"], shared.Metadata!.OwnerReferences!.Select(o => o.Name));
    }

    [Fact]
    public async Task Without_the_collector_dependents_stay_as_most_tests_want()
    {
        using var quiet = new FakeApiServer { BookmarkInterval = null };
        quiet.Register<Gadget>();
        using KubernetesApi api = quiet.CreateClient();
        Gadget gadget = await api.CreateAsync(new Gadget { Metadata = new V1ObjectMeta { Name = "g", Namespace = "shop" } }, cancellationToken: Ct);
        await api.CreateAsync(new V1ConfigMap
        {
            Metadata = new V1ObjectMeta { Name = "child", Namespace = "shop", OwnerReferences = [OwnerReferences.ControllerReferenceTo(gadget)] },
        }, cancellationToken: Ct);

        await api.DeleteAsync<Gadget>("shop", "g", cancellationToken: Ct);

        Assert.NotNull(await api.GetAsync<V1ConfigMap>("shop", "child", Ct));
    }

    [Fact]
    public async Task The_crds_of_generated_manifests_are_served_at_once()
    {
        string directory = Directory.CreateTempSubdirectory("evk-crds-").FullName;
        try
        {
            Assert.Equal(0, OperatorManifests.Generate(["generate", directory], new OperatorManifestOptions
            {
                Name = "gadgets-operator",
                Namespace = "ops",
                Image = "registry.example.com/gadgets:1.0.0",
                CustomResourceDefinitions = [Gadget.CustomResourceDefinition()],
            }));
            using var server = new FakeApiServer { BookmarkInterval = null };
            using KubernetesApi api = server.CreateClient();

            Assert.Equal(1, server.RegisterCustomResourceDefinitions(Path.Combine(directory, "manifests")));

            Gadget created = await api.CreateAsync(new Gadget { Metadata = new V1ObjectMeta { Name = "g", Namespace = "shop" } }, cancellationToken: Ct);
            Assert.NotNull(created.Metadata!.Uid);
            V1CustomResourceDefinition crd = (await api.GetAsync<V1CustomResourceDefinition>(null, Gadget.Descriptor.Plural + "." + Gadget.Descriptor.Group, Ct))!;
            Assert.Contains(crd.Status!.Conditions!, c => c is { Type: "Established", Status: "True" });
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

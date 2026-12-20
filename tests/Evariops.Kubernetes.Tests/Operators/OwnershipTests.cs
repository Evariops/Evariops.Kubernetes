using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Operators;

/// <summary>The children a runtime owns, routed to their parent, and the ownership kit (PLAN L4).</summary>
public sealed class OwnershipTests : IAsyncDisposable
{
    private const string Ns = "shop";
    private readonly FakeApiServer _server = new() { BookmarkInterval = null };
    private readonly KubernetesApi _api;
    private readonly Counting _controller = new();
    private ReconcileDriver<Gadget>? _driver;

    public OwnershipTests()
    {
        _server.Register<Gadget>();
        _api = _server.CreateClient(o => o with { TimeProvider = TimeProvider.System, RequestTimeout = TimeSpan.FromSeconds(10) });
    }

    public async ValueTask DisposeAsync()
    {
        if (_driver is not null)
        {
            await _driver.DisposeAsync();
        }
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Counting : IEntityController<Gadget>
    {
        public int Passes;

        public ValueTask<ReconcileResult> ReconcileAsync(Gadget entity, ReconcileContext context)
        {
            Passes++;
            return ValueTask.FromResult(ReconcileResult.Done);
        }
    }

    private async Task<(ReconcileDriver<Gadget> Driver, Gadget Parent)> StartAsync(Func<EntityRuntime<Gadget>, EntityRuntime<Gadget>> owns)
    {
        Gadget parent = await _api.CreateAsync(Gadget.Of(Ns, "parent"), cancellationToken: Ct);
        var runtime = new EntityRuntime<Gadget>(_api, _controller, options: new EntityRuntimeOptions
        {
            Watch = new InformerOptions { Namespace = Ns },
            Resync = TimeSpan.Zero,
            Queue = new WorkQueueOptions { DampingBurst = 0 },
        });
        _driver = await ReconcileDriver<Gadget>.StartAsync(owns(runtime), Ct);
        await _driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        _controller.Passes = 0;
        return (_driver, parent);
    }

    private static V1ConfigMap Child(string name, Gadget parent, Func<V1ConfigMap, V1ConfigMap>? shape = null)
    {
        var child = new V1ConfigMap { Metadata = new V1ObjectMeta { Name = name, Namespace = Ns }, Data = new() { ["k"] = "v" } };
        OwnerReferences.SetController(child, parent);
        return shape is null ? child : shape(child);
    }

    private static async Task Eventually(Func<bool> condition, string what)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10, Ct);
        }
        Assert.True(condition(), what);
    }

    [Fact]
    public async Task A_childs_change_and_its_deletion_queue_its_parent()
    {
        (ReconcileDriver<Gadget> driver, Gadget parent) = await StartAsync(r => r.Owns<V1ConfigMap>(new OwnsOptions { Watch = new InformerOptions { Namespace = Ns } }));

        V1ConfigMap child = await _api.CreateAsync(Child("child", parent), cancellationToken: Ct);
        await Eventually(() => driver.Runtime.Queue.Depth == 1, "the parent queued by the child's creation");
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);

        child.Data!["k"] = "w";
        await _api.ReplaceAsync(child, cancellationToken: Ct);
        await Eventually(() => driver.Runtime.Queue.Depth == 1, "the parent queued by the child's change");
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);

        await _api.DeleteAsync<V1ConfigMap>(Ns, "child", cancellationToken: Ct);
        await Eventually(() => driver.Runtime.Queue.Depth == 1, "the parent queued by the child's deletion");
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);
        Assert.Equal(3, _controller.Passes);
    }

    [Fact]
    public async Task A_child_of_a_parent_of_the_same_name_but_another_uid_wakes_nothing()
    {
        (ReconcileDriver<Gadget> driver, Gadget parent) = await StartAsync(r => r.Owns<V1ConfigMap>(new OwnsOptions { Watch = new InformerOptions { Namespace = Ns } }));
        V1ConfigMap orphan = Child("orphan", parent, c =>
        {
            c.Metadata!.OwnerReferences![0].Uid = "an-older-incarnation";
            return c;
        });

        await _api.CreateAsync(orphan, cancellationToken: Ct);
        await Task.Delay(200, Ct);

        Assert.Equal(0, driver.Runtime.Queue.Depth);
    }

    [Fact]
    public async Task A_secret_without_owner_reference_is_routed_by_its_labels_and_read_as_metadata_alone()
    {
        (ReconcileDriver<Gadget> driver, Gadget parent) = await StartAsync(r => r.Owns<PartialObjectMetadata<V1Secret>>(new OwnsOptions
        {
            Watch = new InformerOptions { Namespace = Ns, LabelSelector = "tests.evariops.io/owner-uid" },
            OwnerUidLabel = "tests.evariops.io/owner-uid",
            OwnerKindLabel = "tests.evariops.io/owner-kind",
        }));

        await _api.CreateAsync(new V1Secret
        {
            Metadata = new V1ObjectMeta
            {
                Name = "keys",
                Namespace = Ns,
                Labels = new() { ["tests.evariops.io/owner-uid"] = parent.Metadata!.Uid!, ["tests.evariops.io/owner-kind"] = "Gadget" },
            },
            Data = new() { ["key"] = [1, 2, 3] },
        }, cancellationToken: Ct);

        await Eventually(() => driver.Runtime.Queue.Depth == 1, "the parent queued by its key Secret");
    }

    [Fact]
    public async Task A_pods_readiness_wakes_its_parent_and_a_new_ip_does_not()
    {
        (ReconcileDriver<Gadget> driver, Gadget parent) = await StartAsync(r => r.Owns<V1Pod>(new OwnsOptions { Watch = new InformerOptions { Namespace = Ns } }, OwnedChanges.Pod));
        var pod = new V1Pod { Metadata = new V1ObjectMeta { Name = "db-0", Namespace = Ns }, Spec = new V1PodSpec { Containers = [new V1Container { Name = "db", Image = "db" }] } };
        OwnerReferences.SetController(pod, parent);
        pod = await _api.CreateAsync(pod, cancellationToken: Ct);
        await Eventually(() => driver.Runtime.Queue.Depth == 1, "the parent queued by the pod's creation");
        await driver.RunUntilIdleAsync(_server, cancellationToken: Ct);

        pod.Status = new V1PodStatus { PodIP = "10.0.0.9" };
        pod = await _api.ReplaceStatusAsync(pod, cancellationToken: Ct);
        await Task.Delay(200, Ct);
        Assert.Equal(0, driver.Runtime.Queue.Depth);

        pod.Status!.Conditions = [new V1PodCondition { Type = "Ready", Status = "True" }];
        await _api.ReplaceStatusAsync(pod, cancellationToken: Ct);
        await Eventually(() => driver.Runtime.Queue.Depth == 1, "the parent queued by the pod's readiness");
    }

    [Fact]
    public void The_adoption_guard_tells_owned_free_and_foreign()
    {
        Gadget parent = Gadget.Of(Ns, "p");
        parent.Metadata!.Uid = "uid-p";
        Gadget other = Gadget.Of(Ns, "o");
        other.Metadata!.Uid = "uid-o";
        var child = new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "c", OwnerReferences = [new V1OwnerReference { Kind = "Deployment", Name = "x", Uid = "u", ApiVersion = "apps/v1" }] } };

        Assert.Equal(Adoption.Free, OwnerReferences.CanAdopt(child, parent));
        Assert.True(OwnerReferences.SetController(child, parent));
        Assert.False(OwnerReferences.SetController(child, parent));
        Assert.Equal(Adoption.Owned, OwnerReferences.CanAdopt(child, parent));
        Assert.Equal(Adoption.Foreign, OwnerReferences.CanAdopt(child, other));
        Assert.Throws<InvalidOperationException>(() => OwnerReferences.SetController(child, other));
        Assert.Equal(2, child.Metadata.OwnerReferences!.Count);

        V1OwnerReference reference = OwnerReferences.ControllerOf(child)!;
        Assert.Equal(("tests.evariops.io/v1", "Gadget", "p", "uid-p", true, true),
            (reference.ApiVersion, reference.Kind, reference.Name, reference.Uid, reference.Controller, reference.BlockOwnerDeletion));
        Assert.Equal("uid-p", OwnerReferences.ControllerUid(child, Gadget.Descriptor));
        Assert.Null(OwnerReferences.ControllerUid(child, V1ConfigMap.Descriptor));
    }

    [Fact]
    public async Task Pruning_deletes_the_owned_children_no_longer_wanted_and_nothing_else()
    {
        Gadget parent = await _api.CreateAsync(Gadget.Of(Ns, "parent"), cancellationToken: Ct);
        Gadget stranger = await _api.CreateAsync(Gadget.Of(Ns, "stranger"), cancellationToken: Ct);
        await _api.CreateAsync(Child("wanted", parent), cancellationToken: Ct);
        await _api.CreateAsync(Child("stale", parent), cancellationToken: Ct);
        await _api.CreateAsync(Child("foreign", stranger), cancellationToken: Ct);
        await _api.CreateAsync(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "kept", Namespace = Ns } }, cancellationToken: Ct);
        KubernetesList<V1ConfigMap> children = await _api.ListAllAsync<V1ConfigMap>(Ns, cancellationToken: Ct);

        int pruned = await Children.PruneAsync(_api, parent, children.Items, c => c.Metadata!.Name == "wanted", Ct);

        Assert.Equal(1, pruned);
        Assert.Null(_server.Get<V1ConfigMap>(Ns, "stale"));
        Assert.NotNull(_server.Get<V1ConfigMap>(Ns, "wanted"));
        Assert.NotNull(_server.Get<V1ConfigMap>(Ns, "foreign"));
        Assert.NotNull(_server.Get<V1ConfigMap>(Ns, "kept"));
    }
}

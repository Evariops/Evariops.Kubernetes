using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Operators;

/// <summary>A finalizer set and removed under the version read: one of a third party neither goes nor comes back (PLAN L4).</summary>
public sealed class FinalizersTests : IDisposable
{
    private const string Mine = "tests.evariops.io/mine";
    private const string Old = "old.evariops.io/mine";
    private const string Theirs = "theirs.example/hold";

    private readonly FakeApiServer _server = new();
    private readonly KubernetesApi _api;

    public FinalizersTests()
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

    private Gadget Seed(params string[] finalizers)
    {
        Gadget gadget = Gadget.Of("shop", "a");
        gadget.Metadata!.Finalizers = [.. finalizers];
        return _server.Seed(gadget);
    }

    private List<string>? Stored => _server.Get<Gadget>("shop", "a")?.Metadata!.Finalizers;

    /// <summary>Another controller changes the finalizers after they were read.</summary>
    private async Task Meanwhile(params string[] finalizers)
    {
        using var patch = new JsonPatchBuilder();
        patch.Add("/metadata/finalizers", [.. finalizers]);
        await _api.PatchAsync<Gadget>("shop", "a", patch.Build(), cancellationToken: Ct);
    }

    [Fact]
    public async Task The_finalizer_replaces_its_old_names_and_there_alone_it_is_not_written()
    {
        Gadget gadget = Seed(Old, Theirs);
        Assert.False(Finalizers.Has(gadget, Mine));
        Assert.True(Finalizers.HasAny(gadget, Mine, [Old]));
        Assert.False(Finalizers.HasAny(gadget, Mine, ["other.evariops.io/mine"]));

        Gadget written = (await Finalizers.EnsureAsync(_api, gadget, Mine, [Old], Ct))!;
        Assert.Equal([Theirs, Mine], Stored);
        int writes = _server.Writes.Count;
        Assert.Same(written, await Finalizers.EnsureAsync(_api, written, Mine, [Old], Ct));
        Assert.Equal(writes, _server.Writes.Count);
    }

    [Fact]
    public async Task What_a_third_party_wrote_meanwhile_stays()
    {
        Gadget read = Seed();
        await Meanwhile(Theirs);
        Gadget written = (await Finalizers.EnsureAsync(_api, read, Mine, cancellationToken: Ct))!;
        Assert.Equal([Theirs, Mine], Stored);

        await Meanwhile(Mine); // theirs is done: it does not come back
        await Finalizers.RemoveAsync(_api, written, Mine, cancellationToken: Ct);
        Assert.Null(Stored);
    }

    [Fact]
    public async Task One_already_removed_by_another_is_as_wanted()
    {
        Gadget read = Seed(Mine, Theirs);
        await Meanwhile(Theirs);
        int writes = _server.Writes.Count;
        Gadget? left = await Finalizers.RemoveAsync(_api, read, Mine, cancellationToken: Ct);
        Assert.Equal([Theirs], left!.Metadata!.Finalizers);
        Assert.Same(left, await Finalizers.RemoveAsync(_api, left, Mine, cancellationToken: Ct));
        Assert.Equal(writes, _server.Writes.Count);
    }

    [Fact]
    public async Task A_resource_that_is_gone_is_null()
    {
        Gadget read = Seed(Mine);
        await Meanwhile();
        await _api.DeleteAsync<Gadget>("shop", "a", cancellationToken: Ct);
        Assert.Null(await Finalizers.RemoveAsync(_api, read, Mine, cancellationToken: Ct));

        // Gone between the write refused and the read that follows.
        _server.Inject(FakeFault.Respond(System.Net.HttpStatusCode.Conflict, "PATCH"));
        Assert.Null(await Finalizers.RemoveAsync(_api, read, Mine, cancellationToken: Ct));
    }
}

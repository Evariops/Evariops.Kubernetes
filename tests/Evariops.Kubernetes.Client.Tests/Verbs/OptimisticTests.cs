using System.Net;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Client.Tests.Verbs;

/// <summary>The optimistic updates: read, change, write under the version read, and again when another write came first (PLAN L1.2).</summary>
public sealed class OptimisticTests : IDisposable
{
    private readonly FakeApiServer _server = new();
    private readonly KubernetesApi _api;

    public OptimisticTests()
    {
        _server.Register<Models.Gadget>();
        _api = _server.CreateClient(o => o with { TimeProvider = TimeProvider.System });
    }

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private void Seed(string value = "1") => _server.Seed(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "m", Namespace = "shop" }, Data = new() { ["k"] = value } });

    /// <summary>Another writer, between the read and the write, as many times as asked.</summary>
    private Func<int> MeetsAnotherWriter(int times)
    {
        int met = 0;
        _server.AfterRead = (_, _) =>
        {
            if (met < times)
            {
                met++;
                using var patch = new JsonPatchBuilder();
                patch.Add("/data/theirs", met.ToString(System.Globalization.CultureInfo.InvariantCulture));
                _api.PatchAsync<V1ConfigMap>("shop", "m", patch.Build(), cancellationToken: Ct).AsTask().GetAwaiter().GetResult();
            }
        };
        return () => met;
    }

    [Fact]
    public async Task A_change_is_written_and_no_change_is_not()
    {
        Seed();
        V1ConfigMap written = (await _api.OptimisticUpdateAsync<V1ConfigMap>("shop", "m", m => m.Data!["k"] = "2", cancellationToken: Ct))!;
        Assert.Equal("2", written.Data!["k"]);
        V1ConfigMap same = (await _api.OptimisticUpdateAsync<V1ConfigMap>("shop", "m", m => m.Data!["k"] = "2", cancellationToken: Ct))!;
        Assert.Equal(written.Metadata!.ResourceVersion, same.Metadata!.ResourceVersion);
        Assert.Single(_server.Writes, w => w.Verb == "patch");
    }

    [Fact]
    public async Task What_is_not_there_is_null_for_each_of_them()
    {
        Assert.Null(await _api.OptimisticUpdateAsync<V1ConfigMap>("shop", "none", _ => Assert.Fail("nothing to change"), cancellationToken: Ct));
        Assert.Null(await _api.OptimisticUpdateStatusAsync<Models.Gadget>(null, "none", _ => Assert.Fail("nothing to change"), cancellationToken: Ct));
        Assert.Null(await _api.OptimisticPatchAsync<V1ConfigMap>("shop", "none", (_, _) => Assert.Fail("nothing to change"), cancellationToken: Ct));
    }

    [Fact]
    public async Task A_write_that_came_first_is_kept_and_the_change_made_again_over_it()
    {
        Seed();
        MeetsAnotherWriter(2);
        int calls = 0;
        V1ConfigMap written = (await _api.OptimisticUpdateAsync<V1ConfigMap>("shop", "m", m =>
        {
            calls++;
            m.Data!["k"] = "mine";
        }, cancellationToken: Ct))!;
        Assert.Equal(3, calls);
        Assert.Equal(("mine", "2"), (written.Data!["k"], written.Data["theirs"]));
    }

    [Fact]
    public async Task An_update_that_always_meets_another_writer_gives_up_and_says_so()
    {
        Seed();
        MeetsAnotherWriter(int.MaxValue);
        KubernetesConflictException update = await Assert.ThrowsAsync<KubernetesConflictException>(() => _api.OptimisticUpdateAsync<V1ConfigMap>("shop", "m", m => m.Data!["k"] = "mine",
            maxAttempts: 3, cancellationToken: Ct).AsTask());
        Assert.Equal(3, update.Attempts);
        Assert.Contains("shop/m", update.Message, StringComparison.Ordinal);
        Assert.True(Assert.IsType<KubernetesApiException>(update.InnerException).IsConflict);

        KubernetesConflictException patch = await Assert.ThrowsAsync<KubernetesConflictException>(() => _api.OptimisticPatchAsync<V1ConfigMap>("shop", "m",
            (m, p) => p.Test("/metadata/resourceVersion", m.Metadata!.ResourceVersion).Add("/data/k", "mine"), maxAttempts: 2, cancellationToken: Ct).AsTask());
        Assert.Equal(2, patch.Attempts);
        Assert.Equal("1", _server.Get<V1ConfigMap>("shop", "m")!.Data!["k"]);
    }

    [Fact]
    public async Task A_json_patch_whose_test_fails_is_built_again_from_a_fresh_read()
    {
        Seed();
        Func<int> met = MeetsAnotherWriter(1);
        var seen = new List<string?>();
        V1ConfigMap written = (await _api.OptimisticPatchAsync<V1ConfigMap>("shop", "m", (m, p) =>
        {
            seen.Add(m.Data!.GetValueOrDefault("theirs"));
            p.Test("/metadata/resourceVersion", m.Metadata!.ResourceVersion).Replace("/data/k", "mine");
        }, cancellationToken: Ct))!;
        Assert.Equal(1, met());
        Assert.Equal([null, "1"], seen);
        Assert.Equal("mine", written.Data!["k"]);

        // Nothing to do: nothing sent.
        int writes = _server.Writes.Count;
        Assert.NotNull(await _api.OptimisticPatchAsync<V1ConfigMap>("shop", "m", (_, _) => { }, cancellationToken: Ct));
        Assert.Equal(writes, _server.Writes.Count);
    }

    [Fact]
    public async Task A_refusal_that_is_no_conflict_is_not_tried_again()
    {
        Seed();
        int calls = 0;
        KubernetesApiException refused = await Assert.ThrowsAsync<KubernetesApiException>(() => _api.OptimisticUpdateAsync<V1ConfigMap>("shop", "m", m =>
        {
            calls++;
            m.Metadata!.Annotations = new() { ["not a key"] = "x" };
        }, cancellationToken: Ct).AsTask());
        Assert.True(refused.IsInvalid);
        _server.Inject(FakeFault.Respond(HttpStatusCode.Forbidden, "PATCH"));
        await Assert.ThrowsAsync<KubernetesApiException>(() => _api.OptimisticPatchAsync<V1ConfigMap>("shop", "m", (_, p) =>
        {
            calls++;
            p.Add("/data/k", "mine");
        }, cancellationToken: Ct).AsTask());
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task The_status_and_the_rest_are_each_written_through_their_own_endpoint()
    {
        _server.Seed(new Models.Gadget { Metadata = new V1ObjectMeta { Name = "g" }, Spec = new Models.GadgetSpec { Size = 1 } });
        static void Both(Models.Gadget g)
        {
            g.Spec!.Size++;
            g.Status ??= new Models.GadgetStatus();
            g.Status.Ready = g.Spec.Size == 3;
        }
        Models.Gadget updated = (await _api.OptimisticUpdateAsync<Models.Gadget>(null, "g", Both, cancellationToken: Ct))!;
        Assert.Equal((2, null), (updated.Spec!.Size, updated.Status?.Ready));
        Models.Gadget status = (await _api.OptimisticUpdateStatusAsync<Models.Gadget>(null, "g", Both, cancellationToken: Ct))!;
        Assert.Equal((2, true), (status.Spec!.Size, status.Status?.Ready));
        Assert.Equal([null, "status"], _server.Writes.Select(w => w.Subresource));
    }
}

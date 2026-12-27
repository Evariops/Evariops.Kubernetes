using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Client.Tests.Verbs;

/// <summary>A name is one segment of a path: one that would reach another resource is refused before it is sent.</summary>
public sealed class RequestPathTests : IDisposable
{
    private readonly FakeApiServer _server = new();
    private readonly KubernetesApi _api;

    public RequestPathTests()
    {
        _api = _server.CreateClient();
        _server.Seed(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "a", Namespace = "shop" } });
    }

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/../..")]
    [InlineData("a/status")]
    [InlineData("%2e%2e")]
    public async Task A_name_that_is_not_one_segment_is_refused_by_every_verb(string name)
    {
        var resource = new V1ConfigMap { Metadata = new V1ObjectMeta { Name = name, Namespace = "shop" } };
        KubernetesPatch patch = KubernetesPatch.FromJson(PatchType.Merge, "{}");
        foreach (Func<Task> call in new Func<Task>[]
        {
            () => _api.GetAsync<V1ConfigMap>("shop", name, Ct).AsTask(),
            () => _api.GetMetadataAsync<V1ConfigMap>("shop", name, Ct).AsTask(),
            () => _api.DeleteAsync<V1ConfigMap>("shop", name, cancellationToken: Ct).AsTask(),
            () => _api.PatchAsync<V1ConfigMap>("shop", name, patch, cancellationToken: Ct).AsTask(),
            () => _api.ReplaceAsync(resource, cancellationToken: Ct).AsTask(),
            () => _api.ReplaceSubresourceAsync(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "a", Namespace = "shop" } }, name, cancellationToken: Ct).AsTask(),
            () => _api.ApplyAsync(resource, "tests", cancellationToken: Ct).AsTask(),
            () => _api.EvictAsync("shop", name, cancellationToken: Ct).AsTask(),
            () => _api.ExecAsync("shop", name, ["true"], cancellationToken: Ct),
            () => _api.GetAsync<V1ConfigMap>(name, "a", Ct).AsTask(),
            () => _api.ListAsync<V1ConfigMap>(name, cancellationToken: Ct).AsTask(),
        })
        {
            await Assert.ThrowsAsync<ArgumentException>(call);
        }
        Assert.Empty(_server.Accesses);
        Assert.Equal(1, _server.Count<V1ConfigMap>());
    }

    [Fact]
    public void A_subresource_stays_one_segment_whatever_it_holds()
        => Assert.Equal("https://k8s.example/api/v1/namespaces/shop/configmaps/a/status%3FdryRun%3DAll%23",
            Internal.RequestUri.Of("https://k8s.example", V1ConfigMap.Descriptor, "shop", "a", "status?dryRun=All#"));

    [Theory]
    [InlineData("/api/v1/namespaces/shop/configmaps/..")]
    [InlineData("/api/v1/namespaces/shop/./configmaps")]
    [InlineData("/api/v1/namespaces/shop/configmaps/%2E%2e?dryRun=All")]
    public async Task A_raw_path_that_climbs_is_refused(string path)
        => await Assert.ThrowsAsync<ArgumentException>(() => _api.SendAsync(HttpMethod.Delete, path, cancellationToken: Ct));

    [Fact]
    public async Task The_names_kubernetes_has_go_through()
    {
        // RBAC and API service names hold colons and dots; a query may hold anything.
        Assert.Null(await _api.GetAsync<V1ClusterRole>(null, "system:controller:job-controller", Ct));
        Assert.Null(await _api.GetAsync<V1ConfigMap>("shop", "kube-root-ca.crt", Ct));
        using HttpResponseMessage response = await _api.SendAsync(HttpMethod.Get, "/api/v1/namespaces/shop/configmaps?labelSelector=a%2F..", cancellationToken: Ct);
        Assert.True(response.IsSuccessStatusCode);
    }
}

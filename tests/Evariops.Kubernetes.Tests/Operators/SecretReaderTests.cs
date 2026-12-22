using System.Net;
using System.Text;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Operators;

/// <summary>Reading keys of Secrets through the API (PLAN L4, GA-10).</summary>
public sealed class SecretReaderTests : IDisposable
{
    private readonly FakeApiServer _server = new();
    private readonly KubernetesApi _api;

    public SecretReaderTests()
    {
        _api = _server.CreateClient(o => o with { ReadRetries = 0 });
        _server.Seed(new V1Secret
        {
            Metadata = new V1ObjectMeta { Name = "auth", Namespace = "shop" },
            Data = new() { ["password"] = Encoding.UTF8.GetBytes("s3cret"), ["ca.crt"] = [1, 2, 3] },
        });
    }

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_key_reads_its_value_and_a_missing_secret_or_key_reads_null()
    {
        var reader = new SecretReader(_api);

        Assert.Equal("s3cret", await reader.ReadStringAsync("shop", "auth", "password", Ct));
        Assert.Equal([1, 2, 3], await reader.ReadAsync("shop", "auth", "ca.crt", Ct));
        Assert.Null(await reader.ReadAsync("shop", "auth", "tls.key", Ct));
        Assert.Null(await reader.ReadStringAsync("shop", "missing", "password", Ct));
    }

    [Fact]
    public async Task A_secret_is_read_once_for_the_readers_life()
    {
        var reader = new SecretReader(_api);
        Assert.Equal("s3cret", await reader.ReadStringAsync("shop", "auth", "password", Ct));
        Assert.Null(await reader.SecretAsync("shop", "missing", Ct));

        V1Secret changed = _server.Get<V1Secret>("shop", "auth")!;
        changed.Data!["password"] = Encoding.UTF8.GetBytes("rotated");
        await _api.ReplaceAsync(changed, cancellationToken: Ct);
        await _api.CreateAsync(new V1Secret { Metadata = new V1ObjectMeta { Name = "missing", Namespace = "shop" } }, cancellationToken: Ct);

        // The same pass sees what it read first; the next pass's reader sees the change.
        Assert.Equal("s3cret", await reader.ReadStringAsync("shop", "auth", "password", Ct));
        Assert.Null(await reader.SecretAsync("shop", "missing", Ct));
        Assert.Equal("rotated", await new SecretReader(_api).ReadStringAsync("shop", "auth", "password", Ct));
    }

    [Fact]
    public async Task A_refused_read_is_thrown_not_taken_for_a_missing_secret()
    {
        _server.Inject(FakeFault.Respond(HttpStatusCode.Forbidden, "GET", "secrets"));

        var exception = await Assert.ThrowsAsync<KubernetesApiException>(async () => await new SecretReader(_api).ReadAsync("shop", "auth", "password", Ct));
        Assert.True(exception.IsForbidden);
    }
}

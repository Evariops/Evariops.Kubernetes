using System.Security.Authentication;
using Evariops.Kubernetes.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Contract.Tests;

/// <summary>The connection a kubeconfig describes, against each real API server: TLS, tokens and client certificates.</summary>
public sealed class ConnectionTests(ApiServers servers)
{
    public static TheoryData<string, string> Contexts()
    {
        var data = new TheoryData<string, string>();
        foreach (string version in ApiServers.Versions)
        {
            data.Add(version, "test");
            data.Add(version, "test-cert");
        }
        return data;
    }

    public static TheoryData<string> Versions()
    {
        var data = new TheoryData<string>();
        foreach (string version in ApiServers.Versions)
        {
            data.Add(version);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Contexts))]
    public async Task A_kubeconfig_context_connects(string version, string context)
    {
        KubernetesApiOptions options = Kubeconfig.LoadFile(servers[version].KubeconfigPath).ToOptions(context);
        Assert.Equal(context == "test-cert" ? "kube-system" : null, options.Namespace);
        using var api = KubernetesApi.Connect(options);
        V1Namespace? ns = await api.GetAsync<V1Namespace>(null, "kube-system", TestContext.Current.CancellationToken);
        Assert.Equal("kube-system", ns?.Metadata?.Name);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task The_api_server_sees_whom_the_client_impersonates(string version)
    {
        KubernetesApiOptions options = servers[version].Options with
        {
            Impersonate = new Impersonation("jane", ["team-a"], new Dictionary<string, IReadOnlyList<string>> { ["acme.com/project"] = ["p1"] }),
        };
        using var api = KubernetesApi.Connect(options);
        V1SelfSubjectReview review = await api.CreateAsync(new V1SelfSubjectReview(), cancellationToken: TestContext.Current.CancellationToken);
        V1UserInfo? user = review.Status?.UserInfo;
        Assert.Equal("jane", user?.Username);
        Assert.Equal(["team-a", "system:authenticated"], user?.Groups);
        Assert.Equal(["p1"], user?.Extra?["acme.com/project"]);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task The_connection_is_http2(string version)
    {
        using var api = KubernetesApi.Connect(servers[version].Options);
        using HttpResponseMessage response = await api.SendAsync(HttpMethod.Get, "/version", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(System.Net.HttpVersion.Version20, response.Version);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task Another_certificate_authority_is_not_trusted(string version)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=some other ca", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using X509Certificate2 other = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        KubernetesApiOptions options = Kubeconfig.LoadFile(servers[version].KubeconfigPath).ToOptions("test") with
        {
            CertificateAuthorities = [X509CertificateLoader.LoadCertificate(other.RawData)],
            ReadRetries = 0,
        };
        using var api = KubernetesApi.Connect(options);
        KubernetesTransportException exception = await Assert.ThrowsAsync<KubernetesTransportException>(
            async () => await api.GetAsync<V1Namespace>(null, "kube-system", TestContext.Current.CancellationToken));
        Assert.IsType<AuthenticationException>(Assert.IsType<HttpRequestException>(exception.InnerException).InnerException);
    }
}

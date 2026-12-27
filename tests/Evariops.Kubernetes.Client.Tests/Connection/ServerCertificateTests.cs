using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Evariops.Kubernetes.Authentication;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Client.Tests.Connection;

/// <summary>Whom the client gives its token to: a server its cluster's authority vouches for, as a server, by its name.</summary>
public sealed class ServerCertificateTests : IDisposable
{
    private const string ServerUsage = "1.3.6.1.5.5.7.3.1";
    private const string ClientUsage = "1.3.6.1.5.5.7.3.2";
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_server_certificate_of_the_cluster_s_authority_is_accepted()
    {
        using var authority = new Authority();
        await using var server = new TlsServer(authority.Issue("localhost", ServerUsage));
        using KubernetesApi api = Client(server, authority);
        Assert.Equal("answered", (await api.GetAsync<V1ConfigMap>("shop", "a", Ct))!.Metadata!.Name);
        Assert.Equal(1, server.Requests);
    }

    [Theory]
    [InlineData("localhost", ClientUsage)] // a client of the cluster, posing as its API server
    [InlineData("elsewhere", ServerUsage)]
    public async Task Another_usage_or_another_name_is_refused_before_the_token_is_sent(string name, string usage)
    {
        using var authority = new Authority();
        await using var server = new TlsServer(authority.Issue(name, usage));
        using KubernetesApi api = Client(server, authority);
        await Assert.ThrowsAsync<KubernetesTransportException>(async () => await api.GetAsync<V1ConfigMap>("shop", "a", Ct));
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public async Task At_an_address_the_certificate_is_checked_against_the_tls_server_name_which_the_handshake_names()
    {
        using var authority = new Authority();
        await using var server = new TlsServer(authority.Issue("kubernetes", ServerUsage));
        using KubernetesApi api = KubernetesApi.Connect(new KubernetesApiOptions
        {
            Server = new Uri($"https://127.0.0.1:{server.Port}"),
            TlsServerName = "kubernetes",
            CertificateAuthorities = [authority.Certificate],
            Token = new StaticTokenSource("the-token"),
            ReadRetries = 0,
        });
        Assert.Equal("answered", (await api.GetAsync<V1ConfigMap>("shop", "a", Ct))!.Metadata!.Name);
        Assert.Equal(1, server.Requests);
        Assert.Equal("kubernetes", server.ServerName);
    }

    [Fact]
    public async Task At_an_address_another_tls_server_name_is_refused()
    {
        using var authority = new Authority();
        await using var server = new TlsServer(authority.Issue("kubernetes", ServerUsage));
        using KubernetesApi api = KubernetesApi.Connect(new KubernetesApiOptions
        {
            Server = new Uri($"https://127.0.0.1:{server.Port}"),
            TlsServerName = "elsewhere",
            CertificateAuthorities = [authority.Certificate],
            Token = new StaticTokenSource("the-token"),
            ReadRetries = 0,
        });
        await Assert.ThrowsAsync<KubernetesTransportException>(async () => await api.GetAsync<V1ConfigMap>("shop", "a", Ct));
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public void A_tls_server_name_that_is_no_host_is_refused_with_the_client()
        => Assert.Throws<ArgumentException>(() => new KubernetesApi(new KubernetesApiOptions
        {
            Server = new Uri("https://127.0.0.1:6443"),
            TlsServerName = "not a host",
        }));

    [Fact]
    public async Task Another_authority_is_refused()
    {
        using var authority = new Authority();
        using var other = new Authority();
        await using var server = new TlsServer(other.Issue("localhost", ServerUsage));
        using KubernetesApi api = Client(server, authority);
        await Assert.ThrowsAsync<KubernetesTransportException>(async () => await api.GetAsync<V1ConfigMap>("shop", "a", Ct));
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public async Task A_rotated_authority_is_read_again_in_a_pod()
    {
        using var before = new Authority();
        using var after = new Authority();
        _directory.Write("token", "the-token");
        _directory.Write("ca.crt", before.Certificate.ExportCertificatePem());
        await using var server = new TlsServer(after.Issue("localhost", ServerUsage));
        KubernetesApiOptions options = KubernetesApiOptions.InPod(_directory.Path, "localhost", server.Port) with { ReadRetries = 0 };
        using KubernetesApi api = KubernetesApi.Connect(options);
        await Assert.ThrowsAsync<KubernetesTransportException>(async () => await api.GetAsync<V1ConfigMap>("shop", "a", Ct));

        _directory.Write("ca.crt", before.Certificate.ExportCertificatePem() + "\n" + after.Certificate.ExportCertificatePem());
        // A write too: refused at its handshake, it had not been sent.
        Assert.Equal("answered", (await api.CreateAsync(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "a", Namespace = "shop" } }, cancellationToken: Ct)).Metadata!.Name);
        Assert.Equal(1, server.Requests);
    }

    private static KubernetesApi Client(TlsServer server, Authority authority) => KubernetesApi.Connect(new KubernetesApiOptions
    {
        Server = new Uri($"https://localhost:{server.Port}"),
        CertificateAuthorities = [authority.Certificate],
        Token = new StaticTokenSource("the-token"),
        ReadRetries = 0,
    });

    private sealed class Authority : IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public Authority()
        {
            var request = new CertificateRequest("CN=cluster-ca-" + Guid.NewGuid().ToString("N")[..8], _key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            Certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        }

        public X509Certificate2 Certificate { get; }

        public X509Certificate2 Issue(string name, string usage)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(name);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
            using X509Certificate2 leaf = request.Create(Certificate, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1), RandomNumberGenerator.GetBytes(8));
            using X509Certificate2 pair = leaf.CopyWithPrivateKey(key);
            return X509CertificateLoader.LoadPkcs12(pair.Export(X509ContentType.Pkcs12), null);
        }

        public void Dispose()
        {
            Certificate.Dispose();
            _key.Dispose();
        }
    }

    /// <summary>An HTTP/1.1 server over TLS that answers one object to every request.</summary>
    private sealed class TlsServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 _certificate;
        private readonly Task _serving;
        private int _requests;

        public TlsServer(X509Certificate2 certificate)
        {
            _certificate = certificate;
            _listener.Start();
            _serving = ServeAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Requests => Volatile.Read(ref _requests);

        /// <summary>The name the last handshake asked for (SNI), if it named one.</summary>
        public string? ServerName { get; private set; }

        private async Task ServeAsync()
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync();
                }
                catch (Exception exception) when (exception is SocketException or InvalidOperationException)
                {
                    return;
                }
                using (client)
                {
                    try
                    {
                        using var tls = new SslStream(client.GetStream());
                        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificateSelectionCallback = (_, name) =>
                            {
                                ServerName = name;
                                return _certificate;
                            },
                        });
                        if (await tls.ReadAsync(new byte[8192]) > 0)
                        {
                            Interlocked.Increment(ref _requests);
                            await tls.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 32\r\nConnection: close\r\n\r\n{\"metadata\":{\"name\":\"answered\"}}"u8.ToArray());
                        }
                    }
                    catch (Exception exception) when (exception is IOException or System.Security.Authentication.AuthenticationException)
                    {
                    }
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            await _serving;
            _certificate.Dispose();
        }
    }
}

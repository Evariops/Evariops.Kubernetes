using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Evariops.Kubernetes.Certificates;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Pods;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Certificates;

public sealed class CertificateAuthorityTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void An_authority_issues_leaves_it_recognizes_and_another_does_not()
    {
        using var authority = CertificateAuthority.Create("CN=shop peers", TimeSpan.FromDays(3650), Now);
        using var other = CertificateAuthority.Create("CN=other", TimeSpan.FromDays(3650), Now);

        PemPair leaf = authority.Issue(new LeafRequest("CN=peers.shop.svc")
        {
            DnsNames = ["*.peers.shop.svc", "*.peers.shop.svc.cluster.local"],
            IpAddresses = [IPAddress.Loopback],
        }, Now);

        using X509Certificate2 certificate = X509Certificate2.CreateFromPem(leaf.CertificatePem, leaf.KeyPem);
        Assert.True(authority.Issued(certificate, Now));
        Assert.False(other.Issued(certificate, Now));
        Assert.True(certificate.MatchesHostname("a.peers.shop.svc"));
        Assert.Equal(Now.AddDays(365).UtcDateTime, certificate.NotAfter.ToUniversalTime());
        Assert.True(certificate.HasPrivateKey);
    }

    [Fact]
    public void A_leaf_is_renewed_at_two_thirds_of_its_life_or_when_it_is_not_the_authoritys()
    {
        using var authority = CertificateAuthority.Create("CN=shop peers", TimeSpan.FromDays(3650), Now);
        using var other = CertificateAuthority.Create("CN=other", TimeSpan.FromDays(3650), Now);
        string leaf = authority.Issue(new LeafRequest("CN=a") { Lifetime = TimeSpan.FromDays(30) }, Now).CertificatePem;

        Assert.True(authority.Renews(null, Now));
        Assert.True(authority.Renews("garbage", Now));
        Assert.False(authority.Renews(leaf, Now));
        // 30 days from five minutes before now: two thirds are spent 20 days less five minutes plus a third of them later.
        Assert.False(authority.Renews(leaf, Now.AddDays(19)));
        Assert.True(authority.Renews(leaf, Now.AddDays(20)));
        Assert.True(other.Renews(leaf, Now));
    }

    [Fact]
    public void A_leaf_never_outlives_its_authority()
    {
        using var authority = CertificateAuthority.Create("CN=short", TimeSpan.FromDays(10), Now);
        PemPair leaf = authority.Issue(new LeafRequest("CN=a"), Now);

        using X509Certificate2 certificate = X509Certificate2.CreateFromPem(leaf.CertificatePem);
        Assert.Equal(authority.Certificate.NotAfter, certificate.NotAfter);
    }
}

public sealed class MountedCertificateTests : IDisposable
{
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero));
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (IDisposable owned in _owned)
        {
            owned.Dispose();
        }
    }

    private T Own<T>(T disposable) where T : IDisposable
    {
        _owned.Add(disposable);
        return disposable;
    }

    private static Dictionary<string, byte[]> Tls(PemPair leaf, params CertificateAuthority[] authorities)
    {
        var bundle = new StringBuilder();
        foreach (CertificateAuthority authority in authorities)
        {
            bundle.Append(authority.Pem.CertificatePem).Append('\n');
        }
        return new Dictionary<string, byte[]>
        {
            ["tls.crt"] = Encoding.UTF8.GetBytes(leaf.CertificatePem),
            ["tls.key"] = Encoding.UTF8.GetBytes(leaf.KeyPem),
            ["ca.crt"] = Encoding.UTF8.GetBytes(bundle.ToString()),
        };
    }

    private MountedCertificateOptions Options => new() { Watch = new MountedSecretOptions { TimeProvider = _time, Watch = false } };

    [Fact]
    public void A_coherent_set_is_read_and_a_new_one_taken_at_the_next_read()
    {
        CertificateAuthority authority = Own(CertificateAuthority.Create("CN=ca", TimeSpan.FromDays(3650), _time.GetUtcNow()));
        FakeSecretVolume volume = Own(new FakeSecretVolume(Tls(authority.Issue(new LeafRequest("CN=one"), _time.GetUtcNow()), authority), _time));
        MountedCertificate mounted = Own(MountedCertificate.Open(volume.Directory, Options));
        string first = mounted.Current.Certificate!.Thumbprint;
        CertificateSet? seen = null;
        mounted.Changed += set => seen = set;

        Assert.True(mounted.Current.Certificate.HasPrivateKey);
        Assert.NotNull(mounted.ServerCertificateSelection());
        Assert.Single(mounted.Current.Authorities);

        volume.Write(Tls(authority.Issue(new LeafRequest("CN=two"), _time.GetUtcNow()), authority));
        _time.Advance(TimeSpan.FromSeconds(10));

        Assert.NotEqual(first, mounted.Current.Certificate!.Thumbprint);
        Assert.Equal("CN=two", mounted.Current.Certificate.Subject);
        Assert.Same(mounted.Current, seen);
        Assert.Equal(1, mounted.Rotations);
    }

    [Fact]
    public void An_incoherent_set_keeps_the_last_coherent_one()
    {
        CertificateAuthority authority = Own(CertificateAuthority.Create("CN=ca", TimeSpan.FromDays(3650), _time.GetUtcNow().AddDays(-1)));
        CertificateAuthority stranger = Own(CertificateAuthority.Create("CN=stranger", TimeSpan.FromDays(3650), _time.GetUtcNow()));
        PemPair one = authority.Issue(new LeafRequest("CN=one"), _time.GetUtcNow());
        PemPair two = authority.Issue(new LeafRequest("CN=two"), _time.GetUtcNow());
        FakeSecretVolume volume = Own(new FakeSecretVolume(Tls(one, authority), _time));
        MountedCertificate mounted = Own(MountedCertificate.Open(volume.Directory, Options));

        // A certificate with another's key, as files copied one by one would leave it.
        volume.Write(Tls(new PemPair(two.CertificatePem, one.KeyPem), authority));
        Assert.False(mounted.Reload());
        // A certificate of an authority the bundle does not trust.
        volume.Write(Tls(stranger.Issue(new LeafRequest("CN=stranger"), _time.GetUtcNow()), authority));
        Assert.False(mounted.Reload());
        // An expired certificate.
        volume.Write(Tls(authority.Issue(new LeafRequest("CN=old") { Lifetime = TimeSpan.FromMinutes(10) }, _time.GetUtcNow().AddHours(-1)), authority));
        Assert.False(mounted.Reload());

        Assert.Equal("CN=one", mounted.Current.Certificate!.Subject);
        Assert.Equal(0, mounted.Rotations);
    }

    // Refused like a wrong one, it stayed refused once valid: the old certificate was served until it expired.
    [Fact]
    public void A_certificate_not_valid_yet_is_taken_once_it_is()
    {
        var log = new CapturedLog();
        CertificateAuthority authority = Own(CertificateAuthority.Create("CN=ca", TimeSpan.FromDays(3650), _time.GetUtcNow()));
        FakeSecretVolume volume = Own(new FakeSecretVolume(Tls(authority.Issue(new LeafRequest("CN=one"), _time.GetUtcNow()), authority), _time));
        MountedCertificate mounted = Own(MountedCertificate.Open(volume.Directory, new MountedCertificateOptions
        {
            Watch = new MountedSecretOptions { TimeProvider = _time, Watch = false, Log = log },
        }));
        DateTimeOffset ahead = _time.GetUtcNow().AddMinutes(10); // the issuer's clock, or this node's
        PemPair two = authority.Issue(new LeafRequest("CN=two"), ahead);
        DateTimeOffset valid = X509Certificate2.CreateFromPem(two.CertificatePem).NotBefore;
        Assert.InRange(valid, _time.GetUtcNow().AddMinutes(1), ahead);

        volume.Write(Tls(two, authority));
        _time.Advance(valid - _time.GetUtcNow() - TimeSpan.FromSeconds(1));
        Assert.False(mounted.Reload());
        Assert.Equal("CN=one", mounted.Current.Certificate!.Subject);
        // Polled every 10 s meanwhile, and said once.
        Assert.Single(log.Lines, line => line.Level == KubernetesLogLevel.Warning);

        _time.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal("CN=two", mounted.Current.Certificate!.Subject);
        Assert.Equal(1, mounted.Rotations);
    }

    [Fact]
    public void A_change_of_authority_goes_through_a_bundle_of_two()
    {
        CertificateAuthority before = Own(CertificateAuthority.Create("CN=ca-1", TimeSpan.FromDays(3650), _time.GetUtcNow()));
        CertificateAuthority after = Own(CertificateAuthority.Create("CN=ca-2", TimeSpan.FromDays(3650), _time.GetUtcNow()));
        PemPair oldLeaf = before.Issue(new LeafRequest("CN=one"), _time.GetUtcNow());
        FakeSecretVolume volume = Own(new FakeSecretVolume(Tls(oldLeaf, before), _time));
        MountedCertificate mounted = Own(MountedCertificate.Open(volume.Directory, Options));

        volume.Write(Tls(after.Issue(new LeafRequest("CN=two"), _time.GetUtcNow()), before, after));
        Assert.True(mounted.Reload());

        Assert.Equal(2, mounted.Current.Authorities.Count);
        Assert.True(mounted.Current.Trusts(X509Certificate2.CreateFromPem(oldLeaf.CertificatePem)));
    }

    [Fact]
    public void A_bundle_of_authorities_alone_is_read()
    {
        CertificateAuthority authority = Own(CertificateAuthority.Create("CN=ca", TimeSpan.FromDays(3650), _time.GetUtcNow()));
        FakeSecretVolume volume = Own(new FakeSecretVolume(new Dictionary<string, byte[]> { ["ca.crt"] = Encoding.UTF8.GetBytes(authority.Pem.CertificatePem) }, _time));

        MountedCertificate mounted = Own(MountedCertificate.Open(volume.Directory, Options with { CertificateFile = null, AuthoritiesRequired = true }));

        Assert.Null(mounted.Current.Certificate);
        Assert.Single(mounted.Current.Authorities);
        Assert.Throws<InvalidOperationException>(() => mounted.Current.ServerContext);
        Assert.True(mounted.Current.Trusts(X509Certificate2.CreateFromPem(authority.Issue(new LeafRequest("CN=a"), _time.GetUtcNow()).CertificatePem)));
    }

    [Fact]
    public async Task Mutual_tls_handshakes_with_the_set_in_place_then_with_the_new_one()
    {
        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        CertificateAuthority authority = Own(CertificateAuthority.Create("CN=ca", TimeSpan.FromDays(3650), now));
        var request = new LeafRequest("CN=peer") { DnsNames = ["peer.test"] };
        FakeSecretVolume server = Own(new FakeSecretVolume(Tls(authority.Issue(request, now), authority)));
        FakeSecretVolume client = Own(new FakeSecretVolume(Tls(authority.Issue(request, now), authority)));
        var system = new MountedCertificateOptions { Watch = new MountedSecretOptions { Watch = false } };
        MountedCertificate serving = Own(MountedCertificate.Open(server.Directory, system));
        MountedCertificate presenting = Own(MountedCertificate.Open(client.Directory, system));

        string first = await HandshakeAsync(serving, presenting);
        server.Write(Tls(authority.Issue(request, now), authority));
        Assert.True(serving.Reload());
        string second = await HandshakeAsync(serving, presenting);

        Assert.NotEqual(first, second);
        Assert.Equal(serving.Current.Certificate!.Thumbprint, second);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_certificate_for_the_other_side_of_the_handshake_is_refused(bool serverUsage, bool clientUsage)
    {
        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        CertificateAuthority authority = Own(CertificateAuthority.Create("CN=ca", TimeSpan.FromDays(3650), now));
        var both = new LeafRequest("CN=peer") { DnsNames = ["peer.test"] };
        // The same certificate on both sides: one of them presents it for what it is not.
        FakeSecretVolume one = Own(new FakeSecretVolume(Tls(authority.Issue(both with { Server = serverUsage, Client = clientUsage }, now), authority)));
        var system = new MountedCertificateOptions { Watch = new MountedSecretOptions { Watch = false } };
        MountedCertificate peer = Own(MountedCertificate.Open(one.Directory, system));

        await Assert.ThrowsAnyAsync<Exception>(() => HandshakeAsync(peer, peer).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    /// <summary>One mutual TLS handshake over loopback; the thumbprint the client saw.</summary>
    private static async Task<string> HandshakeAsync(MountedCertificate serving, MountedCertificate presenting)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var connecting = new TcpClient();
        Task connect = connecting.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct).AsTask();
        using TcpClient accepted = await listener.AcceptTcpClientAsync(ct);
        await connect;

        await using var serverStream = new SslStream(accepted.GetStream());
        await using var clientStream = new SslStream(connecting.GetStream());
        Task server = serverStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificateContext = serving.ServerCertificateSelection(),
            ClientCertificateRequired = true,
            RemoteCertificateValidationCallback = serving.ValidatePeer,
        }, ct);
        await clientStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "peer.test",
            ClientCertificateContext = presenting.ServerCertificateSelection(),
            RemoteCertificateValidationCallback = presenting.ValidatePeer,
        }, ct);
        await server;
        Assert.True(serverStream.IsMutuallyAuthenticated);
        return clientStream.RemoteCertificate!.GetCertHashString();
    }
}

public sealed class SecretBackedAuthorityTests : IDisposable
{
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero));
    private readonly FakeApiServer _server;
    private readonly KubernetesApi _api;

    public SecretBackedAuthorityTests()
    {
        _server = new FakeApiServer(_time);
        _api = _server.CreateClient(o => o with { ReadRetries = 0 });
    }

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SecretBackedAuthority Keeper() => new(_api, new SecretBackedAuthorityOptions
    {
        Namespace = "ops",
        SecretName = "shop-peers-ca",
        Subject = "CN=shop peers",
        Labels = new Dictionary<string, string> { ["app.kubernetes.io/managed-by"] = "shop-operator" },
    });

    private static string Text(V1Secret secret, string key) => Encoding.UTF8.GetString(secret.Data![key]);

    [Fact]
    public async Task The_authority_is_created_once_then_read()
    {
        using CertificateAuthority created = await Keeper().EnsureAsync(Ct);
        using CertificateAuthority read = await Keeper().EnsureAsync(Ct);

        Assert.Equal(created.Certificate.Thumbprint, read.Certificate.Thumbprint);
        V1Secret secret = _server.Get<V1Secret>("ops", "shop-peers-ca")!;
        Assert.Equal("kubernetes.io/tls", secret.Type);
        Assert.Equal("shop-operator", secret.Metadata!.Labels!["app.kubernetes.io/managed-by"]);
        Assert.Equal(1, _server.Writes.Count(w => w.Resource == "secrets"));
    }

    [Fact]
    public async Task An_authority_that_does_not_read_is_left_as_it_is()
    {
        _server.Seed(new V1Secret { Metadata = new V1ObjectMeta { Name = "shop-peers-ca", Namespace = "ops" }, Data = new() { ["tls.crt"] = [1, 2, 3], ["tls.key"] = [4] } });

        await Assert.ThrowsAsync<InvalidDataException>(async () => await Keeper().EnsureAsync(Ct));
        Assert.Empty(_server.Writes);
    }

    [Fact]
    public async Task A_leaf_is_issued_kept_and_issued_again_at_two_thirds_of_its_life()
    {
        SecretBackedAuthority keeper = Keeper();
        var request = new LeafRequest("CN=peers.shop.svc") { DnsNames = ["*.peers.shop.svc"], Lifetime = TimeSpan.FromDays(30) };

        Assert.True(await keeper.EnsureLeafAsync("shop", "peers-tls", request, Ct));
        V1Secret first = _server.Get<V1Secret>("shop", "peers-tls")!;
        Assert.Equal("kubernetes.io/tls", first.Type);
        Assert.Equal(["ca.crt", "tls.crt", "tls.key"], first.Data!.Keys.Order());

        Assert.False(await keeper.EnsureLeafAsync("shop", "peers-tls", request, Ct));
        _time.Advance(TimeSpan.FromDays(19));
        Assert.False(await keeper.EnsureLeafAsync("shop", "peers-tls", request, Ct));
        _time.Advance(TimeSpan.FromDays(1));
        Assert.True(await keeper.EnsureLeafAsync("shop", "peers-tls", request, Ct));

        V1Secret renewed = _server.Get<V1Secret>("shop", "peers-tls")!;
        Assert.NotEqual(Text(first, "tls.crt"), Text(renewed, "tls.crt"));
        Assert.Equal(Text(first, "ca.crt"), Text(renewed, "ca.crt"));
        Assert.Contains(_server.Writes, w => w.Resource == "secrets" && w.Verb == "patch");
    }

    [Fact]
    public async Task A_new_authority_reissues_every_leaf_and_the_pods_mount_it()
    {
        SecretBackedAuthority keeper = Keeper();
        var request = new LeafRequest("CN=peers.shop.svc");
        Assert.True(await keeper.EnsureLeafAsync("shop", "peers-tls", request, Ct));
        await _api.DeleteAsync<V1Secret>("ops", "shop-peers-ca", cancellationToken: Ct);

        Assert.True(await keeper.EnsureLeafAsync("shop", "peers-tls", request, Ct));

        V1Secret leaf = _server.Get<V1Secret>("shop", "peers-tls")!;
        using var volume = new FakeSecretVolume(leaf.Data!, _time);
        using MountedCertificate mounted = MountedCertificate.Open(volume.Directory, new MountedCertificateOptions
        {
            AuthoritiesRequired = true,
            Watch = new MountedSecretOptions { TimeProvider = _time, Watch = false },
        });
        using CertificateAuthority authority = await keeper.EnsureAsync(Ct);
        Assert.True(authority.Issued(mounted.Current.Certificate!, _time.GetUtcNow()));
    }
}

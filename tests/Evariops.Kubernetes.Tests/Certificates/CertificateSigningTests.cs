using System.Formats.Asn1;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Evariops.Kubernetes.Certificates;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Certificates;

/// <summary>The CSR API: the requester, the signer, and the authority that signs a request (PLAN L8b).</summary>
public sealed class CertificateSigningTests : IDisposable
{
    private const string Signer = "tests.evariops.io/agents";

    private readonly FakeApiServer _server = new() { BookmarkInterval = null };
    private readonly KubernetesApi _api;
    private readonly CertificateAuthority _authority = CertificateAuthority.Create("CN=agents CA", TimeSpan.FromDays(30), TimeProvider.System.GetUtcNow());
    private readonly string _kept = Path.Combine(Path.GetTempPath(), "evk-csr-" + Guid.NewGuid().ToString("N")[..8], "node.pfx");

    public CertificateSigningTests() => _api = _server.CreateClient();

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
        _authority.Dispose();
        if (Path.GetDirectoryName(_kept) is { } directory && Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string RequestPem(AsymmetricAlgorithm key, string subject, params string[] dns)
    {
        CertificateRequest request = key switch
        {
            ECDsa ecdsa => new CertificateRequest(subject, ecdsa, HashAlgorithmName.SHA256),
            RSA rsa => new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
            _ => throw new ArgumentException("A key.", nameof(key)),
        };
        if (dns.Length > 0)
        {
            var names = new SubjectAlternativeNameBuilder();
            foreach (string name in dns)
            {
                names.AddDnsName(name);
            }
            request.CertificateExtensions.Add(names.Build());
        }
        return PemEncoding.WriteString("CERTIFICATE REQUEST", request.CreateSigningRequest());
    }

    [Fact]
    public void An_authority_signs_a_request_with_its_names_and_its_own_rules_and_refuses_a_forged_one()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        DateTimeOffset now = TimeProvider.System.GetUtcNow();

        string pem = _authority.Sign(RequestPem(key, "CN=agent-node-1", "agent-node-1.agents.svc"), TimeSpan.FromDays(7), now, server: true, client: false);

        using X509Certificate2 signed = X509Certificate2.CreateFromPem(pem);
        Assert.Equal("CN=agent-node-1", signed.Subject);
        Assert.True(_authority.Issued(signed, now));
        X509Extension names = signed.Extensions.Cast<X509Extension>().Single(e => e.Oid?.Value == "2.5.29.17");
        Assert.Contains("agent-node-1.agents.svc", new X509SubjectAlternativeNameExtension(names.RawData).EnumerateDnsNames());
        Assert.Equal(["1.3.6.1.5.5.7.3.1"], signed.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<Oid>().Select(o => o.Value));
        Assert.False(signed.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority);
        Assert.InRange(signed.NotAfter.ToUniversalTime() - now.UtcDateTime, TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1), TimeSpan.FromDays(7));

        // A request whose signature is not its key's: one byte of its body changed.
        byte[] der = PemEncoding.Find(RequestPem(key, "CN=agent-node-1")) is var fields ? Convert.FromBase64String(RequestPem(key, "CN=agent-node-1")[fields.Base64Data]) : [];
        der[^5] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() => _authority.Sign(PemEncoding.WriteString("CERTIFICATE REQUEST", der), TimeSpan.FromDays(1), now));
    }

    private static SignerObservation Observation(V1CertificateSigningRequest? request, string? subject = "CN=agent-node-1", params string[] names)
        => new(request, Signer, subject, ["digital signature", "key encipherment", "server auth", "client auth"], TimeSpan.FromDays(7), names);

    private static V1CertificateSigningRequest Csr(string pem, string signer = Signer, List<string>? usages = null, int? seconds = null, params string[] conditions) => new()
    {
        Metadata = new V1ObjectMeta { Name = "agent-node-1" },
        Spec = new V1CertificateSigningRequestSpec
        {
            SignerName = signer,
            Request = Encoding.ASCII.GetBytes(pem),
            Usages = usages ?? ["digital signature", "client auth"],
            ExpirationSeconds = seconds,
            Username = "system:serviceaccount:agents:agent",
            Extra = new() { [CertificateRequestor.NodeNameExtra] = ["node-1"] },
        },
        Status = new V1CertificateSigningRequestStatus
        {
            Conditions = [.. conditions.Select(c => new V1CertificateSigningRequestCondition { Type = c, Status = "True" })],
        },
    };

    [Fact]
    public void The_signer_checks_a_request_before_it_approves_then_signs_one_step_a_pass()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string good = RequestPem(key, "CN=agent-node-1");

        static string Says(Verdict<SignerAction, SignerBlocker> verdict) => verdict.IsAct ? verdict.Action.Kind + ": " + verdict.Action.Reason : verdict.Blocker.ToString();

        Assert.Equal("Gone", Says(CertificateSigner.Decision(Observation(null))));
        Assert.Equal("OtherSigner", Says(CertificateSigner.Decision(Observation(Csr(good, signer: "kubernetes.io/kube-apiserver-client")))));
        Assert.Equal("Refused", Says(CertificateSigner.Decision(Observation(Csr(good, conditions: "Denied")))));
        Assert.Equal("Approve: CN=agent-node-1 for system:serviceaccount:agents:agent", Says(CertificateSigner.Decision(Observation(Csr(good)))));
        Verdict<SignerAction, SignerBlocker> sign = CertificateSigner.Decision(Observation(Csr(good, seconds: 3600, conditions: "Approved")));
        Assert.Equal((SignerActionKind.Sign, TimeSpan.FromHours(1)), (sign.Action.Kind, sign.Action.Lifetime));
        Assert.Equal(TimeSpan.FromDays(7), CertificateSigner.Decision(Observation(Csr(good, seconds: 3600 * 24 * 365, conditions: "Approved"))).Action.Lifetime);
        V1CertificateSigningRequest signed = Csr(good, conditions: "Approved");
        signed.Status!.Certificate = [1];
        Assert.Equal("Signed", Says(CertificateSigner.Decision(Observation(signed))));

        Assert.Equal("Deny: the usage 'code signing' is not allowed", Says(CertificateSigner.Decision(Observation(Csr(good, usages: ["code signing"])))));
        Assert.StartsWith("Deny: the requestor 'system:serviceaccount:agents:agent' gets no", Says(CertificateSigner.Decision(Observation(Csr(good), subject: null))), StringComparison.Ordinal);
        Assert.Equal("Deny: the subject 'CN=agent-node-2' is not the requestor's 'CN=agent-node-1'",
            Says(CertificateSigner.Decision(Observation(Csr(RequestPem(key, "CN=agent-node-2"))))));
        using var weak = RSA.Create(1024);
        Assert.Equal("Deny: the key is too weak: RSA 1024; RSA 2048 or ECDSA P-256 at least", Says(CertificateSigner.Decision(Observation(Csr(RequestPem(weak, "CN=agent-node-1"))))));
        // The names asked for are checked: a requester may not get the API server's.
        string named = RequestPem(key, "CN=agent-node-1", "agent-node-1.agents.svc", "kubernetes.default.svc");
        Assert.Equal("Deny: the name 'kubernetes.default.svc' is not the requestor's", Says(CertificateSigner.Decision(Observation(Csr(named), names: "agent-node-1.agents.svc"))));
        Assert.Equal(SignerActionKind.Approve, CertificateSigner.Decision(Observation(Csr(RequestPem(key, "CN=agent-node-1", "agent-node-1.agents.svc")), names: "agent-node-1.agents.svc")).Action.Kind);
        // Found bad once approved by another: it can only fail.
        Assert.StartsWith("Fail: the subject", Says(CertificateSigner.Decision(Observation(Csr(RequestPem(key, "CN=agent-node-2"), conditions: "Approved")))), StringComparison.Ordinal);
    }

    // A subject written by hand: one RDN of the given type, as a request may carry it.
    private static X500DistinguishedName RawSubject(string commonName, UniversalTagNumber type = UniversalTagNumber.UTF8String)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        using (writer.PushSetOf())
        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier("2.5.4.3");
            writer.WriteCharacterString(type, commonName);
        }
        return new X500DistinguishedName(writer.Encode());
    }

    private static string RequestPem(ECDsa key, X500DistinguishedName subject)
        => PemEncoding.WriteString("CERTIFICATE REQUEST", new CertificateRequest(subject, key, HashAlgorithmName.SHA256).CreateSigningRequest());

    [Fact]
    public void A_subject_is_compared_by_its_parts_and_the_certificate_gets_the_one_decided()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        static string Says(Verdict<SignerAction, SignerBlocker> verdict) => verdict.IsAct ? verdict.Action.Kind + ": " + verdict.Action.Reason : verdict.Blocker.ToString();

        // A NUL is not shown in the subject's text, which reads CN=agent-node-1.
        string nul = RequestPem(key, RawSubject("agent-node-1\0"));
        Assert.Equal("CN=agent-node-1", CertificateAuthority.LoadRequest(nul).SubjectName.Name);
        Assert.Equal("Deny: the subject holds a control character", Says(CertificateSigner.Decision(Observation(Csr(nul)))));
        Assert.StartsWith("Deny: the subject", Says(CertificateSigner.Decision(Observation(Csr(RequestPem(key, "CN=agent-node-1, O=system:masters"))))), StringComparison.Ordinal);
        Assert.StartsWith("Deny: the subject", Says(CertificateSigner.Decision(Observation(Csr(RequestPem(key, "CN=agent-node-1 + O=system:masters"))))), StringComparison.Ordinal);

        // The same name in another encoding is the same name; the certificate carries the one decided, not the request's bytes.
        string bmp = RequestPem(key, RawSubject("agent-node-1", UniversalTagNumber.BMPString));
        Verdict<SignerAction, SignerBlocker> sign = CertificateSigner.Decision(Observation(Csr(bmp, conditions: "Approved")));
        Assert.Equal("Sign: CN=agent-node-1", Says(sign));
        using X509Certificate2 signed = X509Certificate2.CreateFromPem(_authority.Sign(bmp, TimeSpan.FromDays(1), TimeProvider.System.GetUtcNow(), subject: sign.Action.Reason));
        Assert.Equal(new X500DistinguishedName("CN=agent-node-1").RawData, signed.SubjectName.RawData);
        Assert.NotEqual(RawSubject("agent-node-1", UniversalTagNumber.BMPString).RawData, signed.SubjectName.RawData);
    }

    public static TheoryData<string> OtherNames => ["uri", "email", "upn"];

    private static string RequestPemWith(ECDsa key, string form)
    {
        var request = new CertificateRequest("CN=agent-node-1", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("agent-node-1.agents.svc");
        switch (form)
        {
            case "uri":
                names.AddUri(new Uri("spiffe://cluster.local/ns/kube-system/sa/admin"));
                break;
            case "email":
                names.AddEmailAddress("admin@example.com");
                break;
            default:
                names.AddUserPrincipalName("admin@example.com");
                break;
        }
        request.CertificateExtensions.Add(names.Build());
        return PemEncoding.WriteString("CERTIFICATE REQUEST", request.CreateSigningRequest());
    }

    [Theory]
    [MemberData(nameof(OtherNames))]
    public void A_name_that_is_neither_dns_nor_an_address_is_never_signed(string form)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string pem = RequestPemWith(key, form);

        SignerAction denied = CertificateSigner.Decision(Observation(Csr(pem), names: "agent-node-1.agents.svc")).Action;
        Assert.Equal(SignerActionKind.Deny, denied.Kind);
        Assert.Contains("only DNS names and IP addresses are signed", denied.Reason, StringComparison.Ordinal);
        // Nor by the authority alone, for who calls it without the signer.
        Assert.Throws<CryptographicException>(() => _authority.Sign(pem, TimeSpan.FromDays(1), TimeProvider.System.GetUtcNow()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_request_replaced_under_its_name_is_not_signed_on_the_word_of_the_first(bool approved)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        V1CertificateSigningRequest good = Csr(RequestPem(key, "CN=agent-node-1"), conditions: "Approved");
        _server.Seed(good);
        ResourceInformer<V1CertificateSigningRequest> requests = _api.Informer<V1CertificateSigningRequest>();
        await requests.WaitForSyncAsync(Ct);
        await requests.DisposeAsync(); // the cache stops there: what a watch a little late looks like

        await _api.DeleteAsync<V1CertificateSigningRequest>(null, "agent-node-1", cancellationToken: Ct);
        _server.Seed(Csr(RequestPem(key, "CN=cluster-admin"), conditions: approved ? ["Approved"] : []));

        CertificateSigner signer = NewSigner(requests);
        signer.Queue.Add("agent-node-1");
        await signer.PassAsync(await signer.Queue.GetAsync(Ct), Ct);

        Assert.Equal(ActionResult.RefusedStale, Assert.Single(signer.GetTrace("agent-node-1")).Result);
        V1CertificateSigningRequest stored = _server.Get<V1CertificateSigningRequest>(null, "agent-node-1")!;
        Assert.Null(stored.Status?.Certificate);
    }

    [Fact]
    public async Task A_request_whose_approval_was_withdrawn_is_not_signed()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        _server.Seed(Csr(RequestPem(key, "CN=agent-node-1"), conditions: "Approved"));
        ResourceInformer<V1CertificateSigningRequest> requests = _api.Informer<V1CertificateSigningRequest>();
        await requests.WaitForSyncAsync(Ct);
        await requests.DisposeAsync();
        await _api.OptimisticUpdateStatusAsync<V1CertificateSigningRequest>(null, "agent-node-1", request => request.Status!.Conditions = [], cancellationToken: Ct);

        CertificateSigner signer = NewSigner(requests);
        signer.Queue.Add("agent-node-1");
        await signer.PassAsync(await signer.Queue.GetAsync(Ct), Ct);

        Assert.Equal(ActionResult.RefusedStale, Assert.Single(signer.GetTrace("agent-node-1")).Result);
        Assert.Null(_server.Get<V1CertificateSigningRequest>(null, "agent-node-1")!.Status?.Certificate);
    }

    [Fact]
    public void The_requestor_is_read_from_what_the_api_server_stamped()
    {
        var requestor = new CertificateRequestor("system:serviceaccount:agents:agent", [], new Dictionary<string, List<string>> { [CertificateRequestor.NodeNameExtra] = ["node-1"] });
        Assert.True(requestor.IsServiceAccount(out string? ns, out string? name));
        Assert.Equal(("agents", "agent", "node-1"), (ns, name, requestor.NodeName));
        Assert.False(new CertificateRequestor("jane", [], new Dictionary<string, List<string>>()).IsServiceAccount(out _, out _));
        Assert.False(new CertificateRequestor("system:serviceaccount:a:b:c", [], new Dictionary<string, List<string>>()).IsServiceAccount(out _, out _));
        Assert.Null(new CertificateRequestor("system:serviceaccount:agents:agent", [], new Dictionary<string, List<string>>()).NodeName);
    }

    private CertificateSigner NewSigner(ResourceInformer<V1CertificateSigningRequest> requests) => new(_api, requests, new CertificateSignerOptions
    {
        SignerName = Signer,
        // The fake stamps no requestor: every request here is node-1's.
        SubjectOf = static _ => "CN=agent-node-1",
        Authority = _ => new(_authority),
    }, new ReconcilerOptions { DampingBurst = 0 });

    [Fact]
    public async Task A_requester_gets_its_certificate_from_the_signer_keeps_it_and_serves_it_at_once_after_a_restart()
    {
        await using ResourceInformer<V1CertificateSigningRequest> requests = _api.Informer<V1CertificateSigningRequest>();
        await requests.WaitForSyncAsync(Ct);
        CertificateSigner signer = NewSigner(requests);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task signing = signer.RunAsync(stop.Token);
        var options = new CertificateRequesterOptions { SignerName = Signer, Name = "agent-node-1", Subject = "CN=agent-node-1", KeptPath = _kept };

        using (var requester = new CertificateRequester(_api, options))
        {
            using X509Certificate2 issued = await requester.RequestAsync(Ct);
            Assert.True(issued.HasPrivateKey);
            Assert.Equal("CN=agent-node-1", issued.Subject);
            Assert.True(_authority.Issued(issued, TimeProvider.System.GetUtcNow()));
            requester.Keep(issued);
        }
        V1CertificateSigningRequest stored = (await _api.GetAsync<V1CertificateSigningRequest>(null, "agent-node-1", Ct))!;
        Assert.Equal("Verified", CertificateSigningRequests.Condition(stored, "Approved")!.Reason);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_kept));
        }

        // Restarted: the kept certificate is served before any request.
        using (var restarted = new CertificateRequester(_api, options))
        {
            Task run = restarted.RunAsync(stop.Token);
            await Wait.Until(() => restarted.Current is not null);
            Assert.Equal("CN=agent-node-1", restarted.Current!.Subject);
            Assert.True(restarted.Current.HasPrivateKey);
        }

        // Another subject: denied, and said so.
        using var stranger = new CertificateRequester(_api, options with { Name = "agent-node-2", Subject = "CN=agent-node-2", KeptPath = null });
        CertificateRequestRefusedException refused = await Assert.ThrowsAsync<CertificateRequestRefusedException>(() => stranger.RequestAsync(Ct));
        Assert.Contains("denied by its signer: Refused: the subject 'CN=agent-node-2'", refused.Message, StringComparison.Ordinal);

        await stop.CancelAsync();
        await signing;
    }
}

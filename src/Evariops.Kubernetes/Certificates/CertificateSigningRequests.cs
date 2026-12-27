using System.Diagnostics.CodeAnalysis;
using System.Formats.Asn1;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;

namespace Evariops.Kubernetes.Certificates;

/// <summary>What a <see cref="CertificateRequester"/> asks for. Every name comes from the application (PLAN §3.1, F2).</summary>
public sealed record CertificateRequesterOptions
{
    /// <summary>The signer: <c>example.com/agents</c>.</summary>
    public required string SignerName { get; init; }

    /// <summary>The name of the request: one per requester (a node and a role), deleted before each new request.</summary>
    public required string Name { get; init; }

    /// <summary>The subject: <c>CN=agent-node-1</c>.</summary>
    public required string Subject { get; init; }

    /// <summary>The DNS names asked for.</summary>
    public IReadOnlyList<string> DnsNames { get; init; } = [];

    /// <summary>The IP addresses asked for.</summary>
    public IReadOnlyList<IPAddress> IpAddresses { get; init; } = [];

    /// <summary>The usages asked for, as the CSR API names them.</summary>
    public IReadOnlyList<string> Usages { get; init; } = ["digital signature", "server auth", "client auth"];

    /// <summary>How long the certificate is asked to live: 7 days by default; the signer may shorten it.</summary>
    public TimeSpan Lifetime { get; init; } = TimeSpan.FromDays(7);

    /// <summary>A new certificate is asked for once less than this share of its life remains: 25 % by default.</summary>
    public double RenewAt { get; init; } = 0.25;

    /// <summary>How long a request waits for its certificate: 90 seconds by default.</summary>
    public TimeSpan IssueTimeout { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>The wait after a request that failed: 30 seconds by default.</summary>
    public TimeSpan RetryAfter { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Where the last certificate is kept with its key (PKCS#12, mode 0600), and read again at a restart while it is
    /// valid: a requester restarted while its signer is away serves at once. Not kept when left out.
    /// </summary>
    public string? KeptPath { get; init; }

    /// <summary>The labels of the request.</summary>
    public IReadOnlyDictionary<string, string>? Labels { get; init; }

    /// <summary>The clock.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>
/// A certificate obtained through the CSR API (PLAN L8b, from spdk's node certificate requester): the key is made here,
/// ECDSA P-256, and never leaves; only the request does. The request's name is the requester's own: an object left by a
/// previous attempt is deleted first. Its certificate is read soon after the post (50, 100, 200 ms, then every 500 ms)
/// and renewed once a quarter of its life remains.
/// </summary>
public sealed class CertificateRequester : IDisposable
{
    private static readonly TimeSpan[] Polls = [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(500)];
    private static readonly TimeSpan LongestSleep = TimeSpan.FromHours(6);

    private readonly KubernetesApi _api;
    private readonly KubernetesLog _log;
    private X509Certificate2? _current;

    /// <summary>A requester.</summary>
    /// <param name="api">A client with the right to create, read and delete its requests.</param>
    /// <param name="options">What it asks for.</param>
    public CertificateRequester(KubernetesApi api, CertificateRequesterOptions options)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(options);
        _api = api;
        Options = options;
        _log = new KubernetesLog(api.Options.Log, "Evariops.Kubernetes.Certificates");
    }

    /// <summary>What it asks for.</summary>
    public CertificateRequesterOptions Options { get; }

    /// <summary>The certificate, with its key, while it is valid: an expired one presents an identity no peer accepts.</summary>
    public X509Certificate2? Current
        => Volatile.Read(ref _current) is { } held && ExpiresAt(held) > Options.TimeProvider.GetUtcNow() ? held : null;

    /// <summary>
    /// Raised when a certificate is taken: issued, or read from where it was kept. The one it replaces stays usable for
    /// the handshakes that present it.
    /// </summary>
    public event Action<X509Certificate2>? Changed;

    /// <summary>
    /// Takes the kept certificate when it is valid, then asks for one whenever there is none or a quarter of its life
    /// remains, until cancelled. A failure is logged and tried again after <see cref="CertificateRequesterOptions.RetryAfter"/>.
    /// </summary>
    /// <param name="cancellationToken">Stops it.</param>
    /// <returns>A task that completes once stopped.</returns>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        TimeProvider time = Options.TimeProvider;
        if (LoadKept() is { } kept)
        {
            Take(kept);
            _log.Information($"The certificate {Options.Subject} kept at {Options.KeptPath} is served, until {kept.NotAfter:O}.");
        }
        while (!cancellationToken.IsCancellationRequested)
        {
            if (Current is not { } held || ExpiresAt(held) - time.GetUtcNow() < Renewal(held))
            {
                try
                {
                    X509Certificate2 issued = await RequestAsync(cancellationToken).ConfigureAwait(false);
                    Keep(issued);
                    Take(issued);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    _log.Warning($"The certificate request {Options.Name} failed: asked again in {Options.RetryAfter.TotalSeconds:0} s.", exception);
                }
            }
            TimeSpan sleep = Current is { } current ? ExpiresAt(current) - time.GetUtcNow() - Renewal(current) : Options.RetryAfter;
            sleep = sleep <= TimeSpan.Zero ? Options.RetryAfter : sleep > LongestSleep ? LongestSleep : sleep;
            try
            {
                await Task.Delay(sleep, time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Asks for a certificate once, and waits for it.</summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The certificate, with its key.</returns>
    /// <exception cref="CertificateRequestRefusedException">The signer denied it, or it failed.</exception>
    /// <exception cref="TimeoutException">No certificate within <see cref="CertificateRequesterOptions.IssueTimeout"/>.</exception>
    public async Task<X509Certificate2> RequestAsync(CancellationToken cancellationToken = default)
    {
        TimeProvider time = Options.TimeProvider;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(Options.Subject, key, HashAlgorithmName.SHA256);
        if (Options.DnsNames.Count > 0 || Options.IpAddresses.Count > 0)
        {
            var names = new SubjectAlternativeNameBuilder();
            foreach (string dns in Options.DnsNames)
            {
                names.AddDnsName(dns);
            }
            foreach (IPAddress ip in Options.IpAddresses)
            {
                names.AddIpAddress(ip);
            }
            request.CertificateExtensions.Add(names.Build());
        }
        // The CSR API takes PEM: DER is refused at admission.
        string pem = PemEncoding.WriteString("CERTIFICATE REQUEST", request.CreateSigningRequest());
        await _api.DeleteAsync<V1CertificateSigningRequest>(null, Options.Name, cancellationToken: cancellationToken).ConfigureAwait(false);
        await _api.CreateAsync(new V1CertificateSigningRequest
        {
            Metadata = new V1ObjectMeta { Name = Options.Name, Labels = Options.Labels is { } labels ? new Dictionary<string, string>(labels) : null },
            Spec = new V1CertificateSigningRequestSpec
            {
                SignerName = Options.SignerName,
                Request = Encoding.ASCII.GetBytes(pem),
                Usages = [.. Options.Usages],
                ExpirationSeconds = (int)Options.Lifetime.TotalSeconds,
            },
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
        _log.Information($"The certificate request {Options.Name} is posted to {Options.SignerName}.");

        DateTimeOffset deadline = time.GetUtcNow() + Options.IssueTimeout;
        for (int read = 0; time.GetUtcNow() < deadline; read++)
        {
            await Task.Delay(Polls[Math.Min(read, Polls.Length - 1)], time, cancellationToken).ConfigureAwait(false);
            V1CertificateSigningRequest? live = await _api.GetAsync<V1CertificateSigningRequest>(null, Options.Name, cancellationToken).ConfigureAwait(false);
            if ((CertificateSigningRequests.Condition(live, "Denied") ?? CertificateSigningRequests.Condition(live, "Failed")) is { } denied)
            {
                throw new CertificateRequestRefusedException($"The certificate request {Options.Name} was {denied.Type!.ToLowerInvariant()} by its signer: {denied.Reason}: {denied.Message}");
            }
            if (live?.Status?.Certificate is { Length: > 0 } certificate)
            {
                using X509Certificate2 issued = X509Certificate2.CreateFromPem(Encoding.ASCII.GetString(certificate));
                using X509Certificate2 withKey = issued.CopyWithPrivateKey(key);
                // A self-contained certificate: its key no longer the one disposed here.
                X509Certificate2 taken = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
                _log.Information($"The certificate {Options.Subject} is issued, until {taken.NotAfter:O}.");
                return taken;
            }
        }
        throw new TimeoutException($"The certificate request {Options.Name} was not signed within {Options.IssueTimeout.TotalSeconds:0} s: its signer is down or late.");
    }

    private TimeSpan Renewal(X509Certificate2 certificate)
        => TimeSpan.FromTicks((long)((ExpiresAt(certificate) - new DateTimeOffset(certificate.NotBefore.ToUniversalTime(), TimeSpan.Zero)).Ticks * Options.RenewAt));

    /// <summary><see cref="X509Certificate2.NotAfter"/> is local time: every comparison goes through this instant.</summary>
    private static DateTimeOffset ExpiresAt(X509Certificate2 certificate) => new(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero);

    private void Take(X509Certificate2 certificate)
    {
        // The one replaced is not disposed: a handshake may be presenting it now. Its handle goes with it once nobody
        // refers to it.
        Volatile.Write(ref _current, certificate);
        Changed?.Invoke(certificate);
    }

    /// <summary>The kept certificate: valid, with its key, and of this subject; <see langword="null"/> otherwise.</summary>
    internal X509Certificate2? LoadKept()
    {
        if (Options.KeptPath is not { } path || !File.Exists(path))
        {
            return null;
        }
        try
        {
            X509Certificate2 kept = X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.Exportable);
            if (kept.HasPrivateKey && kept.SubjectName.Name == new X500DistinguishedName(Options.Subject).Name
                && ExpiresAt(kept) > Options.TimeProvider.GetUtcNow())
            {
                return kept;
            }
            _log.Warning($"The certificate kept at {path} is not served: expired, without its key, or another subject's.");
            kept.Dispose();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            _log.Warning($"The certificate kept at {path} does not read: a new one is asked for.", exception);
        }
        return null;
    }

    /// <summary>Keeps a certificate with its key: written aside at mode 0600, then moved over the kept one.</summary>
    internal void Keep(X509Certificate2 issued)
    {
        if (Options.KeptPath is not { } path)
        {
            return;
        }
        string aside = path + ".new";
        try
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
            }
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            using (var file = new FileStream(aside, options))
            {
                file.Write(issued.Export(X509ContentType.Pkcs12));
            }
            File.Move(aside, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            _log.Warning($"The certificate could not be kept at {path}: a restart asks for a new one.", exception);
        }
    }

    /// <inheritdoc/>
    public void Dispose() => Interlocked.Exchange(ref _current, null)?.Dispose();
}

/// <summary>A certificate request denied by its signer, or failed.</summary>
public sealed class CertificateRequestRefusedException : Exception
{
    /// <summary>A refusal.</summary>
    public CertificateRequestRefusedException()
    {
    }

    /// <summary>A refusal.</summary>
    /// <param name="message">Why.</param>
    public CertificateRequestRefusedException(string message)
        : base(message)
    {
    }

    /// <summary>A refusal.</summary>
    /// <param name="message">Why.</param>
    /// <param name="innerException">The cause.</param>
    public CertificateRequestRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Who asked for a certificate, as the API server stamped it on the request.</summary>
/// <param name="Username">The user: <c>system:serviceaccount:agents:agent</c>.</param>
/// <param name="Groups">Its groups.</param>
/// <param name="Extra">Its extra fields: a bound token's pod and node (<c>authentication.kubernetes.io/node-name</c>).</param>
public sealed record CertificateRequestor(string Username, IReadOnlyList<string> Groups, IReadOnlyDictionary<string, List<string>> Extra)
{
    /// <summary>The extra field of a bound token that names its pod's node.</summary>
    public const string NodeNameExtra = "authentication.kubernetes.io/node-name";

    /// <summary>The node of the pod whose bound token asked; <see langword="null"/> without a bound token.</summary>
    public string? NodeName => Extra.TryGetValue(NodeNameExtra, out List<string>? nodes) && nodes is [string node, ..] ? node : null;

    /// <summary>The service account that asked, when one did.</summary>
    /// <param name="ns">Its namespace.</param>
    /// <param name="name">Its name.</param>
    /// <returns>Whether a service account asked.</returns>
    public bool IsServiceAccount([NotNullWhen(true)] out string? ns, [NotNullWhen(true)] out string? name)
    {
        const string Prefix = "system:serviceaccount:";
        (ns, name) = (null, null);
        if (!Username.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }
        string rest = Username[Prefix.Length..];
        int colon = rest.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0 || colon == rest.Length - 1 || rest.IndexOf(':', colon + 1) >= 0)
        {
            return false;
        }
        (ns, name) = (rest[..colon], rest[(colon + 1)..]);
        return true;
    }
}

/// <summary>How a <see cref="CertificateSigner"/> signs. Every name comes from the application (PLAN §3.1, F2).</summary>
public sealed record CertificateSignerOptions
{
    /// <summary>The signer whose requests it serves: <c>example.com/agents</c>.</summary>
    public required string SignerName { get; init; }

    /// <summary>
    /// The subject a requestor may have, from who it is (its service account, its node): <c>CN=agent-node-1</c>.
    /// <see langword="null"/> for a requestor that gets none: its request is denied.
    /// </summary>
    public required Func<CertificateRequestor, string?> SubjectOf { get; init; }

    /// <summary>
    /// The names (DNS names, IP addresses) a requestor may have in its certificate; any other asked for denies the
    /// request. None by default: a requester that may ask for any name gets a certificate of the application's authority
    /// for <c>kubernetes.default.svc</c>.
    /// </summary>
    public Func<CertificateRequestor, IReadOnlyCollection<string>> NamesOf { get; init; } = static _ => [];

    /// <summary>The authority that signs: an application's own (<c>SecretBackedAuthority.EnsureAsync</c>).</summary>
    public required Func<CancellationToken, ValueTask<CertificateAuthority>> Authority { get; init; }

    /// <summary>The usages a request may ask for; any other denies it.</summary>
    public IReadOnlyList<string> AllowedUsages { get; init; } = ["digital signature", "key encipherment", "server auth", "client auth"];

    /// <summary>The longest life given: 7 days by default; a request that asks for less gets less.</summary>
    public TimeSpan MaxLifetime { get; init; } = TimeSpan.FromDays(7);

    /// <summary>The field manager of its writes.</summary>
    public string FieldManager { get; init; } = "certificate-signer";
}

/// <summary>Why a <see cref="CertificateSigner"/> does nothing with a request.</summary>
public enum SignerBlocker
{
    /// <summary>It is gone.</summary>
    Gone,

    /// <summary>Another signer's.</summary>
    OtherSigner,

    /// <summary>Signed.</summary>
    Signed,

    /// <summary>Denied or failed.</summary>
    Refused,
}

/// <summary>What a <see cref="CertificateSigner"/> does with a request.</summary>
/// <param name="Kind">Deny, approve or sign.</param>
/// <param name="Reason">Why, for its condition; when it signs, the subject the certificate gets.</param>
/// <param name="Lifetime">How long the certificate lives, when it signs.</param>
public readonly record struct SignerAction(SignerActionKind Kind, string Reason, TimeSpan Lifetime = default)
{
    /// <summary>
    /// The uid of the request it was decided on: a request deleted and posted again under the same name is another one,
    /// which nothing has checked.
    /// </summary>
    public string? Uid { get; init; }
}

/// <summary>The actions of a <see cref="CertificateSigner"/>.</summary>
public enum SignerActionKind
{
    /// <summary>The request is refused: the <c>Denied</c> condition.</summary>
    Deny,

    /// <summary>The request is refused after another approved it: the <c>Failed</c> condition.</summary>
    Fail,

    /// <summary>The request is approved: the <c>Approved</c> condition.</summary>
    Approve,

    /// <summary>The request is signed: its certificate in its status.</summary>
    Sign,
}

/// <summary>What a <see cref="CertificateSigner"/> pass sees of a request.</summary>
/// <param name="Request">The request; <see langword="null"/> when gone.</param>
/// <param name="SignerName">The signer served.</param>
/// <param name="Subject">The subject its requestor may have; <see langword="null"/> for none.</param>
/// <param name="AllowedUsages">The usages allowed.</param>
/// <param name="MaxLifetime">The longest life given.</param>
/// <param name="Names">The names its requestor may have.</param>
public readonly record struct SignerObservation(V1CertificateSigningRequest? Request, string SignerName, string? Subject, IReadOnlyList<string> AllowedUsages,
    TimeSpan MaxLifetime, IReadOnlyCollection<string> Names);

/// <summary>
/// The operator side of a CSR API identity (PLAN L8b, from spdk's agent CSR signer), as an Observe → Decide → Act
/// reconciler: each request of its signer is checked (usages, requestor, the subject the application gives it, proof
/// of possession, key strength), then denied, or approved and signed, one action per pass. The checks come before the
/// approval: a request approved, then found bad, could only fail; and again before each write, on the request as the API
/// server holds it then. Only DNS names and IP addresses are signed, those the application gives the requestor: a request
/// for a URI (a SPIFFE identity), an e-mail address or any other form of name is denied. Run it under the leadership: two
/// replicas would sign twice.
/// </summary>
public sealed class CertificateSigner : Reconciler<string, SignerObservation, SignerAction, SignerBlocker>
{
    private readonly KubernetesApi _api;
    private readonly ResourceInformer<V1CertificateSigningRequest> _requests;
    private readonly CertificateSignerOptions _signer;

    /// <summary>A signer over a cache of the requests.</summary>
    /// <param name="api">A client with the right to approve and sign for <see cref="CertificateSignerOptions.SignerName"/> (<c>RbacRules.SignsCertificates</c>).</param>
    /// <param name="requests">The cache of the requests.</param>
    /// <param name="signer">How it signs.</param>
    /// <param name="options">How it runs: under the leadership, as a rule.</param>
    public CertificateSigner(KubernetesApi api, ResourceInformer<V1CertificateSigningRequest> requests, CertificateSignerOptions signer, ReconcilerOptions? options = null)
        : base("CertificateSigner", options)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(signer);
        _api = api;
        _requests = requests;
        _signer = signer;
        AddSource(new CacheEdgeSource<V1CertificateSigningRequest, string>(requests, (request, keys) =>
        {
            if (request.Spec?.SignerName == signer.SignerName)
            {
                keys.Add(request.Metadata!.Name!);
            }
        }));
        AddSource(new ResyncEdgeSource<string>(keys =>
        {
            foreach (V1CertificateSigningRequest request in requests.Snapshot())
            {
                if (request.Spec?.SignerName == signer.SignerName && request.Status?.Certificate is not { Length: > 0 })
                {
                    keys.Add(request.Metadata!.Name!);
                }
            }
        }, TimeSpan.FromSeconds(30), Options.TimeProvider));
    }

    /// <inheritdoc/>
    protected override ValueTask<SignerObservation> ObserveAsync(string key, CancellationToken cancellationToken)
    {
        _requests.TryGet(null, key, out V1CertificateSigningRequest? request);
        return new(Observation(request));
    }

    private SignerObservation Observation(V1CertificateSigningRequest? request)
    {
        CertificateRequestor? requestor = request?.Spec is { } spec ? new CertificateRequestor(spec.Username ?? "", spec.Groups ?? [], spec.Extra ?? []) : null;
        return new SignerObservation(request, _signer.SignerName, requestor is null ? null : _signer.SubjectOf(requestor), _signer.AllowedUsages,
            _signer.MaxLifetime, requestor is null ? [] : _signer.NamesOf(requestor));
    }

    /// <inheritdoc/>
    protected override Verdict<SignerAction, SignerBlocker> Decide(in SignerObservation observation) => Decision(observation);

    /// <summary>The decision, pure: what to do with a request.</summary>
    /// <param name="observation">The request, and the signer's rules.</param>
    /// <returns>The verdict.</returns>
    public static Verdict<SignerAction, SignerBlocker> Decision(SignerObservation observation)
    {
        if (observation.Request is not { Spec: { } spec } request)
        {
            return Verdict<SignerAction, SignerBlocker>.NoOp(SignerBlocker.Gone);
        }
        if (spec.SignerName != observation.SignerName)
        {
            return Verdict<SignerAction, SignerBlocker>.NoOp(SignerBlocker.OtherSigner);
        }
        if (request.Status?.Certificate is { Length: > 0 })
        {
            return Verdict<SignerAction, SignerBlocker>.NoOp(SignerBlocker.Signed);
        }
        if (CertificateSigningRequests.Condition(request, "Denied") is not null || CertificateSigningRequests.Condition(request, "Failed") is not null)
        {
            return Verdict<SignerAction, SignerBlocker>.NoOp(SignerBlocker.Refused);
        }
        bool approved = CertificateSigningRequests.Condition(request, "Approved") is not null;
        if (Refusal(observation, spec) is { } refusal)
        {
            return Verdict<SignerAction, SignerBlocker>.Act(new SignerAction(approved ? SignerActionKind.Fail : SignerActionKind.Deny, refusal) { Uid = request.Metadata?.Uid });
        }
        if (!approved)
        {
            return Verdict<SignerAction, SignerBlocker>.Act(new SignerAction(SignerActionKind.Approve, $"{observation.Subject} for {spec.Username}") { Uid = request.Metadata?.Uid });
        }
        TimeSpan lifetime = spec.ExpirationSeconds is { } seconds && TimeSpan.FromSeconds(seconds) < observation.MaxLifetime
            ? TimeSpan.FromSeconds(seconds)
            : observation.MaxLifetime;
        return Verdict<SignerAction, SignerBlocker>.Act(new SignerAction(SignerActionKind.Sign, observation.Subject!, lifetime) { Uid = request.Metadata?.Uid });
    }

    // The subject asked, by its parts rather than by its text: a NUL or another control character is not shown in the
    // text, and an encoding (BMPString, UTF8String) not at all. Each value is read from its DER, since .NET's reading of a
    // value drops a trailing NUL. The certificate gets the subject decided, never the asked one's bytes
    // (SignerAction.Reason).
    private static string? SubjectRefusal(X500DistinguishedName asked, string subject)
    {
        string differs = $"the subject '{asked.Name}' is not the requestor's '{subject}'";
        var expected = new X500DistinguishedName(subject);
        using IEnumerator<X500RelativeDistinguishedName> want = expected.EnumerateRelativeDistinguishedNames().GetEnumerator();
        foreach (X500RelativeDistinguishedName part in asked.EnumerateRelativeDistinguishedNames())
        {
            if (!want.MoveNext())
            {
                return differs;
            }
            X500RelativeDistinguishedName wanted = want.Current;
            if (part.HasMultipleElements || wanted.HasMultipleElements)
            {
                if (!part.RawData.Span.SequenceEqual(wanted.RawData.Span))
                {
                    return differs;
                }
                continue;
            }
            string? value = ValueOf(part);
            foreach (char c in value ?? "")
            {
                if (char.IsControl(c))
                {
                    return "the subject holds a control character";
                }
            }
            if (part.GetSingleElementType().Value != wanted.GetSingleElementType().Value || value is null
                || !string.Equals(value, ValueOf(wanted), StringComparison.Ordinal))
            {
                return differs;
            }
        }
        return want.MoveNext() ? differs : null;
    }

    // The text of a single-valued RDN, as its DER holds it; null for a value that is not a character string.
    private static string? ValueOf(X500RelativeDistinguishedName part)
    {
        try
        {
            AsnReader attribute = new AsnReader(part.RawData, AsnEncodingRules.DER).ReadSetOf().ReadSequence();
            attribute.ReadObjectIdentifier();
            Asn1Tag tag = attribute.PeekTag();
            return tag.TagClass == TagClass.Universal && (UniversalTagNumber)tag.TagValue is UniversalTagNumber.UTF8String or UniversalTagNumber.PrintableString
                or UniversalTagNumber.BMPString or UniversalTagNumber.IA5String or UniversalTagNumber.VisibleString or UniversalTagNumber.NumericString
                ? attribute.ReadCharacterString((UniversalTagNumber)tag.TagValue)
                : null;
        }
        catch (AsnContentException)
        {
            return null;
        }
    }

    private static string? Refusal(SignerObservation observation, V1CertificateSigningRequestSpec spec)
    {
        if (spec.Usages is not { Count: > 0 } usages)
        {
            return "no usage asked";
        }
        foreach (string usage in usages)
        {
            if (!Contains(observation.AllowedUsages, usage))
            {
                return $"the usage '{usage}' is not allowed";
            }
        }
        if (observation.Subject is not { } subject)
        {
            return $"the requestor '{spec.Username}' gets no certificate of this signer";
        }
        try
        {
            // Loaded with its signature checked: a request whose signature is not its key's proves nothing.
            CertificateRequest asked = CertificateAuthority.LoadRequest(Encoding.ASCII.GetString(spec.Request ?? []));
            if (SubjectRefusal(asked.SubjectName, subject) is { } refusal)
            {
                return refusal;
            }
            AskedNames names = AskedNames.Of(asked);
            if (names.OtherForm is { } form)
            {
                return $"it asks for {form}: only DNS names and IP addresses are signed";
            }
            foreach (string dns in names.DnsNames)
            {
                if (!Contains(observation.Names, dns))
                {
                    return $"the name '{dns}' is not the requestor's";
                }
            }
            foreach (IPAddress ip in names.Addresses)
            {
                if (!Contains(observation.Names, ip.ToString()))
                {
                    return $"the address '{ip}' is not the requestor's";
                }
            }
            if (Weakness(asked.PublicKey) is { } weak)
            {
                return $"the key is too weak: {weak}; RSA 2048 or ECDSA P-256 at least";
            }
        }
        catch (CryptographicException exception)
        {
            return $"the request does not read, or its signature is not its key's: {exception.Message}";
        }
        return null;
    }

    private static string? Weakness(PublicKey key)
    {
        using RSA? rsa = key.GetRSAPublicKey();
        if (rsa is not null)
        {
            return rsa.KeySize >= 2048 ? null : $"RSA {rsa.KeySize}";
        }
        using ECDsa? ecdsa = key.GetECDsaPublicKey();
        if (ecdsa is not null)
        {
            return ecdsa.KeySize >= 256 ? null : $"ECDSA {ecdsa.KeySize}";
        }
        return $"the algorithm {key.Oid.Value}";
    }

    private static bool Contains(IReadOnlyCollection<string> values, string value)
    {
        foreach (string candidate in values)
        {
            if (candidate == value)
            {
                return true;
            }
        }
        return false;
    }

    /// <inheritdoc/>
    protected override async ValueTask<ActionResult> ActAsync(string key, SignerAction action, CancellationToken cancellationToken)
    {
        V1CertificateSigningRequest? request = await _api.GetAsync<V1CertificateSigningRequest>(null, key, cancellationToken).ConfigureAwait(false);
        // The decision again, on the request about to be answered: the one decided on came from a cache, and its name may
        // hold another now. What is approved or signed is what has just been checked, under the version it was read at.
        if (request is null || request.Metadata?.Uid != action.Uid || Decision(Observation(request)) is not { IsAct: true } again || again.Action.Kind != action.Kind)
        {
            return ActionResult.RefusedStale;
        }
        action = again.Action;
        request.Status ??= new V1CertificateSigningRequestStatus();
        try
        {
            switch (action.Kind)
            {
                case SignerActionKind.Deny or SignerActionKind.Approve:
                    (request.Status.Conditions ??= []).Add(CertificateSigningRequests.NewCondition(action.Kind == SignerActionKind.Deny ? "Denied" : "Approved",
                        action.Kind == SignerActionKind.Deny ? "Refused" : "Verified", action.Reason, Options.TimeProvider));
                    await _api.ReplaceSubresourceAsync(request, "approval", new WriteOptions { FieldManager = _signer.FieldManager }, cancellationToken).ConfigureAwait(false);
                    return ActionResult.Applied;
                case SignerActionKind.Fail:
                    (request.Status.Conditions ??= []).Add(CertificateSigningRequests.NewCondition("Failed", "Refused", action.Reason, Options.TimeProvider));
                    await _api.ReplaceStatusAsync(request, new WriteOptions { FieldManager = _signer.FieldManager }, cancellationToken).ConfigureAwait(false);
                    return ActionResult.Applied;
                default:
                    CertificateAuthority authority = await _signer.Authority(cancellationToken).ConfigureAwait(false);
                    string pem = authority.Sign(Encoding.ASCII.GetString(request.Spec!.Request!), action.Lifetime, Options.TimeProvider.GetUtcNow(),
                        server: Contains(request.Spec.Usages!, "server auth"), client: Contains(request.Spec.Usages!, "client auth"), subject: action.Reason);
                    request.Status.Certificate = Encoding.ASCII.GetBytes(pem);
                    await _api.ReplaceStatusAsync(request, new WriteOptions { FieldManager = _signer.FieldManager }, cancellationToken).ConfigureAwait(false);
                    return ActionResult.Applied;
            }
        }
        catch (KubernetesApiException exception) when (exception.StatusCode == HttpStatusCode.Conflict)
        {
            // Read before the write of another: the next pass sees it.
            return ActionResult.RefusedStale;
        }
    }

    /// <inheritdoc/>
    protected override bool IsSettled(SignerBlocker blocker) => true;

    /// <inheritdoc/>
    protected override string? DescribeObservation(in SignerObservation observation)
        => observation.Request?.Spec is { } spec ? $"{spec.Username} asks {spec.SignerName}" : null;
}

/// <summary>The conditions of a certificate signing request.</summary>
public static class CertificateSigningRequests
{
    /// <summary>A condition of a request, by type: <c>Approved</c>, <c>Denied</c>, <c>Failed</c>.</summary>
    /// <param name="request">The request.</param>
    /// <param name="type">The type.</param>
    /// <returns>The condition, or <see langword="null"/>.</returns>
    public static V1CertificateSigningRequestCondition? Condition(V1CertificateSigningRequest? request, string type)
    {
        foreach (V1CertificateSigningRequestCondition condition in request?.Status?.Conditions ?? [])
        {
            if (condition.Type == type && condition.Status != "False")
            {
                return condition;
            }
        }
        return null;
    }

    internal static V1CertificateSigningRequestCondition NewCondition(string type, string reason, string message, TimeProvider time) => new()
    {
        Type = type,
        Status = "True",
        Reason = reason,
        Message = message,
        LastUpdateTime = time.GetUtcNow(),
    };
}

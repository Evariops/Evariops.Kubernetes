using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Certificates;

/// <summary>Where a <see cref="SecretBackedAuthority"/> keeps its authority. Every name comes from the application (PLAN §3.1, F2).</summary>
public sealed record SecretBackedAuthorityOptions
{
    /// <summary>The namespace of the authority's Secret: one only the operator reads.</summary>
    public required string Namespace { get; init; }

    /// <summary>The name of the authority's Secret.</summary>
    public required string SecretName { get; init; }

    /// <summary>The authority's subject when it is created: <c>CN=shop peers</c>.</summary>
    public required string Subject { get; init; }

    /// <summary>How long a created authority lives. Default: 3 650 days.</summary>
    public TimeSpan Lifetime { get; init; } = TimeSpan.FromDays(3650);

    /// <summary>The labels of the Secrets this authority creates; none by default.</summary>
    public IReadOnlyDictionary<string, string>? Labels { get; init; }
}

/// <summary>
/// An authority kept in a Secret of type <c>kubernetes.io/tls</c> (PLAN L8a, from object-line and spdk-csi): created once,
/// then read; the leaf certificates it issues are written into Secrets of their own (<c>tls.crt</c>, <c>tls.key</c>,
/// <c>ca.crt</c>), which the pods mount (<see cref="MountedCertificate"/>). A leaf is issued again once two thirds of its
/// life are spent, or when the authority changed.
/// </summary>
/// <remarks>
/// An authority's Secret that does not read is never replaced: a new authority would cut every certificate the old one
/// issued. Each write is guarded: the authority's creation by its absence, a leaf's renewal by the version read.
/// </remarks>
public sealed class SecretBackedAuthority
{
    private const string Certificate = "tls.crt";
    private const string Key = "tls.key";
    private const string Authority = "ca.crt";
    private const int MaxAttempts = 5;

    private readonly KubernetesApi _api;
    private readonly TimeProvider _time;

    /// <summary>Creates the authority's keeper; nothing is read before <see cref="EnsureAsync"/>.</summary>
    /// <param name="api">The client.</param>
    /// <param name="options">Where the authority is kept.</param>
    public SecretBackedAuthority(KubernetesApi api, SecretBackedAuthorityOptions options)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.Namespace, nameof(options));
        ArgumentException.ThrowIfNullOrEmpty(options.SecretName, nameof(options));
        ArgumentException.ThrowIfNullOrEmpty(options.Subject, nameof(options));
        _api = api;
        _time = api.Options.TimeProvider;
        Options = options;
    }

    /// <summary>Where the authority is kept.</summary>
    public SecretBackedAuthorityOptions Options { get; }

    /// <summary>Reads the authority, or creates it when its Secret is absent.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The authority; the caller disposes it.</returns>
    /// <exception cref="InvalidDataException">The Secret exists but does not hold a readable authority: it is left as it is.</exception>
    public async ValueTask<CertificateAuthority> EnsureAsync(CancellationToken cancellationToken = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            V1Secret? secret = await _api.GetAsync<V1Secret>(Options.Namespace, Options.SecretName, cancellationToken).ConfigureAwait(false);
            if (secret is not null)
            {
                return Read(secret);
            }
            CertificateAuthority created = CertificateAuthority.Create(Options.Subject, Options.Lifetime, _time.GetUtcNow());
            V1Secret? written = await _api.CreateIfAbsentAsync(Tls(Options.Namespace, Options.SecretName, created.Pem, null, Options.Labels), null, cancellationToken).ConfigureAwait(false);
            if (written is not null)
            {
                return created;
            }
            // Another created it meanwhile: its authority is the one.
            created.Dispose();
            if (attempt >= 1)
            {
                throw new KubernetesConflictException($"The authority's Secret {Options.Namespace}/{Options.SecretName} was created and removed under this process.");
            }
        }
    }

    /// <summary>
    /// Issues a leaf into its Secret when it must be: absent, unreadable, issued by another authority, two thirds of its
    /// life spent, or carrying another <c>ca.crt</c>. A leaf still good is left alone.
    /// </summary>
    /// <param name="ns">The leaf Secret's namespace.</param>
    /// <param name="secretName">The leaf Secret's name.</param>
    /// <param name="request">What the leaf is for.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Whether a leaf was issued.</returns>
    /// <exception cref="KubernetesConflictException">The leaf's Secret changed under five tries.</exception>
    public async ValueTask<bool> EnsureLeafAsync(string ns, string secretName, LeafRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(ns);
        ArgumentException.ThrowIfNullOrEmpty(secretName);
        ArgumentNullException.ThrowIfNull(request);
        using CertificateAuthority authority = await EnsureAsync(cancellationToken).ConfigureAwait(false);
        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            V1Secret? secret = await _api.GetAsync<V1Secret>(ns, secretName, cancellationToken).ConfigureAwait(false);
            DateTimeOffset now = _time.GetUtcNow();
            string? leaf = Text(secret, Certificate);
            if (!authority.Renews(leaf, now) && Text(secret, Authority) == authority.Pem.CertificatePem)
            {
                return false;
            }
            PemPair issued = authority.Issue(request, now);
            if (secret is null)
            {
                if (await _api.CreateIfAbsentAsync(Tls(ns, secretName, issued, authority.Pem.CertificatePem, Options.Labels), null, cancellationToken).ConfigureAwait(false) is not null)
                {
                    return true;
                }
                continue;
            }
            try
            {
                await _api.PatchAsync<PartialObjectMetadata<V1Secret>>(ns, secretName,
                    DataPatch(secret.Metadata?.ResourceVersion, issued, authority.Pem.CertificatePem), null, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (KubernetesApiException exception) when (exception.IsConflict || exception.IsNotFound)
            {
                // Written or removed meanwhile: read it again, and decide again.
            }
        }
        throw new KubernetesConflictException($"The Secret {ns}/{secretName} changed under {MaxAttempts} renewals of its certificate.");
    }

    private CertificateAuthority Read(V1Secret secret)
    {
        if (Text(secret, Certificate) is not { } certificate || Text(secret, Key) is not { } key)
        {
            throw new InvalidDataException($"The Secret {Options.Namespace}/{Options.SecretName} holds no authority ({Certificate}, {Key}); it is left as it is.");
        }
        try
        {
            return CertificateAuthority.FromPem(new PemPair(certificate, key));
        }
        catch (CryptographicException exception)
        {
            throw new InvalidDataException($"The authority of the Secret {Options.Namespace}/{Options.SecretName} does not read; it is left as it is.", exception);
        }
    }

    private static string? Text(V1Secret? secret, string key)
        => secret?.Data is { } data && data.TryGetValue(key, out byte[]? value) ? Encoding.UTF8.GetString(value) : null;

    private static V1Secret Tls(string ns, string name, PemPair pair, string? authority, IReadOnlyDictionary<string, string>? labels)
    {
        var data = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [Certificate] = Encoding.UTF8.GetBytes(pair.CertificatePem),
            [Key] = Encoding.UTF8.GetBytes(pair.KeyPem),
        };
        if (authority is not null)
        {
            data[Authority] = Encoding.UTF8.GetBytes(authority);
        }
        return new V1Secret
        {
            Metadata = new V1ObjectMeta
            {
                Name = name,
                Namespace = ns,
                Labels = labels is { Count: > 0 } ? new Dictionary<string, string>(labels, StringComparer.Ordinal) : null,
            },
            Type = "kubernetes.io/tls",
            Data = data,
        };
    }

    /// <summary><c>{"metadata":{"resourceVersion":…},"data":{"tls.crt":…,"tls.key":…,"ca.crt":…}}</c>, by the writer (PLAN invariant 8).</summary>
    private static KubernetesPatch DataPatch(string? resourceVersion, PemPair pair, string authority)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        var writer = new SimdJsonWriter(buffer);
        writer.WriteRaw("{"u8);
        if (resourceVersion is not null)
        {
            writer.WriteRaw("\"metadata\":{\"resourceVersion\":"u8);
            writer.WriteString(resourceVersion);
            writer.WriteRaw("},"u8);
        }
        writer.WriteRaw("\"data\":{\"tls.crt\":"u8);
        writer.WriteBase64String(Encoding.UTF8.GetBytes(pair.CertificatePem));
        writer.WriteRaw(",\"tls.key\":"u8);
        writer.WriteBase64String(Encoding.UTF8.GetBytes(pair.KeyPem));
        writer.WriteRaw(",\"ca.crt\":"u8);
        writer.WriteBase64String(Encoding.UTF8.GetBytes(authority));
        writer.WriteRaw("}}"u8);
        writer.Flush();
        return new KubernetesPatch(PatchType.Merge, buffer.WrittenMemory);
    }
}

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Evariops.Kubernetes.Testing;

/// <summary>
/// A service account directory as the kubelet mounts it (<c>ca.crt</c>, <c>token</c>, <c>namespace</c>), in a temporary
/// directory, for code that connects with <see cref="KubernetesApiOptions.InPod"/>. The token can rotate as the
/// kubelet rotates it. Deleted on dispose.
/// </summary>
public sealed class FakeServiceAccount : IDisposable
{
    /// <summary>A directory with a fresh CA, the token and the namespace.</summary>
    /// <param name="ns">The pod's namespace.</param>
    /// <param name="token">The token.</param>
    public FakeServiceAccount(string ns = "default", string token = "fake-service-account-token")
    {
        ArgumentException.ThrowIfNullOrEmpty(ns);
        ArgumentException.ThrowIfNullOrEmpty(token);
        Directory = Path.Combine(Path.GetTempPath(), "evariops-sa-" + Guid.NewGuid().ToString("N")[..12]);
        System.IO.Directory.CreateDirectory(Directory);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=fake-service-account-ca", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        using X509Certificate2 ca = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        CaPem = ca.ExportCertificatePem();
        File.WriteAllText(Path.Combine(Directory, "ca.crt"), CaPem);
        File.WriteAllText(Path.Combine(Directory, "namespace"), ns);
        RotateToken(token);
    }

    /// <summary>The directory.</summary>
    public string Directory { get; }

    /// <summary>The CA certificate the directory holds, PEM.</summary>
    public string CaPem { get; }

    /// <summary>Writes a new token, as the kubelet does when it rotates one (through a rename, never half-written).</summary>
    /// <param name="token">The new token.</param>
    public void RotateToken(string token)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        string temporary = Path.Combine(Directory, ".token.tmp");
        File.WriteAllText(temporary, token);
        File.Move(temporary, Path.Combine(Directory, "token"), overwrite: true);
    }

    /// <summary>The connection options a pod with this directory gets.</summary>
    /// <param name="host">The API server's service address.</param>
    /// <param name="port">Its port.</param>
    /// <returns>The options.</returns>
    public KubernetesApiOptions Options(string host = "10.96.0.1", int port = 443) => KubernetesApiOptions.InPod(Directory, host, port);

    /// <inheritdoc/>
    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

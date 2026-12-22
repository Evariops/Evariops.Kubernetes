using Evariops.Kubernetes.Certificates;
using Evariops.Kubernetes.Operators;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Evariops.Kubernetes.Hosting;

/// <summary>
/// The certificate <c>UseOperatorCertificate</c> serves, and its readiness: the pod is not ready until the certificate
/// opens. The start does not fail without it: an operator that issues its own has to run first. One that does not open is
/// tried again at each probe and at each handshake, and said once per reason.
/// </summary>
internal sealed class ServingCertificate(IServiceProvider services, string directory, ILogger<ServingCertificate> logger) : IProbe
{
    private string? _said;

    public string Name => "serving-certificate";

    /// <summary>The certificate, opened at the first call that finds it whole.</summary>
    public MountedCertificate Open()
    {
        try
        {
            // The container keeps the certificate once it opened, and tries again as long as it throws.
            MountedCertificate mounted = services.GetRequiredService<MountedCertificate>();
            _ = mounted.ServerCertificateSelection(); // throws for a bundle of authorities alone
            return mounted;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (Interlocked.Exchange(ref _said, exception.Message) != exception.Message)
            {
                HostLog.CertificateNotServed(logger, directory, LoggerKubernetesLog.Neutralize(exception.Message));
            }
            throw;
        }
    }

    public ValueTask<ProbeResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return new(new ProbeResult(ProbeStatus.Healthy, "expires on " + Open().Current.Certificate?.NotAfter.ToUniversalTime().ToString("u", null)));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new(new ProbeResult(ProbeStatus.Unhealthy, LoggerKubernetesLog.Neutralize(exception.Message)));
        }
    }
}

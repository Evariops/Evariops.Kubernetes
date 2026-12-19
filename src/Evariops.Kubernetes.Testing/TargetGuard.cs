using System.Net;

namespace Evariops.Kubernetes.Testing;

/// <summary>
/// Keeps tests off clusters nobody named for tests. A test that writes to a cluster checks its target first: a
/// loopback address (a local API server, kind) and the fake are allowed; any other server only when its host is
/// listed in <c>EVARIOPS_K8S_TEST_TARGETS</c> (comma-separated). The ambient kube context, whatever it points at, is
/// never read: <see cref="Connect(string, string?)"/> takes an explicit kubeconfig file.
/// </summary>
public static class TargetGuard
{
    /// <summary>The variable that lists the hosts tests may write to, beyond loopback.</summary>
    public const string TargetsVariable = "EVARIOPS_K8S_TEST_TARGETS";

    /// <summary>Throws unless the options point at a test target.</summary>
    /// <param name="options">The connection a test is about to use.</param>
    /// <exception cref="InvalidOperationException">The server is not a test target.</exception>
    public static void Check(KubernetesApiOptions options) => Check(options, Environment.GetEnvironmentVariable(TargetsVariable));

    /// <summary>Throws unless the options point at a test target.</summary>
    /// <param name="options">The connection a test is about to use.</param>
    /// <param name="allowedHosts">The hosts allowed beyond loopback, comma-separated.</param>
    /// <exception cref="InvalidOperationException">The server is not a test target.</exception>
    public static void Check(KubernetesApiOptions options, string? allowedHosts)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (IsAllowed(options.Server, allowedHosts))
        {
            return;
        }
        throw new InvalidOperationException(
            $"Refusing to run a test against {options.Server}: it is not a loopback address, and its host is not listed in {TargetsVariable}. "
            + "List it there only for a cluster that exists for tests.");
    }

    /// <summary>A client of a context of an explicit kubeconfig file, once its server is checked.</summary>
    /// <param name="kubeconfigPath">The kubeconfig file: never the ambient one.</param>
    /// <param name="context">The context; the file's current one when <see langword="null"/>.</param>
    /// <returns>The client.</returns>
    /// <exception cref="InvalidOperationException">The server is not a test target.</exception>
    public static KubernetesApi Connect(string kubeconfigPath, string? context = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(kubeconfigPath);
        KubernetesApiOptions options = Kubeconfig.LoadFile(kubeconfigPath).ToOptions(context);
        Check(options);
        return KubernetesApi.Connect(options);
    }

    internal static bool IsAllowed(Uri server, string? allowedHosts)
    {
        string host = server.IdnHost;
        if (host == FakeApiServer.BaseAddress.IdnHost)
        {
            return true;
        }
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? address) && IPAddress.IsLoopback(address)))
        {
            return true;
        }
        if (string.IsNullOrWhiteSpace(allowedHosts))
        {
            return false;
        }
        foreach (string allowed in allowedHosts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(allowed, host, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}

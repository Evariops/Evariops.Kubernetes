using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Contract;
using Evariops.Kubernetes.Contract.Tests;
using Evariops.Kubernetes.Models;

[assembly: AssemblyFixture(typeof(ApiServers))]

namespace Evariops.Kubernetes.Contract.Tests;

/// <summary>
/// The real API servers of the contract, one per supported version, started in parallel once for the whole assembly
/// with tools/apiserver, and stopped at the end. EVARIOPS_K8S_VERSIONS chooses the versions (comma-separated);
/// EVARIOPS_K8S_VERSIONS=none runs the fake alone.
/// </summary>
public sealed class ApiServers : IAsyncLifetime
{
    public static readonly string[] Versions = Configured();

    private readonly Dictionary<string, RealServer> _servers = new(StringComparer.Ordinal);

    private static string[] Configured()
    {
        string? configured = Environment.GetEnvironmentVariable("EVARIOPS_K8S_VERSIONS");
        if (configured == "none")
        {
            return [];
        }
        return (configured ?? "v1.36.8,v1.37.4,v1.38.0").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public RealServer this[string version] => _servers[version];

    public async ValueTask InitializeAsync()
    {
        string root = RepositoryRoot();
        var starts = new List<Task<RealServer>>();
        foreach (string version in Versions)
        {
            starts.Add(RealServer.StartAsync(root, version));
        }
        try
        {
            await Task.WhenAll(starts);
        }
        finally
        {
            // The servers that did start are stopped at the end even when another one failed.
            foreach (Task<RealServer> start in starts)
            {
                if (start.IsCompletedSuccessfully)
                {
                    _servers[start.Result.Version] = start.Result;
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (RealServer server in _servers.Values)
        {
            await server.DisposeAsync();
        }
    }

    public static string RepositoryRootPath() => RepositoryRoot();

    private static string RepositoryRoot()
    {
        foreach (System.Reflection.AssemblyMetadataAttribute attribute in typeof(ApiServers).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false))
        {
            if (attribute.Key == "RepositoryRoot")
            {
                return Path.GetFullPath(attribute.Value!);
            }
        }
        throw new InvalidOperationException("The test assembly does not know where the repository is.");
    }
}

/// <summary>One real API server, its client options and the contract's CRD installed.</summary>
public sealed class RealServer : IAsyncDisposable
{
    private readonly string _root;
    private readonly string _work;

    private RealServer(string root, string version, string work, KubernetesApiOptions options)
    {
        _root = root;
        Version = version;
        _work = work;
        Options = options;
    }

    public string Version { get; }

    public KubernetesApiOptions Options { get; }

    /// <summary>The kubeconfig start.sh wrote: contexts <c>test</c> (token) and <c>test-cert</c> (client certificate).</summary>
    public string KubeconfigPath => Path.Combine(_work, "kubeconfig");

    public static async Task<RealServer> StartAsync(string root, string version, string purpose = "contract")
    {
        string work = Path.Combine(Path.GetTempPath(), $"evariops-{purpose}-{version}-{Environment.ProcessId}");
        if (Directory.Exists(work))
        {
            Directory.Delete(work, recursive: true);
        }
        await RunAsync(Path.Combine(root, "tools", "apiserver", "start.sh"), version, work);
        try
        {
            // The kubeconfig start.sh wrote, read by the client's own reader: every contract case goes through it.
            string kubeconfig = Path.Combine(work, "kubeconfig");
            KubernetesApiOptions options = Kubeconfig.LoadFile(kubeconfig).ToOptions("test") with
            {
                RequestTimeout = TimeSpan.FromSeconds(30),
                RateLimit = null,
            };
            // The server start.sh started, never anything else: by its address, and by the authority it was started with.
            using (X509Certificate2 authority = X509Certificate2.CreateFromPem(File.ReadAllText(Path.Combine(work, "pki", "ca.crt"))))
            {
                Testing.TargetGuard.EnsureLocal(options, authority);
            }
            var server = new RealServer(root, version, work, options);
            await server.InstallWidgetsAsync();
            return server;
        }
        catch
        {
            // Started, and given to no one who would stop it.
            await RunAsync(Path.Combine(root, "tools", "apiserver", "stop.sh"), work);
            throw;
        }
    }

    private async Task InstallWidgetsAsync()
    {
        using var api = new KubernetesApi(Options);
        await WidgetDefinition.InstallAsync(api);
    }

    public async ValueTask DisposeAsync()
    {
        await ThawAsync(); // a frozen process would not stop
        await RunAsync(Path.Combine(_root, "tools", "apiserver", "stop.sh"), _work);
    }

    /// <summary>Stops the kube-apiserver process without closing its connections (SIGSTOP): a server that hangs.</summary>
    public Task FreezeAsync() => SignalAsync("STOP");

    /// <summary>Lets a frozen kube-apiserver go on (SIGCONT).</summary>
    public Task ThawAsync() => SignalAsync("CONT");

    /// <summary>Ends the kube-apiserver at once (SIGKILL), its connections with it; <see cref="RestartApiServerAsync"/> starts it again.</summary>
    public Task KillAsync() => SignalAsync("KILL");

    /// <summary>Stops the kube-apiserver and starts it again on the same etcd, then waits until it is ready.</summary>
    public Task RestartApiServerAsync() => RunAsync(Path.Combine(_root, "tools", "apiserver", "restart-apiserver.sh"), _work);

    private async Task SignalAsync(string signal)
    {
        string pid = (await File.ReadAllTextAsync(Path.Combine(_work, "kube-apiserver.pid"))).Trim();
        using Process process = Process.Start(new ProcessStartInfo("kill", ["-" + signal, pid]) { RedirectStandardError = true })!;
        await process.WaitForExitAsync();
    }

    private static async Task RunAsync(string script, params string[] arguments)
    {
        var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(script);
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        using Process process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{Path.GetFileName(script)} failed ({process.ExitCode}): {await output}{await error}");
        }
    }
}

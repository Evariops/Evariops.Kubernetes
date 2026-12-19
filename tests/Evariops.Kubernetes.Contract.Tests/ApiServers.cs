using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Authentication;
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

    public static async Task<RealServer> StartAsync(string root, string version)
    {
        string work = Path.Combine(Path.GetTempPath(), $"evariops-contract-{version}-{Environment.ProcessId}");
        if (Directory.Exists(work))
        {
            Directory.Delete(work, recursive: true);
        }
        await RunAsync(Path.Combine(root, "tools", "apiserver", "start.sh"), version, work);
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in await File.ReadAllLinesAsync(Path.Combine(work, "env")))
        {
            int eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                env[line[..eq]] = line[(eq + 1)..];
            }
        }
        var authorities = new X509Certificate2Collection();
        authorities.ImportFromPemFile(env["KUBERNETES_CA_FILE"]);
        var options = new KubernetesApiOptions
        {
            Server = new Uri(env["KUBERNETES_SERVER"]),
            CertificateAuthorities = authorities,
            Token = new StaticTokenSource(env["KUBERNETES_TOKEN"]),
            RequestTimeout = TimeSpan.FromSeconds(30),
            RateLimit = null,
        };
        var server = new RealServer(root, version, work, options);
        await server.InstallWidgetsAsync();
        return server;
    }

    private async Task InstallWidgetsAsync()
    {
        using var api = new KubernetesApi(Options);
        V1CustomResourceDefinition definition = new SimdJsonParser().Deserialize<V1CustomResourceDefinition>(System.Text.Encoding.UTF8.GetBytes(WidgetDefinition.Json))!;
        await api.CreateAsync(definition);
        for (int i = 0; i < 100; i++)
        {
            V1CustomResourceDefinition? stored = await api.GetAsync<V1CustomResourceDefinition>(null, definition.Metadata!.Name!);
            foreach (V1CustomResourceDefinitionCondition condition in stored?.Status?.Conditions ?? [])
            {
                if (condition.Type == "Established" && condition.Status == "True")
                {
                    return;
                }
            }
            await Task.Delay(100);
        }
        throw new InvalidOperationException($"The contract's CRD is not established on {Version}.");
    }

    public async ValueTask DisposeAsync()
        => await RunAsync(Path.Combine(_root, "tools", "apiserver", "stop.sh"), _work);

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

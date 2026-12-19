using System.Diagnostics;
using System.Text;
using Evariops.Kubernetes.Internal;

namespace Evariops.Kubernetes.Authentication;

/// <summary>How a credential plugin may talk to the user.</summary>
public enum ExecInteractiveMode
{
    /// <summary>The plugin never needs the user.</summary>
    Never,

    /// <summary>The plugin uses the user if it can; the client runs it without a terminal, so it cannot.</summary>
    IfAvailable,

    /// <summary>The plugin needs the user: not supported, the client runs without a terminal.</summary>
    Always,
}

/// <summary>A kubeconfig's <c>exec</c> credential plugin: <c>aws eks get-token</c>, <c>kubelogin</c>, <c>gke-gcloud-auth-plugin</c>.</summary>
/// <param name="Command">The program.</param>
/// <param name="Arguments">Its arguments.</param>
/// <param name="Environment">Variables added to the inherited environment.</param>
/// <param name="ApiVersion">The ExecCredential version the plugin speaks: <c>client.authentication.k8s.io/v1</c> or <c>v1beta1</c>.</param>
/// <param name="InteractiveMode">How the plugin may talk to the user.</param>
/// <param name="ProvideClusterInfo">Whether the plugin reads the cluster in <c>KUBERNETES_EXEC_INFO</c>.</param>
public sealed record ExecPlugin(
    string Command,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    string ApiVersion = "client.authentication.k8s.io/v1",
    ExecInteractiveMode InteractiveMode = ExecInteractiveMode.IfAvailable,
    bool ProvideClusterInfo = false);

/// <summary>
/// Runs an <c>exec</c> credential plugin and caches its token until shortly before it expires. Concurrent callers share
/// one run of the plugin; <see cref="Invalidate"/> (after a 401) forces the next call to run it again.
/// </summary>
public sealed class ExecCredentialSource : IAccessTokenSource
{
    private readonly ExecPlugin _plugin;
    private readonly string? _clusterInfo;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _run = new(1, 1);
    private volatile Cached? _cached;

    private sealed record Cached(AccessToken Token, DateTimeOffset RefreshAt);

    /// <summary>A source that runs the plugin.</summary>
    /// <param name="plugin">The plugin.</param>
    /// <param name="cluster">The cluster the plugin is told about when it asks for it.</param>
    /// <param name="time">The clock of the expiration.</param>
    public ExecCredentialSource(ExecPlugin plugin, KubernetesApiOptions? cluster = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        if (plugin.InteractiveMode == ExecInteractiveMode.Always)
        {
            throw new NotSupportedException($"The credential plugin '{plugin.Command}' needs a terminal (interactiveMode: Always); the client runs it without one.");
        }
        _plugin = plugin;
        _time = time ?? TimeProvider.System;
        if (plugin.ProvideClusterInfo && cluster is not null)
        {
            var info = new ExecCredential
            {
                ApiVersion = plugin.ApiVersion,
                Kind = "ExecCredential",
                Spec = new ExecCredentialSpec
                {
                    Interactive = false,
                    Cluster = new ExecCluster
                    {
                        Server = cluster.Server.ToString(),
                        TlsServerName = cluster.TlsServerName,
                        InsecureSkipTlsVerify = cluster.InsecureSkipTlsVerify ? true : null,
                        CertificateAuthorityData = cluster.CertificateAuthorities.Count == 0 ? null : Convert.ToBase64String(
                            Encoding.UTF8.GetBytes(Pem(cluster))),
                        ProxyUrl = cluster.Proxy?.ToString(),
                    },
                },
            };
            using var buffer = new PooledBufferWriter();
            JsonCodec.Serialize(info, buffer);
            _clusterInfo = Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
    }

    /// <summary>The plugin this source runs.</summary>
    public ExecPlugin Plugin => _plugin;

    /// <inheritdoc/>
    public async ValueTask<AccessToken> GetTokenAsync(CancellationToken cancellationToken)
    {
        if (_cached is { } cached && _time.GetUtcNow() < cached.RefreshAt)
        {
            return cached.Token;
        }
        await _run.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cached is { } fresh && _time.GetUtcNow() < fresh.RefreshAt)
            {
                return fresh.Token; // another caller ran the plugin meanwhile
            }
            ExecCredentialStatus status = await RunAsync(cancellationToken).ConfigureAwait(false);
            DateTimeOffset now = _time.GetUtcNow();
            DateTimeOffset refreshAt = DateTimeOffset.MaxValue;
            if (status.ExpirationTimestamp is { } expiration)
            {
                // A tenth of the lifetime before it ends, at least a minute when the lifetime allows it.
                TimeSpan lifetime = expiration.Value - now;
                TimeSpan margin = TimeSpan.FromTicks(Math.Max(lifetime.Ticks / 10, Math.Min(TimeSpan.FromMinutes(1).Ticks, lifetime.Ticks / 2)));
                refreshAt = expiration.Value - margin;
            }
            var token = new AccessToken(status.Token!, status.ExpirationTimestamp?.Value);
            _cached = new Cached(token, refreshAt);
            return token;
        }
        finally
        {
            _run.Release();
        }
    }

    /// <inheritdoc/>
    public void Invalidate() => _cached = null;

    private async Task<ExecCredentialStatus> RunAsync(CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(_plugin.Command)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        foreach (string argument in _plugin.Arguments)
        {
            start.ArgumentList.Add(argument);
        }
        foreach (KeyValuePair<string, string> variable in _plugin.Environment)
        {
            start.Environment[variable.Key] = variable.Value;
        }
        start.Environment["KUBERNETES_EXEC_INFO"] = _clusterInfo ?? $"{{\"apiVersion\":\"{_plugin.ApiVersion}\",\"kind\":\"ExecCredential\",\"spec\":{{\"interactive\":false}}}}";

        using Process process = Process.Start(start)
            ?? throw new InvalidOperationException($"The credential plugin '{_plugin.Command}' did not start.");
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        string stdout = await output.ConfigureAwait(false);
        string stderr = await error.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"The credential plugin '{_plugin.Command}' exited with {process.ExitCode}: {Truncate(stderr)}");
        }
        ExecCredential credential;
        try
        {
            credential = JsonCodec.Deserialize<ExecCredential>(Encoding.UTF8.GetBytes(stdout));
        }
        catch (KubernetesSerializationException exception)
        {
            throw new InvalidOperationException($"The credential plugin '{_plugin.Command}' did not write an ExecCredential: {Truncate(stdout)}", exception);
        }
        ExecCredentialStatus? status = credential.Status;
        if (status?.Token is { Length: > 0 })
        {
            return status;
        }
        if (status?.ClientCertificateData is not null)
        {
            throw new NotSupportedException($"The credential plugin '{_plugin.Command}' returned a client certificate; only tokens are supported.");
        }
        throw new InvalidOperationException($"The credential plugin '{_plugin.Command}' returned no token.");
    }

    private static string Truncate(string text) => text.Length <= 1024 ? text.Trim() : text[..1024].Trim() + "…";

    private static string Pem(KubernetesApiOptions cluster)
    {
        var pem = new StringBuilder();
        foreach (System.Security.Cryptography.X509Certificates.X509Certificate2 authority in cluster.CertificateAuthorities)
        {
            pem.Append(authority.ExportCertificatePem()).Append('\n');
        }
        return pem.ToString();
    }
}

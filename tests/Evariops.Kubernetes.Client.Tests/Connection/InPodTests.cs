using Evariops.Kubernetes.Authentication;

namespace Evariops.Kubernetes.Client.Tests.Connection;

public sealed class InPodTests : IDisposable
{
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public async Task A_service_account_directory_gives_the_ca_the_token_and_the_namespace()
    {
        _directory.Write("ca.crt", Pki.Create().CaPem);
        _directory.Write("token", "sa-token");
        _directory.Write("namespace", "operators\n");
        KubernetesApiOptions options = KubernetesApiOptions.InPod(_directory.Path, "10.96.0.1", 443);
        Assert.Equal(new Uri("https://10.96.0.1:443"), options.Server);
        Assert.Single(options.CertificateAuthorities);
        Assert.Equal("operators", options.Namespace);
        Assert.Equal("sa-token", (await Assert.IsType<FileTokenSource>(options.Token).GetTokenAsync(TestContext.Current.CancellationToken)).Value);
    }

    [Fact]
    public void An_ipv6_service_address_is_bracketed()
    {
        _directory.Write("ca.crt", Pki.Create().CaPem);
        _directory.Write("token", "sa-token");
        KubernetesApiOptions options = KubernetesApiOptions.InPod(_directory.Path, "fd00:10:96::1", 443);
        Assert.Equal(new Uri("https://[fd00:10:96::1]:443"), options.Server);
        Assert.Null(options.Namespace);
    }

    [Fact]
    public void A_pod_without_a_mounted_token_says_so()
    {
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => KubernetesApiOptions.InPod(_directory.Path, "10.96.0.1", 443));
        Assert.Contains("automountServiceAccountToken", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_pod_without_a_certificate_authority_does_not_fall_back_to_the_machine_s_store()
    {
        _directory.Write("token", "sa-token");
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => KubernetesApiOptions.InPod(_directory.Path, "10.96.0.1", 443));
        Assert.Contains("ca.crt", exception.Message, StringComparison.Ordinal);
    }
}

/// <summary>The one fallback rule, with the environment given: never the machine's own kubeconfig.</summary>
public sealed class FromEnvironmentTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly string _serviceAccount;
    private readonly string _home;
    private readonly Dictionary<string, string> _variables = new(StringComparer.Ordinal);

    public FromEnvironmentTests()
    {
        _serviceAccount = Path.Combine(_directory.Path, "sa");
        _home = Path.Combine(_directory.Path, "home");
        Directory.CreateDirectory(_home);
    }

    public void Dispose() => _directory.Dispose();

    private string? Variable(string name) => _variables.GetValueOrDefault(name);

    private KubernetesApiOptions Resolve() => KubernetesApiOptions.FromEnvironmentOf(Variable, _serviceAccount, _home);

    private string Config(string relative, string server)
        => _directory.Write(relative, $"clusters: [{{name: c, cluster: {{server: \"{server}\"}}}}]\nusers: [{{name: u, user: {{token: t}}}}]\ncontexts: [{{name: x, context: {{cluster: c, user: u}}}}]\ncurrent-context: x\n");

    private void InAPod()
    {
        _directory.Write("sa/token", "sa-token");
        _directory.Write("sa/ca.crt", Pki.Create().CaPem);
        _variables["KUBERNETES_SERVICE_HOST"] = "10.96.0.1";
        _variables["KUBERNETES_SERVICE_PORT"] = "6443";
    }

    [Fact]
    public void In_a_pod_the_pod_s_cluster_wins_over_the_home_kubeconfig()
    {
        InAPod();
        Config("home/.kube/config", "https://home:6443");
        Assert.Equal(new Uri("https://10.96.0.1:6443"), Resolve().Server);
    }

    [Fact]
    public void An_explicit_kubeconfig_wins_over_the_pod()
    {
        InAPod();
        _variables["KUBECONFIG"] = Config("other/config", "https://other:6443");
        Assert.Equal(new Uri("https://other:6443"), Resolve().Server);
    }

    [Fact]
    public void Outside_a_pod_the_home_kubeconfig_is_read()
    {
        Config("home/.kube/config", "https://home:6443");
        Assert.Equal(new Uri("https://home:6443"), Resolve().Server);
    }

    [Fact]
    public void A_pod_without_a_token_falls_back_to_a_kubeconfig()
    {
        _variables["KUBERNETES_SERVICE_HOST"] = "10.96.0.1";
        Config("home/.kube/config", "https://home:6443");
        Assert.Equal(new Uri("https://home:6443"), Resolve().Server);
    }

    [Fact]
    public void Nothing_at_all_throws_and_says_why()
    {
        InvalidOperationException outside = Assert.Throws<InvalidOperationException>(Resolve);
        Assert.Contains("not in a pod", outside.Message, StringComparison.Ordinal);
        _variables["KUBERNETES_SERVICE_HOST"] = "10.96.0.1";
        InvalidOperationException tokenless = Assert.Throws<InvalidOperationException>(Resolve);
        Assert.Contains("without a service account token", tokenless.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_bad_service_port_is_named()
    {
        InAPod();
        _variables["KUBERNETES_SERVICE_PORT"] = "https";
        Assert.Contains("'https'", Assert.Throws<InvalidOperationException>(Resolve).Message, StringComparison.Ordinal);
    }
}

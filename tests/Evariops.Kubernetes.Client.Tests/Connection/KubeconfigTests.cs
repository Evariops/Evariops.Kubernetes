using System.Security.Cryptography.X509Certificates;
using Evariops.Kubernetes.Authentication;
using Evariops.Kubernetes.Yaml;

namespace Evariops.Kubernetes.Client.Tests.Connection;

/// <summary>The kubeconfig reader. No test reads the machine's kubeconfig: every file is written here.</summary>
public sealed class KubeconfigTests : IDisposable
{
    private static readonly Pki s_pki = Pki.Create();
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // What kind writes: everything inline.
    private static string Kind => $"""
        apiVersion: v1
        kind: Config
        preferences: {"{}"}
        clusters:
        - cluster:
            certificate-authority-data: {Pki.Base64(s_pki.CaPem)}
            server: https://127.0.0.1:39047
          name: kind-kind
        contexts:
        - context:
            cluster: kind-kind
            user: kind-kind
          name: kind-kind
        current-context: kind-kind
        users:
        - name: kind-kind
          user:
            client-certificate-data: {Pki.Base64(s_pki.CertificatePem)}
            client-key-data: {Pki.Base64(s_pki.KeyPem)}
        """;

    [Fact]
    public void A_kind_kubeconfig_gives_its_server_its_ca_and_its_client_certificate()
    {
        Kubeconfig kubeconfig = Kubeconfig.Parse(Kind);
        Assert.Equal("kind-kind", kubeconfig.CurrentContext);
        Assert.Equal(["kind-kind"], kubeconfig.Contexts);
        Assert.Equal(new KubeconfigContext("kind-kind", "kind-kind", "kind-kind", null), kubeconfig.GetContext("kind-kind"));

        KubernetesApiOptions options = kubeconfig.ToOptions();
        Assert.Equal(new Uri("https://127.0.0.1:39047"), options.Server);
        Assert.Equal("CN=evariops-test-ca", Assert.Single(options.CertificateAuthorities).Subject);
        Assert.NotNull(options.ClientCertificate);
        Assert.True(options.ClientCertificate.HasPrivateKey);
        Assert.Contains("CN=evariops-test-user", options.ClientCertificate.Subject, StringComparison.Ordinal);
        Assert.Null(options.Token);
        Assert.Null(options.Namespace);
        Assert.False(options.InsecureSkipTlsVerify);
    }

    [Fact]
    public void Relative_paths_resolve_against_the_kubeconfig_directory()
    {
        _directory.Write("pki/ca.crt", s_pki.CaPem);
        _directory.Write("pki/user.crt", s_pki.CertificatePem);
        _directory.Write("pki/user.key", s_pki.KeyPem);
        _directory.Write("token", "file-token\n");
        string path = _directory.Write("config", """
            apiVersion: v1
            kind: Config
            clusters:
              - name: talos
                cluster:
                  server: https://10.0.0.1:6443
                  certificate-authority: pki/ca.crt
                  tls-server-name: kubernetes
                  proxy-url: http://proxy.local:3128
            users:
              - name: cert
                user:
                  client-certificate: pki/user.crt
                  client-key: pki/user.key
              - name: file
                user:
                  tokenFile: token
            contexts:
              - name: cert
                context: {cluster: talos, user: cert, namespace: apps}
              - name: file
                context: {cluster: talos, user: file}
            current-context: cert
            """);
        Kubeconfig kubeconfig = Kubeconfig.LoadFile(path);

        KubernetesApiOptions cert = kubeconfig.ToOptions();
        Assert.Single(cert.CertificateAuthorities);
        Assert.True(cert.ClientCertificate?.HasPrivateKey);
        Assert.Equal("apps", cert.Namespace);
        Assert.Equal("kubernetes", cert.TlsServerName);
        Assert.Equal(new Uri("http://proxy.local:3128"), cert.Proxy);

        KubernetesApiOptions file = kubeconfig.ToOptions("file");
        FileTokenSource source = Assert.IsType<FileTokenSource>(file.Token);
        Assert.Equal(Path.Combine(_directory.Path, "token"), source.Path);
        Assert.Null(file.ClientCertificate);
    }

    [Fact]
    public async Task A_token_user_gives_a_static_token()
    {
        Kubeconfig kubeconfig = Kubeconfig.Parse("""
            clusters: [{name: c, cluster: {server: "https://k8s.example:443", insecure-skip-tls-verify: true}}]
            users: [{name: u, user: {token: abc.def}}]
            contexts: [{name: x, context: {cluster: c, user: u, namespace: team}}]
            current-context: x
            """);
        KubernetesApiOptions options = kubeconfig.ToOptions();
        Assert.True(options.InsecureSkipTlsVerify);
        Assert.Empty(options.CertificateAuthorities);
        Assert.Equal("team", options.Namespace);
        AccessToken token = await Assert.IsType<StaticTokenSource>(options.Token).GetTokenAsync(Ct);
        Assert.Equal("abc.def", token.Value);
    }

    [Fact]
    public void A_token_file_wins_over_a_token_as_in_client_go()
    {
        Kubeconfig kubeconfig = Kubeconfig.Parse("""
            clusters: [{name: c, cluster: {server: "https://k8s.example:443"}}]
            users: [{name: u, user: {token: abc.def, tokenFile: the-token-file}}]
            contexts: [{name: x, context: {cluster: c, user: u}}]
            current-context: x
            """);
        Assert.Equal("the-token-file", Assert.IsType<FileTokenSource>(kubeconfig.ToOptions().Token).Path);
    }

    [Fact]
    public void Insecure_with_a_certificate_authority_is_refused_as_kubectl_refuses_it()
    {
        Kubeconfig kubeconfig = Kubeconfig.Parse($"""
            clusters:
              - name: c
                cluster:
                  server: https://k8s.example:443
                  insecure-skip-tls-verify: true
                  certificate-authority-data: {Pki.Base64(s_pki.CaPem)}
            users:
              - name: u
                user:
                  token: t
            contexts:
              - name: x
                context:
                  cluster: c
                  user: u
            current-context: x
            """);
        Assert.Contains("insecure-skip-tls-verify", Assert.Throws<InvalidOperationException>(() => kubeconfig.ToOptions()).Message);
        using X509Certificate2 authority = X509Certificate2.CreateFromPem(s_pki.CaPem);
        Assert.Throws<ArgumentException>(() => new KubernetesApi(new KubernetesApiOptions
        {
            Server = new Uri("https://k8s.example:443"),
            InsecureSkipTlsVerify = true,
            CertificateAuthorities = [authority],
        }));
    }

    [Fact]
    public void A_json_kubeconfig_is_read_too()
    {
        Kubeconfig kubeconfig = Kubeconfig.Parse("""
            {"apiVersion":"v1","kind":"Config","clusters":[{"name":"c","cluster":{"server":"https://a:6443"}}],
             "users":[{"name":"u","user":{"token":"t"}}],
             "contexts":[{"name":"x","context":{"cluster":"c","user":"u"}}],"current-context":"x"}
            """);
        Assert.Equal(new Uri("https://a:6443"), kubeconfig.ToOptions().Server);
    }

    [Fact]
    public void A_named_context_overrides_the_current_one()
    {
        Kubeconfig kubeconfig = Kubeconfig.Parse("""
            clusters:
            - {name: a, cluster: {server: "https://a:6443"}}
            - {name: b, cluster: {server: "https://b:6443"}}
            users: [{name: u, user: {token: t}}]
            contexts:
            - {name: a, context: {cluster: a, user: u}}
            - {name: b, context: {cluster: b, user: u}}
            current-context: a
            """);
        Assert.Equal(new Uri("https://a:6443"), kubeconfig.ToOptions().Server);
        Assert.Equal(new Uri("https://b:6443"), kubeconfig.ToOptions("b").Server);
    }

    [Fact]
    public void Files_merge_as_kubectl_merges_them()
    {
        _directory.Write("one/ca.crt", s_pki.CaPem);
        string one = _directory.Write("one/config", """
            clusters:
            - {name: shared, cluster: {server: "https://one:6443", certificate-authority: ca.crt}}
            users: [{name: u, user: {token: one}}]
            contexts: [{name: shared, context: {cluster: shared, user: u}}]
            """);
        _directory.Write("two/token", "two-token");
        string two = _directory.Write("two/config", """
            clusters:
            - {name: shared, cluster: {server: "https://two:6443"}}
            - {name: own, cluster: {server: "https://own:6443"}}
            users:
            - {name: u, user: {token: two}}
            - {name: f, user: {tokenFile: token}}
            contexts:
            - {name: shared, context: {cluster: own, user: f}}
            - {name: own, context: {cluster: own, user: f}}
            current-context: own
            """);
        string missing = Path.Combine(_directory.Path, "missing");
        Kubeconfig kubeconfig = Kubeconfig.Load(string.Join(Path.PathSeparator, one, missing, two), home: null);

        // The first file to name a context, a cluster or a user wins; the current context comes from the first file
        // that sets one, here the second.
        Assert.Equal("own", kubeconfig.CurrentContext);
        Assert.Equal(["shared", "own"], kubeconfig.Contexts);
        KubernetesApiOptions shared = kubeconfig.ToOptions("shared");
        Assert.Equal(new Uri("https://one:6443"), shared.Server);
        Assert.Single(shared.CertificateAuthorities); // resolved against one/
        KubernetesApiOptions own = kubeconfig.ToOptions();
        Assert.Equal(new Uri("https://own:6443"), own.Server);
        Assert.Equal(Path.Combine(_directory.Path, "two", "token"), Assert.IsType<FileTokenSource>(own.Token).Path); // against two/
    }

    [Fact]
    public void Without_kubeconfig_the_home_file_is_read()
    {
        _directory.Write(".kube/config", "clusters: [{name: c, cluster: {server: \"https://home:6443\"}}]\nusers: [{name: u, user: {}}]\ncontexts: [{name: x, context: {cluster: c, user: u}}]\ncurrent-context: x\n");
        Assert.Equal(new Uri("https://home:6443"), Kubeconfig.Load(null, _directory.Path).ToOptions().Server);
        Assert.Equal(new Uri("https://home:6443"), Kubeconfig.Load("", _directory.Path).ToOptions().Server);
    }

    [Fact]
    public void No_kubeconfig_at_all_says_so()
    {
        FileNotFoundException none = Assert.Throws<FileNotFoundException>(() => Kubeconfig.Load(null, _directory.Path));
        Assert.Contains("KUBECONFIG is not set", none.Message, StringComparison.Ordinal);
        string missing = Path.Combine(_directory.Path, "missing");
        FileNotFoundException absent = Assert.Throws<FileNotFoundException>(() => Kubeconfig.Load(missing, _directory.Path));
        Assert.Contains(missing, absent.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("contexts: [{name: x, context: {cluster: c, user: u}}]", null, "no current context")]
    [InlineData("contexts: [{name: x, context: {cluster: c, user: u}}]", "y", "no context 'y'")]
    [InlineData("contexts: [{name: x, context: {cluster: nope, user: u}}]", "x", "cluster 'nope'")]
    [InlineData("contexts: [{name: x, context: {cluster: c, user: nope}}]", "x", "user 'nope'")]
    public void A_missing_reference_is_named(string contexts, string? context, string expected)
    {
        Kubeconfig kubeconfig = Kubeconfig.Parse($"clusters: [{{name: c, cluster: {{server: \"https://a\"}}}}]\nusers: [{{name: u, user: {{token: t}}}}]\n{contexts}\n");
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => kubeconfig.ToOptions(context));
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{auth-provider: {name: oidc, config: {idp-issuer-url: x}}}", "exec credential plugin")]
    [InlineData("{username: admin, password: secret}", "no longer supports")]
    [InlineData("{exec: {command: login, apiVersion: client.authentication.k8s.io/v1, interactiveMode: Always}}", "needs a terminal")]
    public void Unsupported_authentication_is_refused_with_a_way_out(string user, string expected)
    {
        Kubeconfig kubeconfig = Kubeconfig.Parse($"clusters: [{{name: c, cluster: {{server: \"https://a\"}}}}]\nusers: [{{name: u, user: {user}}}]\ncontexts: [{{name: x, context: {{cluster: c, user: u}}}}]\n");
        NotSupportedException exception = Assert.Throws<NotSupportedException>(() => kubeconfig.ToOptions("x"));
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    private static Kubeconfig OfUser(string user)
        => Kubeconfig.Parse($"clusters: [{{name: c, cluster: {{server: \"https://a\"}}}}]\nusers: [{{name: u, user: {user}}}]\ncontexts: [{{name: x, context: {{cluster: c, user: u}}}}]\n");

    [Fact]
    public void An_impersonated_user_is_read()
    {
        Impersonation impersonation = OfUser("{token: admin-token, as: read-only, as-uid: \"42\", as-groups: [viewers], as-user-extra: {scopes: [view]}}").ToOptions("x").Impersonate!;
        Assert.Equal("read-only", impersonation.User);
        Assert.Equal("42", impersonation.Uid);
        Assert.Equal(["viewers"], impersonation.Groups!);
        Assert.Equal(["view"], impersonation.Extra!["scopes"]);
        Assert.Null(OfUser("{token: t}").ToOptions("x").Impersonate);
    }

    [Fact]
    public void An_impersonation_the_client_cannot_do_is_refused_not_dropped()
    {
        Assert.Throws<NotSupportedException>(() => OfUser("{token: t, as: jane, as-groups: [a, b]}").ToOptions("x"));
        Assert.Contains("without 'as'", Assert.Throws<InvalidOperationException>(() => OfUser("{token: t, as-groups: [a]}").ToOptions("x")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_certificate_without_its_key_is_refused()
    {
        Kubeconfig kubeconfig = Kubeconfig.Parse($"clusters: [{{name: c, cluster: {{server: \"https://a\"}}}}]\nusers: [{{name: u, user: {{client-certificate-data: {Pki.Base64(s_pki.CertificatePem)}}}}}]\ncontexts: [{{name: x, context: {{cluster: c, user: u}}}}]\n");
        Assert.Contains("no client key", Assert.Throws<InvalidOperationException>(() => kubeconfig.ToOptions("x")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Broken_yaml_names_its_file()
    {
        string path = _directory.Write("config", "clusters:\n  - &anchor {name: c}\n");
        YamlException exception = Assert.Throws<YamlException>(() => Kubeconfig.LoadFile(path));
        Assert.StartsWith(path + ":", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_exec_plugin_is_read_with_its_arguments_and_environment()
    {
        _directory.Write("bin/login", "");
        string path = _directory.Write("config", """
            clusters: [{name: c, cluster: {server: "https://a:6443"}}]
            users:
            - name: u
              user:
                exec:
                  apiVersion: client.authentication.k8s.io/v1beta1
                  command: ./bin/login
                  args: [get-token, --cluster, prod]
                  env:
                  - {name: REGION, value: eu-west-3}
                  interactiveMode: Never
                  provideClusterInfo: true
            contexts: [{name: x, context: {cluster: c, user: u}}]
            current-context: x
            """);
        ExecPlugin plugin = Assert.IsType<ExecCredentialSource>(Kubeconfig.LoadFile(path).ToOptions().Token).Plugin;
        Assert.Equal(Path.Combine(_directory.Path, "bin", "login"), plugin.Command); // against the kubeconfig's directory
        Assert.Equal(["get-token", "--cluster", "prod"], plugin.Arguments);
        Assert.Equal("eu-west-3", plugin.Environment["REGION"]);
        Assert.Equal("client.authentication.k8s.io/v1beta1", plugin.ApiVersion);
        Assert.Equal(ExecInteractiveMode.Never, plugin.InteractiveMode);
        Assert.True(plugin.ProvideClusterInfo);
    }

    [Fact]
    public void A_bare_exec_command_is_left_to_the_path()
    {
        Kubeconfig kubeconfig = Kubeconfig.Parse("clusters: [{name: c, cluster: {server: \"https://a\"}}]\nusers: [{name: u, user: {exec: {command: kubelogin, apiVersion: client.authentication.k8s.io/v1}}}]\ncontexts: [{name: x, context: {cluster: c, user: u}}]\n", _directory.Path);
        Assert.Equal("kubelogin", Assert.IsType<ExecCredentialSource>(kubeconfig.ToOptions("x").Token).Plugin.Command);
    }

    [Fact]
    public void An_access_token_never_prints_its_value()
    {
        var token = new AccessToken("very-secret", null);
        Assert.DoesNotContain("very-secret", token.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("very-secret", new KubernetesApiOptions { Server = new Uri("https://a"), Token = new StaticTokenSource("very-secret") }.ToString(), StringComparison.Ordinal);
    }
}

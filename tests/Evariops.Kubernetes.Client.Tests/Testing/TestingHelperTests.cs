using System.Net;
using Evariops.Kubernetes.Authentication;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Client.Tests.Testing;

public sealed class KubeApiErrorsTests
{
    [Fact]
    public async Task The_errors_read_as_the_fake_s()
    {
        using var server = new FakeApiServer();
        using KubernetesApi api = server.CreateClient();
        CancellationToken ct = TestContext.Current.CancellationToken;
        server.Seed(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "a", Namespace = "default" } });
        KubernetesApiException real = await Assert.ThrowsAsync<KubernetesApiException>(async () =>
            await api.CreateAsync(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "a", Namespace = "default" } }, cancellationToken: ct));
        KubernetesApiException made = KubeApiErrors.AlreadyExists(V1ConfigMap.Descriptor, "a");
        Assert.Equal(real.Status?.Message, made.Status?.Message);
        Assert.Equal(real.Status?.Reason, made.Status?.Reason);
        Assert.True(made.IsAlreadyExists);
    }

    [Fact]
    public void Each_error_answers_its_own_question()
    {
        Assert.True(KubeApiErrors.NotFound(V1Pod.Descriptor, "p").IsNotFound);
        Assert.True(KubeApiErrors.Conflict(V1Pod.Descriptor, "p").IsConflict);
        Assert.False(KubeApiErrors.AlreadyExists(V1Pod.Descriptor, "p").IsConflict);
        KubernetesApiException invalid = KubeApiErrors.Invalid(V1Pod.Descriptor, "p", ("spec.containers", "Required value"));
        Assert.True(invalid.IsInvalid);
        Assert.False(invalid.IsPatchNotApplicable);
        Assert.Equal("spec.containers", Assert.Single(invalid.Status!.Details!.Causes!).Field);
        Assert.True(KubeApiErrors.PatchNotApplicable().IsPatchNotApplicable);
        Assert.False(KubeApiErrors.PatchNotApplicable().IsInvalid);
        Assert.True(KubeApiErrors.Gone().IsGone);
        Assert.True(KubeApiErrors.Unauthorized().IsUnauthorized);
        Assert.True(KubeApiErrors.TooManyRequests(3).IsTooManyRequests);
        KubernetesApiException forbidden = KubeApiErrors.Forbidden(V1Secret.Descriptor, "list", "system:serviceaccount:ops:agent", "prod");
        Assert.True(forbidden.IsForbidden);
        Assert.Contains("cannot list resource \"secrets\" in API group \"\" in the namespace \"prod\"", forbidden.Message, StringComparison.Ordinal);
    }
}

public sealed class FakeServiceAccountTests
{
    [Fact]
    public async Task A_pod_s_connection_comes_from_it_and_follows_a_rotation()
    {
        using var account = new FakeServiceAccount("operators", "first");
        var clock = new ManualTimeProvider();
        KubernetesApiOptions options = account.Options("fd00::1", 6443);
        Assert.Equal(new Uri("https://[fd00::1]:6443"), options.Server);
        Assert.Equal("operators", options.Namespace);
        Assert.Single(options.CertificateAuthorities);
        var token = new FileTokenSource(Path.Combine(account.Directory, "token"), clock);
        Assert.Equal("first", (await token.GetTokenAsync(TestContext.Current.CancellationToken)).Value);
        account.RotateToken("second");
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal("second", (await token.GetTokenAsync(TestContext.Current.CancellationToken)).Value);
    }

    [Fact]
    public void It_goes_away_with_the_test()
    {
        string directory;
        using (var account = new FakeServiceAccount())
        {
            directory = account.Directory;
            Assert.True(Directory.Exists(directory));
        }
        Assert.False(Directory.Exists(directory));
    }
}

public sealed class TargetGuardTests
{
    private static KubernetesApiOptions To(string server) => new() { Server = new Uri(server) };

    [Theory]
    [InlineData("https://127.0.0.1:6443")]
    [InlineData("https://[::1]:6443")]
    [InlineData("https://localhost:39047")]
    [InlineData("https://fake-api-server.invalid")]
    public void Local_servers_and_the_fake_are_test_targets(string server) => TargetGuard.Check(To(server), allowedHosts: null);

    [Theory]
    [InlineData("https://10.0.0.1:6443", null)]
    [InlineData("https://k8s.prod.example:6443", "k8s.test.example")]
    [InlineData("https://k8s.prod.example:6443", "")]
    public void Any_other_server_is_refused(string server, string? allowed)
    {
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => TargetGuard.Check(To(server), allowed));
        Assert.Contains(TargetGuard.TargetsVariable, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_listed_host_is_a_test_target()
        => TargetGuard.Check(To("https://K8S.test.example:6443"), "other.example, k8s.test.example");

    [Fact]
    public void Connect_reads_the_file_it_is_given_and_checks_it()
    {
        string path = Path.Combine(Path.GetTempPath(), "evariops-guard-" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(path, "clusters: [{name: c, cluster: {server: \"https://k8s.prod.example:6443\"}}]\nusers: [{name: u, user: {token: t}}]\ncontexts: [{name: x, context: {cluster: c, user: u}}]\ncurrent-context: x\n");
        try
        {
            Assert.Throws<InvalidOperationException>(() => TargetGuard.Connect(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}

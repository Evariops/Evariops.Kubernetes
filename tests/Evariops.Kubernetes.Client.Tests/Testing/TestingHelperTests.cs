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

/// <summary>The guard's one property: a suite never picks a target nobody named (Garnet's tests, ported).</summary>
public sealed class TargetGuardTests
{
    private const string Variable = "APP_TEST_CONTEXT";
    private static readonly string[] Contexts = ["admin@turing", "kind-garnet-e2e", "oidc@tooling"];

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void No_context_named_skips_and_never_falls_back_to_the_active_one(string? requested)
    {
        TargetGuard.Decision decision = TargetGuard.Decide(false, Variable, requested, Contexts, "admin@turing", "THIS SUITE DELETES PODS.");
        Assert.Equal(TargetGuard.Verdict.Skip, decision.Verdict);
        Assert.False(decision.HasTarget);
        Assert.Null(decision.Context);
        Assert.Contains("DELETES PODS", decision.Message, StringComparison.Ordinal);
        Assert.Contains("admin@turing", decision.Message, StringComparison.Ordinal);
        Assert.Contains(Variable, decision.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => decision.Options());
    }

    [Fact]
    public void An_unknown_context_fails_loudly_and_lists_what_exists()
    {
        TargetGuard.Decision decision = TargetGuard.Decide(false, Variable, "kind-typo", Contexts, "admin@turing");
        Assert.Equal(TargetGuard.Verdict.UnknownContext, decision.Verdict);
        Assert.Contains("kind-typo", decision.Message, StringComparison.Ordinal);
        Assert.Contains("kind-garnet-e2e", decision.Message, StringComparison.Ordinal);
        Assert.Contains("Refusing to run", decision.Message, StringComparison.Ordinal);
        Assert.Equal(decision.Message, Assert.Throws<InvalidOperationException>(() => decision.Options()).Message);
    }

    [Fact]
    public void A_named_existing_context_is_the_target()
    {
        TargetGuard.Decision decision = TargetGuard.Decide(false, Variable, "kind-garnet-e2e", Contexts, "admin@turing");
        Assert.Equal(TargetGuard.Verdict.ExplicitContext, decision.Verdict);
        Assert.Equal("kind-garnet-e2e", decision.Context);
        Assert.True(decision.HasTarget);
    }

    [Fact]
    public void In_a_pod_no_variable_is_needed()
        => Assert.Equal(TargetGuard.Verdict.InCluster, TargetGuard.Decide(true, Variable, null, [], null).Verdict);

    [Fact]
    public void Without_any_kubeconfig_it_still_skips()
        => Assert.Equal(TargetGuard.Verdict.Skip, TargetGuard.Decide(false, Variable, null, [], null).Verdict);

    [Theory]
    [InlineData("https://127.0.0.1:6443")]
    [InlineData("https://[::1]:6443")]
    [InlineData("https://localhost:39047")]
    [InlineData("https://fake-api-server.invalid")]
    public void Local_servers_and_the_fake_are_local(string server)
        => TargetGuard.EnsureLocal(new KubernetesApiOptions { Server = new Uri(server) });

    [Theory]
    [InlineData("https://10.0.0.1:6443")]
    [InlineData("https://k8s.prod.example:6443")]
    public void Any_other_server_is_not(string server)
        => Assert.Throws<InvalidOperationException>(() => TargetGuard.EnsureLocal(new KubernetesApiOptions { Server = new Uri(server) }));
}

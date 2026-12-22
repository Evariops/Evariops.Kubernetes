using System.Text;
using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Allocations.Tests;

/// <summary>The coordination's budgets (annex C): what a lease renewal costs above the client's own replace.</summary>
public sealed class CoordinationAllocationTests
{
    private static readonly byte[] LeaseJson = Encoding.UTF8.GetBytes("""
        {"apiVersion":"coordination.k8s.io/v1","kind":"Lease","metadata":{"name":"operator-leader","namespace":"ops","resourceVersion":"42","creationTimestamp":"2026-12-19T10:00:00Z"},
        "spec":{"holderIdentity":"operator-0","leaseDurationSeconds":15,"acquireTime":"2026-12-19T10:00:00.000000Z","renewTime":"2026-12-19T10:00:10.000000Z","leaseTransitions":3}}
        """);

    private static KubernetesApi Client() => new(new KubernetesApiOptions
    {
        Server = new Uri("https://api.invalid"),
        Handler = new StaticHandler(LeaseJson),
        RateLimit = null,
        Token = new Authentication.StaticTokenSource("token"),
    });

    [Fact]
    public async Task A_renewal_costs_the_clients_replace_and_nothing_more()
    {
        using KubernetesApi api = Client();
        using var elector = new LeaderElector(api, new LeaderElectorOptions { LeaseName = "operator-leader", Namespace = "ops", Identity = "operator-0" });
        Assert.True(await elector.TryAcquireAsync(TestContext.Current.CancellationToken));
        V1Lease lease = (await api.GetAsync<V1Lease>("ops", "operator-leader", TestContext.Current.CancellationToken))!;

        long replace = Measure.Bytes(() => Measure.Synchronously(api.ReplaceAsync(lease)));
        long renewal = Measure.Bytes(() => Measure.Synchronously(elector.RenewAsync(CancellationToken.None)));
        long overhead = renewal - replace;

        Measure.Report($"Lease renewal: {renewal} B = replace {replace} + elector {overhead}");
        Assert.Equal(RenewOutcome.Renewed, await elector.RenewAsync(TestContext.Current.CancellationToken));
        Assert.InRange(overhead, 0, Budgets.RenewalOverhead);
    }
}

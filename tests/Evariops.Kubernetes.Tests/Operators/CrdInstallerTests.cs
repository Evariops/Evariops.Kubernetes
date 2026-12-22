using System.Net;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Operators;

/// <summary>The CRD installer against the fake API server, which serves a CRD once written (PLAN L4, F3, F5).</summary>
public sealed class CrdInstallerTests : IDisposable
{
    private const string Manager = "gadgets-operator";
    private readonly ManualTimeProvider _time = new();
    private readonly FakeApiServer _server;
    private readonly KubernetesApi _api;

    public CrdInstallerTests()
    {
        _server = new FakeApiServer(_time) { BookmarkInterval = null };
        _api = _server.CreateClient(o => o with { ReadRetries = 0 });
    }

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static V1CustomResourceDefinition Definition() => SimdJsonSerializer.Deserialize<V1CustomResourceDefinition>("""
        {
          "apiVersion": "apiextensions.k8s.io/v1",
          "kind": "CustomResourceDefinition",
          "metadata": { "name": "gadgets.tests.evariops.io" },
          "spec": {
            "group": "tests.evariops.io",
            "scope": "Namespaced",
            "names": { "kind": "Gadget", "plural": "gadgets", "singular": "gadget", "listKind": "GadgetList" },
            "versions": [ {
              "name": "v1", "served": true, "storage": true,
              "subresources": { "status": {} },
              "schema": { "openAPIV3Schema": { "type": "object", "x-kubernetes-preserve-unknown-fields": true } }
            } ]
          }
        }
        """u8)!;

    private int Applies() => _server.Writes.Count(w => w.Resource == "customresourcedefinitions" && w.Verb == "apply" && w.FieldManager == Manager);

    private CrdInstaller Installer(FakeLeadership? leadership = null)
        => new(_api, [Definition()], new CrdInstallerOptions { FieldManager = Manager }, leadership);

    private static async Task Eventually(Func<bool> condition, string what)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10, Ct);
        }
        Assert.True(condition(), what);
    }

    /// <summary>
    /// Moves the clock by steps until the condition holds: the installer's waits are relative to when it arms them, and a
    /// timer the client arms for a request may be the one a single probe sees.
    /// </summary>
    private async Task AdvanceUntil(Func<bool> condition, string what)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(10, Ct);
        }
        Assert.True(condition(), what);
    }

    [Fact]
    public async Task A_single_process_applies_waits_for_the_crd_to_be_served_and_opens_its_gate()
    {
        CrdInstaller installer = Installer();
        Assert.False(installer.Gate.IsOpen);

        await installer.RunAsync(Ct);

        Assert.True(installer.Gate.IsOpen);
        Assert.Equal(1, Applies());
        // Served: an object of the new resource is written and read.
        await _api.CreateAsync(Gadget.Of("shop", "a"), cancellationToken: Ct);
        Assert.NotNull(await _api.GetAsync<Gadget>("shop", "a", Ct));
    }

    [Fact]
    public async Task A_follower_waits_for_the_crd_without_applying_and_each_new_leadership_applies()
    {
        var leadership = new FakeLeadership(_time);
        CrdInstaller installer = Installer(leadership);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = installer.RunAsync(stop.Token);

        // No CRD, not leading: nothing applied, the gate closed, the installer looking again.
        await Eventually(() => _time.ArmedTimers > 0, "a retry armed");
        Assert.Equal(0, Applies());
        Assert.False(installer.Gate.IsOpen);

        // Another leader installs it: the follower's gate opens, its informers can warm up.
        await _api.CreateAsync(Definition(), cancellationToken: Ct);
        await AdvanceUntil(() => installer.Gate.IsOpen, "the gate open once served");
        Assert.Equal(0, Applies());

        leadership.Grant();
        await Eventually(() => Applies() == 1, "applied by the new leader");
        leadership.Revoke();
        leadership.Grant();
        await Eventually(() => Applies() == 2, "applied again by the next leadership");

        await stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task A_refused_apply_is_tried_again_and_another_owner_is_left_alone()
    {
        CrdInstaller installer = Installer();
        _server.Inject(FakeFault.Respond(HttpStatusCode.Forbidden, "PATCH", "customresourcedefinitions"));
        Task run = installer.RunAsync(Ct);

        await Eventually(() => _time.ArmedTimers > 0, "a retry armed");
        Assert.False(installer.Gate.IsOpen);
        await AdvanceUntil(() => run.IsCompleted, "applied at the next try");
        await run;
        Assert.True(installer.Gate.IsOpen);

        // Fields another manager owns, without force: reported, left as they are, the gate opened all the same.
        CrdInstaller second = Installer();
        _server.Inject(FakeFault.Respond(HttpStatusCode.Conflict, "PATCH", "customresourcedefinitions"));
        await second.RunAsync(Ct);
        Assert.True(second.Gate.IsOpen);
    }

    [Fact]
    public async Task A_leadership_taken_between_two_reads_is_not_missed()
    {
        // Fifty handovers, as fast as the installer turns: each term must be applied, or the CRD of a new version waits
        // for the leadership after it.
        var leadership = new FakeLeadership(_time);
        CrdInstaller installer = Installer(leadership);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        leadership.Grant();
        Task run = installer.RunAsync(stop.Token);
        await Eventually(() => Applies() == 1, "applied by the first leader");
        for (int i = 2; i <= 50; i++)
        {
            leadership.Grant();
            await Eventually(() => Applies() >= i, $"applied by the leadership {i}");
        }
        await stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task A_role_without_the_right_is_said_as_a_warning_from_the_first_refusal()
    {
        var log = new CapturedLog();
        using KubernetesApi api = _server.CreateClient(o => o with { ReadRetries = 0, Log = log });
        var installer = new CrdInstaller(api, [Definition()], new CrdInstallerOptions { FieldManager = Manager });
        for (int i = 0; i < 3; i++)
        {
            _server.Inject(FakeFault.Respond(HttpStatusCode.Forbidden, "PATCH", "customresourcedefinitions"));
        }
        Task run = installer.RunAsync(Ct);
        await AdvanceUntil(() => run.IsCompleted, "applied once allowed");

        // Once a minute at most: the next refusals are debug lines.
        Assert.Single(log.Lines, line => line.Level == Diagnostics.KubernetesLogLevel.Warning && line.Message.Contains("could not be applied (403", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_invalid_crd_is_thrown_not_tried_forever()
    {
        _server.Inject(FakeFault.Respond(HttpStatusCode.UnprocessableEntity, "PATCH", "customresourcedefinitions"));

        var exception = await Assert.ThrowsAsync<KubernetesApiException>(() => Installer().RunAsync(Ct));
        Assert.True(exception.IsInvalid);
    }
}

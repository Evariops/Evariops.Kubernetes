using Evariops.Kubernetes.Hosting;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Evariops.Kubernetes.Contract.Tests;

/// <summary>
/// The boundary of PLAN §3.1, checked (T3): two operators in one process, of two groups and two namespaces, each with its
/// CRD installed, its lease, its finalizer, its Events, its child and its status, against the fake and against each real
/// API server. Everything they wrote carries only names one of them declared, and none of the other's: the fake's log
/// of writes, and the objects the API server holds.
/// </summary>
public sealed class BoundaryTests(ApiServers servers)
{
    private const string Tester = "boundary-test";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Targets()
    {
        var targets = new TheoryData<string> { "fake" };
        foreach (string version in ApiServers.Versions)
        {
            targets.Add(version);
        }
        return targets;
    }

    /// <summary>What one operator is called, and where it writes.</summary>
    public sealed record Names(string Domain, string Namespace)
    {
        public string FieldManager => Domain.Split('.')[0] + "-operator";

        public string Lease => FieldManager + "-leader";

        public BoundaryNames Declared(string crd) => new()
        {
            Application = FieldManager,
            Namespaces = [Namespace],
            Domains = [Domain],
            // The test's own writes (the resources it creates) are under its manager.
            FieldManagers = [FieldManager, Tester],
            ClusterObjects = [crd, Namespace],
        };
    }

    /// <summary>Writes a child, a status and an Event; a finalizer that records one more Event.</summary>
    public sealed class Writer<T>(KubernetesApi api, EventRecorder events, Names names) : IEntityController<T>, IEntityFinalizer<T>
        where T : CustomResource<BoundarySpec, BoundaryStatus>, IKubernetesResource<T>, new()
    {
        private readonly StatusWriter<T> _status = new(api, new StatusWriterOptions { FieldManager = names.FieldManager });

        public string Identifier => names.Domain + "/cleanup";

        public async ValueTask<ReconcileResult> ReconcileAsync(T entity, ReconcileContext context)
        {
            V1ObjectMeta metadata = entity.Metadata!;
            await context.Api.ApplyAsync(new V1ConfigMap
            {
                Metadata = new V1ObjectMeta
                {
                    Name = metadata.Name + "-child",
                    Namespace = metadata.Namespace,
                    Labels = new() { [names.Domain + "/part"] = "child" },
                    Annotations = new() { [names.Domain + "/source"] = metadata.Name! },
                    OwnerReferences = [OwnerReferences.ControllerReferenceTo(entity)],
                },
                Data = new() { ["message"] = entity.Spec?.Message ?? "" },
            }, names.FieldManager, force: true, cancellationToken: context.CancellationToken);
            T written = new()
            {
                Metadata = metadata,
                Spec = entity.Spec,
                Status = new BoundaryStatus { Phase = "Written", ObservedGeneration = metadata.Generation },
            };
            await _status.WriteAsync(entity, written, context.CancellationToken);
            events.Normal(entity, "Written", "The child is written.");
            return ReconcileResult.Done;
        }

        public ValueTask<ReconcileResult> FinalizeAsync(T entity, ReconcileContext context)
        {
            events.Normal(entity, "Finalized", "Nothing left to clean.");
            return new(ReconcileResult.Done);
        }
    }

    private static async Task<WebApplication> StartAsync<T>(KubernetesApiOptions connection, Names names)
        where T : CustomResource<BoundarySpec, BoundaryStatus>, IKubernetesResource<T>, new()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = ["--hostBuilder:reloadConfigOnChange=false"] });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        // As an application connects: the operator's field manager becomes the client's.
        builder.Services.AddKubernetes(_ => connection);
        builder.Services.AddSingleton(names);
        builder.Services.AddOperator(o => o
                .FieldManager(names.FieldManager)
                .LeaderElection(names.Lease, names.Namespace)
                .InstallCrds([T.Descriptor.Group == "alpha.boundary.test" ? Alpha.CustomResourceDefinition() : Beta.CustomResourceDefinition()])
                .Events(names.Domain + "/operator"))
            .AddController<T, Writer<T>>(o => o with
            {
                Watch = new InformerOptions { Namespace = names.Namespace },
                PauseAnnotation = names.Domain + "/paused",
                PausedCondition = "Paused",
            })
            .Owns<V1ConfigMap>(new OwnsOptions { Watch = new InformerOptions { Namespace = names.Namespace } });
        WebApplication app = builder.Build();
        app.MapOperatorEndpoints();
        await app.StartAsync(Ct);
        return app;
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Targets))]
    public async Task Two_operators_in_one_process_write_only_the_names_they_declared(string target)
    {
        string suffix = Guid.NewGuid().ToString("N")[..8];
        var alpha = new Names("alpha.boundary.test", "alpha-" + suffix);
        var beta = new Names("beta.boundary.test", "beta-" + suffix);
        FakeApiServer? fake = target == "fake" ? new FakeApiServer() : null;
        KubernetesApiOptions connection = target == "fake" ? Options(fake!) : servers[target].Options;

        using var api = new KubernetesApi(connection);
        var asTester = new WriteOptions { FieldManager = Tester };
        foreach (string ns in (string[])[alpha.Namespace, beta.Namespace])
        {
            await api.CreateAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = ns } }, asTester, Ct);
        }
        WebApplication alphaHost = await StartAsync<Alpha>(connection, alpha);
        WebApplication betaHost = await StartAsync<Beta>(connection, beta);
        try
        {
            await api.WaitForCrdEstablishedAsync("alphas.alpha.boundary.test", TimeSpan.FromSeconds(30), Ct);
            await api.WaitForCrdEstablishedAsync("betas.beta.boundary.test", TimeSpan.FromSeconds(30), Ct);
            await CreateAsync(api, new Alpha { Metadata = new V1ObjectMeta { Name = "a", Namespace = alpha.Namespace }, Spec = new BoundarySpec { Message = "hello" } }, asTester);
            await CreateAsync(api, new Beta { Metadata = new V1ObjectMeta { Name = "b", Namespace = beta.Namespace }, Spec = new BoundarySpec { Message = "hello" } }, asTester);
            await api.WaitForAsync<Alpha>(alpha.Namespace, "a", a => a?.Status?.Phase == "Written", TimeSpan.FromSeconds(30), "alpha written", Ct);
            await api.WaitForAsync<Beta>(beta.Namespace, "b", b => b?.Status?.Phase == "Written", TimeSpan.FromSeconds(30), "beta written", Ct);

            // The finalizer's path, and the Events written meanwhile.
            await api.DeleteAsync<Alpha>(alpha.Namespace, "a", cancellationToken: Ct);
            await api.WaitForDeletionAsync<Alpha>(alpha.Namespace, "a", TimeSpan.FromSeconds(30), Ct);
            for (int i = 0; i < 300 && (await api.ListAsync<Eventsv1Event>(alpha.Namespace, cancellationToken: Ct)).Items.Count < 2; i++)
            {
                await Task.Delay(100, Ct);
            }
        }
        finally
        {
            await alphaHost.StopAsync(CancellationToken.None);
            await betaHost.StopAsync(CancellationToken.None);
            await alphaHost.DisposeAsync();
            await betaHost.DisposeAsync();
        }

        BoundaryNames[] declared = [alpha.Declared("alphas.alpha.boundary.test"), beta.Declared("betas.beta.boundary.test")];
        var objects = new List<IKubernetesObject>();
        foreach (Names names in (Names[])[alpha, beta])
        {
            objects.AddRange((await api.ListAllAsync<Alpha>(names.Namespace, cancellationToken: Ct)).Items);
            objects.AddRange((await api.ListAllAsync<Beta>(names.Namespace, cancellationToken: Ct)).Items);
            objects.AddRange((await api.ListAllAsync<V1ConfigMap>(names.Namespace, cancellationToken: Ct)).Items);
            objects.AddRange((await api.ListAllAsync<V1Lease>(names.Namespace, cancellationToken: Ct)).Items);
            objects.AddRange((await api.ListAllAsync<Eventsv1Event>(names.Namespace, cancellationToken: Ct)).Items);
        }
        objects.Add((await api.GetAsync<V1CustomResourceDefinition>(null, "alphas.alpha.boundary.test", Ct))!);
        objects.Add((await api.GetAsync<V1CustomResourceDefinition>(null, "betas.beta.boundary.test", Ct))!);

        // Each operator wrote: its lease, its child, its status, its Events.
        Assert.Contains(objects, o => o is V1Lease { Metadata.Name: "alpha-operator-leader" });
        Assert.Contains(objects, o => o is V1ConfigMap { Metadata.Name: "b-child" });
        Assert.Contains(objects, o => o is Eventsv1Event { ReportingController: "alpha.boundary.test/operator", Reason: "Finalized" });
        IReadOnlyList<string> crossed = BoundaryAudit.Objects(objects, declared);
        Assert.True(crossed.Count == 0, "Objects outside the boundary:\n" + string.Join("\n", crossed));
        if (fake is not null)
        {
            IReadOnlyList<string> written = BoundaryAudit.Writes(fake.Writes, declared);
            Assert.True(written.Count == 0, "Writes outside the boundary:\n" + string.Join("\n", written));
            fake.Dispose();
        }
    }

    private static KubernetesApiOptions Options(FakeApiServer fake)
    {
        using KubernetesApi client = fake.CreateClient();
        return client.Options;
    }

    // A CRD just established may not be served by every handler yet: the first creations can be 404s.
    private static async Task CreateAsync<T>(KubernetesApi api, T resource, WriteOptions options) where T : class, IKubernetesResource<T>
    {
        for (int i = 0; ; i++)
        {
            try
            {
                await api.CreateAsync(resource, options, Ct);
                return;
            }
            catch (KubernetesApiException e) when (e.IsNotFound && i < 50)
            {
                await Task.Delay(100, Ct);
            }
        }
    }
}

using System.Net;
using System.Text;
using Evariops.Kubernetes.Certificates;
using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;
using Evariops.Kubernetes.Tests.Operators;

namespace Evariops.Kubernetes.Tests.Resilience;

/// <summary>
/// Every loop that runs behind an operator, before every way a request fails. The loop must not end, which would stop
/// the process, nor spin, and must do its work once the fault is over. A loop added to the library is added to one of the
/// classes below, which run side by side.
/// </summary>
public abstract class FaultMatrix : IDisposable
{
    /// <summary>The faults of a run, one per request: a few, so that a loop that gives up at the first is caught.</summary>
    private protected const int Repeats = 3;

    public enum Fault
    {
        /// <summary>The API server never answers.</summary>
        Timeout,

        /// <summary>The connection is refused, or lost before the request arrives.</summary>
        Refused,

        /// <summary>The request lands, its answer does not.</summary>
        LostAnswer,

        /// <summary>A right missing for a while: a role applied after the deployment.</summary>
        Forbidden,

        /// <summary>The API server fails.</summary>
        ServerError,

        /// <summary>The answer is cut half-way.</summary>
        CutBody,

        /// <summary>The answer stops half-way.</summary>
        StalledBody,
    }

    private protected readonly FakeApiServer _server = new() { BookmarkInterval = null };
    private protected readonly CapturedLog _log = new();
    private protected readonly KubernetesApi _api;

    protected FaultMatrix()
    {
        _server.Register<Gadget>();
        _api = _server.CreateClient(o => o with
        {
            TimeProvider = TimeProvider.System,
            RequestTimeout = TimeSpan.FromMilliseconds(100),
            ReadRetries = 0,
            RateLimit = null,
            Log = _log,
        });
    }

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
        GC.SuppressFinalize(this);
    }

    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected void Inject(Fault fault, string? method, string? resource, int times = Repeats)
    {
        for (int i = 0; i < times; i++)
        {
            _server.Inject(fault switch
            {
                Fault.Timeout => FakeFault.Hang(method, resource),
                Fault.Refused => FakeFault.LoseRequest(method, resource),
                Fault.LostAnswer => FakeFault.LoseResponse(method, resource),
                Fault.Forbidden => FakeFault.Respond(HttpStatusCode.Forbidden, method, resource),
                Fault.ServerError => FakeFault.Respond(HttpStatusCode.InternalServerError, method, resource),
                Fault.CutBody => FakeFault.CutResponse(method, resource),
                _ => FakeFault.StallResponse(method, resource),
            });
        }
    }

    /// <summary>The loop runs, the faults pass, the work is done; then it stops when asked, without an exception.</summary>
    private protected async Task SurvivesAsync(Func<CancellationToken, Task> loop, Func<ValueTask<bool>> done, int mostRequests = 200)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task run = loop(stop.Token);
        long deadline = Environment.TickCount64 + 20_000;
        bool worked = false;
        while (!worked && !run.IsFaulted && Environment.TickCount64 < deadline)
        {
            await Task.Delay(10, Ct);
            worked = _server.PendingFaults == 0 && await done();
        }
        Assert.False(run.IsFaulted, "the loop ended: " + run.Exception);
        Assert.True(worked, "the work is not done; the log: " + string.Join(" | ", _log.Lines.Select(l => l.Message)));
        Assert.InRange(_server.Accesses.Count, 0, mostRequests);
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    /// <summary>A client on a clock that runs twenty times faster, for a loop whose delays are of seconds: its deadline of 2 s is the others' 100 ms.</summary>
    private protected KubernetesApi Hurried()
        => _server.CreateClient(o => o with
        {
            TimeProvider = new HurriedClock(20),
            RequestTimeout = TimeSpan.FromSeconds(2),
            ReadRetries = 0,
            RateLimit = null,
            Log = _log,
        });

    private protected static FakeLeadership Leading()
    {
        var leadership = new FakeLeadership();
        leadership.Grant();
        return leadership;
    }

    /// <summary>Every fault, so that a loop's test cannot leave one out.</summary>
    public static TheoryData<Fault> Faults => [.. Enum.GetValues<Fault>()];
}

/// <summary>The lease, the epoch and the heartbeat before every fault.</summary>
public sealed class CoordinationFaultTests : FaultMatrix
{
    [Theory]
    [MemberData(nameof(Faults))]
    public async Task The_elector_as_it_takes_and_renews_its_lease(Fault fault)
    {
        using var elector = new LeaderElector(_api, new LeaderElectorOptions
        {
            LeaseName = "matrix",
            Namespace = "ops",
            Identity = "a",
            LeaseDuration = TimeSpan.FromSeconds(10),
            RetryPeriod = TimeSpan.FromMilliseconds(100),
            ClockSkewMargin = TimeSpan.FromMilliseconds(200),
            ExitDelay = TimeSpan.Zero,
        });
        Inject(fault, null, "leases");
        int renewals = -1;
        await SurvivesAsync(elector.RunAsync, () =>
        {
            int updates = _server.Writes.Count(w => w is { Resource: "leases", Verb: "update" });
            if (renewals < 0 && elector.IsLeader)
            {
                // Now its renewals: three fail, the leadership stands, the next ones land.
                Inject(fault, "PUT", "leases");
                renewals = updates + Repeats;
                return new(false);
            }
            return new(elector.IsLeader && renewals >= 0 && updates > renewals + 1);
        });
        Assert.Equal("stopped", elector.EndReason);
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public async Task The_execution_epoch(Fault fault)
    {
        var epoch = new ExecutionEpoch(_api, Leading(), new ExecutionEpochOptions
        {
            Namespace = "ops",
            Identity = "pod-a",
            LeasePrefix = "epoch-",
            LabelKey = "tests.evariops.io/epoch",
            TermAnnotation = "tests.evariops.io/term",
            RenewInterval = TimeSpan.FromMilliseconds(20),
        });
        Inject(fault, null, "leases");
        await SurvivesAsync(epoch.RunAsync, () => new(epoch.IsEstablished && _server.Writes.Count(w => w.Name == epoch.LeaseName) > Repeats), mostRequests: 1000);
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public async Task The_heartbeat(Fault fault)
    {
        var options = new LeaseHeartbeatOptions { Namespace = "ops", LeaseName = "node", Holder = "agent" };
        await new LeaseHeartbeat(_api, options).BeatAsync(Ct); // no fault yet, and a first call may take longer than the bound below
        var heartbeat = new LeaseHeartbeat(_api, new LeaseHeartbeatOptions { Namespace = "ops", LeaseName = "node", Holder = "agent", CallTimeout = TimeSpan.FromMilliseconds(100) });
        string? before = _server.Get<V1Lease>("ops", "node")!.Metadata!.ResourceVersion;
        Inject(fault, "PATCH", "leases");
        await SurvivesAsync(stop => heartbeat.RunAsync(TimeSpan.FromMilliseconds(20), stop),
            () => new(_server.Get<V1Lease>("ops", "node")!.Metadata!.ResourceVersion != before), mostRequests: 1000);
    }
}

/// <summary>The watch, the reconciliations and the Events before every fault.</summary>
public sealed class OperatorFaultTests : FaultMatrix
{
    [Theory]
    [MemberData(nameof(Faults))]
    public async Task The_informer_as_it_lists_and_as_it_watches(Fault fault)
    {
        // Its delays are of seconds: on a clock that runs twenty times faster, its deadline of 2 s is the others' 100 ms.
        using KubernetesApi api = Hurried();
        await _api.CreateAsync(Gadget.Of("shop", "a"), cancellationToken: Ct);
        Inject(fault, "GET", "gadgets");
        await using ResourceInformer<Gadget> informer = api.Informer<Gadget>(new InformerOptions { Namespace = "shop", ListMode = InformerListMode.Paginated });
        await SurvivesAsync(Idle, () => new(informer.TryGet("shop", "a", out _) && informer.IsWatching));

        // And once it watches: each request it makes again meets one of the faults.
        Inject(fault, "GET", "gadgets");
        for (int i = 0; i < 2000 && _server.PendingFaults > 0; i++)
        {
            _server.BreakWatches();
            await Task.Delay(5, Ct);
        }
        await _api.CreateAsync(Gadget.Of("shop", "b"), cancellationToken: Ct);
        await SurvivesAsync(Idle, () => new(informer.TryGet("shop", "b", out _)));

        static async Task Idle(CancellationToken stop) => await Task.Delay(Timeout.InfiniteTimeSpan, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>A controller as operators write them: a finalizer, a status, a cleanup.</summary>
    private sealed class Whole(KubernetesApi api) : IEntityController<Gadget>, IEntityFinalizer<Gadget>
    {
        private readonly StatusWriter<Gadget> _status = new(api);

        public string Identifier => "tests.evariops.io/whole";

        public async ValueTask<ReconcileResult> ReconcileAsync(Gadget entity, ReconcileContext context)
        {
            Gadget next = entity.DeepCopy();
            next.Status = new GadgetStatus { Phase = "size " + entity.Spec!.Size };
            return (await _status.WriteAsync(entity, next, context.CancellationToken)).Outcome == StatusWrite.Conflict
                ? ReconcileResult.Failure("the status changed meanwhile")
                : ReconcileResult.Done;
        }

        public ValueTask<ReconcileResult> FinalizeAsync(Gadget entity, ReconcileContext context) => new(ReconcileResult.Done);
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public async Task The_entity_runtime_from_the_finalizer_to_the_cleanup(Fault fault)
    {
        // Its backoff is of seconds, like the informer's.
        using KubernetesApi api = Hurried();
        var controller = new Whole(api);
        await using var runtime = new EntityRuntime<Gadget>(api, controller, controller, options: new EntityRuntimeOptions { Watch = new InformerOptions { Namespace = "shop" } });
        await _api.CreateAsync(Gadget.Of("shop", "a"), cancellationToken: Ct);
        // A write that lands though its answer is lost is not sent again: one fault for each, not three.
        int times = fault is Fault.LostAnswer or Fault.CutBody or Fault.StalledBody ? 1 : Repeats;
        Inject(fault, "PATCH", "gadgets", times); // the finalizer, then the status
        bool deleted = false;
        await SurvivesAsync(runtime.RunAsync, async () =>
        {
            Gadget? stored = _server.Get<Gadget>("shop", "a");
            if (!deleted && stored?.Status?.Phase == "size 1")
            {
                Inject(fault, "PATCH", "gadgets", times); // the finalizer removed
                deleted = await _api.DeleteAsync<Gadget>("shop", "a", cancellationToken: Ct);
                return false;
            }
            return deleted && stored is null;
        });
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public async Task The_event_recorder(Fault fault)
    {
        Gadget gadget = await _api.CreateAsync(Gadget.Of("shop", "a"), cancellationToken: Ct);
        var recorder = new EventRecorder(_api, new EventRecorderOptions { ReportingController = "tests.evariops.io/operator" });
        for (int i = 0; i < Repeats; i++)
        {
            recorder.Warning(gadget, "Refused" + i, "lost, and nothing more than that");
        }
        Inject(fault, "POST", "events");
        // An Event is not tried again: those of the faults are lost or not, the one after them is written.
        await SurvivesAsync(recorder.RunAsync, async () =>
        {
            recorder.Normal(gadget, "Recovered", "written");
            return (await _api.ListAsync<Eventsv1Event>("shop", cancellationToken: Ct)).Items.Exists(e => e.Reason == "Recovered");
        });
        Assert.Contains(_log.Lines, line => line.Level == Diagnostics.KubernetesLogLevel.Warning && line.Message.Contains("could not be written", StringComparison.Ordinal));
    }
}

/// <summary>What an operator installs or asks for as it starts, before every fault.</summary>
public sealed class InstallationFaultTests : FaultMatrix
{
    [Theory]
    [MemberData(nameof(Faults))]
    public async Task The_crd_installer_as_it_applies(Fault fault)
    {
        var installer = new CrdInstaller(_api, [Definition()], new CrdInstallerOptions { FieldManager = "tests", RetryDelay = TimeSpan.FromMilliseconds(20) }, Leading());
        Inject(fault, "PATCH", "customresourcedefinitions");
        await SurvivesAsync(installer.RunAsync, () => new(installer.Gate.IsOpen));
        Assert.Contains(_log.Lines, line => line.Level == Diagnostics.KubernetesLogLevel.Warning);
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public async Task The_crd_installer_as_it_waits(Fault fault)
    {
        var installer = new CrdInstaller(_api, [Definition()], new CrdInstallerOptions { FieldManager = "tests", RetryDelay = TimeSpan.FromMilliseconds(20) }, Leading());
        Inject(fault, "GET", "customresourcedefinitions");
        await SurvivesAsync(installer.RunAsync, () => new(installer.Gate.IsOpen));
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public async Task The_certificate_requester(Fault fault)
    {
        using var authority = CertificateAuthority.Create("CN=ca", TimeSpan.FromDays(1), TimeProvider.System.GetUtcNow());
        using var requester = new CertificateRequester(_api, new CertificateRequesterOptions
        {
            SignerName = "tests.evariops.io/agents",
            Name = "agent",
            Subject = "CN=agent",
            RetryAfter = TimeSpan.FromMilliseconds(20),
        });
        Inject(fault, null, "certificatesigningrequests");
        await SurvivesAsync(requester.RunAsync, async () =>
        {
            // The signer, as a hand that signs what it finds.
            if (await _api.GetAsync<V1CertificateSigningRequest>(null, "agent", Ct) is { } asked && asked.Status?.Certificate is null)
            {
                string pem = authority.Sign(Encoding.ASCII.GetString(asked.Spec!.Request!), TimeSpan.FromHours(1), TimeProvider.System.GetUtcNow());
                asked.Status = new V1CertificateSigningRequestStatus { Certificate = Encoding.ASCII.GetBytes(pem) };
                try
                {
                    await _api.ReplaceStatusAsync(asked, cancellationToken: Ct);
                }
                catch (KubernetesApiException exception) when (exception.IsConflict || exception.IsNotFound)
                {
                    // Asked again meanwhile, under another key.
                }
            }
            return requester.Current is not null;
        }, mostRequests: 600);
    }

    private static V1CustomResourceDefinition Definition() => new()
    {
        ApiVersion = "apiextensions.k8s.io/v1",
        Kind = "CustomResourceDefinition",
        Metadata = new V1ObjectMeta { Name = "gadgets.tests.evariops.io" },
        Spec = new V1CustomResourceDefinitionSpec
        {
            Group = "tests.evariops.io",
            Scope = "Namespaced",
            Names = new V1CustomResourceDefinitionNames { Kind = "Gadget", Plural = "gadgets", Singular = "gadget", ListKind = "GadgetList" },
            Versions = [new V1CustomResourceDefinitionVersion { Name = "v1", Served = true, Storage = true }],
        },
    };
}

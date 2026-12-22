using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Manifests;
using Evariops.Kubernetes.Operators;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Evariops.Kubernetes.Hosting;

/// <summary>What the host, the endpoints and the generate verb share about the operator.</summary>
internal sealed class OperatorState(OperatorOptions options)
{
    public OperatorOptions Options { get; } = options;

    public RbacRules Rbac { get; } = new();

    public List<PartRegistration> Parts { get; } = [];

    public List<WebhookRegistration> Webhooks { get; } = [];

    public IReadOnlyList<OperatorPart> Running { get; set; } = [];

    public IProbe? ApiServer { get; set; }

    /// <summary>Set when the application stops, or lost its leadership: the readiness falls first.</summary>
    public bool Stopping { get; set; }

    /// <summary>The requests in flight that only the leader answers (<c>RequireLeader</c>): work done under the leadership, as a pass is.</summary>
    public int LeaderRequests => Volatile.Read(ref _leaderRequests);

    private int _leaderRequests;

    public void EnterLeaderRequest() => Interlocked.Increment(ref _leaderRequests);

    public void ExitLeaderRequest() => Interlocked.Decrement(ref _leaderRequests);

    /// <summary>How the process exits by force; replaced in tests.</summary>
    public Action<int> Exit { get; set; } = Environment.Exit;

    /// <summary>
    /// The exit code of the process (<c>RunOperatorAsync</c>): 0 when it was asked to stop, 1 when a part ended on its own,
    /// 3 when the leadership was lost. The pod shows why its container stopped: Completed, or Error and its code.
    /// </summary>
    public int ExitCode { get; set; }

    public const int PartEndedCode = 1;

    public const int LeadershipLostCode = 3;

    public bool InstalledCrd(ResourceDescriptor descriptor)
    {
        foreach (Models.V1CustomResourceDefinition crd in Options.Crds ?? [])
        {
            if (crd.Spec?.Group == descriptor.Group && crd.Spec.Names?.Plural == descriptor.Plural)
            {
                return true;
            }
        }
        return false;
    }
}

/// <summary>A webhook declared on the builder: served by MapOperatorEndpoints, written by generate.</summary>
internal sealed record WebhookRegistration(bool Mutating, ResourceDescriptor Descriptor, WebhookOptions Options,
    Func<Microsoft.AspNetCore.Routing.IEndpointRouteBuilder, string, Microsoft.AspNetCore.Builder.IEndpointConventionBuilder> Map)
{
    public string Path => Options.Path ?? OperatorWebhooks.DefaultPath(Mutating, Descriptor);

    public WebhookManifest Manifest() => new(Mutating, Path, Descriptor.Group, Descriptor.Version, Descriptor.Plural)
    {
        Operations = [.. Operations()],
        FailurePolicy = Options.FailurePolicy,
        TimeoutSeconds = Options.TimeoutSeconds,
    };

    private IEnumerable<string> Operations()
    {
        foreach (Admission.AdmissionOperation operation in Options.Operations)
        {
            yield return operation switch
            {
                Admission.AdmissionOperation.Create => "CREATE",
                Admission.AdmissionOperation.Update => "UPDATE",
                Admission.AdmissionOperation.Delete => "DELETE",
                _ => "CONNECT",
            };
        }
    }
}

/// <summary>A part of the operator the host runs: a runtime, an informer, a leader-scoped service…</summary>
internal abstract class OperatorPart
{
    public abstract string Name { get; }

    /// <summary>Whether the part may finish before the application stops without stopping it.</summary>
    public virtual bool MayComplete => false;

    /// <summary>
    /// Whether the part acts under the leadership: it must have stopped before another process may lead, or the process
    /// exits by force.
    /// </summary>
    public virtual bool ActsAsLeader => false;

    public virtual IProbe? Liveness => null;

    public virtual IProbe? Readiness => null;

    public abstract Task RunAsync(CancellationToken cancellationToken);

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal abstract class PartRegistration
{
    public abstract OperatorPart Create(IServiceProvider services, OperatorState state);
}

internal static class RegistrationServices
{
    /// <summary>
    /// The service of one registration: the part finds its own by its key, and the application by its type, so that a
    /// type registered twice (one per namespace) is two services rather than the first one twice.
    /// </summary>
    public static void AddOwn<TService>(this IServiceCollection services, PartRegistration registration, Func<IServiceProvider, TService> create)
        where TService : class
    {
        services.AddKeyedSingleton(registration, (sp, _) => create(sp));
        services.AddSingleton(sp => sp.GetRequiredKeyedService<TService>(registration));
    }
}

internal abstract class RuntimeRegistration : PartRegistration
{
    public abstract void Owns<TChild>(OwnsOptions? options, ResourceChangeFilter<TChild>? matters) where TChild : class, IKubernetesResource<TChild>;
}

internal sealed class RuntimeRegistration<T> : RuntimeRegistration
    where T : class, IKubernetesResource<T>
{
    private readonly List<Action<EntityRuntime<T>>> _owned = [];

    public override void Owns<TChild>(OwnsOptions? options, ResourceChangeFilter<TChild>? matters) => _owned.Add(runtime => runtime.Owns(options, matters));

    /// <summary>Gives a new runtime its owned resources, declared after its registration.</summary>
    public void Own(EntityRuntime<T> runtime)
    {
        foreach (Action<EntityRuntime<T>> owned in _owned)
        {
            owned(runtime);
        }
    }

    public override OperatorPart Create(IServiceProvider services, OperatorState state)
        => new RuntimePart<T>(services.GetRequiredKeyedService<EntityRuntime<T>>(this));
}

internal sealed class RuntimePart<T>(EntityRuntime<T> runtime) : OperatorPart
    where T : class, IKubernetesResource<T>
{
    public override string Name => "runtime of " + T.Descriptor.Kind;

    public override IProbe Liveness { get; } = runtime.LivenessProbe();

    public override IProbe Readiness { get; } = runtime.ReadinessProbe();

    public override bool ActsAsLeader => true;

    public override Task RunAsync(CancellationToken cancellationToken) => runtime.RunAsync(cancellationToken);

    public override ValueTask DisposeAsync() => runtime.DisposeAsync();
}

internal sealed class ReconcilerRegistration<TReconciler> : PartRegistration
    where TReconciler : class, IReconciler
{
    public override OperatorPart Create(IServiceProvider services, OperatorState state) => new ReconcilerPart(services.GetRequiredKeyedService<TReconciler>(this));
}

internal sealed class ReconcilerPart(IReconciler reconciler) : OperatorPart
{
    public override string Name => "reconciler " + reconciler.Name;

    public override IProbe Liveness { get; } = reconciler.LivenessProbe();

    public override bool ActsAsLeader => true;

    public override Task RunAsync(CancellationToken cancellationToken) => reconciler.RunAsync(cancellationToken);
}

internal sealed class InformerRegistration<T> : PartRegistration
    where T : class, IKubernetesResource<T>
{
    public override OperatorPart Create(IServiceProvider services, OperatorState state)
        => new InformerPart<T>(services.GetRequiredKeyedService<ResourceInformer<T>>(this), services.GetRequiredService<KubernetesApi>().Options.TimeProvider);
}

internal sealed class InformerPart<T>(ResourceInformer<T> informer, TimeProvider time) : OperatorPart
    where T : class, IKubernetesResource<T>
{
    public override string Name => "informer of " + T.Descriptor.Kind;

    public override IProbe Readiness { get; } = Probes.Informer(T.Descriptor.Kind.ToLowerInvariant() + "-informer", () => informer, time: time);

    // The informer runs by itself, and says in its readiness when its resource is not there; the part keeps it in the
    // host's life.
    public override Task RunAsync(CancellationToken cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, time, cancellationToken);
}

internal sealed class LeaderScopedRegistration<TService>(string name, TimeSpan heartbeat) : PartRegistration
    where TService : class, ILeaderScopedService
{
    public override OperatorPart Create(IServiceProvider services, OperatorState state)
        => new LeaderScopedPart(name, services.GetRequiredService<TService>(), services.GetService<ILeadership>(),
            services.GetRequiredService<KubernetesApi>().Options.TimeProvider, heartbeat, services.GetService<IKubernetesLog>());
}

/// <summary>A leader-scoped service, run again under each leadership by the core's loop; its heartbeat is its liveness.</summary>
internal sealed class LeaderScopedPart : OperatorPart
{
    private readonly string _name;
    private readonly Gated _loop;
    private readonly bool _elected;

    public LeaderScopedPart(string name, ILeaderScopedService service, ILeadership? leadership, TimeProvider time, TimeSpan heartbeat, IKubernetesLog? log)
    {
        _name = name;
        _elected = leadership is not null;
        _loop = new Gated(name, service, leadership, time, log);
        Liveness = _loop.HeartbeatProbe(heartbeat);
    }

    public override string Name => "leader-scoped " + _name;

    public override IProbe Liveness { get; }

    public override bool MayComplete => !_elected;

    public override bool ActsAsLeader => _elected;

    public override Task RunAsync(CancellationToken cancellationToken) => _loop.RunAsync(cancellationToken);

    private sealed class Gated(string name, ILeaderScopedService service, ILeadership? leadership, TimeProvider time, IKubernetesLog? log)
        : LeaderGatedService(name, leadership, time, log)
    {
        protected override Task RunLeadingAsync(LeaderScope scope, CancellationToken leading) => service.RunAsync(scope, leading);
    }
}

internal sealed class DelegatePart(string name, Func<CancellationToken, Task> run, bool mayComplete = false, bool actsAsLeader = false) : OperatorPart
{
    public override bool ActsAsLeader => actsAsLeader;

    public override string Name => name;

    public override bool MayComplete => mayComplete;

    public override Task RunAsync(CancellationToken cancellationToken) => run(cancellationToken);
}

/// <summary>
/// Runs the operator's parts under one leadership scope (PLAN L7). When the leadership is lost, the readiness falls first,
/// the parts stop, then the application; the process exits by force if what acts under the leadership has not stopped
/// within the delay the lease leaves it. A part that ends stops the application. At a stop asked for, the lease is held
/// until the parts have stopped, then handed over: the next leader does not wait for it to expire.
/// </summary>
internal sealed class OperatorHost(IServiceProvider services, OperatorState state, IHostApplicationLifetime lifetime, ILogger logger) : IHostedService
{
    /// <summary>The delay without an elector to give one: the leadership is the application's, its lease unknown here.</summary>
    private static readonly TimeSpan DefaultExitDelay = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenSource _electing = new();
    private readonly List<Task> _tasks = [];
    private readonly List<Task> _acting = [];
    private Task _election = Task.CompletedTask;
    private ILeadership? _leadership;
    private LeaderElector? _elector;
    private int _lost;
    private volatile bool _led;
    private volatile bool _stopped;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        KubernetesApi api = services.GetRequiredService<KubernetesApi>();
        _leadership = services.GetService<ILeadership>();
        _elector = services.GetService<LeaderElector>();
        var parts = new List<OperatorPart>();
        if (services.GetService<CrdInstaller>() is { } installer)
        {
            parts.Add(new DelegatePart("CRD installer", installer.RunAsync, mayComplete: true, actsAsLeader: _leadership is not null));
        }
        if (state.Options.EventOptions is not null)
        {
            EventRecorder recorder = services.GetRequiredService<EventRecorder>();
            parts.Add(new DelegatePart("Event recorder", recorder.RunAsync));
        }
        foreach (PartRegistration registration in state.Parts)
        {
            parts.Add(registration.Create(services, state));
        }
        state.Running = parts;
        state.ApiServer = Probes.ApiServer("api-server", api);
        lifetime.ApplicationStopping.Register(() => state.Stopping = true);
        HostLog.Starting(logger, state.Options.FieldManagerName!, state.Parts.Count, _leadership is null ? "off" : "on");
        foreach (OperatorPart part in parts)
        {
            Task run = RunAsync(part, _stopping.Token);
            _tasks.Add(run);
            if (part.ActsAsLeader)
            {
                _acting.Add(run);
            }
        }
        // Both outlive the parts: a leadership lost while they stop still bounds the time they have.
        Task watch = _leadership is null ? Task.CompletedTask : WatchAsync(_leadership);
        _election = _elector is null ? watch : Task.WhenAll(watch, RunAsync(new DelegatePart("leader election", _elector.RunAsync), _electing.Token));
        return Task.CompletedTask;
    }

    private async Task RunAsync(OperatorPart part, CancellationToken stopping)
    {
        await Task.Yield();
        try
        {
            await part.RunAsync(stopping).ConfigureAwait(false);
            if (!stopping.IsCancellationRequested && !part.MayComplete)
            {
                Ended(part, null);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        catch (LeadershipLostException)
        {
            Lost();
        }
        catch (Exception exception)
        {
            Ended(part, exception);
        }
    }

    /// <summary>Once leading, waits for the end of the leadership, whoever ends it.</summary>
    private async Task WatchAsync(ILeadership leadership)
    {
        try
        {
            await leadership.WaitForLeadershipAsync(_electing.Token).ConfigureAwait(false);
            CancellationToken ended = leadership.LeadershipEnded;
            _led = true;
            using var over = CancellationTokenSource.CreateLinkedTokenSource(ended, _electing.Token);
            await Task.Delay(Timeout.InfiniteTimeSpan, over.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!_electing.IsCancellationRequested)
        {
            Lost();
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Ended(OperatorPart part, Exception? exception)
    {
        if (_stopping.IsCancellationRequested || _lost != 0)
        {
            return;
        }
        if (exception is null && _led && _leadership is { IsLeader: false })
        {
            // It stopped with the leadership it acted under, and said so first.
            Lost();
            return;
        }
        state.Stopping = true;
        state.ExitCode = OperatorState.PartEndedCode;
        HostLog.PartEnded(logger, part.Name, exception);
        lifetime.StopApplication();
    }

    private void Lost()
    {
        if (Interlocked.Exchange(ref _lost, 1) != 0)
        {
            return;
        }
        if (!_stopping.IsCancellationRequested)
        {
            state.ExitCode = OperatorState.LeadershipLostCode;
        }
        state.Stopping = true;
        TimeSpan delay = _elector?.Options.ExitDelay ?? state.Options.ExitDelay ?? DefaultExitDelay;
        HostLog.LeadershipLost(logger, delay);
        // On a thread of its own: what does not stop may be what holds the pool's threads.
        new Thread(() => ExitAfter(delay)) { IsBackground = true, Name = "exit after the leadership" }.Start();
        // At once, not when the host gets here: it stops its web server first, which waits for the requests in flight.
        try
        {
            _stopping.Cancel();
        }
        catch (AggregateException exception)
        {
            // A callback registered on the stop threw: the stop stands.
            HostLog.StopCallbackFailed(logger, exception);
        }
        lifetime.StopApplication();
    }

    private void ExitAfter(TimeSpan delay)
    {
        Thread.Sleep(delay);
        if (!_stopped && (state.LeaderRequests > 0 || !_acting.TrueForAll(static task => task.IsCompleted)))
        {
            HostLog.ForcedExit(logger, delay);
            state.Exit(OperatorState.LeadershipLostCode);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        state.Stopping = true;
        await _stopping.CancelAsync().ConfigureAwait(false);
        bool complete = false;
        try
        {
            // The parts first, under a lease still renewed: another process must not lead while one of them finishes.
            await Task.WhenAll(_tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
            complete = state.LeaderRequests == 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        await _electing.CancelAsync().ConfigureAwait(false);
        try
        {
            await _election.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (complete && _lost == 0 && _elector is not null)
            {
                await _elector.ReleaseAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Out of time: the lease expires on its own.
        }
        foreach (OperatorPart part in state.Running)
        {
            await part.DisposeAsync().ConfigureAwait(false);
        }
        _stopped = true;
    }
}

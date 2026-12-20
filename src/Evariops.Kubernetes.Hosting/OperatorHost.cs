using Evariops.Kubernetes.Coordination;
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

    public CrdInstaller? Installer { get; set; }

    public IReadOnlyList<OperatorPart> Running { get; set; } = [];

    public IProbe? ApiServer { get; set; }

    /// <summary>Set when the application stops, or lost its leadership: the readiness falls first.</summary>
    public bool Stopping { get; set; }

    /// <summary>How the process exits by force; replaced in tests.</summary>
    public Action<int> Exit { get; set; } = Environment.Exit;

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

    public virtual IProbe? Liveness => null;

    public virtual IProbe? Readiness => null;

    public abstract Task RunAsync(CancellationToken cancellationToken);

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal abstract class PartRegistration
{
    public abstract OperatorPart Create(IServiceProvider services, OperatorState state);
}

internal abstract class RuntimeRegistration : PartRegistration
{
    public abstract void Owns<TChild>(OwnsOptions? options) where TChild : class, IKubernetesResource<TChild>;
}

internal sealed class RuntimeRegistration<T>(Func<IServiceProvider, EntityRuntime<T>> factory) : RuntimeRegistration
    where T : class, IKubernetesResource<T>
{
    private readonly List<Action<EntityRuntime<T>>> _owned = [];

    public override void Owns<TChild>(OwnsOptions? options) => _owned.Add(runtime => runtime.Owns<TChild>(options));

    public override OperatorPart Create(IServiceProvider services, OperatorState state)
    {
        EntityRuntime<T> runtime = factory(services);
        foreach (Action<EntityRuntime<T>> owned in _owned)
        {
            owned(runtime);
        }
        return new RuntimePart<T>(runtime);
    }
}

internal sealed class RuntimePart<T>(EntityRuntime<T> runtime) : OperatorPart
    where T : class, IKubernetesResource<T>
{
    public override string Name => "runtime of " + T.Descriptor.Kind;

    public override IProbe Liveness { get; } = runtime.LivenessProbe();

    public override IProbe Readiness { get; } = runtime.ReadinessProbe();

    public override Task RunAsync(CancellationToken cancellationToken) => runtime.RunAsync(cancellationToken);

    public override ValueTask DisposeAsync() => runtime.DisposeAsync();
}

internal sealed class InformerRegistration<T> : PartRegistration
    where T : class, IKubernetesResource<T>
{
    public override OperatorPart Create(IServiceProvider services, OperatorState state)
        => new InformerPart<T>(services.GetRequiredService<ResourceInformer<T>>(), services.GetRequiredService<KubernetesApi>().Options.TimeProvider);
}

internal sealed class InformerPart<T>(ResourceInformer<T> informer, TimeProvider time) : OperatorPart
    where T : class, IKubernetesResource<T>
{
    public override string Name => "informer of " + T.Descriptor.Kind;

    public override IProbe Readiness { get; } = Probes.Informer(T.Descriptor.Kind.ToLowerInvariant() + "-informer", () => informer, time: time);

    public override async Task RunAsync(CancellationToken cancellationToken)
    {
        // The informer runs by itself; the part keeps it in the host's life.
        await informer.WaitForSyncAsync(cancellationToken).ConfigureAwait(false);
        await Task.Delay(Timeout.InfiniteTimeSpan, time, cancellationToken).ConfigureAwait(false);
    }
}

internal sealed class LeaderScopedRegistration<TService>(string name, TimeSpan heartbeat) : PartRegistration
    where TService : class, ILeaderScopedService
{
    public override OperatorPart Create(IServiceProvider services, OperatorState state)
        => new LeaderScopedPart(name, services.GetRequiredService<TService>(), services.GetService<ILeadership>(),
            services.GetRequiredService<KubernetesApi>().Options.TimeProvider, heartbeat,
            services.GetRequiredService<ILoggerFactory>().CreateLogger("Evariops.Kubernetes.Hosting"));
}

/// <summary>A leader-scoped service, run again under each leadership; its heartbeat is its liveness.</summary>
internal sealed class LeaderScopedPart : OperatorPart
{
    private readonly string _name;
    private readonly ILeaderScopedService _service;
    private readonly ILeadership? _leadership;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private LeaderScope? _scope;

    public LeaderScopedPart(string name, ILeaderScopedService service, ILeadership? leadership, TimeProvider time, TimeSpan heartbeat, ILogger logger)
    {
        _name = name;
        _service = service;
        _leadership = leadership;
        _time = time;
        _logger = logger;
        Liveness = new HeartbeatProbe(this, heartbeat);
    }

    public override string Name => "leader-scoped " + _name;

    public override IProbe Liveness { get; }

    public override bool MayComplete => _leadership is null;

    public override async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (_leadership is null)
            {
                _scope = new LeaderScope(null, _time);
                await _service.RunAsync(_scope, cancellationToken).ConfigureAwait(false);
                return;
            }
            await _leadership.WaitForLeadershipAsync(cancellationToken).ConfigureAwait(false);
            using var leading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _leadership.LeadershipEnded);
            var scope = new LeaderScope(_leadership.Term, _time);
            _scope = scope;
            HostLog.LeaderScopedStarting(_logger, _name, _leadership.Term?.ToString() ?? "none");
            try
            {
                await _service.RunAsync(scope, leading.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (leading.IsCancellationRequested)
            {
            }
            finally
            {
                _scope = null;
            }
            // A service that returns while still leading waits for the next leadership, not for the end of this one.
            if (_leadership.IsLeader && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, _time, leading.Token).ContinueWith(static _ => { }, TaskScheduler.Default).ConfigureAwait(false);
            }
        }
    }

    private sealed class HeartbeatProbe(LeaderScopedPart part, TimeSpan heartbeat) : IProbe
    {
        public string Name => part._name.ToLowerInvariant() + "-heartbeat";

        public ValueTask<ProbeResult> CheckAsync(CancellationToken cancellationToken = default)
        {
            if (part._scope is not { } scope)
            {
                return new(new ProbeResult(ProbeStatus.Healthy, "Not leading: not running."));
            }
            TimeSpan since = scope.SinceBeat;
            return new(since > heartbeat
                ? new ProbeResult(ProbeStatus.Unhealthy, $"No heartbeat for {since.TotalSeconds:0} s, past {heartbeat.TotalSeconds:0} s.")
                : new ProbeResult(ProbeStatus.Healthy, $"Last heartbeat {since.TotalSeconds:0} s ago."));
        }
    }
}

internal sealed class DelegatePart(string name, Func<CancellationToken, Task> run, bool mayComplete = false) : OperatorPart
{
    public override string Name => name;

    public override bool MayComplete => mayComplete;

    public override Task RunAsync(CancellationToken cancellationToken) => run(cancellationToken);
}

/// <summary>
/// Runs the operator's parts under one leadership scope (PLAN L7). When the leadership is lost, the readiness falls first,
/// then the application stops, then the process exits by force if it has not stopped in time; a part that ends stops
/// the application.
/// </summary>
internal sealed class OperatorHost(IServiceProvider services, OperatorState state, IHostApplicationLifetime lifetime, ILogger logger) : IHostedService
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<Task> _tasks = [];
    private int _lost;
    private volatile bool _stopped;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        KubernetesApi api = services.GetRequiredService<KubernetesApi>();
        ILeadership? leadership = services.GetService<ILeadership>();
        var parts = new List<OperatorPart>();
        if (state.Options.Crds is { } crds)
        {
            state.Installer = new CrdInstaller(api, crds, new CrdInstallerOptions { FieldManager = state.Options.FieldManagerName!, Force = state.Options.ForceCrds }, leadership);
            parts.Add(new DelegatePart("CRD installer", state.Installer.RunAsync, mayComplete: true));
        }
        if (services.GetService<LeaderElector>() is { } elector)
        {
            parts.Add(new DelegatePart("leader election", elector.RunAsync));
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
        HostLog.Starting(logger, state.Options.FieldManagerName!, state.Parts.Count, leadership is null ? "off" : "on");
        foreach (OperatorPart part in parts)
        {
            _tasks.Add(RunAsync(part));
        }
        if (leadership is not null)
        {
            _tasks.Add(WatchAsync(leadership));
        }
        return Task.CompletedTask;
    }

    private async Task RunAsync(OperatorPart part)
    {
        await Task.Yield();
        try
        {
            await part.RunAsync(_stopping.Token).ConfigureAwait(false);
            if (!_stopping.IsCancellationRequested && !part.MayComplete)
            {
                Ended(part, null);
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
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
            await leadership.WaitForLeadershipAsync(_stopping.Token).ConfigureAwait(false);
            await Task.Delay(Timeout.InfiniteTimeSpan, leadership.LeadershipEnded).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!_stopping.IsCancellationRequested)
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
        state.Stopping = true;
        HostLog.PartEnded(logger, part.Name, exception);
        lifetime.StopApplication();
    }

    private void Lost()
    {
        if (Interlocked.Exchange(ref _lost, 1) != 0 || _stopping.IsCancellationRequested)
        {
            return;
        }
        state.Stopping = true;
        TimeSpan delay = state.Options.ExitDelay;
        HostLog.LeadershipLost(logger, delay);
        lifetime.StopApplication();
        _ = ExitAfterAsync(delay);
    }

    private async Task ExitAfterAsync(TimeSpan delay)
    {
        await Task.Delay(delay).ConfigureAwait(false);
        if (!_stopped)
        {
            HostLog.ForcedExit(logger, delay);
            state.Exit(1);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        state.Stopping = true;
        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        foreach (OperatorPart part in state.Running)
        {
            await part.DisposeAsync().ConfigureAwait(false);
        }
        _stopped = true;
    }
}

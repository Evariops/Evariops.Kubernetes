using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Manifests;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Pods;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Evariops.Kubernetes.Hosting;

/// <summary>Registers the client and the operator in the host (PLAN L7). The library binds no configuration: options are code.</summary>
public static class KubernetesServiceCollectionExtensions
{
    /// <summary>
    /// The client, connected by the one fallback rule (<see cref="KubernetesApiOptions.FromEnvironment"/>: KUBECONFIG, else the
    /// pod's cluster, else <c>~/.kube/config</c>) unless <paramref name="options"/> says otherwise; its log written to
    /// <c>ILogger</c>.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="options">The connection; the fallback rule when <see langword="null"/>.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddKubernetes(this IServiceCollection services, Func<IServiceProvider, KubernetesApiOptions>? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IKubernetesLog>(static sp => new LoggerKubernetesLog(sp.GetRequiredService<ILoggerFactory>()));
        services.TryAddSingleton(sp =>
        {
            KubernetesApiOptions connection = options?.Invoke(sp) ?? KubernetesApiOptions.FromEnvironment();
            // An operator's writes that name no field manager (its lease, its Events, its finalizers) are under its own.
            if (connection.FieldManager is null && sp.GetService<OperatorState>()?.Options.FieldManagerName is { } fieldManager)
            {
                connection = connection with { FieldManager = fieldManager };
            }
            if (connection.Log is NullKubernetesLog)
            {
                connection = connection with { Log = sp.GetRequiredService<IKubernetesLog>() };
            }
            return KubernetesApi.Connect(connection);
        });
        return services;
    }

    /// <summary>
    /// The operator: its options, then its controllers, informers and leader-scoped services on the builder returned. The
    /// client comes from <see cref="AddKubernetes"/>, added with the fallback rule if it is not already.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="configure">The operator's options: its field manager, its leader election, its CRDs, its Events, its manifests.</param>
    /// <returns>The builder.</returns>
    public static OperatorBuilder AddOperator(this IServiceCollection services, Action<OperatorOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OperatorOptions();
        configure(options);
        if (options.FieldManagerName is null)
        {
            throw new InvalidOperationException("An operator names its field manager (PLAN F2): AddOperator(o => o.FieldManager(\"...\")).");
        }
        services.AddKubernetes();
        var state = new OperatorState(options);
        services.AddSingleton(state);
        if (options.Election is { } election)
        {
            services.TryAddSingleton(sp =>
            {
                // One delay: what the timing of the lease is checked with is what the host leaves to the work.
                LeaderElectorOptions elected = election(sp);
                return new LeaderElector(sp.GetRequiredService<KubernetesApi>(), options.ExitDelay is { } delay ? elected with { ExitDelay = delay } : elected);
            });
            services.TryAddSingleton<ILeadership>(static sp => sp.GetRequiredService<LeaderElector>());
        }
        if (options.EventOptions is { } events)
        {
            services.TryAddSingleton(sp => new EventRecorder(sp.GetRequiredService<KubernetesApi>(), events));
            state.Rbac.Events();
        }
        if (options.Crds is { } crds)
        {
            // In the services: a runtime resolved before the host starts finds its gate too.
            services.TryAddSingleton(sp => new CrdInstaller(sp.GetRequiredService<KubernetesApi>(), crds,
                new CrdInstallerOptions { FieldManager = options.FieldManagerName, Force = options.ForceCrds }, sp.GetService<ILeadership>()));
            var names = new List<string>(crds.Count);
            foreach (V1CustomResourceDefinition crd in crds)
            {
                names.Add(crd.Metadata?.Name ?? throw new InvalidOperationException("A CRD to install has no name."));
            }
            if (names.Count > 0)
            {
                state.Rbac.InstallsCrds(names);
            }
        }
        services.AddHostedService(static sp => new OperatorHost(sp, sp.GetRequiredService<OperatorState>(),
            sp.GetRequiredService<IHostApplicationLifetime>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger("Evariops.Kubernetes.Hosting")));
        return new OperatorBuilder(services, state);
    }
}

/// <summary>The options of an operator. Every name it writes to the cluster is the application's (PLAN F2).</summary>
public sealed class OperatorOptions
{
    internal string? FieldManagerName { get; private set; }

    internal Func<IServiceProvider, LeaderElectorOptions>? Election { get; private set; }

    internal Action<RbacRules>? ElectionRole { get; private set; }

    internal IReadOnlyList<V1CustomResourceDefinition>? Crds { get; private set; }

    internal bool ForceCrds { get; private set; }

    internal EventRecorderOptions? EventOptions { get; private set; }

    internal OperatorManifestOptions? ManifestOptions { get; private set; }

    internal TimeSpan? ExitDelay { get; private set; }

    /// <summary>The field manager of every write, and the operator's name in its manifests.</summary>
    /// <param name="name">The name: <c>garnet-operator</c>.</param>
    /// <returns>These options.</returns>
    public OperatorOptions FieldManager(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        FieldManagerName = name;
        return this;
    }

    /// <summary>
    /// Leader election on a Lease: the runtimes and the leader-scoped services act while this process leads. The identity
    /// is the pod's incarnation, <c>{name}_{uid}</c> (<c>POD_NAME</c> and <c>POD_UID</c>, by the downward API), which a
    /// container restarted in its pod keeps and a pod recreated under the same name does not. Without the uid, the pod's
    /// name, else the host's, with a suffix of this process: a restarted container then waits for the lease to expire.
    /// The namespace is the pod's.
    /// </summary>
    /// <param name="lease">The Lease's name.</param>
    /// <param name="ns">Its namespace; the pod's when left out.</param>
    /// <param name="configure">
    /// Changes the election's options. It is called by <c>generate</c> too, for the rights they ask for, outside a pod: the
    /// identity, and the namespace when it is the pod's, are then empty. A label on the leader's pod names the pod:
    /// <c>o => o with { PodLabel = new(o.Namespace, PodIdentity.TryFromEnvironment()?.Name ?? "", "example.com/leader") }</c>.
    /// </param>
    /// <returns>These options.</returns>
    public OperatorOptions LeaderElection(string lease, string? ns = null, Func<LeaderElectorOptions, LeaderElectorOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(lease);
        // At generation, neither the pod nor its namespace is known: an empty one is the operator's.
        ElectionRole = rules =>
        {
            var asked = new LeaderElectorOptions { LeaseName = lease, Namespace = ns ?? "", Identity = "" };
            asked = configure?.Invoke(asked) ?? asked;
            rules.LeaderElection(asked.LeaseName, asked.Namespace.Length == 0 ? null : asked.Namespace);
            if (asked.PodLabel is { } label)
            {
                // By no name: a pod's is not known before it runs.
                rules.In(label.Namespace.Length == 0 ? null : label.Namespace,
                    static role => role.Add(new V1PolicyRule { ApiGroups = [V1Pod.Descriptor.Group], Resources = [V1Pod.Descriptor.Plural], Verbs = ["patch"] }));
            }
        };
        Election = _ =>
        {
            PodIdentity? pod = PodIdentity.TryFromEnvironment();
            var options = new LeaderElectorOptions
            {
                LeaseName = lease,
                Namespace = ns ?? pod?.Namespace ?? throw new InvalidOperationException(
                    "The election's namespace is not given, and the pod's is not known (POD_NAMESPACE): give it to LeaderElection."),
                Identity = ElectionIdentity(pod),
            };
            return configure?.Invoke(options) ?? options;
        };
        return this;
    }

    internal static string ElectionIdentity(PodIdentity? pod)
        => pod?.Incarnation ?? (pod?.Name ?? Environment.MachineName) + "_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));

    /// <summary>
    /// Installs the CRDs at the start (PLAN F3, F5): off unless asked. Not with a GitOps tool that manages the same CRDs.
    /// It costs the operator a strong right, to create CRDs whatever their names (<see cref="RbacRules.InstallsCrds"/>):
    /// CRDs applied with the manifests, which <c>generate</c> writes, need none.
    /// </summary>
    /// <param name="crds">The CRDs: <c>CustomResourceDefinitions.All()</c>.</param>
    /// <param name="force">Takes over the fields another manager owns.</param>
    /// <returns>These options.</returns>
    public OperatorOptions InstallCrds(IReadOnlyList<V1CustomResourceDefinition> crds, bool force = false)
    {
        ArgumentNullException.ThrowIfNull(crds);
        Crds = crds;
        ForceCrds = force;
        return this;
    }

    /// <summary>An <see cref="EventRecorder"/> in the services, run by the host.</summary>
    /// <param name="reportingController">The <c>reportingController</c>: <c>garnet.evariops.io/operator</c>.</param>
    /// <param name="configure">Changes the recorder's options.</param>
    /// <returns>These options.</returns>
    public OperatorOptions Events(string reportingController, Func<EventRecorderOptions, EventRecorderOptions>? configure = null)
    {
        var options = new EventRecorderOptions { ReportingController = reportingController };
        EventOptions = configure?.Invoke(options) ?? options;
        return this;
    }

    /// <summary>
    /// What the <c>generate</c> verb writes (<see cref="OperatorApplication.RunOperatorAsync"/>): the image and the namespace;
    /// the name, the RBAC rules and the CRDs come from the registrations.
    /// </summary>
    /// <param name="image">The operator's image.</param>
    /// <param name="ns">The namespace it runs in.</param>
    /// <param name="configure">Changes the rest of the manifests' options.</param>
    /// <returns>These options.</returns>
    public OperatorOptions Manifests(string image, string ns, Func<OperatorManifestOptions, OperatorManifestOptions>? configure = null)
    {
        var options = new OperatorManifestOptions { Name = "operator", Namespace = ns, Image = image };
        ManifestOptions = configure?.Invoke(options) ?? options;
        return this;
    }

    /// <summary>
    /// How long after the end of the leadership the work done under it may take to stop, before the process exits by
    /// force: the election's <see cref="LeaderElectorOptions.ExitDelay"/>, a second by default. Another process leads once
    /// the lease duration has passed, so the start refuses a delay that does not fit in it (<see
    /// cref="LeaseTiming.EnsureSafe"/>): a longer one needs a longer lease. What else the process does (webhooks being
    /// answered) has the host's shutdown timeout.
    /// </summary>
    /// <param name="delay">The delay; without an election of this host's (an <see cref="ILeadership"/> of the application's), 10 seconds by default.</param>
    /// <returns>These options.</returns>
    public OperatorOptions ForcedExitAfter(TimeSpan delay)
    {
        ExitDelay = delay;
        return this;
    }
}

/// <summary>
/// A service that runs while this process leads, and is stopped when it no longer does (PLAN L7): a sweep, a scheduler.
/// It reports a heartbeat, which the liveness probe checks.
/// </summary>
public interface ILeaderScopedService
{
    /// <summary>Runs under one leadership, until <paramref name="leading"/> is cancelled.</summary>
    /// <param name="scope">The leadership's term, and the heartbeat.</param>
    /// <param name="leading">Cancelled when the leadership ends or the application stops.</param>
    /// <returns>A task that completes when the service stops.</returns>
    Task RunAsync(LeaderScope scope, CancellationToken leading);
}

/// <summary>Adds the operator's controllers, informers and leader-scoped services; it derives their RBAC rules as it goes.</summary>
public sealed class OperatorBuilder
{
    private readonly OperatorState _state;
    private RuntimeRegistration? _last;

    internal OperatorBuilder(IServiceCollection services, OperatorState state)
    {
        Services = services;
        _state = state;
    }

    /// <summary>The services.</summary>
    public IServiceCollection Services { get; }

    /// <summary>
    /// A controller of <typeparamref name="T"/>, in the per-entity model: resolved from the services, its finalizer too if
    /// it implements <see cref="IEntityFinalizer{T}"/>. RBAC: reconciles <typeparamref name="T"/>. Its runtime is in the
    /// services: another loop, an agent's stream or a leader-scoped service wakes a key with
    /// <see cref="EntityRuntime{T}.Enqueue"/>, since a change of the status alone wakes none (the controller itself asks
    /// with <c>RequeueAfter</c>, and cannot take its own runtime in its constructor). A type registered twice, for
    /// two namespaces, has two runtimes: <c>GetServices</c> gives both, <c>GetRequiredService</c> the last.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <typeparam name="TController">The controller.</typeparam>
    /// <param name="configure">Changes the runtime's options; the field manager is the operator's.</param>
    /// <returns>This builder.</returns>
    public OperatorBuilder AddController<T, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TController>(
        Func<EntityRuntimeOptions, EntityRuntimeOptions>? configure = null)
        where T : class, IKubernetesResource<T>
        where TController : class, IEntityController<T>
    {
        Services.TryAddSingleton<TController>();
        var registration = new RuntimeRegistration<T>();
        Services.AddOwn(registration, sp =>
        {
            TController controller = sp.GetRequiredService<TController>();
            EntityRuntimeOptions options = new() { FieldManager = _state.Options.FieldManagerName! };
            options = configure?.Invoke(options) ?? options;
            if (sp.GetService<CrdInstaller>() is { } installer && options.SchemaGate is null && _state.InstalledCrd(T.Descriptor))
            {
                options = options with { SchemaGate = installer.Gate };
            }
            var runtime = new EntityRuntime<T>(sp.GetRequiredService<KubernetesApi>(), controller, controller as IEntityFinalizer<T>,
                sp.GetService<ILeadership>(), options);
            registration.Own(runtime);
            return runtime;
        });
        _state.Parts.Add(registration);
        _state.Rbac.Reconciles<T>();
        _last = registration;
        return this;
    }

    /// <summary>
    /// An Observe → Decide → Act reconciler (PLAN L5), built by <paramref name="create"/> with the options the host
    /// prepares (the leadership, the log, the clock), added to the services, and run by the operator: its liveness is its
    /// queue's. Its sources (<c>CacheEdgeSource</c> over an <see cref="AddInformer{T}"/>, a resync) are added by the
    /// factory; its RBAC rules by <see cref="Rbac"/>.
    /// </summary>
    /// <typeparam name="TReconciler">The reconciler.</typeparam>
    /// <param name="create">Builds it from the services and the host's options.</param>
    /// <returns>This builder.</returns>
    public OperatorBuilder AddReconciler<TReconciler>(Func<IServiceProvider, ReconcilerOptions, TReconciler> create)
        where TReconciler : class, IReconciler
    {
        ArgumentNullException.ThrowIfNull(create);
        var registration = new ReconcilerRegistration<TReconciler>();
        Services.AddOwn(registration, sp => create(sp, new ReconcilerOptions
        {
            Leadership = sp.GetService<ILeadership>(),
            Log = sp.GetService<IKubernetesLog>() ?? NullKubernetesLog.Instance,
            TimeProvider = sp.GetRequiredService<KubernetesApi>().Options.TimeProvider,
        }));
        _state.Parts.Add(registration);
        _last = null;
        return this;
    }

    /// <summary>A kind of child the last controller owns: its changes go to its parent. RBAC: owns <typeparamref name="TChild"/>.</summary>
    /// <typeparam name="TChild">The child.</typeparam>
    /// <param name="options">How the children are watched and routed. By default the cache holds every <typeparamref name="TChild"/>
    /// of the cluster, owned or not: select them by a label, or watch <c>PartialObjectMetadata&lt;TChild&gt;</c>.</param>
    /// <param name="matters">Which changes of a child matter to its parent; <see cref="OwnedChanges.Default{T}"/> by default, <see cref="OwnedChanges.Pod"/> for pods.</param>
    /// <returns>This builder.</returns>
    public OperatorBuilder Owns<TChild>(OwnsOptions? options = null, ResourceChangeFilter<TChild>? matters = null) where TChild : class, IKubernetesResource<TChild>
    {
        RuntimeRegistration last = _last ?? throw new InvalidOperationException("Owns follows an AddController.");
        last.Owns(options, matters);
        _state.Rbac.Owns<TChild>();
        return this;
    }

    /// <summary>
    /// An informer of <typeparamref name="T"/> in the services, started by the host and part of its readiness. RBAC: watches
    /// <typeparamref name="T"/>. Added twice, for two namespaces, it is two informers: <c>GetServices</c> gives both,
    /// <c>GetRequiredService</c> the last. When the operator installs the CRD of <typeparamref name="T"/>, it starts as
    /// a controller does, once the installer has opened its <see cref="CrdInstaller.Gate"/>.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="options">The informer's namespace, selectors and lists.</param>
    /// <returns>This builder.</returns>
    public OperatorBuilder AddInformer<T>(InformerOptions? options = null) where T : class, IKubernetesResource<T>
    {
        var registration = new InformerRegistration<T>();
        Services.AddOwn(registration, sp => sp.GetRequiredService<KubernetesApi>().Informer<T>(
            sp.GetService<CrdInstaller>() is { } installer && _state.InstalledCrd(T.Descriptor) ? installer.Gate.Before(options) : options));
        _state.Parts.Add(registration);
        _state.Rbac.Watches<T>();
        return this;
    }

    /// <summary>A service that runs while this process leads (<see cref="ILeaderScopedService"/>), resolved from the services.</summary>
    /// <typeparam name="TService">The service.</typeparam>
    /// <param name="name">Its name, in the log and the probes: <c>sweeper</c>.</param>
    /// <param name="heartbeat">How long it may go without a heartbeat before the liveness probe fails; 5 minutes by default.</param>
    /// <returns>This builder.</returns>
    public OperatorBuilder AddLeaderScoped<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TService>(string name, TimeSpan? heartbeat = null)
        where TService : class, ILeaderScopedService
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Services.TryAddSingleton<TService>();
        _state.Parts.Add(new LeaderScopedRegistration<TService>(name, heartbeat ?? TimeSpan.FromMinutes(5)));
        return this;
    }

    /// <summary>
    /// A validating webhook of <typeparamref name="T"/>: served by <see cref="OperatorEndpoints.MapOperatorEndpoints"/> on every
    /// replica, written by <c>generate</c> with its configuration and its Service.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="validator">The validator, from the services.</param>
    /// <param name="options">Its operations, failure policy, timeout and path.</param>
    /// <returns>This builder.</returns>
    public OperatorBuilder AddValidatingWebhook<T>(Func<IServiceProvider, Admission.AdmissionValidator<T>> validator, WebhookOptions? options = null)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(validator);
        _state.Webhooks.Add(new WebhookRegistration(false, T.Descriptor, options ?? new WebhookOptions(),
            (endpoints, path) => endpoints.MapValidatingWebhook(validator(endpoints.ServiceProvider), path)));
        return this;
    }

    /// <summary>
    /// A mutating webhook of <typeparamref name="T"/>: served by <see cref="OperatorEndpoints.MapOperatorEndpoints"/> on every
    /// replica, written by <c>generate</c> with its configuration and its Service.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="mutator">The mutator, from the services.</param>
    /// <param name="options">Its operations, failure policy, timeout and path.</param>
    /// <returns>This builder.</returns>
    public OperatorBuilder AddMutatingWebhook<T>(Func<IServiceProvider, Admission.AdmissionMutator<T>> mutator, WebhookOptions? options = null)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(mutator);
        _state.Webhooks.Add(new WebhookRegistration(true, T.Descriptor, options ?? new WebhookOptions(),
            (endpoints, path) => endpoints.MapMutatingWebhook(mutator(endpoints.ServiceProvider), path)));
        return this;
    }

    /// <summary>A rule the application's RBAC needs beside those derived (PLAN F6).</summary>
    /// <param name="configure">Adds to the rules.</param>
    /// <returns>This builder.</returns>
    public OperatorBuilder Rbac(Action<RbacRules> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(_state.Rbac);
        return this;
    }
}

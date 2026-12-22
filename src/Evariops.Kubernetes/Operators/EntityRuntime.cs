using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Operators;

/// <summary>How an <see cref="EntityRuntime{T}"/> runs. Every name it writes comes from the application (PLAN §3.1, F2).</summary>
public sealed record EntityRuntimeOptions
{
    /// <summary>The defaults.</summary>
    public static EntityRuntimeOptions Default { get; } = new();

    /// <summary>The passes that run at once, on distinct keys. Default: 2.</summary>
    public int Workers { get; init; } = 2;

    /// <summary>
    /// The longest a pass may run: one that hangs holds a worker the whole kind no longer has (mssql-operator). Default:
    /// 10 min.
    /// </summary>
    public TimeSpan PassTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How often a resource is looked at again after a success, ±20 %; zero for never. Default: 5 min.</summary>
    public TimeSpan Resync { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>What is watched: a namespace or the cluster, selectors (PLAN §3.1, F4). The cluster by default.</summary>
    public InformerOptions Watch { get; init; } = InformerOptions.Default;

    /// <summary>
    /// The annotation that pauses the reconciliation of a resource when <c>true</c>: deletion is not paused.
    /// <see langword="null"/> (the default): no pause.
    /// </summary>
    public string? PauseAnnotation { get; init; }

    /// <summary>
    /// The condition the runtime sets while a resource is paused, on <c>/status</c> under <see cref="FieldManager"/>, for a
    /// resource that implements <see cref="IHasConditions"/>; the rest of the status stays as it is.
    /// <see langword="null"/> (the default): nothing is written (PLAN §3.1, F3).
    /// </summary>
    public string? PausedCondition { get; init; }

    /// <summary>
    /// The condition that says the resource is ready, which the runtime sets to <c>False</c> with
    /// <see cref="PausedCondition"/>: nothing keeps a paused resource ready. The controller's next pass sets it again.
    /// <see langword="null"/> (the default): it is left as the controller last wrote it.
    /// </summary>
    public string? ReadyCondition { get; init; }

    /// <summary>
    /// Whether a pass reads the resource from the API server instead of the cache, at the cost of a GET per pass. A pass
    /// that follows the last one closely can find in the cache the resource as it was before its own write; and the
    /// instance read is the pass's own, free to modify. Default: <see langword="false"/>.
    /// </summary>
    public bool FreshRead { get; init; }

    /// <summary>The field manager of what the runtime writes itself: the paused condition.</summary>
    public string? FieldManager { get; init; }

    /// <summary>How often a paused resource is looked at again. Default: 30 s.</summary>
    public TimeSpan PausedRecheck { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The gate the runtime waits on before it watches; <see langword="null"/> (the default) to start at once.</summary>
    public SchemaGate? SchemaGate { get; init; }

    /// <summary>The pacing of the queue.</summary>
    public WorkQueueOptions Queue { get; init; } = WorkQueueOptions.Default;

    /// <summary>The failpoints the passes see (<see cref="ReconcileContext.Failpoints"/>); none by default.</summary>
    public IFailpoints Failpoints { get; init; } = Operators.Failpoints.None;
}

/// <summary>
/// The runtime of one resource in the per-entity model (PLAN L4, from mssql-operator's, see docs/design.md): an
/// informer feeds a work queue, and workers run the passes, one at a time per resource.
/// </summary>
/// <remarks>
/// <para>A change of the status alone is not queued: it is almost always the operator's own write. The finalizer is set
/// before any other work, pause included, and removed once the finalizer succeeded; a deleted resource is told to the
/// controller once, with its last known state. Each pass has a deadline, its id in the log, a span and a measure.</para>
/// <para>The passes run only while the leadership holds, and the leadership is checked again before an action
/// (<see cref="ReconcileContext.EnsureLeader"/>). The informer watches from the start, so that a new leader acts on a
/// warm cache.</para>
/// </remarks>
/// <typeparam name="T">The resource.</typeparam>
public sealed class EntityRuntime<T> : IAsyncDisposable, IQueueGauge
    where T : class, IKubernetesResource<T>
{
    private readonly KubernetesApi _api;
    private readonly IEntityController<T> _controller;
    private readonly IEntityFinalizer<T>? _finalizer;
    private readonly ILeadership? _leadership;
    private readonly KubernetesLog _log;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<ResourceKey, T> _lastSeen = new();
    private readonly ConcurrentDictionary<string, ResourceKey> _keyByUid = new(StringComparer.Ordinal);

    // The objects deleted whose name another took before a pass told the controller.
    private readonly ConcurrentDictionary<ResourceKey, T> _replaced = new();
    private readonly string _kind;
    private readonly List<IOwnedWatch> _owned = [];
    private ResourceInformer<T>? _informer;
    private readonly Progress _progress;
    private long _passes;
    private int _running;

    /// <summary>Creates a runtime; nothing runs before <see cref="RunAsync"/>.</summary>
    /// <param name="api">The client.</param>
    /// <param name="controller">The application's controller.</param>
    /// <param name="finalizer">The application's finalizer; none by default.</param>
    /// <param name="leadership">The leadership the passes run under; none: they always run.</param>
    /// <param name="options">How it runs.</param>
    public EntityRuntime(KubernetesApi api, IEntityController<T> controller, IEntityFinalizer<T>? finalizer = null, ILeadership? leadership = null,
        EntityRuntimeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(controller);
        Options = options ?? EntityRuntimeOptions.Default;
        ArgumentOutOfRangeException.ThrowIfLessThan(Options.Workers, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Options.PassTimeout, TimeSpan.Zero, nameof(options));
        if (Options.PausedCondition is not null && (Options.PauseAnnotation is null || Options.FieldManager is null))
        {
            throw new ArgumentException("A paused condition needs the pause annotation and a field manager.", nameof(options));
        }
        if (Options.ReadyCondition is not null && Options.PausedCondition is null)
        {
            throw new ArgumentException("A ready condition is set with the paused condition, which is not named.", nameof(options));
        }
        if (finalizer is not null)
        {
            ArgumentException.ThrowIfNullOrEmpty(finalizer.Identifier, nameof(finalizer));
        }
        _api = api;
        _controller = controller;
        _finalizer = finalizer;
        _leadership = leadership;
        _time = api.Options.TimeProvider;
        _progress = new Progress(_time);
        _kind = T.Descriptor.Kind;
        _log = new KubernetesLog(api.Options.Log, "Evariops.Kubernetes.Operators");
        Queue = new WorkQueue<ResourceKey>(Options.Queue with { TimeProvider = _time });
    }

    /// <summary>How it runs.</summary>
    public EntityRuntimeOptions Options { get; }

    /// <summary>The queue of the keys to look at.</summary>
    public WorkQueue<ResourceKey> Queue { get; }

    /// <summary>The informer, once <see cref="RunAsync"/> started it.</summary>
    public ResourceInformer<T>? Informer => _informer;

    /// <summary>
    /// The liveness probe of this runtime: unhealthy when a pass stays in flight a minute past its timeout
    /// (<see cref="EntityRuntimeOptions.PassTimeout"/>), a worker that only a restart frees.
    /// </summary>
    /// <param name="backlogAfter">How long a key may wait before the probe says it, degraded; 5 minutes by default.</param>
    /// <returns>The probe, named after the kind: <c>gadget-queue</c>.</returns>
    public IProbe LivenessProbe(TimeSpan? backlogAfter = null)
        => Probes.Queue(_kind.ToLowerInvariant() + "-queue", Queue, Options.PassTimeout + TimeSpan.FromMinutes(1), backlogAfter);

    /// <summary>
    /// The readiness probe of this runtime: its informer started and synced. Degraded, not unready, when its resource is
    /// not served any more, when the watch has been silent for <paramref name="staleAfter"/>, when objects do not read, or
    /// when the watch of an owned resource is refused: its parents then miss their children's changes. A follower is ready
    /// too: its cache is warm for the takeover.
    /// </summary>
    /// <param name="staleAfter">How long the watch may stay silent; 5 minutes by default.</param>
    /// <returns>The probe, named after the kind: <c>gadget-informer</c>.</returns>
    public IProbe ReadinessProbe(TimeSpan? staleAfter = null)
        => Probes.Informer(_kind.ToLowerInvariant() + "-informer", () => _informer, staleAfter, _time, OwnedFault);

    private string? OwnedFault()
    {
        foreach (IOwnedWatch owned in _owned)
        {
            if (owned.Fault is { } fault)
            {
                return fault;
            }
        }
        return null;
    }

    string IQueueGauge.Kind => _kind;

    int IQueueGauge.Depth => Queue.Depth;

    int IQueueGauge.InFlight => Queue.InFlight;

    TimeSpan IQueueGauge.OldestWaiting => Queue.OldestWaiting;

    TimeSpan IQueueGauge.OldestInFlight => Queue.OldestInFlight;

    TimeSpan? IQueueGauge.SinceSuccess => _lastSeen.IsEmpty ? null : _progress.Elapsed;

    /// <summary>Queues a resource from outside its watch: a child's change routed to its parent.</summary>
    /// <param name="key">The resource's key.</param>
    /// <param name="urgent">Whether it goes in the urgent lane.</param>
    public void Enqueue(ResourceKey key, bool urgent = false) => Queue.Add(key, urgent);

    /// <summary>The key of the resource of a uid, as last seen; <see langword="null"/> when unknown.</summary>
    /// <param name="uid">The uid.</param>
    /// <returns>The key, or <see langword="null"/>.</returns>
    public ResourceKey? KeyOfUid(string uid)
        => _keyByUid.TryGetValue(uid, out ResourceKey key) && _lastSeen.TryGetValue(key, out T? seen) && seen.Metadata?.Uid == uid ? key : null;

    /// <summary>
    /// Watches the children of a type this resource owns: a change that matters queues the parent, found by the child's
    /// controller reference (group, kind and uid) or its owner labels. Call before <see cref="RunAsync"/>.
    /// </summary>
    /// <remarks>
    /// The cache holds every object of <typeparamref name="TChild"/> that <see cref="OwnsOptions.Watch"/> selects, owned or
    /// not, and by default that is the whole cluster's: all its ConfigMaps, with their data, for a few children. Select them
    /// by a label the operator puts on what it creates, or watch <c>PartialObjectMetadata&lt;TChild&gt;</c>, which caches
    /// the metadata alone: enough to route a child, and no Secret's data in the process.
    /// </remarks>
    /// <typeparam name="TChild">The children's resource.</typeparam>
    /// <param name="options">What is watched, and how a child names its parent.</param>
    /// <param name="matters">Which changes matter; <see cref="OwnedChanges.Default{T}"/> by default.</param>
    /// <returns>The runtime.</returns>
    public EntityRuntime<T> Owns<TChild>(OwnsOptions? options = null, ResourceChangeFilter<TChild>? matters = null)
        where TChild : class, IKubernetesResource<TChild>
    {
        if (Volatile.Read(ref _running) != 0)
        {
            throw new InvalidOperationException("The owned resources are declared before the runtime runs.");
        }
        _owned.Add(new OwnedWatch<TChild, T>(this, _api, options ?? OwnsOptions.Default, matters, _log));
        return this;
    }

    /// <summary>
    /// Watches the resource and runs the passes until <paramref name="cancellationToken"/> is cancelled or the leadership
    /// ends. A runtime runs once.
    /// </summary>
    /// <param name="cancellationToken">Stops the runtime.</param>
    /// <returns>A task that completes once stopped.</returns>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
        {
            throw new InvalidOperationException("A runtime runs once.");
        }
        OperatorTelemetry.Track(this);
        try
        {
            if (Options.SchemaGate is { } gate)
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            await using ResourceInformer<T> informer = _api.Informer<T>(Options.Watch);
            _informer = informer;
            using IDisposable subscription = informer.Subscribe(OnChange);
            foreach (IOwnedWatch owned in _owned)
            {
                owned.Start();
            }
            await informer.WaitForSyncAsync(cancellationToken).ConfigureAwait(false);

            CancellationToken leading = cancellationToken;
            CancellationTokenSource? linked = null;
            if (_leadership is not null)
            {
                (_, CancellationToken ended) = await NextLeadership.WaitAsync(_leadership, cancellationToken).ConfigureAwait(false);
                linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ended);
                leading = linked.Token;
            }
            using (linked)
            {
                _log.Information($"The runtime of {_kind} runs, {Options.Workers} workers.");
                _progress.Mark();
                var workers = new Task[Options.Workers];
                for (int i = 0; i < workers.Length; i++)
                {
                    workers[i] = WorkerAsync(leading);
                }
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            _progress.Stop();
            OperatorTelemetry.Untrack(this);
            foreach (IOwnedWatch owned in _owned)
            {
                await owned.DisposeAsync().ConfigureAwait(false);
            }
            _informer = null;
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        Queue.Dispose();
        if (_manual is { } manual)
        {
            _manual = null;
            manual.Subscription.Dispose();
            foreach (IOwnedWatch owned in _owned)
            {
                await owned.DisposeAsync().ConfigureAwait(false);
            }
            await manual.Informer.DisposeAsync().ConfigureAwait(false);
            _informer = null;
        }
    }

    private (ResourceInformer<T> Informer, IDisposable Subscription)? _manual;

    /// <summary>Starts the watch without the workers: the passes are run one by one (<c>ReconcileDriver</c>).</summary>
    internal async Task StartManualAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
        {
            throw new InvalidOperationException("A runtime runs once.");
        }
        if (Options.SchemaGate is { } gate)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        ResourceInformer<T> informer = _api.Informer<T>(Options.Watch);
        _informer = informer;
        _manual = (informer, informer.Subscribe(OnChange));
        foreach (IOwnedWatch owned in _owned)
        {
            owned.Start();
        }
        await informer.WaitForSyncAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A new context, a worker's or that of a pass run by hand: the failpoints with it.</summary>
    internal ReconcileContext NewContext() => new(_api, _leadership, _log) { Failpoints = Options.Failpoints };

    /// <summary>The next pass number.</summary>
    internal long NextPass() => Interlocked.Increment(ref _passes);

    private void OnChange(in ResourceChange<T> change)
    {
        ResourceKey key = change.Key;
        Remember(key, change.Current);
        // A change of the status alone carries no new intent: almost always the operator's own write. Without a
        // generation (a resource without a status subresource), nothing can be concluded.
        if (change.Kind == ResourceChangeKind.Updated && change.Current.Metadata?.Generation is not null && !ResourcePredicates.IsSpecChange(change))
        {
            return;
        }
        Queue.Add(key);
    }

    private void Remember(ResourceKey key, T item)
    {
        bool known = _lastSeen.TryGetValue(key, out T? previous);
        if (known && ReferenceEquals(previous, item))
        {
            // The pass of a resource already seen: nothing to write, nothing allocated.
            return;
        }
        if (known && previous!.Metadata?.Uid is { } previousUid && previousUid != item.Metadata?.Uid)
        {
            _keyByUid.TryRemove(previousUid, out _);
            _replaced[key] = previous;
        }
        _lastSeen[key] = item;
        // A key is a struct: a write of the same value would still allocate a node of the dictionary.
        if (item.Metadata?.Uid is { } uid && (!_keyByUid.TryGetValue(uid, out ResourceKey indexed) || indexed != key))
        {
            _keyByUid[uid] = key;
        }
    }

    private async Task WorkerAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        ReconcileContext context = NewContext();
        var deadline = new CallDeadline(Options.PassTimeout, _time);
        while (!cancellationToken.IsCancellationRequested)
        {
            ResourceKey key;
            try
            {
                key = await Queue.GetAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            context.Key = key;
            context.PassId = Interlocked.Increment(ref _passes);
            // The pass's logs, the application's included, carry the object.
            using IDisposable? scope = _log.BeginObjectScope(_kind, key.Namespace, key.Name);
            context.CancellationToken = deadline.Start(cancellationToken);
            long started = Stopwatch.GetTimestamp();
            bool success = false;
            string outcome = "error";
            using Activity? activity = KubernetesTelemetry.ActivitySource.HasListeners()
                ? KubernetesTelemetry.ActivitySource.StartActivity("reconcile " + _kind, ActivityKind.Internal)
                : null;
            activity?.SetTag("k8s.kind", _kind);
            activity?.SetTag("k8s.reconcile.pass", context.PassId);
            try
            {
                success = await PassAsync(key, context).ConfigureAwait(false);
                outcome = success ? "success" : "failure";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // A stop or the end of the leadership: no error, no backoff.
                Queue.Done(key, success: false);
                return;
            }
            catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
            {
                outcome = "timeout";
                _log.Error($"The pass {context.PassId} of {_kind} {key} exceeded its {Options.PassTimeout.TotalSeconds:0} s and was cancelled.");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _log.Error($"The pass {context.PassId} of {_kind} {key} failed.", exception);
            }
            finally
            {
                deadline.Stop();
            }
            activity?.SetTag("k8s.reconcile.outcome", outcome);
            if (OperatorTelemetry.PassDuration.Enabled)
            {
                OperatorTelemetry.PassDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds,
                    new TagList { { "k8s.kind", _kind }, { "k8s.reconcile.outcome", outcome } });
            }
            Queue.Done(key, success);
            if (success)
            {
                _progress.Mark();
            }
            else
            {
                Queue.AddWithBackoff(key);
            }
        }
    }

    /// <summary>One pass of a key: <see langword="false"/> when it failed and must be backed off.</summary>
    internal async ValueTask<bool> PassAsync(ResourceKey key, ReconcileContext context)
    {
        CancellationToken cancellationToken = context.CancellationToken;
        ResourceInformer<T> informer = _informer ?? throw new InvalidOperationException("The runtime does not run.");
        bool exists = informer.TryGet(key.Namespace, key.Name, out T? entity);
        if (exists)
        {
            Remember(key, entity!);
        }
        if (_replaced.TryGetValue(key, out T? replaced))
        {
            // Deleted, and created again before this pass: the end of the first is told before the second is looked at.
            await _controller.DeletedAsync(replaced, context).ConfigureAwait(false);
            _replaced.TryRemove(KeyValuePair.Create(key, replaced));
        }
        if (!exists || entity is null)
        {
            // Gone: the controller hears it once, with the last known state, which is dropped only once it heard it.
            if (_lastSeen.TryGetValue(key, out T? last))
            {
                await _controller.DeletedAsync(last, context).ConfigureAwait(false);
                // Unless another took its name meanwhile: Remember then has it among the replaced, told already.
                if (!_lastSeen.TryRemove(KeyValuePair.Create(key, last)))
                {
                    _replaced.TryRemove(KeyValuePair.Create(key, last));
                }
                if (last.Metadata?.Uid is { } uid)
                {
                    _keyByUid.TryRemove(uid, out _);
                }
            }
            Queue.Forget(key);
            StatusWriters<T>.Forget(_api, key);
            return true;
        }

        if (Options.FreshRead)
        {
            T? fresh = await _api.GetAsync<T>(key.Namespace, key.Name, cancellationToken).ConfigureAwait(false);
            if (fresh is null || fresh.Metadata?.Uid != entity.Metadata?.Uid)
            {
                // Gone, or replaced: the informer is about to say so, and its event queues the key.
                return true;
            }
            entity = fresh;
        }

        if (entity.Metadata?.DeletionTimestamp is null)
        {
            // The finalizer before anything else, pause included: a resource created paused is deleted in order too.
            if (_finalizer is not null && (!Finalizers.Has(entity, _finalizer.Identifier) || HasLegacy(entity)))
            {
                context.EnsureLeader();
                await Finalizers.EnsureAsync(_api, entity, _finalizer.Identifier, _finalizer.LegacyIdentifiers, cancellationToken).ConfigureAwait(false);
                Queue.Add(key);
                return true;
            }
            bool paused = IsPaused(entity);
            // The pass goes on with the resource as written: its status is the base of what the controller writes.
            if (Options.PausedCondition is not null && entity is IHasConditions && PauseToWrite(entity, paused))
            {
                entity = await WritePauseAsync(entity, paused, context).ConfigureAwait(false);
            }
            if (paused)
            {
                _log.Information($"The pass {context.PassId} of {_kind} {key} is skipped: {Options.PauseAnnotation}=true.");
                Queue.AddAfter(key, Options.PausedRecheck);
                return true;
            }

            context.EnsureLeader();
            ReconcileResult result = await _controller.ReconcileAsync(entity, context).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                _log.Warning($"The pass {context.PassId} of {_kind} {key} failed: {result.Error ?? "no reason given"}.");
                return false;
            }
            if (result.RequeueAfter is { } requeue)
            {
                Queue.AddAfter(key, requeue, result.Urgent);
            }
            else if (Options.Resync > TimeSpan.Zero)
            {
                // ±20 %, so that a restart does not resync everything in one wave.
                Queue.AddAfter(key, Options.Resync * (0.8 + (0.4 * Random.Shared.NextDouble())));
            }
            return true;
        }

        if (_finalizer is not null && Finalizers.HasAny(entity, _finalizer.Identifier, _finalizer.LegacyIdentifiers))
        {
            context.EnsureLeader();
            ReconcileResult result = await _finalizer.FinalizeAsync(entity, context).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                _log.Warning($"The finalizer of {_kind} {key} is not done (pass {context.PassId}): {result.Error ?? "no reason given"}.");
                return false;
            }
            context.EnsureLeader();
            await Finalizers.RemoveAsync(_api, entity, _finalizer.Identifier, _finalizer.LegacyIdentifiers, cancellationToken).ConfigureAwait(false);
        }
        return true;
    }

    private bool HasLegacy(T entity)
    {
        foreach (string legacy in _finalizer!.LegacyIdentifiers)
        {
            if (Finalizers.Has(entity, legacy))
            {
                return true;
            }
        }
        return false;
    }

    private bool IsPaused(T entity)
        => Options.PauseAnnotation is { } annotation
            && entity.Metadata?.Annotations?.TryGetValue(annotation, out string? value) == true
            && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Says the pause in the status, and clears it once lifted: a paused resource once reported itself ready while nothing
    /// ran, and a lifted pause stayed in the status for hours (mssql-operator). A patch of the conditions guarded by the
    /// version read, and not a server-side apply: applied under the manager the controller applies its status with, one
    /// condition alone removes the rest of the status.
    /// </summary>
    private async ValueTask<T> WritePauseAsync(T entity, bool paused, ReconcileContext context)
    {
        context.EnsureLeader();
        try
        {
            T? written = await _api.OptimisticUpdateStatusAsync<T>(entity.Metadata!.Namespace, entity.Metadata.Name!, read =>
            {
                // The cache may be behind the last write: what is stored decides.
                if (read.Metadata?.Uid == entity.Metadata.Uid && PauseToWrite(read, paused))
                {
                    SetPause(read, paused);
                }
            }, new WriteOptions { FieldManager = Options.FieldManager }, cancellationToken: context.CancellationToken).ConfigureAwait(false);
            _log.Information($"{_kind} {context.Key} is {(paused ? "paused" : "no longer paused")}.");
            return written?.Metadata?.Uid == entity.Metadata.Uid ? written! : entity;
        }
        catch (KubernetesConflictException)
        {
            _log.Debug($"The pause of {_kind} {context.Key} could not be written in its status, which kept changing.");
        }
        catch (KubernetesApiException exception) when (!exception.IsForbidden)
        {
            _log.Debug($"The pause of {_kind} {context.Key} could not be written in its status ({(int)exception.StatusCode}).");
        }
        return entity;
    }

    private bool PauseToWrite(T entity, bool paused)
    {
        List<V1Condition>? conditions = ((IHasConditions)entity).GetConditions(create: false);
        V1Condition? shown = Conditions.Find(conditions, Options.PausedCondition!);
        return paused
            ? shown?.Status != Conditions.True || (Options.ReadyCondition is { } ready && Conditions.Find(conditions, ready)?.Status != Conditions.False)
            : shown?.Status == Conditions.True;
    }

    private void SetPause(T entity, bool paused)
    {
        List<V1Condition> conditions = ((IHasConditions)entity).GetConditions(create: true)!;
        string reason = paused ? "Paused" : "Resumed";
        string message = paused
            ? $"Reconciliation is paused by the {Options.PauseAnnotation} annotation."
            : $"The {Options.PauseAnnotation} annotation was removed: reconciliation runs again.";
        DateTimeOffset now = _time.GetUtcNow();
        long? generation = entity.Metadata?.Generation;
        Conditions.Set(conditions, Options.PausedCondition!, paused ? Conditions.True : Conditions.False, reason, message, generation, now);
        if (paused && Options.ReadyCondition is { } ready)
        {
            Conditions.Set(conditions, ready, Conditions.False, reason, message, generation, now);
        }
    }
}

/// <summary>The engine's instruments, on the library's meter (PLAN §4.6).</summary>
internal static class OperatorTelemetry
{
    internal static readonly System.Diagnostics.Metrics.Histogram<double> PassDuration = KubernetesTelemetry.Meter.CreateHistogram<double>(
        "k8s.operator.reconcile.duration", "s", "Duration of the reconcile passes, by kind and outcome.");

    // The runtimes that run, for the queue gauges.
    private static readonly ConcurrentDictionary<IQueueGauge, byte> s_queues = new();

    internal static readonly System.Diagnostics.Metrics.ObservableGauge<int> QueueDepth = KubernetesTelemetry.Meter.CreateObservableGauge(
        "k8s.operator.queue.depth", () => Measure<int>(static q => q.Depth, static (a, b) => a + b), "{key}", "Keys waiting in the runtimes' queues, by kind.");

    internal static readonly System.Diagnostics.Metrics.ObservableGauge<int> QueueInFlight = KubernetesTelemetry.Meter.CreateObservableGauge(
        "k8s.operator.queue.in_flight", () => Measure<int>(static q => q.InFlight, static (a, b) => a + b), "{key}", "Passes in flight in the runtimes, by kind.");

    internal static readonly System.Diagnostics.Metrics.ObservableGauge<double> QueueOldest = KubernetesTelemetry.Meter.CreateObservableGauge(
        "k8s.operator.queue.oldest", () => Measure<double>(static q => q.OldestWaiting.TotalSeconds, Math.Max), "s", "Age of the oldest key waiting in the runtimes' queues, by kind.");

    internal static readonly System.Diagnostics.Metrics.ObservableGauge<double> PassOldest = KubernetesTelemetry.Meter.CreateObservableGauge(
        "k8s.operator.reconcile.oldest", () => Measure<double>(static q => q.OldestInFlight.TotalSeconds, Math.Max), "s", "Age of the oldest pass in flight in the runtimes, by kind.");

    internal static readonly System.Diagnostics.Metrics.ObservableGauge<double> SinceSuccess = KubernetesTelemetry.Meter.CreateObservableGauge(
        "k8s.operator.reconcile.since_success", () => Measure(static q => q.SinceSuccess?.TotalSeconds, Math.Max), "s",
        "Time since a pass last succeeded, by kind, or since the runtime acts when none has; nothing where the process does not lead, or has no object to reconcile.");

    internal static void Track(IQueueGauge queue) => s_queues.TryAdd(queue, 0);

    internal static void Untrack(IQueueGauge queue) => s_queues.TryRemove(queue, out _);

    // One measurement per kind: two runtimes of a kind (one per namespace, say) would otherwise give two series with the
    // same tags, which an exporter keeps one of, or refuses.
    private static List<System.Diagnostics.Metrics.Measurement<TValue>> Measure<TValue>(Func<IQueueGauge, TValue?> read, Func<TValue, TValue, TValue> combine)
        where TValue : struct
    {
        var kinds = new Dictionary<string, TValue>(StringComparer.Ordinal);
        foreach (KeyValuePair<IQueueGauge, byte> pair in s_queues)
        {
            if (read(pair.Key) is not { } value)
            {
                continue;
            }
            kinds[pair.Key.Kind] = kinds.TryGetValue(pair.Key.Kind, out TValue seen) ? combine(seen, value) : value;
        }
        var measurements = new List<System.Diagnostics.Metrics.Measurement<TValue>>(kinds.Count);
        foreach (KeyValuePair<string, TValue> kind in kinds)
        {
            measurements.Add(new System.Diagnostics.Metrics.Measurement<TValue>(kind.Value, new KeyValuePair<string, object?>("k8s.kind", kind.Key)));
        }
        return measurements;
    }

    internal static readonly System.Diagnostics.Metrics.Counter<long> EventsDropped = KubernetesTelemetry.Meter.CreateCounter<long>(
        "k8s.events.dropped", "{event}", "Events dropped: queue full, memory full, or refused by the API server.");
}

/// <summary>What the queue gauges read of a runtime.</summary>
internal interface IQueueGauge
{
    string Kind { get; }

    int Depth { get; }

    int InFlight { get; }

    TimeSpan OldestWaiting { get; }

    TimeSpan OldestInFlight { get; }

    /// <summary>Since the last success; <see langword="null"/> where there is nothing to say: no leadership, no object.</summary>
    TimeSpan? SinceSuccess { get; }
}

/// <summary>When the passes of a runtime last succeeded: since it acts, until one does.</summary>
internal sealed class Progress(TimeProvider time)
{
    private long _at;

    public TimeSpan? Elapsed => Volatile.Read(ref _at) is var at and not 0 ? time.GetElapsedTime(at) : null;

    public void Mark() => Volatile.Write(ref _at, time.GetTimestamp() is var now and not 0 ? now : 1);

    public void Stop() => Volatile.Write(ref _at, 0);
}

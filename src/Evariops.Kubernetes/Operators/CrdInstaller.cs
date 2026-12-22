using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Operators;

/// <summary>How a <see cref="CrdInstaller"/> applies. Its field manager is the application's (PLAN F2).</summary>
public sealed record CrdInstallerOptions
{
    /// <summary>The field manager the CRDs are applied under, the application's.</summary>
    public required string FieldManager { get; init; }

    /// <summary>
    /// Takes over the fields another manager owns. Off by default: a CRD another tool manages (a GitOps tool, a chart) is
    /// reported and left to it, instead of two owners rewriting it in turn (PLAN F5).
    /// </summary>
    public bool Force { get; init; }

    /// <summary>The first wait before trying again, after a failure or while a CRD is not established.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The longest wait before trying again.</summary>
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Installs the application's CRDs at its start, by server-side apply, when the application asks for it (PLAN L4, F3,
/// F5): nothing installs a CRD by default. It applies them under the application's field manager, by the leader alone,
/// waits until the API server serves them (<c>Established</c>), then opens <see cref="Gate"/>, which the runtimes of
/// these resources wait for before they watch.
/// </summary>
/// <remarks>
/// <para>A follower does not apply: it opens its gate once the CRDs are served, so that its informers are warm when it
/// takes over. Each new leadership applies again, so that the CRDs of a new version are applied by its first leader,
/// whatever an earlier version left. Without leadership (one process), it applies once.</para>
/// <para>It must not share the CRDs with a tool that manages them too (Argo CD, Flux, a Helm chart): with two owners,
/// each rewrites the other's fields at each turn. Without <see cref="CrdInstallerOptions.Force"/>, the API server
/// reports the other owner's fields as a conflict: the installer logs it, and leaves the CRD as it is.</para>
/// <para>The role needs <c>get</c> and <c>patch</c> on <c>customresourcedefinitions</c>, a cluster-wide right that a
/// deployment managed by GitOps usually does not give: there, leave the installer off.</para>
/// </remarks>
public sealed class CrdInstaller
{
    private readonly KubernetesApi _api;
    private readonly IReadOnlyList<V1CustomResourceDefinition> _definitions;
    private readonly ILeadership? _leadership;
    private readonly TimeProvider _time;
    private readonly KubernetesLog _log;
    private long? _warnedAt;

    /// <summary>An installer of CRDs.</summary>
    /// <param name="api">The client.</param>
    /// <param name="definitions">The CRDs, each with its name.</param>
    /// <param name="options">The field manager, and whether to take over another manager's fields.</param>
    /// <param name="leadership">The leadership the applies wait for; <see langword="null"/> for a single process.</param>
    public CrdInstaller(KubernetesApi api, IReadOnlyList<V1CustomResourceDefinition> definitions, CrdInstallerOptions options, ILeadership? leadership = null)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.FieldManager, nameof(options));
        foreach (V1CustomResourceDefinition definition in definitions)
        {
            if (string.IsNullOrEmpty(definition?.Metadata?.Name))
            {
                throw new ArgumentException("Each CRD has a name.", nameof(definitions));
            }
        }
        _api = api;
        _definitions = definitions;
        Options = options;
        _leadership = leadership;
        _time = api.Options.TimeProvider;
        _log = new KubernetesLog(api.Options.Log, "Evariops.Kubernetes.Operators");
    }

    /// <summary>The field manager, and whether to take over another manager's fields.</summary>
    public CrdInstallerOptions Options { get; }

    /// <summary>Opened once every CRD is served. Give it to the runtimes of these resources (<see cref="EntityRuntimeOptions.SchemaGate"/>).</summary>
    public SchemaGate Gate { get; } = new();

    /// <summary>
    /// Applies when leading, waits for the CRDs to be served, opens <see cref="Gate"/>; then, with a leadership, applies
    /// again at each new leadership, until <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    /// <param name="cancellationToken">Stops the installer.</param>
    /// <returns>A task that completes once stopped, or once done without leadership.</returns>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        LeadershipTerm? appliedTerm = null;
        bool applied = false;
        int failures = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The end before the term: a leadership that replaces this one in between has cancelled the end read, and
                // its own term is found at the next turn.
                CancellationToken ended = _leadership?.LeadershipEnded ?? default;
                LeadershipTerm? term = _leadership?.Term;
                bool leading = _leadership is null || term is not null;
                bool done = true;
                if (leading && (!applied || (_leadership is not null && appliedTerm != term)))
                {
                    done = await ApplyAsync(cancellationToken).ConfigureAwait(false);
                    if (done)
                    {
                        applied = true;
                        appliedTerm = term;
                    }
                }
                if (done && !Gate.IsOpen)
                {
                    done = await ServedAsync(cancellationToken).ConfigureAwait(false);
                    if (done)
                    {
                        Gate.Open();
                        _log.Information($"The CRDs are served ({_definitions.Count}).");
                    }
                }
                if (!done)
                {
                    await Task.Delay(Delay(failures++), _time, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                failures = 0;
                if (_leadership is null)
                {
                    return;
                }
                if (term is not null)
                {
                    // Leading, applied, served: the next apply is at the next leadership.
                    using var over = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ended);
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, _time, over.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                    }
                }
                else
                {
                    await NextLeadership.WaitAsync(_leadership, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Applies each CRD; false when one failed for a reason that may pass.</summary>
    private async Task<bool> ApplyAsync(CancellationToken cancellationToken)
    {
        foreach (V1CustomResourceDefinition definition in _definitions)
        {
            string name = definition.Metadata!.Name!;
            try
            {
                await _api.ApplyAsync(definition, Options.FieldManager, Options.Force, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (KubernetesApiException exception) when (exception.IsConflict)
            {
                // Another manager owns fields of it: left to that owner, said each time this process applies.
                _log.Warning($"The CRD {name} has fields another manager owns; it is left as it is ({exception.Message}). Leave it to one owner, or set Force.");
            }
            catch (KubernetesApiException exception) when (!exception.IsInvalid)
            {
                Failed($"The CRD {name} could not be applied ({(int)exception.StatusCode} {exception.Reason}); trying again.", exception);
                return false;
            }
            catch (Exception exception) when (exception is not (KubernetesApiException or OutOfMemoryException) && !cancellationToken.IsCancellationRequested)
            {
                Failed($"The CRD {name} could not be applied ({exception.Message}); trying again.", exception);
                return false;
            }
        }
        return true;
    }

    /// <summary>Whether every CRD is established; a refused name is said.</summary>
    private async Task<bool> ServedAsync(CancellationToken cancellationToken)
    {
        foreach (V1CustomResourceDefinition definition in _definitions)
        {
            string name = definition.Metadata!.Name!;
            V1CustomResourceDefinition? stored;
            try
            {
                stored = await _api.GetAsync<V1CustomResourceDefinition>(null, name, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
            {
                Failed($"The CRD {name} could not be read ({exception.Message}); trying again.", exception);
                return false;
            }
            bool established = false;
            foreach (V1CustomResourceDefinitionCondition condition in stored?.Status?.Conditions ?? [])
            {
                if (condition.Type == "Established" && condition.Status == "True")
                {
                    established = true;
                }
                else if (condition.Type == "NamesAccepted" && condition.Status == "False")
                {
                    Failed($"The names of the CRD {name} are refused: {condition.Message}", null);
                }
            }
            if (!established)
            {
                _log.Debug($"The CRD {name} is {(stored is null ? "missing" : "not established yet")}.");
                return false;
            }
        }
        return true;
    }

    private TimeSpan Delay(int failures)
    {
        long ticks = Options.RetryDelay.Ticks << Math.Min(failures, 16);
        return TimeSpan.FromTicks(Math.Min(ticks, Options.MaxRetryDelay.Ticks));
    }

    /// <summary>A failure that repeats is a warning once a minute, a debug line otherwise.</summary>
    private void Failed(string message, Exception? exception)
    {
        if (_warnedAt is not { } warned || _time.GetElapsedTime(warned) >= TimeSpan.FromMinutes(1))
        {
            _warnedAt = _time.GetTimestamp();
            _log.Warning($"{message}", exception);
        }
        else
        {
            _log.Debug($"{message}");
        }
    }
}

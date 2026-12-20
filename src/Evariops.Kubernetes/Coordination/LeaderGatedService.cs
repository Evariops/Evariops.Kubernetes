using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Operators;

namespace Evariops.Kubernetes.Coordination;

/// <summary>What a loop run under a leadership knows of it, and how it says it is alive.</summary>
public sealed class LeaderScope
{
    private readonly TimeProvider _time;
    private long _beat;

    /// <summary>A scope.</summary>
    /// <param name="term">The leadership's fencing token; <see langword="null"/> without leader election.</param>
    /// <param name="time">The clock of the heartbeat.</param>
    public LeaderScope(LeadershipTerm? term, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        Term = term;
        _time = time;
        Beat();
    }

    /// <summary>The fencing token of the leadership; <see langword="null"/> without leader election.</summary>
    public LeadershipTerm? Term { get; }

    /// <summary>Says the loop is alive; the heartbeat probe fails when it has not for its interval.</summary>
    public void Beat() => Volatile.Write(ref _beat, _time.GetUtcNow().UtcTicks);

    /// <summary>How long since the last heartbeat.</summary>
    public TimeSpan SinceBeat => TimeSpan.FromTicks(_time.GetUtcNow().UtcTicks - Volatile.Read(ref _beat));
}

/// <summary>
/// A loop that runs only where this process leads (PLAN L5): a sweep, a scheduler, a publisher of facts. It waits for the
/// leadership, runs under a token cancelled when the leadership ends, and runs again under the next one; without leader
/// election it runs once. The leadership checks spdk repeated by hand in some thirty loops live here, once.
/// </summary>
/// <remarks>
/// A loop that returns while its leadership lasts waits for the next one, not for a restart within the same term. A loop
/// that throws ends <see cref="RunAsync"/> with its exception: the host that runs it decides (Hosting stops the
/// application, which the orchestrator restarts).
/// </remarks>
public abstract class LeaderGatedService
{
    private readonly KubernetesLog _log;
    private LeaderScope? _scope;

    /// <summary>A loop.</summary>
    /// <param name="name">Its name, in the logs and its probe: <c>sweeper</c>.</param>
    /// <param name="leadership">The leadership it runs under; <see langword="null"/> to run without one.</param>
    /// <param name="time">The clock of its heartbeat; the system's by default.</param>
    /// <param name="log">Where its starts are logged.</param>
    protected LeaderGatedService(string name, ILeadership? leadership, TimeProvider? time = null, IKubernetesLog? log = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Name = name;
        Leadership = leadership;
        Time = time ?? TimeProvider.System;
        _log = new KubernetesLog(log ?? NullKubernetesLog.Instance, "Evariops.Kubernetes.Coordination");
    }

    /// <summary>The loop's name.</summary>
    public string Name { get; }

    /// <summary>The leadership it runs under.</summary>
    public ILeadership? Leadership { get; }

    /// <summary>The clock of its heartbeat.</summary>
    public TimeProvider Time { get; }

    /// <summary>The current run's scope; <see langword="null"/> while it does not run.</summary>
    public LeaderScope? Scope => Volatile.Read(ref _scope);

    /// <summary>
    /// The liveness of the loop: its heartbeat within <paramref name="heartbeat"/> while it runs; healthy while it waits
    /// for a leadership.
    /// </summary>
    /// <param name="heartbeat">How long it may stay silent.</param>
    /// <returns>The probe, named after the loop: <c>sweeper-heartbeat</c>.</returns>
    public IProbe HeartbeatProbe(TimeSpan heartbeat) => new Heartbeat(this, heartbeat);

    /// <summary>Runs the loop under each leadership in turn, until <paramref name="cancellationToken"/> is cancelled.</summary>
    /// <param name="cancellationToken">Stops it.</param>
    /// <returns>A task that completes once stopped.</returns>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (Leadership is null)
        {
            await RunScopeAsync(new LeaderScope(null, Time), cancellationToken).ConfigureAwait(false);
            return;
        }
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Leadership.WaitForLeadershipAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            using var leading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Leadership.LeadershipEnded);
            LeadershipTerm? term = Leadership.Term;
            _log.Information($"The leader-gated loop {Name} starts, under term {term?.ToString() ?? "none"}.");
            try
            {
                await RunScopeAsync(new LeaderScope(term, Time), leading.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (leading.IsCancellationRequested)
            {
            }
            // A loop that returns while still leading waits for the next leadership, not for the end of this one.
            if (Leadership.IsLeader && !cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, Time, leading.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (leading.IsCancellationRequested)
                {
                }
            }
        }
    }

    private async Task RunScopeAsync(LeaderScope scope, CancellationToken leading)
    {
        Volatile.Write(ref _scope, scope);
        try
        {
            await RunLeadingAsync(scope, leading).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _scope, null);
        }
    }

    /// <summary>The loop, under one leadership, until <paramref name="leading"/> is cancelled.</summary>
    /// <param name="scope">The leadership's term, and the heartbeat.</param>
    /// <param name="leading">Cancelled when the leadership ends or the loop is stopped.</param>
    /// <returns>A task that completes when the loop stops.</returns>
    protected abstract Task RunLeadingAsync(LeaderScope scope, CancellationToken leading);

    private sealed class Heartbeat(LeaderGatedService service, TimeSpan heartbeat) : IProbe
    {
        public string Name => service.Name.ToLowerInvariant() + "-heartbeat";

        public ValueTask<ProbeResult> CheckAsync(CancellationToken cancellationToken = default)
        {
            if (service.Scope is not { } scope)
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

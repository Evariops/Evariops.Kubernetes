namespace Evariops.Kubernetes.Pods;

/// <summary>How a pod drains before it stops (PLAN L7).</summary>
public sealed record DrainOptions
{
    /// <summary>
    /// How long the readiness is down while the requests are still served: the time a Service takes to drop the pod from
    /// its endpoints, and kube-proxy, or the API server calling a webhook, to stop sending it requests. Zero for a pod
    /// reached by its address alone, whose clients go elsewhere at the first refusal.
    /// </summary>
    public TimeSpan EndpointPropagation { get; init; } = TimeSpan.Zero;

    /// <summary>
    /// The longest wait for the requests in flight, after which the drain returns anyway: below the pod's
    /// <c>terminationGracePeriodSeconds</c>, with room left for the host's own stop after SIGTERM.
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>The clock; the system's by default.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>The outcome of a drain.</summary>
/// <param name="Complete">Whether every request in flight ended before the timeout.</param>
/// <param name="InFlight">The requests still in flight when the drain returned.</param>
/// <param name="Elapsed">How long the drain took, the endpoints' propagation included.</param>
public sealed record DrainResult(bool Complete, int InFlight, TimeSpan Elapsed);

/// <summary>Work abandoned because the pod drains: the caller redoes it elsewhere or later (503, <c>Unavailable</c>).</summary>
public sealed class DrainingException : Exception
{
    /// <summary>The pod drains.</summary>
    public DrainingException()
        : base("The pod is draining: the work was abandoned, to be redone elsewhere or later.")
    {
    }

    /// <summary>The pod drains.</summary>
    /// <param name="message">The message.</param>
    public DrainingException(string message)
        : base(message)
    {
    }

    /// <summary>The pod drains.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cancellation.</param>
    public DrainingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// A request counted by the drain; disposing it ends it, once: disposed again, by a copy too, it changes nothing.
/// </summary>
public readonly struct DrainTicket : IDisposable, IEquatable<DrainTicket>
{
    private readonly Admission? _admission;

    internal DrainTicket(DrainCoordinator coordinator) => _admission = new Admission(coordinator);

    /// <summary>Whether the request may go on: <see langword="false"/> once the pod refuses new requests.</summary>
    public bool Admitted => _admission is not null;

    /// <summary>Ends the request.</summary>
    public void Dispose() => _admission?.End();

    /// <inheritdoc/>
    public bool Equals(DrainTicket other) => ReferenceEquals(_admission, other._admission);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is DrainTicket other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => _admission?.GetHashCode() ?? 0;

    // The request's own state, which every copy of its ticket shares: the count goes down once.
    private sealed class Admission(DrainCoordinator coordinator)
    {
        private int _ended;

        public void End()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
            {
                coordinator.Exit();
            }
        }
    }

    /// <summary>Whether two tickets are the same.</summary>
    /// <param name="left">A ticket.</param>
    /// <param name="right">Another.</param>
    /// <returns>Whether they are equal.</returns>
    public static bool operator ==(DrainTicket left, DrainTicket right) => left.Equals(right);

    /// <summary>Whether two tickets differ.</summary>
    /// <param name="left">A ticket.</param>
    /// <param name="right">Another.</param>
    /// <returns>Whether they differ.</returns>
    public static bool operator !=(DrainTicket left, DrainTicket right) => !left.Equals(right);
}

/// <summary>
/// The drain of a pod that stops (PLAN L7): asked by its preStop hook, or by SIGTERM when it has none. The readiness
/// falls first, while the requests are still served for <see cref="DrainOptions.EndpointPropagation"/>; then the new
/// requests are refused, the work that can be redone is abandoned (<see cref="Abandoned"/>), and the drain waits for the
/// requests in flight, up to <see cref="DrainOptions.Timeout"/>. One coordinator per process, and one drain: every call
/// of <see cref="DrainAsync"/> waits for the same.
/// </summary>
public sealed class DrainCoordinator : IDisposable
{
    private const int Serving = 0;
    private const int Leaving = 1;
    private const int Refusing = 2;

    private readonly DrainOptions _options;
    private readonly CancellationTokenSource _abandoned = new();
    private readonly TaskCompletionSource _empty = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private Task<DrainResult>? _drain;
    private int _phase;
    private int _inFlight;

    /// <summary>A coordinator.</summary>
    /// <param name="options">The drain's options; the defaults when left out.</param>
    public DrainCoordinator(DrainOptions? options = null) => _options = options ?? new DrainOptions();

    /// <summary>The drain's options.</summary>
    public DrainOptions Options => _options;

    /// <summary>Whether the drain has started: the readiness answers 503 from there.</summary>
    public bool IsDraining => Volatile.Read(ref _phase) >= Leaving;

    /// <summary>Whether the new requests are refused.</summary>
    public bool IsRefusing => Volatile.Read(ref _phase) >= Refusing;

    /// <summary>The requests in flight.</summary>
    public int InFlight => Math.Max(0, Volatile.Read(ref _inFlight));

    /// <summary>
    /// Cancelled when the pod starts refusing requests: a long-lived request (a stream) ends there, or the drain waits it
    /// out; the work the caller can redo elsewhere ends there too (<see cref="AbandonOnDrainAsync{T}"/>).
    /// </summary>
    public CancellationToken Abandoned => _abandoned.Token;

    /// <summary>
    /// Counts a request, before reading whether the pod refuses: a drain that starts in between either sees this request
    /// and waits for it, or is seen by it, and the request goes no further. Dispose the ticket when the request ends,
    /// admitted or not.
    /// </summary>
    /// <returns>The ticket; not <see cref="DrainTicket.Admitted"/> once the pod refuses.</returns>
    public DrainTicket Enter()
    {
        Interlocked.Increment(ref _inFlight);
        if (Volatile.Read(ref _phase) >= Refusing)
        {
            Exit();
            return default;
        }
        return new DrainTicket(this);
    }

    internal void Exit()
    {
        // The count is read again after the phase: the zero this decrement made may be stale by the time the phase reads
        // Refusing, a request admitted in between (before the drain began refusing) and still in flight. A zero read after
        // the phase has no such request behind it: any request admitted was counted before the drain began refusing.
        if (Interlocked.Decrement(ref _inFlight) == 0 && Volatile.Read(ref _phase) >= Refusing && Volatile.Read(ref _inFlight) <= 0)
        {
            _empty.TrySetResult();
        }
    }

    /// <summary>
    /// Runs work the caller can redo elsewhere or later (a read-only comparison, say) under a token the drain cancels:
    /// the drain does not wait it out.
    /// </summary>
    /// <typeparam name="T">The result.</typeparam>
    /// <param name="work">The work.</param>
    /// <param name="cancellationToken">The caller's own cancellation.</param>
    /// <returns>The work's result.</returns>
    /// <exception cref="DrainingException">The drain abandoned the work.</exception>
    public async Task<T> AbandonOnDrainAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _abandoned.Token);
        try
        {
            return await work(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (_abandoned.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new DrainingException("The pod is draining: the work was abandoned, to be redone elsewhere or later.", exception);
        }
    }

    /// <summary>
    /// Drains: the first call starts the drain, every call waits for it. Cancelling the wait does not stop the drain:
    /// a pod that started to leave does not come back.
    /// </summary>
    /// <param name="cancellationToken">Cancels this caller's wait.</param>
    /// <returns>The outcome.</returns>
    public Task<DrainResult> DrainAsync(CancellationToken cancellationToken = default)
    {
        Task<DrainResult> drain;
        lock (_gate)
        {
            drain = _drain ??= RunAsync();
        }
        return drain.WaitAsync(cancellationToken);
    }

    private async Task<DrainResult> RunAsync()
    {
        TimeProvider time = _options.Time;
        long started = time.GetTimestamp();
        Interlocked.Exchange(ref _phase, Leaving);
        if (_options.EndpointPropagation > TimeSpan.Zero)
        {
            await Task.Delay(_options.EndpointPropagation, time).ConfigureAwait(false);
        }
        // A full fence between the phase written and the count read: see Enter.
        Interlocked.Exchange(ref _phase, Refusing);
        await _abandoned.CancelAsync().ConfigureAwait(false);
        if (Volatile.Read(ref _inFlight) <= 0)
        {
            _empty.TrySetResult();
        }
        bool complete = true;
        try
        {
            await _empty.Task.WaitAsync(_options.Timeout, time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The requests left are the host's own stop's, after SIGTERM.
            complete = false;
        }
        return new DrainResult(complete, InFlight, time.GetElapsedTime(started));
    }

    /// <inheritdoc/>
    public void Dispose() => _abandoned.Dispose();
}

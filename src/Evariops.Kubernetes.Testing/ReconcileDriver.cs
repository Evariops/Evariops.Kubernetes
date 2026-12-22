using Evariops.Kubernetes.Operators;

namespace Evariops.Kubernetes.Testing;

/// <summary>What one pass run by a <see cref="ReconcileDriver{T}"/> did.</summary>
/// <param name="Key">The key.</param>
/// <param name="Success">Whether it succeeded.</param>
/// <param name="Error">What it threw, if it did.</param>
public sealed record DrivenPass(ResourceKey Key, bool Success, Exception? Error);

/// <summary>
/// Runs the passes of an <see cref="EntityRuntime{T}"/> one at a time, on the test's thread, in the queue's order (PLAN
/// L4): the runtime watches as in production, and no worker runs. With a manual clock, deadlines and backoff move only
/// when the test moves the clock.
/// </summary>
/// <typeparam name="T">The resource.</typeparam>
public sealed class ReconcileDriver<T> : IAsyncDisposable
    where T : class, IKubernetesResource<T>
{
    private readonly EntityRuntime<T> _runtime;
    private readonly List<DrivenPass> _passes = [];

    private ReconcileDriver(EntityRuntime<T> runtime) => _runtime = runtime;

    /// <summary>The passes run, in order.</summary>
    public IReadOnlyList<DrivenPass> Passes => _passes;

    /// <summary>The runtime.</summary>
    public EntityRuntime<T> Runtime => _runtime;

    /// <summary>Starts the runtime's watch, without its workers, and waits until the cache holds every resource.</summary>
    /// <param name="runtime">A runtime that has not run.</param>
    /// <param name="cancellationToken">Cancels the start.</param>
    /// <returns>The driver; disposing it disposes the runtime.</returns>
    public static async Task<ReconcileDriver<T>> StartAsync(EntityRuntime<T> runtime, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        await runtime.StartManualAsync(cancellationToken).ConfigureAwait(false);
        return new ReconcileDriver<T>(runtime);
    }

    /// <summary>
    /// Waits until the runtime's cache has seen every write of <paramref name="server"/>: the changes a test made are
    /// queued before it runs the passes.
    /// </summary>
    /// <param name="server">The fake API server.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>A task that completes once settled.</returns>
    public async Task SettleAsync(FakeApiServer server, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        long target = server.ResourceVersion;
        // A bookmark brings the watch to the server's version even when the last writes were of other resources; it
        // follows the events of the writes already made.
        server.SendBookmarks();
        for (int i = 0; i < 1000; i++)
        {
            if (_runtime.Informer?.ResourceVersion is { } seen && long.TryParse(seen, out long version) && version >= target)
            {
                return;
            }
            await Task.Delay(5, cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException($"The cache of {T.Descriptor.Kind} did not reach version {target} within 5 s.");
    }

    /// <summary>Runs the next ready pass, if any.</summary>
    /// <param name="cancellationToken">Cancels the pass.</param>
    /// <returns>The pass; <see langword="null"/> when no key is ready.</returns>
    public async Task<DrivenPass?> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        if (!_runtime.Queue.TryTake(out ResourceKey key))
        {
            return null;
        }
        ReconcileContext context = _runtime.NewContext();
        context.Key = key;
        context.PassId = _runtime.NextPass();
        context.CancellationToken = cancellationToken;
        DrivenPass pass;
        try
        {
            bool success = await _runtime.PassAsync(key, context).ConfigureAwait(false);
            pass = new DrivenPass(key, success, null);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            pass = new DrivenPass(key, false, exception);
        }
        _runtime.Queue.Done(key, pass.Success);
        if (!pass.Success)
        {
            _runtime.Queue.AddWithBackoff(key);
        }
        _passes.Add(pass);
        return pass;
    }

    /// <summary>Runs the ready passes until none is left, settling on <paramref name="server"/> before each, if given.</summary>
    /// <param name="server">The fake API server the passes write to; its writes are waited for before the next pass.</param>
    /// <param name="maxPasses">The most passes to run: a loop that never settles fails instead of hanging.</param>
    /// <param name="cancellationToken">Cancels the passes.</param>
    /// <returns>The passes run.</returns>
    /// <exception cref="InvalidOperationException">More than <paramref name="maxPasses"/> passes were ready.</exception>
    public async Task<IReadOnlyList<DrivenPass>> RunUntilIdleAsync(FakeApiServer? server = null, int maxPasses = 100, CancellationToken cancellationToken = default)
    {
        var run = new List<DrivenPass>();
        while (true)
        {
            if (server is not null)
            {
                await SettleAsync(server, cancellationToken).ConfigureAwait(false);
            }
            if (await RunOnceAsync(cancellationToken).ConfigureAwait(false) is not { } pass)
            {
                return run;
            }
            run.Add(pass);
            if (run.Count > maxPasses)
            {
                throw new InvalidOperationException($"More than {maxPasses} passes of {T.Descriptor.Kind}: the reconciliation does not settle.");
            }
        }
    }

    /// <summary>Disposes the runtime.</summary>
    /// <returns>A task that completes once disposed.</returns>
    public ValueTask DisposeAsync() => _runtime.DisposeAsync();
}

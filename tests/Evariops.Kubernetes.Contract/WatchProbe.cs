using System.Threading.Channels;

namespace Evariops.Kubernetes.Contract;

/// <summary>A watch read in the background into a queue, for the contract's cases to wait on, event by event.</summary>
public sealed class WatchProbe<T> : IAsyncDisposable
    where T : class, IKubernetesResource<T>
{
    private readonly Channel<WatchEvent<T>> _events = Channel.CreateUnbounded<WatchEvent<T>>();
    private readonly CancellationTokenSource _stop;
    private readonly Task _pump;

    public WatchProbe(KubernetesApi api, string? ns, WatchOptions options, CancellationToken cancellationToken)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _pump = Task.Run(async () =>
        {
            try
            {
                await foreach (WatchEvent<T> next in api.WatchAsync<T>(ns, options, _stop.Token).ConfigureAwait(false))
                {
                    _events.Writer.TryWrite(next);
                }
                _events.Writer.TryComplete();
            }
            catch (Exception exception)
            {
                _events.Writer.TryComplete(exception);
            }
        }, CancellationToken.None);
    }

    /// <summary>The next event, bookmarks included; throws when the watch failed or ended, or after the timeout.</summary>
    public async Task<WatchEvent<T>> NextAsync(TimeSpan? timeout = null)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        wait.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
        try
        {
            return await _events.Reader.ReadAsync(wait.Token).ConfigureAwait(false);
        }
        catch (ChannelClosedException exception) when (exception.InnerException is { } inner)
        {
            throw inner;
        }
        catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
        {
            throw new ContractException("No watch event within the time allowed.");
        }
    }

    /// <summary>The next event that is not a bookmark.</summary>
    public async Task<WatchEvent<T>> NextChangeAsync(TimeSpan? timeout = null)
    {
        while (true)
        {
            WatchEvent<T> next = await NextAsync(timeout).ConfigureAwait(false);
            if (next.Type != WatchEventType.Bookmark)
            {
                return next;
            }
        }
    }

    /// <summary>Whether the watch has ended, cleanly or not.</summary>
    public bool Ended => _events.Reader.Completion.IsCompleted;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await _pump.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // The stop asked for just above.
        }
        _stop.Dispose();
    }
}

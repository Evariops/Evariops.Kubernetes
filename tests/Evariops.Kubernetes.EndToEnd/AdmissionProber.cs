using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.EndToEnd;

/// <summary>
/// Admissions, one every 200 ms, through both webhooks: a greeting created in dry run, which the API server sends to the
/// mutating webhook, then the validating one, and stores nowhere. Counts those answered and those that failed.
/// </summary>
public sealed class AdmissionProber : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly List<string> _failures = [];
    private Task? _loop;
    private int _answered;

    /// <summary>What a prober saw.</summary>
    /// <param name="Answered">Admissions answered.</param>
    /// <param name="Failed">Admissions that failed.</param>
    /// <param name="First">The first failures' messages.</param>
    public readonly record struct Result(int Answered, int Failed, IReadOnlyList<string> First)
    {
        /// <inheritdoc/>
        public override string ToString()
            => $"{Answered} admissions answered, {Failed} failed{(First.Count > 0 ? ": " + string.Join(" | ", First) : "")}";
    }

    /// <summary>Starts probing.</summary>
    /// <param name="api">The client.</param>
    /// <param name="ns">The namespace.</param>
    /// <returns>The prober.</returns>
    public static AdmissionProber Start(KubernetesApi api, string ns)
    {
        var prober = new AdmissionProber();
        prober._loop = prober.LoopAsync(api, ns);
        return prober;
    }

    private async Task LoopAsync(KubernetesApi api, string ns)
    {
        var dryRun = new WriteOptions { DryRun = true };
        int i = 0;
        while (!_stop.IsCancellationRequested)
        {
            var greeting = new Greeting
            {
                Metadata = new V1ObjectMeta { Name = "probe-" + i++, Namespace = ns },
                Spec = new GreetingSpec { Message = "hello" },
            };
            try
            {
                Greeting admitted = await api.CreateAsync(greeting, dryRun, _stop.Token);
                if (admitted.Spec?.Times == 1)
                {
                    Interlocked.Increment(ref _answered);
                }
                else
                {
                    Fail("admitted without the mutating webhook's default");
                }
            }
            catch (KubernetesApiException e)
            {
                Fail(e.Message);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                return;
            }
            try
            {
                await Task.Delay(200, _stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void Fail(string message)
    {
        lock (_failures)
        {
            _failures.Add(TimeProvider.System.GetUtcNow().ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture) + " " + message);
        }
    }

    /// <summary>Stops probing.</summary>
    /// <returns>What it saw.</returns>
    public async Task<Result> StopAsync()
    {
        await _stop.CancelAsync();
        if (_loop is not null)
        {
            await _loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        lock (_failures)
        {
            return new Result(Volatile.Read(ref _answered), _failures.Count, _failures.GetRange(0, Math.Min(5, _failures.Count)));
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _stop.Dispose();
    }
}

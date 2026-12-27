using System.Net;
using System.Net.Http.Headers;

namespace Evariops.Kubernetes.Allocations.Tests;

/// <summary>Bytes allocated per call by the current thread, after warm-up.</summary>
internal static class Measure
{
    public const int Iterations = 2_000;

    /// <summary>The bytes of one call, a round's total divided: less than one byte a call shows as none (<see cref="Total"/>).</summary>
    public static long Bytes(Action operation, int iterations = Iterations, int warmup = 200, int rounds = 3)
        => Total(operation, iterations, warmup, rounds) / iterations;

    /// <summary>
    /// Holds an operation to allocate nothing: not a byte in a whole round. Divided by the calls, a box in one call out of
    /// a hundred, or a table that grows, went for none.
    /// </summary>
    public static void Nothing(string what, Action operation)
    {
        long total = Total(operation);
        Report($"{what}: {total} B in {Iterations} calls");
        Assert.Equal(0, total);
    }

    /// <summary>The bytes of a whole round of calls.</summary>
    public static long Total(Action operation, int iterations = Iterations, int warmup = 200, int rounds = 3)
    {
        for (int i = 0; i < warmup; i++)
        {
            operation();
        }
        // The least of a few rounds: what the runtime grows now and then (its timer queue, under the deadlines) falls in
        // one round, not in the steady cost of the operation.
        long least = long.MaxValue;
        for (int round = 0; round < rounds; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < iterations; i++)
            {
                operation();
            }
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return least;
    }

    /// <summary>
    /// The bytes one call allocates on every thread: for what waits, as a request does on a network. The tests that use
    /// it run alone (<see cref="ProcessWide"/>). A few dozen bytes move from one run to another.
    /// </summary>
    public static async Task<long> EveryThreadAsync(Func<Task> operation, int iterations = 5_000, int warmup = 500, int rounds = 3)
    {
        for (int i = 0; i < warmup; i++)
        {
            await operation();
        }
        long least = long.MaxValue;
        for (int round = 0; round < rounds; round++)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            for (int i = 0; i < iterations; i++)
            {
                await operation();
            }
            least = Math.Min(least, GC.GetTotalAllocatedBytes(precise: true) - before);
        }
        return least / iterations;
    }

    /// <summary>
    /// The bytes one asynchronous operation allocates when what it waits for comes <see cref="Later"/>: this thread starts
    /// it, sees it wait, then delivers what it waits for, one wait after the other. So every method that awaits goes to the
    /// heap, each time, and the thread's count is the operation's to the byte: with a pool thread that delivers, the
    /// answer is there before the wait one time out of some, and the count moves.
    /// </summary>
    public static long Awaited(Func<Task> operation, int iterations = Iterations, int warmup = 200)
    {
        SynchronizationContext? context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            return Bytes(() => Later.Complete(operation()), iterations, warmup);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }

    /// <summary>
    /// Writes a measure to the test's output and, when <c>EVARIOPS_ALLOCATIONS_REPORT</c> names a file, to that file:
    /// the numbers of annex C come from there.
    /// </summary>
    public static void Report(string line)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        if (Environment.GetEnvironmentVariable("EVARIOPS_ALLOCATIONS_REPORT") is { Length: > 0 } path)
        {
            lock (typeof(Measure))
            {
                File.AppendAllText(path, $"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}: {line}{Environment.NewLine}");
            }
        }
    }

    /// <summary>The result of an asynchronous call that completed synchronously.</summary>
    public static T Completed<T>(ValueTask<T> task)
        => task.IsCompletedSuccessfully ? task.Result : throw new InvalidOperationException("The call did not complete synchronously.");

    /// <summary>Runs an asynchronous call that must complete synchronously, so that this thread did all its work.</summary>
    public static void Synchronously<T>(Task<T> task)
    {
        if (!task.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("The measured call did not complete synchronously: the thread's count would miss part of it.");
        }
        _ = task.Result;
    }

    /// <summary>Runs an asynchronous call that must complete synchronously, so that this thread did all its work.</summary>
    public static void Synchronously<T>(ValueTask<T> task)
    {
        if (!task.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("The measured call did not complete synchronously: the thread's count would miss part of it.");
        }
        _ = task.Result;
    }
}

/// <summary>
/// An API server reduced to one answer, given at once: what SocketsHttpHandler allocates for a response (the message,
/// its headers, its content) without the network, so that the floor is the same in every measure.
/// </summary>
internal sealed class StaticHandler(byte[] body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
{
    private static readonly MediaTypeHeaderValue Json = new("application/json");

    public HttpResponseMessage Answer()
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = Json;
        return new HttpResponseMessage(status) { Content = content };
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(Answer());

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) => Answer();
}

/// <summary>A wait that ends when the thread that waits says so (<see cref="Measure.Awaited"/>).</summary>
internal readonly struct Later : System.Runtime.CompilerServices.ICriticalNotifyCompletion
{
    [ThreadStatic]
    private static Queue<Action>? t_waiting;

    public static Later Now => default;

    public bool IsCompleted => false;

    public Later GetAwaiter() => this;

    public void GetResult()
    {
    }

    public void OnCompleted(Action continuation) => (t_waiting ??= new Queue<Action>()).Enqueue(continuation);

    public void UnsafeOnCompleted(Action continuation) => OnCompleted(continuation);

    /// <summary>Ends this thread's waits, the oldest first, until <paramref name="task"/> is over.</summary>
    public static void Complete(Task task)
    {
        while (!task.IsCompleted)
        {
            if (t_waiting is null || !t_waiting.TryDequeue(out Action? continuation))
            {
                throw new InvalidOperationException("The call waits for something else: the thread's count would miss part of it.");
            }
            continuation();
        }
        task.GetAwaiter().GetResult();
    }
}

/// <summary>
/// The same answer as a network gives it: the headers later, then the body later. Every method that awaits the response
/// goes to the heap, which <see cref="StaticHandler"/>'s answers hide.
/// </summary>
internal sealed class YieldingHandler(byte[] body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
{
    private static readonly MediaTypeHeaderValue Json = new("application/json");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Later.Now;
        var content = new StreamContent(new YieldingStream(body));
        content.Headers.ContentType = Json;
        content.Headers.ContentLength = body.Length;
        return new HttpResponseMessage(status) { Content = content };
    }

    /// <summary>What the handler itself allocates for an answer, its body read.</summary>
    public async Task FloorAsync(HttpRequestMessage request, byte[] buffer)
    {
        using HttpResponseMessage response = await SendAsync(request, CancellationToken.None);
        Stream stream = await response.Content.ReadAsStreamAsync();
        while (await stream.ReadAsync(buffer) > 0)
        {
        }
    }

    private sealed class YieldingStream(byte[] body) : MemoryStream(body, writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Later.Now;
            return Read(buffer.Span);
        }
    }
}

/// <summary>
/// Serves a list in the pages a client asks for (<c>limit</c>, <c>continue</c> as an offset): each page is rendered
/// once, so that a measured list costs the handler no more than <see cref="StaticHandler"/> does.
/// </summary>
internal sealed class PagingHandler(byte[][] items) : HttpMessageHandler
{
    private static readonly MediaTypeHeaderValue Json = new("application/json");
    private readonly Dictionary<(int Offset, int Limit), byte[]> _pages = [];

    /// <summary>The distinct pages rendered.</summary>
    public int Pages => _pages.Count;

    /// <summary>The bytes of one full list, in the pages served.</summary>
    public long BytesServed(byte[][] all)
    {
        long total = 0;
        foreach (byte[] page in _pages.Values)
        {
            total += page.Length;
        }
        return total;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(Send(request, cancellationToken));

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        int offset = 0, limit = items.Length;
        foreach (string pair in request.RequestUri!.Query.TrimStart('?').Split('&'))
        {
            if (pair.StartsWith("limit=", StringComparison.Ordinal))
            {
                limit = int.Parse(pair["limit=".Length..], System.Globalization.CultureInfo.InvariantCulture);
            }
            else if (pair.StartsWith("continue=", StringComparison.Ordinal))
            {
                offset = int.Parse(pair["continue=".Length..], System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        if (!_pages.TryGetValue((offset, limit), out byte[]? page))
        {
            int end = Math.Min(items.Length, offset + limit);
            var body = new System.Text.StringBuilder("{\"apiVersion\":\"v1\",\"kind\":\"PodList\",\"metadata\":{\"resourceVersion\":\"999\"");
            body.Append(end < items.Length ? ",\"continue\":\"" + end + "\"" : "").Append("},\"items\":[");
            for (int i = offset; i < end; i++)
            {
                body.Append(i == offset ? "" : ",").Append(System.Text.Encoding.UTF8.GetString(items[i]));
            }
            page = System.Text.Encoding.UTF8.GetBytes(body.Append("]}").ToString());
            _pages[(offset, limit)] = page;
        }
        var content = new ByteArrayContent(page);
        content.Headers.ContentType = Json;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }
}

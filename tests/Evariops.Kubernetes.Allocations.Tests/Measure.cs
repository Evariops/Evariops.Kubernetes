using System.Net;
using System.Net.Http.Headers;


namespace Evariops.Kubernetes.Allocations.Tests;

/// <summary>Bytes allocated per call by the current thread, after warm-up.</summary>
internal static class Measure
{
    public const int Iterations = 2_000;

    public static long Bytes(Action operation, int iterations = Iterations, int warmup = 200)
    {
        for (int i = 0; i < warmup; i++)
        {
            operation();
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            operation();
        }
        return (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;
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

using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Evariops.Kubernetes;

/// <summary>
/// How a test waits for what another flow does: a condition looked at again until it holds, never a time that is hoped to
/// be long enough. What must <em>not</em> happen is waited for by something that comes after it in the same flow.
/// </summary>
internal static class Wait
{
    /// <summary>Far beyond what any wait takes: a run on a busy machine is slow, not wrong.</summary>
    private static readonly TimeSpan s_most = TimeSpan.FromSeconds(20);

    public static async Task Until(Func<bool> condition, string? what = null, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        long start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            await Again(start, what ?? expression);
        }
    }

    public static async Task Until(Func<Task<bool>> condition, string? what = null, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        long start = Stopwatch.GetTimestamp();
        while (!await condition())
        {
            await Again(start, what ?? expression);
        }
    }

    private static Task Again(long start, string? what)
    {
        Assert.True(Stopwatch.GetElapsedTime(start) < s_most, "Never came: " + what);
        return Task.Delay(5, TestContext.Current.CancellationToken);
    }
}

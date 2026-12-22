using Evariops.Formats.SimdJson;

namespace Evariops.Kubernetes.Internal;

/// <summary>
/// Parsers for the documents too large for the thread's parser (a LIST page): kept for any thread within a budget for all
/// of them (PLAN SJ-2, after SimdJson's recipe). A parser keeps about ten times the largest document it read; without
/// them, each large page built a parser of that size (12.6 bytes allocated per byte of a 1 MB page, against 4.2 for the
/// objects alone).
/// </summary>
internal static class LargeParsers
{
    /// <summary>The most the parsers kept may hold together: a 3 MB page's parser.</summary>
    internal const long Budget = 32L << 20;

    private static readonly SimdJsonParser?[] s_parsers = new SimdJsonParser?[4];
    private static long s_retained;

    /// <summary>What the parsers kept hold now (tests).</summary>
    internal static long RetainedBytes => Volatile.Read(ref s_retained);

    /// <summary>A kept parser, or a new one.</summary>
    public static SimdJsonParser Rent()
    {
        for (int i = 0; i < s_parsers.Length; i++)
        {
            SimdJsonParser? parser = s_parsers[i];
            if (parser is not null && Interlocked.CompareExchange(ref s_parsers[i], null, parser) == parser)
            {
                Interlocked.Add(ref s_retained, -parser.RetainedBytes);
                return parser;
            }
        }
        return new SimdJsonParser();
    }

    /// <summary>Gives a parser back, once what it parsed is no longer read: kept if it fits the budget and a slot.</summary>
    public static void Return(SimdJsonParser parser)
    {
        long bytes = parser.RetainedBytes;
        if (Interlocked.Add(ref s_retained, bytes) <= Budget)
        {
            for (int i = 0; i < s_parsers.Length; i++)
            {
                if (s_parsers[i] is null && Interlocked.CompareExchange(ref s_parsers[i], parser, null) is null)
                {
                    return;
                }
            }
        }
        Interlocked.Add(ref s_retained, -bytes);
    }
}

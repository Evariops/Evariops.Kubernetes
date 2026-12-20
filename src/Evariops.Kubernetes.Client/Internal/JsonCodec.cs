using System.Buffers;
using Evariops.Formats.SimdJson;

namespace Evariops.Kubernetes.Internal;

/// <summary>
/// One SimdJson parser and one serializer per thread: once warm, they allocate nothing (PLAN D9). SimdJson's static
/// methods keep their thread's parser while it holds at most 2 MiB, documents up to about 200 KB: a larger document, a
/// LIST page, is read by a parser of <see cref="LargeParsers"/>, kept within a budget for the whole process (PLAN SJ-2).
/// </summary>
internal static class JsonCodec
{
    /// <summary>The largest document read by the thread's parser; above, a large parser.</summary>
    internal const int SmallDocument = 128 * 1024;

    [ThreadStatic]
    private static SimdJsonSerializer? t_serializer;

    /// <summary>Reads a document, in one parse: a failure names the JSON path at fault, from SimdJson's exception.</summary>
    public static T Deserialize<T>(ReadOnlySpan<byte> utf8Json) where T : ISimdJsonSerializable<T>
    {
        T? value;
        try
        {
            if (utf8Json.Length <= SmallDocument)
            {
                value = SimdJsonSerializer.Deserialize<T>(utf8Json);
            }
            else
            {
                SimdJsonParser parser = LargeParsers.Rent();
                try
                {
                    value = parser.Deserialize<T>(utf8Json);
                }
                finally
                {
                    LargeParsers.Return(parser);
                }
            }
        }
        catch (SimdJsonException exception)
        {
            throw new KubernetesSerializationException($"The API server's response does not read as {typeof(T)}: {exception.Message}", exception);
        }
        return value ?? throw new KubernetesSerializationException($"The API server's response does not read as {typeof(T)}: it is null.");
    }

    public static bool TryDeserialize<T>(ReadOnlySpan<byte> utf8Json, out T? value) where T : ISimdJsonSerializable<T>
    {
        if (utf8Json.Length <= SmallDocument)
        {
            return SimdJsonSerializer.TryDeserialize(utf8Json, out value) == SimdJsonError.None && value is not null;
        }
        SimdJsonParser parser = LargeParsers.Rent();
        try
        {
            return parser.TryDeserialize(utf8Json, out value) == SimdJsonError.None && value is not null;
        }
        finally
        {
            LargeParsers.Return(parser);
        }
    }

    public static void Serialize<T>(T value, IBufferWriter<byte> output) where T : ISimdJsonSerializable<T>
        => (t_serializer ??= new SimdJsonSerializer()).Serialize(value, output);
}

/// <summary>A response of the API server that does not read as the type the client expected.</summary>
public sealed class KubernetesSerializationException : Exception
{
    /// <summary>Creates the exception.</summary>
    public KubernetesSerializationException()
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">What did not read.</param>
    public KubernetesSerializationException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">What did not read.</param>
    /// <param name="innerException">The cause.</param>
    public KubernetesSerializationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

using System.Buffers;
using Evariops.Formats.SimdJson;

namespace Evariops.Kubernetes.Internal;

/// <summary>
/// One SimdJson parser and one serializer per thread: once warm, they allocate nothing (PLAN D9). A parser keeps its
/// buffers at the size of the largest document it read, which the pagination of lists bounds (PLAN ALLOC-3).
/// </summary>
internal static class JsonCodec
{
    [ThreadStatic]
    private static SimdJsonSerializer? t_serializer;

    // SimdJsonSerializer's static methods keep one parser per thread, and only while it holds at most 2 MiB: a page of
    // a big LIST does not stay in every thread of a server (PLAN SJ-2).
    public static T Deserialize<T>(ReadOnlySpan<byte> utf8Json) where T : ISimdJsonSerializable<T>
    {
        SimdJsonError error = SimdJsonSerializer.TryDeserialize(utf8Json, out T? value);
        if (error == SimdJsonError.None && value is not null)
        {
            return value;
        }
        throw Malformed<T>(utf8Json, error);
    }

    public static bool TryDeserialize<T>(ReadOnlySpan<byte> utf8Json, out T? value) where T : ISimdJsonSerializable<T>
        => SimdJsonSerializer.TryDeserialize(utf8Json, out value) == SimdJsonError.None && value is not null;

    public static void Serialize<T>(T value, IBufferWriter<byte> output) where T : ISimdJsonSerializable<T>
        => (t_serializer ??= new SimdJsonSerializer()).Serialize(value, output);

    private static KubernetesSerializationException Malformed<T>(ReadOnlySpan<byte> utf8Json, SimdJsonError error)
        where T : ISimdJsonSerializable<T>
    {
        // The error path parses again to get the exception, which names the JSON path at fault.
        string detail = error.ToString();
        try
        {
            SimdJsonSerializer.Deserialize<T>(utf8Json);
        }
        catch (SimdJsonException exception)
        {
            detail = exception.Message;
        }
        return new KubernetesSerializationException($"The API server's response does not read as {typeof(T)}: {detail}");
    }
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

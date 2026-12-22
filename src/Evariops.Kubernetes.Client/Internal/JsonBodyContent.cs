using System.Net;
using System.Net.Http.Headers;
using Evariops.Formats.SimdJson;

namespace Evariops.Kubernetes.Internal;

/// <summary>
/// A request body serialized once into a pooled buffer and written straight to the connection, which a retry can
/// send again (PLAN ALLOC-3).
/// </summary>
internal sealed class JsonBodyContent : HttpContent
{
    private static readonly MediaTypeHeaderValue Json = new("application/json");
    private static readonly MediaTypeHeaderValue JsonPatch = new("application/json-patch+json");
    private static readonly MediaTypeHeaderValue MergePatch = new("application/merge-patch+json");
    private static readonly MediaTypeHeaderValue StrategicMergePatch = new("application/strategic-merge-patch+json");
    private static readonly MediaTypeHeaderValue ApplyPatch = new("application/apply-patch+yaml");

    private readonly PooledBufferWriter _buffer;

    private JsonBodyContent(PooledBufferWriter buffer, MediaTypeHeaderValue contentType)
    {
        _buffer = buffer;
        Headers.ContentType = contentType;
    }

    public static JsonBodyContent Of<T>(T value) where T : ISimdJsonSerializable<T>
    {
        var buffer = new PooledBufferWriter();
        JsonCodec.Serialize(value, buffer);
        return new JsonBodyContent(buffer, Json);
    }

    public static JsonBodyContent Of(KubernetesPatch patch)
    {
        var buffer = new PooledBufferWriter(patch.Body.Length);
        patch.Body.Span.CopyTo(buffer.GetSpan(patch.Body.Length));
        buffer.Advance(patch.Body.Length);
        return new JsonBodyContent(buffer, patch.Type switch
        {
            PatchType.Json => JsonPatch,
            PatchType.Merge => MergePatch,
            PatchType.StrategicMerge => StrategicMergePatch,
            PatchType.Apply => ApplyPatch,
            _ => throw new ArgumentOutOfRangeException(nameof(patch), patch.Type, "Unknown patch type."),
        });
    }

    public static JsonBodyContent ApplyOf<T>(T value) where T : ISimdJsonSerializable<T>
    {
        // Server-side apply takes YAML, of which JSON is a subset.
        var buffer = new PooledBufferWriter();
        JsonCodec.Serialize(value, buffer);
        return new JsonBodyContent(buffer, ApplyPatch);
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        => stream.WriteAsync(_buffer.WrittenMemory).AsTask();

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        => stream.WriteAsync(_buffer.WrittenMemory, cancellationToken).AsTask();

    protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        => stream.Write(_buffer.WrittenSpan);

    protected override bool TryComputeLength(out long length)
    {
        length = _buffer.WrittenCount;
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _buffer.Dispose();
        }
        base.Dispose(disposing);
    }
}

using System.Buffers;
using Evariops.Formats.SimdJson;

namespace Evariops.Kubernetes.Internal;

/// <summary>
/// Merge patches of one label or one annotation, written with SimdJson's writer, never by interpolation (PLAN invariant
/// 8). With a <c>resourceVersion</c>, the API server applies the patch only to that version, and answers 409 otherwise.
/// </summary>
internal static class MetadataPatch
{
    /// <summary><c>{"metadata":{"labels":{key:value}}}</c>; a <see langword="null"/> value removes the label.</summary>
    public static KubernetesPatch Label(string key, string? value, string? resourceVersion = null)
        => Of("labels"u8, key, value, resourceVersion);

    /// <summary><c>{"metadata":{"annotations":{key:value}}}</c>; a <see langword="null"/> value removes the annotation.</summary>
    public static KubernetesPatch Annotation(string key, string? value, string? resourceVersion = null)
        => Of("annotations"u8, key, value, resourceVersion);

    private static KubernetesPatch Of(ReadOnlySpan<byte> map, string key, string? value, string? resourceVersion)
    {
        var buffer = new ArrayBufferWriter<byte>(64 + key.Length + (value?.Length ?? 0));
        var writer = new SimdJsonWriter(buffer);
        writer.WriteRaw("{\"metadata\":{"u8);
        if (resourceVersion is not null)
        {
            writer.WriteRaw("\"resourceVersion\":"u8);
            writer.WriteString(resourceVersion);
            writer.WriteRaw(","u8);
        }
        writer.WriteString(map);
        writer.WriteRaw(":{"u8);
        writer.WriteString(key);
        writer.WriteRaw(":"u8);
        if (value is null)
        {
            writer.WriteNull();
        }
        else
        {
            writer.WriteString(value);
        }
        writer.WriteRaw("}}}"u8);
        writer.Flush();
        return new KubernetesPatch(PatchType.Merge, buffer.WrittenMemory);
    }
}

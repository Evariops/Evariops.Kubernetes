using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes;

/// <summary>
/// The metadata of a <typeparamref name="T"/>, without the rest of it (PLAN ALLOC-12): reads, lists, watches and
/// informers of this type ask the API server for <c>PartialObjectMetadata</c>, so that a Secret's labels come without
/// its data and a Pod's owners without its spec. <c>api.Informer&lt;PartialObjectMetadata&lt;V1Secret&gt;&gt;()</c> is an
/// informer of metadata alone. Meant for reading: write <typeparamref name="T"/> itself. The annotation in which
/// <c>kubectl apply</c> keeps the whole object, a Secret's values included, is left out.
/// </summary>
/// <typeparam name="T">The resource whose metadata is read.</typeparam>
public sealed class PartialObjectMetadata<T> : IKubernetesResource<PartialObjectMetadata<T>>
    where T : class, IKubernetesResource<T>
{
    private const string LastApplied = "kubectl.kubernetes.io/last-applied-configuration";

    /// <summary>The descriptor of <typeparamref name="T"/>, read as metadata alone.</summary>
    public static ResourceDescriptor Descriptor => T.Descriptor.MetadataOnly();

    /// <summary><c>meta.k8s.io/v1</c>, as the API server answers.</summary>
    public string? ApiVersion { get; set; }

    /// <summary><c>PartialObjectMetadata</c>, as the API server answers.</summary>
    public string? Kind { get; set; }

    /// <summary>The object's metadata.</summary>
    public V1ObjectMeta? Metadata { get; set; }

    /// <inheritdoc/>
    public static bool TryReadJson(ref SimdJsonReader reader, out PartialObjectMetadata<T>? value)
    {
        value = null;
        if (reader.TokenType != SimdJsonTokenType.StartObject)
        {
            return reader.TokenType == SimdJsonTokenType.Null || reader.Fail(SimdJsonValueKind.Object, "PartialObjectMetadata");
        }
        var partial = new PartialObjectMetadata<T>();
        while (reader.Read() && reader.TokenType == SimdJsonTokenType.PropertyName)
        {
            ReadOnlySpan<byte> name = reader.GetUtf8String();
            reader.Read();
            if (name.SequenceEqual("metadata"u8))
            {
                if (!Read(ref reader, out V1ObjectMeta? metadata))
                {
                    return false;
                }
                metadata?.Annotations?.Remove(LastApplied);
                partial.Metadata = metadata;
            }
            else if (name.SequenceEqual("apiVersion"u8) && reader.TokenType == SimdJsonTokenType.String)
            {
                partial.ApiVersion = reader.GetString();
            }
            else if (name.SequenceEqual("kind"u8) && reader.TokenType == SimdJsonTokenType.String)
            {
                partial.Kind = reader.GetString();
            }
            else
            {
                reader.Skip();
            }
        }
        value = partial;
        return true;
    }

    /// <inheritdoc/>
    public static void WriteJson(ref SimdJsonWriter writer, PartialObjectMetadata<T>? value)
    {
        if (value is null)
        {
            writer.WriteNull();
            return;
        }
        writer.WriteRaw("{\"apiVersion\":"u8);
        writer.WriteString(value.ApiVersion ?? T.Descriptor.ApiVersion);
        writer.WriteRaw(",\"kind\":"u8);
        writer.WriteString(value.Kind ?? T.Descriptor.Kind);
        if (value.Metadata is not null)
        {
            writer.WriteRaw(",\"metadata\":"u8);
            Write(ref writer, value.Metadata);
        }
        writer.WriteRaw("}"u8);
    }

    private static bool Read<TValue>(ref SimdJsonReader reader, out TValue? value) where TValue : ISimdJsonSerializable<TValue>
        => TValue.TryReadJson(ref reader, out value);

    private static void Write<TValue>(ref SimdJsonWriter writer, TValue value) where TValue : ISimdJsonSerializable<TValue>
        => TValue.WriteJson(ref writer, value);
}

using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes;

/// <summary>
/// A page of a list: its items and the metadata that continues it. One generic type for every resource, with a codec
/// written by hand: SimdJson's generator does not take generic types, and no generated <c>V1PodList</c> is needed.
/// </summary>
/// <typeparam name="T">The resource.</typeparam>
public sealed class KubernetesList<T> : ISimdJsonSerializable<KubernetesList<T>>
    where T : class, IKubernetesResource<T>
{
    /// <summary>The list's group and version.</summary>
    public string? ApiVersion { get; set; }

    /// <summary>The list's kind: <c>PodList</c>.</summary>
    public string? Kind { get; set; }

    /// <summary>The version of the list and the token of the next page.</summary>
    public V1ListMeta? Metadata { get; set; }

    /// <summary>The items of the page.</summary>
    public List<T> Items { get; set; } = [];

    /// <inheritdoc/>
    public static bool TryReadJson(ref SimdJsonReader reader, out KubernetesList<T>? value)
    {
        value = null;
        if (reader.TokenType != SimdJsonTokenType.StartObject)
        {
            return reader.TokenType == SimdJsonTokenType.Null || reader.Fail(SimdJsonValueKind.Object, "KubernetesList");
        }
        var list = new KubernetesList<T>();
        while (reader.Read() && reader.TokenType == SimdJsonTokenType.PropertyName)
        {
            ReadOnlySpan<byte> name = reader.GetUtf8String();
            reader.Read();
            if (name.SequenceEqual("items"u8))
            {
                if (reader.TokenType == SimdJsonTokenType.Null)
                {
                    continue;
                }
                if (reader.TokenType != SimdJsonTokenType.StartArray)
                {
                    return reader.Fail(SimdJsonValueKind.Array, "items");
                }
                list.Items.Capacity = reader.GetArrayLength();
                while (reader.Read() && reader.TokenType != SimdJsonTokenType.EndArray)
                {
                    if (!T.TryReadJson(ref reader, out T? item))
                    {
                        return false;
                    }
                    if (item is not null)
                    {
                        list.Items.Add(item);
                    }
                }
            }
            else if (name.SequenceEqual("metadata"u8))
            {
                if (!ReadMetadata(ref reader, out V1ListMeta? metadata))
                {
                    return false;
                }
                list.Metadata = metadata;
            }
            else if (name.SequenceEqual("apiVersion"u8) && reader.TokenType == SimdJsonTokenType.String)
            {
                list.ApiVersion = reader.GetString();
            }
            else if (name.SequenceEqual("kind"u8) && reader.TokenType == SimdJsonTokenType.String)
            {
                list.Kind = reader.GetString();
            }
            else
            {
                reader.Skip();
            }
        }
        value = list;
        return true;
    }

    /// <inheritdoc/>
    public static void WriteJson(ref SimdJsonWriter writer, KubernetesList<T>? value)
    {
        if (value is null)
        {
            writer.WriteNull();
            return;
        }
        writer.WriteRaw("{\"apiVersion\":"u8);
        writer.WriteString(value.ApiVersion ?? T.Descriptor.ApiVersion);
        writer.WriteRaw(",\"kind\":"u8);
        writer.WriteString(value.Kind ?? T.Descriptor.Kind + "List");
        if (value.Metadata is not null)
        {
            writer.WriteRaw(",\"metadata\":"u8);
            WriteMetadata(ref writer, value.Metadata);
        }
        writer.WriteRaw(",\"items\":["u8);
        for (int i = 0; i < value.Items.Count; i++)
        {
            if (i > 0)
            {
                writer.WriteRaw(","u8);
            }
            T.WriteJson(ref writer, value.Items[i]);
        }
        writer.WriteRaw("]}"u8);
    }

    private static bool ReadMetadata<TMeta>(ref SimdJsonReader reader, out TMeta? value) where TMeta : ISimdJsonSerializable<TMeta>
        => TMeta.TryReadJson(ref reader, out value);

    private static void WriteMetadata<TMeta>(ref SimdJsonWriter writer, TMeta value) where TMeta : ISimdJsonSerializable<TMeta>
        => TMeta.WriteJson(ref writer, value);
}

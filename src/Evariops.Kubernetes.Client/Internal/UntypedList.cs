using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Internal;

/// <summary>
/// A page whose items are read one by one, once the page as a whole did not read: one object whose fields do not fit
/// its type any more must not hide the others. The rare way, twice the work.
/// </summary>
internal sealed class UntypedList : ISimdJsonSerializable<UntypedList>
{
    private V1ListMeta? _metadata;
    private readonly List<RawJson> _items = [];

    /// <summary>The page, without the items that do not read, which go to <paramref name="unreadable"/>.</summary>
    /// <exception cref="KubernetesSerializationException">The page is no list at all.</exception>
    public static KubernetesList<T> Read<T>(ReadOnlySpan<byte> utf8Json, List<UnreadableItem> unreadable)
        where T : class, IKubernetesResource<T>
    {
        UntypedList untyped = JsonCodec.Deserialize<UntypedList>(utf8Json);
        var list = new KubernetesList<T> { Metadata = untyped._metadata };
        foreach (RawJson item in untyped._items)
        {
            try
            {
                list.Items.Add(JsonCodec.Deserialize<T>(item.Utf8.Span));
            }
            catch (KubernetesSerializationException fault)
            {
                V1ObjectMeta? identity = JsonCodec.TryDeserialize(item.Utf8.Span, out PartialObjectMetadata<T>? partial) ? partial!.Metadata : null;
                unreadable.Add(new UnreadableItem(identity?.Name is { Length: > 0 } ? identity : null, fault));
            }
        }
        return list;
    }

    public static bool TryReadJson(ref SimdJsonReader reader, out UntypedList? value)
    {
        value = null;
        if (reader.TokenType != SimdJsonTokenType.StartObject)
        {
            return reader.Fail(SimdJsonValueKind.Object, "list");
        }
        var list = new UntypedList();
        while (reader.Read() && reader.TokenType == SimdJsonTokenType.PropertyName)
        {
            ReadOnlySpan<byte> name = reader.GetUtf8String();
            reader.Read();
            if (name.SequenceEqual("metadata"u8))
            {
                if (!Read(ref reader, out list._metadata))
                {
                    return false;
                }
            }
            else if (name.SequenceEqual("items"u8) && reader.TokenType == SimdJsonTokenType.StartArray)
            {
                while (reader.Read() && reader.TokenType != SimdJsonTokenType.EndArray)
                {
                    if (!Read(ref reader, out RawJson? item))
                    {
                        return false;
                    }
                    if (item is not null)
                    {
                        list._items.Add(item);
                    }
                }
            }
            else
            {
                reader.Skip();
            }
        }
        value = list;
        return true;
    }

    public static void WriteJson(ref SimdJsonWriter writer, UntypedList? value)
        => throw new NotSupportedException("An untyped list is read, never written.");

    // Through a generic constraint: the generated codecs implement the interface explicitly.
    private static bool Read<TValue>(ref SimdJsonReader reader, out TValue? value) where TValue : ISimdJsonSerializable<TValue>
        => TValue.TryReadJson(ref reader, out value);
}

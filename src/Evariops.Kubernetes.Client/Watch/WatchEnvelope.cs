using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Internal;

/// <summary>
/// One line of a watch, <c>{"type":"MODIFIED","object":{...}}</c>, read in one pass (PLAN ALLOC-2): the object straight
/// into its type, a bookmark into its version alone, an error into its <c>Status</c>.
/// </summary>
internal readonly struct WatchEnvelope<T> : ISimdJsonSerializable<WatchEnvelope<T>>
    where T : class, IKubernetesResource<T>
{
    private WatchEnvelope(WatchEventType type, T? obj, string? resourceVersion, V1Status? status, bool initialEventsEnd)
        => Event = new WatchEvent<T>(type, obj, resourceVersion, status, initialEventsEnd);

    public WatchEvent<T> Event { get; }

    public static bool TryReadJson(ref SimdJsonReader reader, out WatchEnvelope<T> value)
    {
        value = default;
        if (reader.TokenType != SimdJsonTokenType.StartObject)
        {
            return reader.Fail(SimdJsonValueKind.Object, "watch event");
        }
        WatchEventType? type = null;
        T? obj = null;
        string? version = null;
        V1Status? status = null;
        bool end = false;
        bool hasObject = false;
        while (reader.Read() && reader.TokenType == SimdJsonTokenType.PropertyName)
        {
            ReadOnlySpan<byte> name = reader.GetUtf8String();
            reader.Read();
            if (name.SequenceEqual("type"u8))
            {
                if (reader.TokenType != SimdJsonTokenType.String)
                {
                    return reader.Fail(SimdJsonValueKind.String, "watch event type");
                }
                type = TypeOf(reader.GetUtf8String());
                if (type is null)
                {
                    return reader.Fail(SimdJsonError.InvalidValue, "an unknown watch event type: " + reader.GetString());
                }
            }
            else if (name.SequenceEqual("object"u8))
            {
                hasObject = true;
                switch (type)
                {
                    case WatchEventType.Bookmark:
                        if (!ReadBookmark(ref reader, out version, out end))
                        {
                            return false;
                        }
                        break;
                    case WatchEventType.Error:
                        if (!Read(ref reader, out status))
                        {
                            return false;
                        }
                        break;
                    case null:
                        // The API server writes the type first; a writer that does not is refused rather than guessed
                        // at, since an error's object is a Status and not a T.
                        return reader.Fail(SimdJsonError.InvalidValue, "a watch event whose object comes before its type");
                    default:
                        if (!T.TryReadJson(ref reader, out obj))
                        {
                            return false;
                        }
                        version = obj?.Metadata?.ResourceVersion;
                        break;
                }
            }
            else
            {
                reader.Skip();
            }
        }
        if (type is null || !hasObject)
        {
            return reader.Fail(SimdJsonError.InvalidValue, "a watch event without its type or its object");
        }
        value = new WatchEnvelope<T>(type.Value, obj, version, status, end);
        return true;
    }

    public static void WriteJson(ref SimdJsonWriter writer, WatchEnvelope<T> value)
        => throw new NotSupportedException("Watch events are read, never written, by the client.");

    private static WatchEventType? TypeOf(ReadOnlySpan<byte> text)
    {
        if (text.SequenceEqual("ADDED"u8))
        {
            return WatchEventType.Added;
        }
        if (text.SequenceEqual("MODIFIED"u8))
        {
            return WatchEventType.Modified;
        }
        if (text.SequenceEqual("DELETED"u8))
        {
            return WatchEventType.Deleted;
        }
        if (text.SequenceEqual("BOOKMARK"u8))
        {
            return WatchEventType.Bookmark;
        }
        if (text.SequenceEqual("ERROR"u8))
        {
            return WatchEventType.Error;
        }
        return null;
    }

    // A bookmark's object is the resource's kind with metadata.resourceVersion and, at the end of a streamed list's
    // initial events, the annotation k8s.io/initial-events-end: nothing else is read, nothing materialized.
    private static bool ReadBookmark(ref SimdJsonReader reader, out string? version, out bool end)
    {
        version = null;
        end = false;
        if (reader.TokenType != SimdJsonTokenType.StartObject)
        {
            return reader.Fail(SimdJsonValueKind.Object, "bookmark");
        }
        while (reader.Read() && reader.TokenType == SimdJsonTokenType.PropertyName)
        {
            bool isMetadata = reader.GetUtf8String().SequenceEqual("metadata"u8);
            reader.Read();
            if (!isMetadata || reader.TokenType != SimdJsonTokenType.StartObject)
            {
                reader.Skip();
                continue;
            }
            while (reader.Read() && reader.TokenType == SimdJsonTokenType.PropertyName)
            {
                ReadOnlySpan<byte> field = reader.GetUtf8String();
                reader.Read();
                if (field.SequenceEqual("resourceVersion"u8) && reader.TokenType == SimdJsonTokenType.String)
                {
                    version = reader.GetString();
                }
                else if (field.SequenceEqual("annotations"u8) && reader.TokenType == SimdJsonTokenType.StartObject)
                {
                    while (reader.Read() && reader.TokenType == SimdJsonTokenType.PropertyName)
                    {
                        bool isEnd = reader.GetUtf8String().SequenceEqual("k8s.io/initial-events-end"u8);
                        reader.Read();
                        end |= isEnd && reader.TokenType == SimdJsonTokenType.String && reader.ValueEquals("true"u8);
                        reader.Skip();
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
        }
        return true;
    }

    // Through a generic constraint: the generated codecs implement the interface explicitly.
    private static bool Read<TValue>(ref SimdJsonReader reader, out TValue? value) where TValue : ISimdJsonSerializable<TValue>
        => TValue.TryReadJson(ref reader, out value);
}

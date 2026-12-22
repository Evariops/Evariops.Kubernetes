using System.Buffers;
using System.Text;
using Evariops.Formats.SimdJson;

namespace Evariops.Kubernetes.Models;

/// <summary>
/// A JSON value the models do not type: a <c>RawExtension</c> (the object of an admission review), the free-form
/// values of a CRD's schema (<c>default</c>, <c>enum</c>, <c>example</c>), a <c>FieldsV1</c>. It keeps the value as
/// UTF-8 JSON and writes it back.
/// </summary>
/// <remarks>
/// Read from the API server, it is the same value, not the same bytes: without white space, its strings unescaped where
/// they can be, its numbers as the API server itself holds them, an <c>int64</c>, a <c>uint64</c> or a <c>double</c>
/// (<c>1.50</c> is <c>1.5</c>). Members keep their order. Built from bytes or from a text, it keeps them as given.
/// </remarks>
public sealed class RawJson : ISimdJsonSerializable<RawJson>, IEquatable<RawJson>
{
    private readonly byte[] _utf8;

    /// <summary>A value, from its UTF-8 JSON. The bytes are copied; they are not validated.</summary>
    /// <param name="utf8Json">The JSON value.</param>
    public RawJson(ReadOnlySpan<byte> utf8Json) => _utf8 = utf8Json.ToArray();

    private RawJson(byte[] utf8Json) => _utf8 = utf8Json;

    /// <summary>A value, from its JSON text.</summary>
    /// <param name="json">The JSON value.</param>
    /// <returns>The value.</returns>
    public static RawJson Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return new RawJson(Encoding.UTF8.GetBytes(json));
    }

    /// <summary>The value, as UTF-8 JSON.</summary>
    public ReadOnlyMemory<byte> Utf8 => _utf8;

    /// <summary>Reads the value as a typed object.</summary>
    /// <typeparam name="T">The type.</typeparam>
    /// <returns>The object; <see langword="null"/> for a JSON <c>null</c>.</returns>
    /// <exception cref="SimdJsonException">The value does not fit the type.</exception>
    public T? As<T>() where T : ISimdJsonSerializable<T> => SimdJsonSerializer.Deserialize<T>(_utf8);

    /// <inheritdoc/>
    public static bool TryReadJson(ref SimdJsonReader reader, out RawJson? value)
    {
        // A JSON null is no value, as Kubernetes reads a RawExtension: the oldObject of a creation, the object of a
        // deletion, which the API server sends as null.
        if (reader.TokenType == SimdJsonTokenType.Null)
        {
            value = null;
            return true;
        }
        var buffer = new ArrayBufferWriter<byte>();
        reader.GetElement().WriteTo(buffer);
        reader.Skip();
        value = new RawJson(buffer.WrittenSpan.ToArray());
        return true;
    }

    /// <inheritdoc/>
    public static void WriteJson(ref SimdJsonWriter writer, RawJson? value)
    {
        if (value is null)
        {
            writer.WriteNull();
        }
        else
        {
            writer.WriteRaw(value._utf8);
        }
    }

    /// <summary>Whether two values hold the same bytes.</summary>
    /// <param name="other">The other value.</param>
    /// <returns>Whether the bytes are equal.</returns>
    public bool Equals(RawJson? other) => other is not null && _utf8.AsSpan().SequenceEqual(other._utf8);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as RawJson);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.AddBytes(_utf8);
        return hash.ToHashCode();
    }

    /// <summary>The value as JSON text.</summary>
    /// <returns>The JSON.</returns>
    public override string ToString() => Encoding.UTF8.GetString(_utf8);
}

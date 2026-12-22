using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Internal;

namespace Evariops.Kubernetes;

/// <summary>
/// Builds a JSON patch (RFC 6902) with SimdJson's writer, into a pooled buffer: pointers and values are written by the
/// builder, never by string interpolation (PLAN invariant 8). A <c>test</c> operation makes the whole patch
/// conditional: the API server refuses it (422) if the tested value differs.
/// </summary>
/// <example>
/// <code>
/// using var patch = new JsonPatchBuilder()
///     .Test("/metadata/resourceVersion", observed)
///     .Add(JsonPointer.Annotation("example.com/lock"), holder);
/// await api.PatchAsync&lt;V1ConfigMap&gt;("ns", "name", patch.Build(), cancellationToken: ct);
/// </code>
/// </example>
public sealed class JsonPatchBuilder : IDisposable
{
    private readonly PooledBufferWriter _buffer = new(256);
    private bool _any;
    private bool _closed;

    /// <summary>Starts an empty patch.</summary>
    public JsonPatchBuilder()
    {
        _buffer.GetSpan(1)[0] = (byte)'[';
        _buffer.Advance(1);
    }

    /// <summary>Whether the patch has no operation.</summary>
    public bool IsEmpty => !_any;

    /// <summary>Tests that a value is the given string.</summary>
    /// <param name="path">The JSON pointer.</param>
    /// <param name="value">The expected value; <see langword="null"/> for a JSON <c>null</c>.</param>
    /// <returns>The builder.</returns>
    public JsonPatchBuilder Test(string path, string? value) => Operation("test"u8, path, value);

    /// <summary>Adds a member or an array item, replacing a member that exists.</summary>
    /// <param name="path">The JSON pointer.</param>
    /// <param name="value">The string; <see langword="null"/> for a JSON <c>null</c>.</param>
    /// <returns>The builder.</returns>
    public JsonPatchBuilder Add(string path, string? value) => Operation("add"u8, path, value);

    /// <summary>Replaces a member that must exist.</summary>
    /// <param name="path">The JSON pointer.</param>
    /// <param name="value">The string; <see langword="null"/> for a JSON <c>null</c>.</param>
    /// <returns>The builder.</returns>
    public JsonPatchBuilder Replace(string path, string? value) => Operation("replace"u8, path, value);

    /// <summary>Adds a typed value.</summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="path">The JSON pointer.</param>
    /// <param name="value">The value.</param>
    /// <returns>The builder.</returns>
    public JsonPatchBuilder Add<T>(string path, T value) where T : ISimdJsonSerializable<T> => Operation("add"u8, path, value);

    /// <summary>Replaces with a typed value.</summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="path">The JSON pointer.</param>
    /// <param name="value">The value.</param>
    /// <returns>The builder.</returns>
    public JsonPatchBuilder Replace<T>(string path, T value) where T : ISimdJsonSerializable<T> => Operation("replace"u8, path, value);

    /// <summary>Tests a typed value.</summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="path">The JSON pointer.</param>
    /// <param name="value">The value.</param>
    /// <returns>The builder.</returns>
    public JsonPatchBuilder Test<T>(string path, T value) where T : ISimdJsonSerializable<T> => Operation("test"u8, path, value);

    /// <summary>Adds an array of strings, replacing a member that exists: <c>/metadata/finalizers</c>.</summary>
    /// <param name="path">The JSON pointer.</param>
    /// <param name="values">The strings.</param>
    /// <returns>The builder.</returns>
    public JsonPatchBuilder Add(string path, IReadOnlyList<string> values) => Strings("add"u8, path, values);

    /// <summary>Tests that a value is an array of these strings, in this order.</summary>
    /// <param name="path">The JSON pointer.</param>
    /// <param name="values">The strings.</param>
    /// <returns>The builder.</returns>
    public JsonPatchBuilder Test(string path, IReadOnlyList<string> values) => Strings("test"u8, path, values);

    /// <summary>Removes a member or an array item, which must exist.</summary>
    /// <param name="path">The JSON pointer.</param>
    /// <returns>The builder.</returns>
    public JsonPatchBuilder Remove(string path)
    {
        var writer = Begin("remove"u8, path);
        writer.WriteRaw("}"u8);
        writer.Flush();
        return this;
    }

    /// <summary>The patch so far, a copy of its own: it outlives the builder, and the operations added after it.</summary>
    /// <returns>The patch.</returns>
    public KubernetesPatch Build() => new(PatchType.Json, Written().Body.ToArray());

    /// <summary>
    /// The patch in the builder's own buffer, without a copy (PLAN annex C): sent before the builder is disposed or
    /// written again, by who holds it.
    /// </summary>
    internal KubernetesPatch Written()
    {
        if (!_closed)
        {
            _buffer.GetSpan(1)[0] = (byte)']';
            _buffer.Advance(1);
            _closed = true;
        }
        return new KubernetesPatch(PatchType.Json, _buffer.WrittenMemory);
    }

    /// <inheritdoc/>
    public void Dispose() => _buffer.Dispose();

    private JsonPatchBuilder Operation(ReadOnlySpan<byte> op, string path, string? value)
    {
        var writer = Begin(op, path);
        writer.WriteRaw(",\"value\":"u8);
        if (value is null)
        {
            writer.WriteNull();
        }
        else
        {
            writer.WriteString(value);
        }
        writer.WriteRaw("}"u8);
        writer.Flush();
        return this;
    }

    private JsonPatchBuilder Strings(ReadOnlySpan<byte> op, string path, IReadOnlyList<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var writer = Begin(op, path);
        writer.WriteRaw(",\"value\":["u8);
        for (int i = 0; i < values.Count; i++)
        {
            if (i > 0)
            {
                writer.WriteRaw(","u8);
            }
            writer.WriteString(values[i]);
        }
        writer.WriteRaw("]}"u8);
        writer.Flush();
        return this;
    }

    private JsonPatchBuilder Operation<T>(ReadOnlySpan<byte> op, string path, T value) where T : ISimdJsonSerializable<T>
    {
        var writer = Begin(op, path);
        writer.WriteRaw(",\"value\":"u8);
        T.WriteJson(ref writer, value);
        writer.WriteRaw("}"u8);
        writer.Flush();
        return this;
    }

    private SimdJsonWriter Begin(ReadOnlySpan<byte> op, string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length > 0 && path[0] != '/')
        {
            throw new ArgumentException("A JSON pointer starts with '/': build it with JsonPointer.", nameof(path));
        }
        if (_closed)
        {
            _buffer.Truncate(_buffer.WrittenCount - 1);
            _closed = false;
        }
        var writer = new SimdJsonWriter(_buffer);
        writer.WriteRaw(_any ? ",{\"op\":"u8 : "{\"op\":"u8);
        writer.WriteString(op);
        writer.WriteRaw(",\"path\":"u8);
        writer.WriteString(path);
        _any = true;
        return writer;
    }
}

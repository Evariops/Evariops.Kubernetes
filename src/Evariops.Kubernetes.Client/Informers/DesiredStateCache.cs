using System.Diagnostics.CodeAnalysis;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes;

/// <summary>
/// The last state an agent received from the API server, kept on disk, so that an agent cut off from the API (or
/// restarted while it is) goes on from what it last knew rather than from nothing (PLAN L2). Generic: the state is any
/// type with a codec.
/// </summary>
/// <remarks>
/// A save is atomic: a temporary file, flushed to the disk, then renamed over the previous one; a crash leaves the old
/// state or the new one, never half of one. A load refuses a state of another schema version (the application changed
/// its shape), an unreadable file, or a state older than the maximal age: an agent that has been cut off too long
/// should not act on what it remembers.
/// </remarks>
/// <typeparam name="T">The state.</typeparam>
public sealed class DesiredStateCache<T>
    where T : ISimdJsonSerializable<T>
{
    private readonly TimeProvider _time;

    /// <summary>A cache in a file.</summary>
    /// <param name="path">The file; its directory is created if needed.</param>
    /// <param name="schemaVersion">The version of the state's shape: change it when the shape changes.</param>
    /// <param name="maxAge">How old a state may be and still be loaded.</param>
    /// <param name="time">The clock of the ages.</param>
    public DesiredStateCache(string path, int schemaVersion, TimeSpan maxAge, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxAge, TimeSpan.Zero);
        Path = System.IO.Path.GetFullPath(path);
        SchemaVersion = schemaVersion;
        MaxAge = maxAge;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The file.</summary>
    public string Path { get; }

    /// <summary>The version of the state's shape.</summary>
    public int SchemaVersion { get; }

    /// <summary>How old a state may be and still be loaded.</summary>
    public TimeSpan MaxAge { get; }

    /// <summary>Saves a state, atomically, with the time it was saved.</summary>
    /// <param name="state">The state.</param>
    /// <param name="cancellationToken">Cancels the write; the previous state stays.</param>
    /// <returns>A task.</returns>
    /// <exception cref="IOException">The file could not be written; the previous state stays.</exception>
    /// <exception cref="UnauthorizedAccessException">The file may not be written; the previous state stays.</exception>
    public async Task SaveAsync(T state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        using var buffer = new PooledBufferWriter();
        var writer = new SimdJsonWriter(buffer);
        writer.WriteRaw("{\"schema\":"u8);
        writer.WriteNumber(SchemaVersion);
        writer.WriteRaw(",\"savedAt\":"u8);
        writer.WriteString(new MicroTime(_time.GetUtcNow()).ToString());
        writer.WriteRaw(",\"state\":"u8);
        T.WriteJson(ref writer, state);
        writer.WriteRaw("}"u8);
        writer.Flush();

        string? directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        string temporary = Path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await file.WriteAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, Path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // What matters is why the save failed.
            }
            throw;
        }
    }

    /// <summary>Loads the state, unless there is none, it is unreadable, of another schema, or too old.</summary>
    /// <param name="state">The state.</param>
    /// <param name="savedAt">When it was saved.</param>
    /// <returns>Whether a usable state was found.</returns>
    public bool TryLoad([NotNullWhen(true)] out T? state, out DateTimeOffset savedAt)
    {
        state = default;
        savedAt = default;
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(Path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Absent, or that cannot be read (its rights, a directory in its place): a cache, not a source of truth.
            return false;
        }
        if (SimdJsonSerializer.TryDeserialize(bytes, out Envelope envelope) != SimdJsonError.None
            || envelope.Schema != SchemaVersion || envelope.SavedAt is not { } saved || envelope.State is not { } loaded)
        {
            return false;
        }
        if (_time.GetUtcNow() - saved.Value > MaxAge)
        {
            return false;
        }
        state = loaded;
        savedAt = saved.Value;
        return true;
    }

    /// <summary>Deletes the saved state, if any.</summary>
    public void Clear()
    {
        try
        {
            File.Delete(Path);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private readonly struct Envelope(int schema, MicroTime? savedAt, T? state) : ISimdJsonSerializable<Envelope>
    {
        public int Schema { get; } = schema;

        public MicroTime? SavedAt { get; } = savedAt;

        public T? State { get; } = state;

        public static bool TryReadJson(ref SimdJsonReader reader, out Envelope value)
        {
            value = default;
            if (reader.TokenType != SimdJsonTokenType.StartObject)
            {
                return reader.Fail(SimdJsonValueKind.Object, "desired state");
            }
            int schema = -1;
            MicroTime? savedAt = null;
            T? state = default;
            while (reader.Read() && reader.TokenType == SimdJsonTokenType.PropertyName)
            {
                ReadOnlySpan<byte> name = reader.GetUtf8String();
                reader.Read();
                if (name.SequenceEqual("schema"u8) && reader.TokenType == SimdJsonTokenType.Number && reader.TryGetInt32(out int read))
                {
                    schema = read;
                }
                else if (name.SequenceEqual("savedAt"u8))
                {
                    if (!Read(ref reader, out MicroTime time))
                    {
                        return false;
                    }
                    savedAt = time;
                }
                else if (name.SequenceEqual("state"u8))
                {
                    if (!T.TryReadJson(ref reader, out state))
                    {
                        return false;
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
            value = new Envelope(schema, savedAt, state);
            return true;
        }

        public static void WriteJson(ref SimdJsonWriter writer, Envelope value) => throw new NotSupportedException();

        private static bool Read<TValue>(ref SimdJsonReader reader, out TValue? value) where TValue : ISimdJsonSerializable<TValue>
            => TValue.TryReadJson(ref reader, out value);
    }
}

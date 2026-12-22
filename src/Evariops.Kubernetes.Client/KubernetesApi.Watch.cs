using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes;

public sealed partial class KubernetesApi
{
    /// <summary>
    /// Watches a resource: one event per change, as the API server sends them, until the server ends the watch (its
    /// timeout), the connection drops, or the caller stops enumerating. A raw watch: no list, no reconnection, no
    /// cache — what an informer is built on (PLAN L2). A 410 arrives as an <see cref="WatchEventType.Error"/> event
    /// (<see cref="WatchEvent{T}.IsGone"/>) when the stream had started, as a <see cref="KubernetesApiException"/>
    /// otherwise.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="ns">The namespace; <see langword="null"/> for every namespace, or for a cluster-scoped resource.</param>
    /// <param name="options">Selectors, the version to start from, bookmarks, timeout.</param>
    /// <param name="cancellationToken">Stops the watch.</param>
    /// <returns>The events.</returns>
    /// <exception cref="KubernetesApiException">The API server refused the watch.</exception>
    /// <exception cref="KubernetesTransportException">The connection was lost; the end the API server gives is no exception.</exception>
    public IAsyncEnumerable<WatchEvent<T>> WatchAsync<T>(string? ns = null, WatchOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
        => WatchAsync<T>(ns, options, null, cancellationToken);

    /// <summary>The watch, as an informer hears it with <paramref name="hooks"/>: an object that does not read is an event of its own, not the end.</summary>
    internal async IAsyncEnumerable<WatchEvent<T>> WatchAsync<T>(string? ns, WatchOptions? options, WatchHooks? hooks,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where T : class, IKubernetesResource<T>
    {
        ResourceDescriptor descriptor = T.Descriptor;
        options ??= WatchOptions.Default;
        var query = new QueryBuilder();
        query.Add("watch", "1");
        query.Add("labelSelector", options.LabelSelector);
        query.Add("fieldSelector", options.FieldSelector);
        query.Add("resourceVersion", options.ResourceVersion);
        query.Add("allowWatchBookmarks", options.AllowBookmarks);
        if (options.Timeout is { } timeout)
        {
            query.Add("timeoutSeconds", (long)Math.Ceiling(timeout.TotalSeconds));
        }
        if (options.SendInitialEvents)
        {
            query.Add("sendInitialEvents", true);
            query.Add("resourceVersionMatch", "NotOlderThan");
        }
        using Response response = await SendAsync(HttpMethod.Get, RequestUri.Of(_server, descriptor, ns, null, null, query.ToString()), null,
            RequestKind.Stream, "watch", descriptor.Plural, cancellationToken, descriptor.IsMetadataOnly ? AcceptPartialObjectMetadata : null).ConfigureAwait(false);
        if (!response.Message.IsSuccessStatusCode)
        {
            throw await ErrorAsync(response, "WATCH", Describe(descriptor, ns, null)).ConfigureAwait(false);
        }
        hooks?.Opened(response.Message.Version);

        Stream stream = await response.Message.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        PipeReader reader = PipeReader.Create(stream, new StreamPipeReaderOptions(bufferSize: 64 * 1024, minimumReadSize: 4 * 1024));
        // One parser per watch: its buffers fit the largest event of this resource, and stay with the watch alone.
        var parser = new SimdJsonParser();
        TagList tags = default;
        if (KubernetesTelemetry.WatchEvents.Enabled)
        {
            tags.Add("k8s.resource", descriptor.Plural);
        }
        try
        {
            while (true)
            {
                ReadResult result;
                try
                {
                    result = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or HttpRequestException && !cancellationToken.IsCancellationRequested)
                {
                    throw new KubernetesTransportException($"The watch of {descriptor} lost its connection: {exception.Message}", exception, timeout: false, whileReading: true);
                }
                ReadOnlySequence<byte> buffer = result.Buffer;
                while (TryReadLine(ref buffer, out ReadOnlySequence<byte> line))
                {
                    if (IsBlank(line))
                    {
                        continue;
                    }
                    WatchEvent<T> next = Decode<T>(parser, line, hooks is not null);
                    if (parser.RetainedBytes > KeptWatchParserBytes)
                    {
                        // An event far larger than the others: its buffers do not stay for the watch's life.
                        parser = new SimdJsonParser();
                    }
                    if (KubernetesTelemetry.WatchEvents.Enabled)
                    {
                        TagList eventTags = tags;
                        eventTags.Add("k8s.watch.event", EventNames[(int)next.Type]);
                        KubernetesTelemetry.WatchEvents.Add(1, eventTags);
                    }
                    yield return next;
                }
                if (result.IsCompleted)
                {
                    if (!IsBlank(buffer))
                    {
                        yield return Decode<T>(parser, buffer, hooks is not null); // a last event without its newline
                    }
                    yield break;
                }
                reader.AdvanceTo(buffer.Start, buffer.End);
            }
        }
        finally
        {
            await reader.CompleteAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The most a watch's parser keeps, events of about 1.5 MB.</summary>
    private const long KeptWatchParserBytes = 16L << 20;

    private static readonly string[] EventNames = ["ADDED", "MODIFIED", "DELETED", "BOOKMARK", "ERROR"];

    private static bool TryReadLine(ref ReadOnlySequence<byte> buffer, out ReadOnlySequence<byte> line)
    {
        SequencePosition? end = buffer.PositionOf((byte)'\n');
        if (end is null)
        {
            line = default;
            return false;
        }
        line = buffer.Slice(0, end.Value);
        buffer = buffer.Slice(buffer.GetPosition(1, end.Value));
        return true;
    }

    private static bool IsBlank(ReadOnlySequence<byte> line)
    {
        foreach (ReadOnlyMemory<byte> segment in line)
        {
            foreach (byte b in segment.Span)
            {
                if (b is not ((byte)' ' or (byte)'\r' or (byte)'\t'))
                {
                    return false;
                }
            }
        }
        return true;
    }

    // A line in one segment is read in place; one across segments is copied into a pooled buffer first (ALLOC-2).
    private static WatchEvent<T> Decode<T>(SimdJsonParser parser, ReadOnlySequence<byte> line, bool tolerant)
        where T : class, IKubernetesResource<T>
    {
        if (line.IsSingleSegment)
        {
            return Decode<T>(parser, line.FirstSpan, tolerant);
        }
        int length = checked((int)line.Length);
        byte[] rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            line.CopyTo(rented);
            return Decode<T>(parser, rented.AsSpan(0, length), tolerant);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static WatchEvent<T> Decode<T>(SimdJsonParser parser, ReadOnlySpan<byte> line, bool tolerant = false)
        where T : class, IKubernetesResource<T>
    {
        // One parse: the error path gets SimdJson's exception, which names the JSON path at fault, without a throw.
        if (parser.TryDeserialize(line, out WatchEnvelope<T> envelope, out SimdJsonException? exception) == SimdJsonError.None)
        {
            return envelope.Event;
        }
        var fault = new KubernetesSerializationException($"A watch event of {T.Descriptor} does not read: {exception?.Message ?? "unreadable"}",
            exception!);
        if (tolerant && parser.TryDeserialize(line, out WatchEnvelope<PartialObjectMetadata<T>> partial, out _) == SimdJsonError.None
            && partial.Event.Object?.Metadata is { Name.Length: > 0 } identity)
        {
            return new WatchEvent<T>(partial.Event.Type, identity, fault);
        }
        throw fault;
    }
}

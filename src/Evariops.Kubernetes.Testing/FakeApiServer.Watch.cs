using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Evariops.Kubernetes.Testing.Internal;

namespace Evariops.Kubernetes.Testing;

public sealed partial class FakeApiServer
{
    private readonly List<HistoryEntry> _history = [];
    private readonly List<FakeWatch> _watches = [];
    private long _compacted;

    /// <summary>
    /// How often a watch that allows bookmarks gets one, on the server's clock; <see langword="null"/> for none but those
    /// <see cref="SendBookmarks"/> sends. A minute by default, as the API server.
    /// </summary>
    public TimeSpan? BookmarkInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The watches open now.</summary>
    public int ActiveWatches
    {
        get
        {
            lock (_lock)
            {
                return _watches.Count;
            }
        }
    }

    /// <summary>Ends every open watch cleanly, as the API server does when a watch's timeout comes.</summary>
    public void CloseWatches() => ForEachWatch(static watch => watch.End());

    /// <summary>Drops the connection of every open watch: the client's next read fails.</summary>
    public void BreakWatches() => ForEachWatch(static watch => watch.Break());

    /// <summary>Ends every open watch with an <c>ERROR</c> event: 410 Gone by default, which asks for a new list.</summary>
    /// <param name="code">The status code of the event.</param>
    public void SendWatchError(HttpStatusCode code = HttpStatusCode.Gone)
        => ForEachWatch(watch =>
        {
            watch.Send("ERROR", ErrorStatus(code, $"too old resource version: {watch.LastVersion} ({ResourceVersion})"));
            watch.End();
        });

    /// <summary>Sends a bookmark at the current version to every open watch that allows them.</summary>
    public void SendBookmarks()
    {
        lock (_lock)
        {
            foreach (FakeWatch watch in _watches)
            {
                SendBookmark(watch, initialEventsEnd: false);
            }
        }
    }

    /// <summary>
    /// Forgets the history of changes, as etcd's compaction does: a watch from a version older than now ends with
    /// 410 Gone, and the client has to list again.
    /// </summary>
    public void Compact()
    {
        lock (_lock)
        {
            _compacted = ResourceVersion;
            _history.Clear();
        }
    }

    private void ForEachWatch(Action<FakeWatch> action)
    {
        lock (_lock)
        {
            foreach (FakeWatch watch in _watches.ToArray())
            {
                action(watch);
            }
        }
    }

    /// <summary>Records a change and sends it to the watches it concerns. Called under the lock.</summary>
    private void Emit(string type, ResourceDescriptor descriptor, StoreKey key, JsonObject? previous, JsonObject current)
    {
        long version = long.Parse((string)current["metadata"]!["resourceVersion"]!, CultureInfo.InvariantCulture);
        var entry = new HistoryEntry(version, key, type, (JsonObject?)previous?.DeepClone(), (JsonObject)current.DeepClone());
        _history.Add(entry);
        foreach (FakeWatch watch in _watches)
        {
            Deliver(watch, entry);
        }
    }

    private static void Deliver(FakeWatch watch, HistoryEntry entry)
    {
        if (entry.Key.Resource != watch.Resource || (watch.Namespace is not null && entry.Key.Namespace != watch.Namespace))
        {
            return;
        }
        bool was = entry.Previous is not null && watch.Matches(entry.Previous);
        bool @is = watch.Matches(entry.Current);
        // As the API server filters a watch by its selectors: an object that starts to match is ADDED, one that stops
        // matching is DELETED with the last state that matched (seen on 1.36 to 1.38).
        (string? type, JsonObject? value) = entry.Type switch
        {
            "ADDED" => @is ? ("ADDED", entry.Current) : (null, null),
            "DELETED" => was || @is ? ("DELETED", entry.Current) : (null, null),
            _ => (was, @is) switch
            {
                (true, true) => ("MODIFIED", entry.Current),
                (true, false) => ("DELETED", entry.Previous),
                (false, true) => ("ADDED", entry.Current),
                _ => (null, null),
            },
        };
        if (type is not null)
        {
            watch.Send(type, value!);
        }
        watch.LastVersion = Math.Max(watch.LastVersion, entry.Version);
    }

    private FakeResult Watch(ResourceDescriptor descriptor, FakeRequest request)
    {
        var watch = new FakeWatch(this, descriptor, ResourceId(descriptor), request.Namespace,
            LabelSelector.Parse(request.QueryValue("labelSelector")), FieldSelector.Parse(request.QueryValue("fieldSelector")),
            request.QueryValue("allowWatchBookmarks") is "true" or "1")
        {
            MetadataOnly = request.Accept is { } accept && accept.Contains("as=PartialObjectMetadata", StringComparison.Ordinal),
        };
        string? from = request.QueryValue("resourceVersion");
        bool initialEvents = request.QueryValue("sendInitialEvents") is "true" or "1";
        if (initialEvents && !watch.Bookmarks)
        {
            return StatusResult(HttpStatusCode.UnprocessableEntity, "Invalid",
                "ListOptions.meta.k8s.io \"\" is invalid: allowWatchBookmarks: Required value: allowWatchBookmarks must be set to true when sendInitialEvents is set");
        }

        if (initialEvents || string.IsNullOrEmpty(from) || from == "0")
        {
            // Every object first, as ADDED; a streamed list ends them with a bookmark.
            foreach ((StoreKey key, JsonObject value) in _objects)
            {
                if (key.Resource == watch.Resource && (watch.Namespace is null || key.Namespace == watch.Namespace) && watch.Matches(value))
                {
                    watch.Send("ADDED", value);
                }
            }
            watch.LastVersion = ResourceVersion;
            if (initialEvents)
            {
                SendBookmark(watch, initialEventsEnd: true);
            }
        }
        else if (!long.TryParse(from, NumberStyles.None, CultureInfo.InvariantCulture, out long version))
        {
            return StatusResult(HttpStatusCode.BadRequest, "BadRequest", $"invalid resource version \"{from}\"");
        }
        else if (version < _compacted)
        {
            // As the API server: the watch starts, then ends at once with a 410 event.
            watch.Send("ERROR", ErrorStatus(HttpStatusCode.Gone, $"too old resource version: {version} ({_compacted})"));
            watch.End();
            return new FakeResult(HttpStatusCode.OK, null, Content: watch.Stream);
        }
        else
        {
            watch.LastVersion = version;
            foreach (HistoryEntry entry in _history)
            {
                if (entry.Version > version)
                {
                    Deliver(watch, entry);
                }
            }
        }

        _watches.Add(watch);
        if (watch.Bookmarks && BookmarkInterval is { } interval && interval > TimeSpan.Zero)
        {
            // Periodic: with a manual clock's AutoAdvance, it fires once when armed, not in a loop.
            watch.Timers.Add(Time.CreateTimer(static state =>
            {
                var watched = (FakeWatch)state!;
                lock (watched.Server._lock)
                {
                    watched.Server.SendBookmark(watched, initialEventsEnd: false);
                }
            }, watch, interval, interval));
        }
        if (long.TryParse(request.QueryValue("timeoutSeconds"), NumberStyles.None, CultureInfo.InvariantCulture, out long seconds) && seconds > 0)
        {
            watch.Timers.Add(Time.CreateTimer(static state => ((FakeWatch)state!).End(), watch, TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan));
        }
        return new FakeResult(HttpStatusCode.OK, null, Content: watch.Stream);
    }

    private void SendBookmark(FakeWatch watch, bool initialEventsEnd)
    {
        if (!watch.Bookmarks || watch.Ended)
        {
            return;
        }
        var metadata = new JsonObject { ["resourceVersion"] = ResourceVersion.ToString(CultureInfo.InvariantCulture) };
        if (initialEventsEnd)
        {
            metadata["annotations"] = new JsonObject { ["k8s.io/initial-events-end"] = "true" };
        }
        watch.Send("BOOKMARK", new JsonObject
        {
            ["kind"] = watch.Descriptor.Kind,
            ["apiVersion"] = watch.Descriptor.ApiVersion,
            ["metadata"] = metadata,
        });
    }

    private static JsonObject ErrorStatus(HttpStatusCode code, string message) => new()
    {
        ["kind"] = "Status",
        ["apiVersion"] = "v1",
        ["metadata"] = new JsonObject(),
        ["status"] = "Failure",
        ["message"] = message,
        ["reason"] = code == HttpStatusCode.Gone ? "Expired" : code.ToString(),
        ["code"] = (int)code,
    };

    private void Unregister(FakeWatch watch)
    {
        lock (_lock)
        {
            _watches.Remove(watch);
        }
        foreach (ITimer timer in watch.Timers)
        {
            timer.Dispose();
        }
    }

    private readonly record struct HistoryEntry(long Version, StoreKey Key, string Type, JsonObject? Previous, JsonObject Current);

    /// <summary>An open watch: its filters, and the lines it has still to send.</summary>
    private sealed class FakeWatch
    {
        private readonly Channel<byte[]> _lines = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });

        public FakeWatch(FakeApiServer server, ResourceDescriptor descriptor, string resource, string? ns, LabelSelector labels, FieldSelector fields, bool bookmarks)
        {
            Server = server;
            Descriptor = descriptor;
            Resource = resource;
            Namespace = ns;
            Labels = labels;
            Fields = fields;
            Bookmarks = bookmarks;
            Stream = new WatchStream(this, _lines.Reader);
        }

        public FakeApiServer Server { get; }

        public ResourceDescriptor Descriptor { get; }

        public string Resource { get; }

        public string? Namespace { get; }

        public LabelSelector Labels { get; }

        public FieldSelector Fields { get; }

        public bool Bookmarks { get; }

        /// <summary>Whether the client asked for <c>PartialObjectMetadata</c>: each object goes as its metadata alone.</summary>
        public bool MetadataOnly { get; init; }

        public long LastVersion { get; set; }

        public bool Ended { get; private set; }

        public List<ITimer> Timers { get; } = [];

        public Stream Stream { get; }

        public bool Matches(JsonObject value) => Labels.Matches(value["metadata"]?["labels"] as JsonObject) && Fields.Matches(value);

        public void Send(string type, JsonObject value)
        {
            if (Ended)
            {
                return;
            }
            JsonNode sent = MetadataOnly && type is not ("BOOKMARK" or "ERROR")
                ? new JsonObject { ["kind"] = "PartialObjectMetadata", ["apiVersion"] = "meta.k8s.io/v1", ["metadata"] = value["metadata"]?.DeepClone() }
                : value.DeepClone();
            string line = new JsonObject { ["type"] = type, ["object"] = sent }.ToJsonString() + "\n";
            _lines.Writer.TryWrite(Encoding.UTF8.GetBytes(line));
        }

        public void End()
        {
            Ended = true;
            _lines.Writer.TryComplete();
        }

        public void Break()
        {
            Ended = true;
            _lines.Writer.TryComplete(new IOException("The fake API server dropped the watch's connection (injected fault)."));
        }

        public void Closed() => Server.Unregister(this);
    }

    /// <summary>The body of a watch: the lines as the server sends them, an end, or a dropped connection.</summary>
    private sealed class WatchStream(FakeWatch watch, ChannelReader<byte[]> lines) : Stream
    {
        private byte[] _current = [];
        private int _offset;
        private int _closed;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_offset == _current.Length)
            {
                bool more;
                try
                {
                    more = await lines.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    throw;
                }
                catch (ChannelClosedException exception) when (exception.InnerException is IOException dropped)
                {
                    throw new IOException(dropped.Message, dropped);
                }
                if (!more)
                {
                    return 0;
                }
                if (lines.TryRead(out byte[]? next))
                {
                    _current = next;
                    _offset = 0;
                }
            }
            int count = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsSpan(_offset, count).CopyTo(buffer.Span);
            _offset += count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                watch.Closed();
            }
            base.Dispose(disposing);
        }
    }
}

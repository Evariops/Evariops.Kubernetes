using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Evariops.Kubernetes.Profiles;

/// <summary>Documents the scenarios answer with: a realistic pod, a lease, a gadget, an Event.</summary>
internal static class Documents
{
    public const string Pod = """
        {"apiVersion":"v1","kind":"Pod","metadata":{"name":"web-{I}","namespace":"default","uid":"3f6c1d2e-5b7a-4c8d-9e0f-{I}",
        "resourceVersion":"{RV}","generation":1,"creationTimestamp":"2026-12-19T10:00:00Z","labels":{"app":"web","tier":"front"},
        "ownerReferences":[{"apiVersion":"apps/v1","kind":"StatefulSet","name":"web","uid":"0a1b2c3d-4e5f-6a7b-8c9d-0e1f2a3b4c5d","controller":true}]},
        "spec":{"containers":[{"name":"web","image":"registry.example/web:1.2.3","ports":[{"containerPort":8080,"protocol":"TCP"}],
        "resources":{"requests":{"cpu":"250m","memory":"256Mi"},"limits":{"memory":"512Mi"}}}],"nodeName":"node-{N}","restartPolicy":"Always"},
        "status":{"phase":"Running","podIP":"10.0.0.12","conditions":[{"type":"Ready","status":"True","lastTransitionTime":"2026-12-19T10:00:05Z"}]}}
        """;

    public static readonly byte[] Lease = Encoding.UTF8.GetBytes("""
        {"apiVersion":"coordination.k8s.io/v1","kind":"Lease","metadata":{"name":"gadget-a","namespace":"ops","resourceVersion":"42"},
        "spec":{"holderIdentity":"bench-0","leaseDurationSeconds":15,"acquireTime":"2026-12-19T10:00:00.000000Z","renewTime":"2026-12-19T10:00:10.000000Z","leaseTransitions":3}}
        """);

    public static readonly byte[] Gadget = Encoding.UTF8.GetBytes("""
        {"apiVersion":"bench.evariops.io/v1","kind":"Gadget","metadata":{"name":"g","namespace":"default","uid":"u-1","resourceVersion":"7","generation":2},
        "spec":{"size":3},"status":{"phase":"Ready","observedGeneration":2}}
        """);

    public static readonly byte[] Event = Encoding.UTF8.GetBytes("""
        {"apiVersion":"events.k8s.io/v1","kind":"Event","metadata":{"name":"web-0.1","namespace":"default","resourceVersion":"9"},
        "eventTime":"2026-12-19T10:00:00.000000Z","reportingController":"bench.evariops.io/profiles","reportingInstance":"bench-0","action":"Scale",
        "reason":"Scaled","type":"Normal","note":"x","regarding":{"kind":"Pod","name":"web-0","namespace":"default"}}
        """);

    public static string PodOf(int i, long resourceVersion) => Pod
        .Replace("{I}", i.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
        .Replace("{N}", (i % 50).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
        .Replace("{RV}", resourceVersion.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
        .Replace("\n", "", StringComparison.Ordinal);
}

/// <summary>Answers every request with one document: the floor of a request, nothing more.</summary>
internal sealed class StaticHandler(byte[] body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
{
    private static readonly MediaTypeHeaderValue Json = new("application/json");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(Send(request, cancellationToken));

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = Json;
        return new HttpResponseMessage(status) { Content = content };
    }
}

/// <summary>Serves a list in the pages asked for (<c>limit</c>, <c>continue</c> as an offset), each page rendered once.</summary>
internal sealed class PagingHandler(byte[][] items) : HttpMessageHandler
{
    private static readonly MediaTypeHeaderValue Json = new("application/json");
    private readonly Dictionary<(int Offset, int Limit), byte[]> _pages = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(Send(request, cancellationToken));

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        int offset = 0, limit = items.Length;
        foreach (string pair in request.RequestUri!.Query.TrimStart('?').Split('&'))
        {
            if (pair.StartsWith("limit=", StringComparison.Ordinal))
            {
                limit = int.Parse(pair["limit=".Length..], CultureInfo.InvariantCulture);
            }
            else if (pair.StartsWith("continue=", StringComparison.Ordinal))
            {
                offset = int.Parse(pair["continue=".Length..], CultureInfo.InvariantCulture);
            }
        }
        byte[] page;
        lock (_pages)
        {
            if (!_pages.TryGetValue((offset, limit), out page!))
            {
                int end = Math.Min(items.Length, offset + limit);
                var body = new StringBuilder("{\"apiVersion\":\"v1\",\"kind\":\"PodList\",\"metadata\":{\"resourceVersion\":\"999\"");
                body.Append(end < items.Length ? ",\"continue\":\"" + end + "\"" : "").Append("},\"items\":[");
                for (int i = offset; i < end; i++)
                {
                    body.Append(i == offset ? "" : ",").Append(Encoding.UTF8.GetString(items[i]));
                }
                page = Encoding.UTF8.GetBytes(body.Append("]}").ToString());
                _pages[(offset, limit)] = page;
            }
        }
        var content = new ByteArrayContent(page);
        content.Headers.ContentType = Json;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }
}

/// <summary>
/// A watch storm: an empty list, then watches that stream MODIFIED events of <c>objects</c> pods in rotation, each with
/// a resource version one higher than the last, until <c>events</c> are sent. Each event is spliced from bytes rendered
/// once and the version's digits: the stream allocates nothing per event.
/// </summary>
internal sealed class WatchStormHandler : HttpMessageHandler
{
    private static readonly MediaTypeHeaderValue Json = new("application/json");
    private static readonly byte[] EmptyList = """{"apiVersion":"v1","kind":"PodList","metadata":{"resourceVersion":"1"},"items":[]}"""u8.ToArray();
    private readonly byte[][] _before;
    private readonly byte[][] _after;
    private readonly long _events;
    private long _sent;

    public WatchStormHandler(int objects, long events)
    {
        _events = events;
        _before = new byte[objects][];
        _after = new byte[objects][];
        for (int i = 0; i < objects; i++)
        {
            string line = "{\"type\":\"MODIFIED\",\"object\":" + Documents.PodOf(i, 0).Replace("\"resourceVersion\":\"0\"", "\"resourceVersion\":\"{RV}\"", StringComparison.Ordinal) + "}\n";
            int at = line.IndexOf("{RV}", StringComparison.Ordinal);
            _before[i] = Encoding.UTF8.GetBytes(line[..at]);
            _after[i] = Encoding.UTF8.GetBytes(line[(at + 4)..]);
        }
    }

    /// <summary>The events sent so far.</summary>
    public long Sent => Interlocked.Read(ref _sent);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        bool watch = request.RequestUri!.Query.Contains("watch=", StringComparison.Ordinal);
        HttpContent content = watch ? new StreamContent(new Storm(this)) : new ByteArrayContent(EmptyList);
        content.Headers.ContentType = Json;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    // One watch: events until the total is reached, then the end of the stream (the informer watches again).
    private sealed class Storm(WatchStormHandler handler) : Stream
    {
        private readonly byte[] _digits = new byte[20];
        private ReadOnlyMemory<byte> _pending;
        private int _part;
        private int _object;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(Read(buffer.Span));

        public override int Read(Span<byte> buffer)
        {
            int written = 0;
            while (written < buffer.Length)
            {
                if (_pending.IsEmpty && !Next())
                {
                    break;
                }
                int n = Math.Min(_pending.Length, buffer.Length - written);
                _pending.Span[..n].CopyTo(buffer[written..]);
                _pending = _pending[n..];
                written += n;
            }
            return written;
        }

        // The next part of an event: its head, the version's digits, its tail.
        private bool Next()
        {
            switch (_part)
            {
                case 0:
                    long sent = Interlocked.Increment(ref handler._sent);
                    if (sent > handler._events)
                    {
                        return false;
                    }
                    _object = (int)(sent % handler._before.Length);
                    _pending = handler._before[_object];
                    Utf8Formatter.TryFormat(sent + 1, _digits, out int length);
                    _digitsLength = length;
                    _part = 1;
                    return true;
                case 1:
                    _pending = _digits.AsMemory(0, _digitsLength);
                    _part = 2;
                    return true;
                default:
                    _pending = handler._after[_object];
                    _part = 0;
                    return true;
            }
        }

        private int _digitsLength;

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

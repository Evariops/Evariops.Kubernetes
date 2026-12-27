using System.Net;
using System.Text.Json.Nodes;

namespace Evariops.Kubernetes.Testing;

/// <summary>A write the fake API server applied.</summary>
/// <param name="Verb">create, update, patch, apply, delete.</param>
/// <param name="Group">The API group; empty for the core group.</param>
/// <param name="Resource">The plural.</param>
/// <param name="Subresource">The subresource, such as <c>status</c>; <see langword="null"/> for the object itself.</param>
/// <param name="Namespace">The namespace; <see langword="null"/> for a cluster-scoped object.</param>
/// <param name="Name">The name.</param>
/// <param name="FieldManager">The field manager the write gave, if any.</param>
public sealed record FakeWrite(string Verb, string Group, string Resource, string? Subresource, string? Namespace, string Name, string? FieldManager);

/// <summary>What an injected fault does.</summary>
public enum FakeFaultKind
{
    /// <summary>The request is lost before it reaches the store: nothing changes, the client sees a network error.</summary>
    LoseRequest,

    /// <summary>The request is applied, then its response is lost: the client does not know the outcome.</summary>
    LoseResponse,

    /// <summary>The request never answers, until the client cancels it.</summary>
    Hang,

    /// <summary>The request is answered with an error status (500, 401, 403, 429...), without effect.</summary>
    Status,

    /// <summary>The request is applied, then its connection drops half-way through the body of the answer.</summary>
    CutResponse,

    /// <summary>The request is applied, then the body of the answer stops half-way, on a connection that stays open.</summary>
    StallResponse,
}

/// <summary>A fault the fake API server applies once, to the next request it matches (PLAN L1.5).</summary>
public sealed class FakeFault
{
    private FakeFault(FakeFaultKind kind, string? method, string? resource)
    {
        Kind = kind;
        Method = method;
        Resource = resource;
    }

    /// <summary>What the fault does.</summary>
    public FakeFaultKind Kind { get; }

    /// <summary>The HTTP method it applies to; <see langword="null"/> for any.</summary>
    public string? Method { get; }

    /// <summary>The plural it applies to; <see langword="null"/> for any.</summary>
    public string? Resource { get; }

    /// <summary>The status of a <see cref="FakeFaultKind.Status"/> fault.</summary>
    public HttpStatusCode StatusCode { get; private init; }

    /// <summary>The reason of the status.</summary>
    public string? Reason { get; private init; }

    /// <summary>The <c>Retry-After</c> of a 429.</summary>
    public TimeSpan? RetryAfter { get; private init; }

    /// <summary>The request is lost before its effect.</summary>
    /// <param name="method">The HTTP method; <see langword="null"/> for any.</param>
    /// <param name="resource">The plural; <see langword="null"/> for any.</param>
    /// <returns>The fault.</returns>
    public static FakeFault LoseRequest(string? method = null, string? resource = null) => new(FakeFaultKind.LoseRequest, method, resource);

    /// <summary>The request takes effect, then its response is lost.</summary>
    /// <param name="method">The HTTP method; <see langword="null"/> for any.</param>
    /// <param name="resource">The plural; <see langword="null"/> for any.</param>
    /// <returns>The fault.</returns>
    public static FakeFault LoseResponse(string? method = null, string? resource = null) => new(FakeFaultKind.LoseResponse, method, resource);

    /// <summary>The request takes effect, then its connection drops half-way through the answer.</summary>
    /// <param name="method">The HTTP method; <see langword="null"/> for any.</param>
    /// <param name="resource">The plural; <see langword="null"/> for any.</param>
    /// <returns>The fault.</returns>
    public static FakeFault CutResponse(string? method = null, string? resource = null) => new(FakeFaultKind.CutResponse, method, resource);

    /// <summary>The request takes effect, then half of its answer comes, and nothing more.</summary>
    /// <param name="method">The HTTP method; <see langword="null"/> for any.</param>
    /// <param name="resource">The plural; <see langword="null"/> for any.</param>
    /// <returns>The fault.</returns>
    public static FakeFault StallResponse(string? method = null, string? resource = null) => new(FakeFaultKind.StallResponse, method, resource);

    /// <summary>The request never answers.</summary>
    /// <param name="method">The HTTP method; <see langword="null"/> for any.</param>
    /// <param name="resource">The plural; <see langword="null"/> for any.</param>
    /// <returns>The fault.</returns>
    public static FakeFault Hang(string? method = null, string? resource = null) => new(FakeFaultKind.Hang, method, resource);

    /// <summary>The request is answered with an error, without effect.</summary>
    /// <param name="statusCode">The status: 500, 503, 401, 403, 429.</param>
    /// <param name="method">The HTTP method; <see langword="null"/> for any.</param>
    /// <param name="resource">The plural; <see langword="null"/> for any.</param>
    /// <param name="retryAfter">The <c>Retry-After</c> of a 429.</param>
    /// <returns>The fault.</returns>
    public static FakeFault Respond(HttpStatusCode statusCode, string? method = null, string? resource = null, TimeSpan? retryAfter = null)
        => new(FakeFaultKind.Status, method, resource)
        {
            StatusCode = statusCode,
            Reason = statusCode switch
            {
                HttpStatusCode.Unauthorized => "Unauthorized",
                HttpStatusCode.Forbidden => "Forbidden",
                (HttpStatusCode)429 => "TooManyRequests",
                HttpStatusCode.ServiceUnavailable => "ServiceUnavailable",
                _ => "InternalError",
            },
            RetryAfter = retryAfter,
        };

    internal bool Matches(string method, string? resource)
        => (Method is null || string.Equals(Method, method, StringComparison.OrdinalIgnoreCase))
            && (Resource is null || Resource == resource);
}

/// <summary>Half of an answer's body, then a lost connection, or nothing more.</summary>
internal sealed class HalfBody(byte[] body, bool stalls, TimeProvider time) : Stream
{
    private int _position;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => _position; set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int left = body.Length / 2 - _position;
        if (left > 0)
        {
            int count = Math.Min(left, buffer.Length);
            body.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
        if (stalls)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, time, cancellationToken).ConfigureAwait(false);
        }
        throw new IOException("The fake API server dropped the connection half-way through its answer (injected fault).");
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

internal readonly record struct StoreKey(string Resource, string? Namespace, string Name) : IComparable<StoreKey>
{
    public int CompareTo(StoreKey other)
    {
        int c = string.CompareOrdinal(Resource, other.Resource);
        if (c != 0)
        {
            return c;
        }
        return Namespace == other.Namespace ? string.CompareOrdinal(Name, other.Name) : ComparePaths(Namespace ?? "", other.Namespace ?? "");
    }

    // As etcd orders its keys, by the path "namespace/name": '-' comes before '/', so that shop-staging comes before shop.
    // A page goes on after the path its token holds, which must be the order of the walk.
    private static int ComparePaths(string left, string right)
    {
        int common = left.AsSpan().CommonPrefixLength(right);
        char l = common < left.Length ? left[common] : '/';
        char r = common < right.Length ? right[common] : '/';
        return l != r ? l.CompareTo(r) : string.CompareOrdinal(left, right);
    }
}

internal readonly record struct FakeResult(HttpStatusCode Status, JsonObject? Body, TimeSpan? RetryAfter = null,
    ResourceKey? AfterRead = null, ResourceDescriptor? AfterList = null, Stream? Content = null);

/// <summary>A request, cut into the parts of the API's paths.</summary>
internal sealed class FakeRequest
{
    public required string Method { get; init; }

    public string Group { get; init; } = "";

    public string Version { get; init; } = "";

    public string? Namespace { get; init; }

    public string? Plural { get; init; }

    public string? Name { get; init; }

    public string? Subresource { get; init; }

    public required Dictionary<string, string> Query { get; init; }

    public string? ContentType { get; init; }

    /// <summary>The <c>Accept</c> header: <c>as=PartialObjectMetadata</c> asks for the metadata alone.</summary>
    public string? Accept { get; init; }

    public required byte[] Body { get; init; }

    public string? QueryValue(string name) => Query.TryGetValue(name, out string? value) ? value : null;

    public static FakeRequest Parse(HttpMethod method, Uri uri, string? contentType, byte[] body, string? accept = null)
    {
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        string rawQuery = uri.Query.TrimStart('?');
        if (rawQuery.Length > 0)
        {
            foreach (string pair in rawQuery.Split('&'))
            {
                int eq = pair.IndexOf('=');
                string key = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]);
                query[key] = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            }
        }
        string[] segments = uri.AbsolutePath.Trim('/').Split('/');
        for (int i = 0; i < segments.Length; i++)
        {
            segments[i] = Uri.UnescapeDataString(segments[i]);
        }
        string group = "", version = "";
        int index;
        if (segments.Length >= 2 && segments[0] == "api")
        {
            version = segments[1];
            index = 2;
        }
        else if (segments.Length >= 3 && segments[0] == "apis")
        {
            group = segments[1];
            version = segments[2];
            index = 3;
        }
        else
        {
            return new FakeRequest { Method = method.Method, Query = query, ContentType = contentType, Body = body, Accept = accept };
        }
        string? ns = null;
        int remaining = segments.Length - index;
        if (remaining >= 3 && segments[index] == "namespaces" && segments[index + 2] is not "status" and not "finalize")
        {
            ns = segments[index + 1];
            index += 2;
        }
        return new FakeRequest
        {
            Method = method.Method,
            Accept = accept,
            Group = group,
            Version = version,
            Namespace = ns,
            Plural = index < segments.Length ? segments[index] : null,
            Name = index + 1 < segments.Length ? segments[index + 1] : null,
            Subresource = index + 2 < segments.Length ? segments[index + 2] : null,
            Query = query,
            ContentType = contentType,
            Body = body,
        };
    }
}

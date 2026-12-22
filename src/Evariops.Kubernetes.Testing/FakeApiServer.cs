using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing.Internal;

namespace Evariops.Kubernetes.Testing;

/// <summary>
/// A fake API server, plugged under the real <see cref="KubernetesApi"/> as its HTTP handler: the client runs its
/// whole code path (URIs, JSON, errors, retries) against an in-memory store that follows the API server's rules —
/// monotonic resource versions, <c>generation</c>, the status subresource, finalizers, preconditions, conflicts,
/// server-side apply and the ownership of fields, selectors, pagination. The contract suite proves it against a real API
/// server (PLAN §6.1).
/// </summary>
/// <remarks>
/// A write that changes nothing makes no version and no event, as in the API server; it is in <see cref="Writes"/> all the
/// same. Not simulated: the defaults and the validation of a schema, a CRD's or an API type's, namespaces that do not
/// exist, admission, RBAC (see <see cref="Accesses"/>), and the controllers, but for the garbage collector.
/// </remarks>
public sealed partial class FakeApiServer : HttpMessageHandler
{
    internal static readonly Uri BaseAddress = new("https://fake-api-server.invalid");

    private readonly Lock _lock = new();
    private readonly Dictionary<string, ResourceDescriptor> _resources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MergeSchema> _schemas = new(StringComparer.Ordinal); // of the CRDs written
    private readonly SortedDictionary<StoreKey, JsonObject> _objects = new();
    private readonly List<FakeWrite> _writes = [];
    private readonly ConcurrentQueue<FakeFault> _faults = new();
    private long _resourceVersion = 1000;

    /// <summary>A fake API server that knows every built-in resource of the generated models.</summary>
    /// <param name="time">The clock of creation and deletion timestamps.</param>
    public FakeApiServer(TimeProvider? time = null)
    {
        Time = time ?? TimeProvider.System;
        foreach (ResourceDescriptor descriptor in BuiltInResources.All)
        {
            Register(descriptor);
        }
    }

    /// <summary>The clock of creation and deletion timestamps.</summary>
    public TimeProvider Time { get; }

    /// <summary>Called after a GET of an object is answered, to let a test change the store between a read and a write.</summary>
    public Action<FakeApiServer, ResourceKey>? AfterRead { get; set; }

    /// <summary>Called after a list is answered.</summary>
    public Action<FakeApiServer, ResourceDescriptor>? AfterList { get; set; }

    /// <summary>
    /// The writes the server accepted, in order, those that changed nothing included: what a test or an RBAC assertion checks
    /// (PLAN L1.5, L6).
    /// </summary>
    public IReadOnlyList<FakeWrite> Writes
    {
        get
        {
            lock (_lock)
            {
                return [.. _writes];
            }
        }
    }

    /// <summary>
    /// Every access to a resource, as RBAC sees it, refused ones included: compare them with the application's rules
    /// (<c>RbacRules.Refused</c>) to check that its role covers what its tests did (PLAN L6).
    /// </summary>
    public IReadOnlyList<Manifests.ApiAccess> Accesses
    {
        get
        {
            lock (_lock)
            {
                return [.. _accesses];
            }
        }
    }

    private readonly List<Manifests.ApiAccess> _accesses = [];

    private static Manifests.ApiAccess Access(FakeRequest request)
    {
        string verb = request.Method switch
        {
            // A WebSocket upgrade is a GET, which RBAC authorizes as create for these (1.35 on).
            "GET" when request.Subresource is "exec" or "attach" or "portforward" => "create",
            "GET" when request.Name is not null => "get",
            "GET" when request.QueryValue("watch") is "true" or "1" => "watch",
            "GET" => "list",
            "POST" => "create",
            "PUT" => "update",
            "PATCH" => "patch",
            "DELETE" when request.Name is null => "deletecollection",
            "DELETE" => "delete",
            _ => request.Method.ToLowerInvariant(),
        };
        return new Manifests.ApiAccess(verb, request.Group, request.Plural!, request.Subresource, request.Name);
    }

    /// <summary>The current resource version of the store.</summary>
    public long ResourceVersion => Interlocked.Read(ref _resourceVersion);

    /// <summary>Registers a resource, typically a custom resource.</summary>
    /// <param name="descriptor">The resource.</param>
    public void Register(ResourceDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        lock (_lock)
        {
            _resources[ResourceId(descriptor.Group, descriptor.Version, descriptor.Plural)] = descriptor;
        }
    }

    /// <summary>Registers a resource, typically a custom resource.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    public void Register<T>() where T : class, IKubernetesResource<T> => Register(T.Descriptor);

    /// <summary>
    /// Creates CRDs, which the fake serves at once, as the API server does once they are established: the generated ones
    /// (<c>CustomResourceDefinitions.All()</c>), or those of a manifests folder.
    /// </summary>
    /// <param name="definitions">The CRDs.</param>
    public void RegisterCustomResourceDefinitions(IEnumerable<V1CustomResourceDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        foreach (V1CustomResourceDefinition definition in definitions)
        {
            Seed(definition);
        }
    }

    /// <summary>
    /// Creates the CRDs a folder of manifests holds, as <c>generate</c> writes them (<c>manifests/crds/*.yaml</c>), or as
    /// an application versions them: every <c>.yaml</c> under it, the other kinds skipped.
    /// </summary>
    /// <param name="directory">The folder.</param>
    /// <returns>How many CRDs were created.</returns>
    public int RegisterCustomResourceDefinitions(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        int count = 0;
        string[] files = Directory.GetFiles(directory, "*.yaml", SearchOption.AllDirectories);
        Array.Sort(files, StringComparer.Ordinal);
        foreach (string file in files)
        {
            foreach (V1CustomResourceDefinition definition in Manifests.YamlManifests.Read<V1CustomResourceDefinition>(File.ReadAllText(file)))
            {
                if (definition.Kind == "CustomResourceDefinition")
                {
                    Seed(definition);
                    count++;
                }
            }
        }
        return count;
    }

    /// <summary>
    /// Whether the fake collects garbage, as the API server's garbage collector does: an object removed takes with it
    /// its dependents (their <c>ownerReferences</c> name its uid) that no other owner keeps, their own finalizers
    /// honoured; a deletion with <c>propagationPolicy: Orphan</c> takes its reference off them instead. A foreground
    /// deletion is collected as a background one. Off by default: most tests watch one object at a time.
    /// </summary>
    public bool GarbageCollection { get; set; }

    /// <summary>Whether a pod's eviction is refused (429), as a PodDisruptionBudget would; none is by default.</summary>
    public Predicate<ResourceKey>? BlockEviction { get; set; }

    /// <summary>Queues a fault: the next request that matches it fails as described, once.</summary>
    /// <param name="fault">The fault.</param>
    public void Inject(FakeFault fault)
    {
        ArgumentNullException.ThrowIfNull(fault);
        _faults.Enqueue(fault);
    }

    /// <summary>Drops the faults no request consumed yet.</summary>
    public void ClearFaults() => _faults.Clear();

    /// <summary>The faults injected and not met yet: zero once the code under test has gone through them all.</summary>
    public int PendingFaults => _faults.Count;

    /// <summary>A client of this fake API server.</summary>
    /// <param name="configure">Changes the options; the server and the handler are set by the fake.</param>
    /// <returns>The client.</returns>
    public KubernetesApi CreateClient(Func<KubernetesApiOptions, KubernetesApiOptions>? configure = null)
    {
        var options = new KubernetesApiOptions { Server = BaseAddress, Handler = this, RateLimit = null, TimeProvider = Time };
        if (configure is not null)
        {
            options = configure(options);
            // A handler of the caller's stays: one that records or delays, with this server under it.
            options = options with { Server = BaseAddress, Handler = options.Handler ?? this };
        }
        return new KubernetesApi(options);
    }

    /// <summary>
    /// Puts an object in the store directly, as if it had been created, without going through a request. No one owns its
    /// fields: the first apply finds them owned by <c>before-first-apply</c>, as on the API server, and conflicts with it
    /// on what it would change, unless it is forced.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="resource">The object.</param>
    /// <returns>The object as stored, with its uid, version and timestamps.</returns>
    public T Seed<T>(T resource) where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(resource);
        ResourceDescriptor descriptor = T.Descriptor;
        resource.ApiVersion ??= descriptor.ApiVersion;
        resource.Kind ??= descriptor.Kind;
        JsonObject json = ToJson(resource);
        lock (_lock)
        {
            string? ns = descriptor.IsNamespaced ? resource.Metadata?.Namespace : null;
            FakeResult result = CreateLocked(descriptor, ns, json, dryRun: false, keepStatus: true);
            if (result.Status != HttpStatusCode.Created)
            {
                throw new InvalidOperationException($"Seeding {descriptor} failed: {result.Body}");
            }
            return FromJson<T>(result.Body!);
        }
    }

    /// <summary>Reads an object from the store directly.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="ns">The namespace.</param>
    /// <param name="name">The name.</param>
    /// <returns>The object; <see langword="null"/> when it does not exist.</returns>
    public T? Get<T>(string? ns, string name) where T : class, IKubernetesResource<T>
    {
        ResourceDescriptor descriptor = T.Descriptor;
        lock (_lock)
        {
            return _objects.TryGetValue(new StoreKey(ResourceId(descriptor), descriptor.IsNamespaced ? ns : null, name), out JsonObject? json)
                ? FromJson<T>(json)
                : null;
        }
    }

    /// <summary>Counts the objects of a resource in the store.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <returns>The count.</returns>
    public int Count<T>() where T : class, IKubernetesResource<T>
    {
        string id = ResourceId(T.Descriptor);
        lock (_lock)
        {
            int count = 0;
            foreach (StoreKey key in _objects.Keys)
            {
                if (key.Resource == id)
                {
                    count++;
                }
            }
            return count;
        }
    }

    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        string? accept = request.Headers.TryGetValues("Accept", out IEnumerable<string>? values) ? string.Join(",", values) : null;
        var parsed = FakeRequest.Parse(request.Method, request.RequestUri!, request.Content?.Headers.ContentType?.MediaType, body, accept);

        if (parsed.Plural is not null)
        {
            lock (_lock)
            {
                _accesses.Add(Access(parsed));
            }
        }
        FakeFault? fault = null;
        lock (_lock)
        {
            // Looked at and taken at once: between the two, another request took it, and this one the next.
            if (_faults.TryPeek(out FakeFault? candidate) && candidate.Matches(request.Method.Method, parsed.Plural))
            {
                _faults.TryDequeue(out fault);
            }
        }
        if (fault is not null)
        {
            switch (fault.Kind)
            {
                case FakeFaultKind.LoseRequest:
                    throw new HttpRequestException("The fake API server lost the request (injected fault).");
                case FakeFaultKind.Hang:
                    await Task.Delay(Timeout.InfiniteTimeSpan, Time, cancellationToken).ConfigureAwait(false);
                    break;
                case FakeFaultKind.Status:
                    return Respond(StatusResult(fault.StatusCode, fault.Reason ?? "InjectedFault", "injected fault", fault.RetryAfter));
            }
        }

        if (parsed is { Group: "", Plural: "pods", Subresource: "exec", Namespace: not null, Name: not null })
        {
            return ExecUpgrade(request, parsed);
        }
        if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath is "/readyz" or "/livez" or "/healthz")
        {
            // The API server's own health endpoints, which any identity may read.
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok"), RequestMessage = request };
        }
        FakeResult result;
        lock (_lock)
        {
            result = Handle(parsed);
        }
        if (fault?.Kind == FakeFaultKind.LoseResponse)
        {
            throw new HttpRequestException("The fake API server lost the response (injected fault, after the effect).");
        }
        if (result.AfterRead is { } key)
        {
            AfterRead?.Invoke(this, key);
        }
        if (result.AfterList is { } listed)
        {
            AfterList?.Invoke(this, listed);
        }
        if (fault?.Kind is FakeFaultKind.CutResponse or FakeFaultKind.StallResponse && result.Body is { } whole)
        {
            result = result with { Body = null, Content = new HalfBody(Encoding.UTF8.GetBytes(whole.ToJsonString()), fault.Kind == FakeFaultKind.StallResponse, Time) };
        }
        return Respond(result);
    }

    private static HttpResponseMessage Respond(FakeResult result)
    {
        var response = new HttpResponseMessage(result.Status)
        {
            Version = HttpVersion.Version20, // as the API server answers
            Content = result.Content is { } stream
                ? new StreamContent(stream)
                : new ByteArrayContent(result.Body is null ? [] : Encoding.UTF8.GetBytes(result.Body.ToJsonString())),
        };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        if (result.RetryAfter is { } retryAfter)
        {
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retryAfter);
        }
        return response;
    }

    private static string ResourceId(ResourceDescriptor descriptor) => ResourceId(descriptor.Group, descriptor.Version, descriptor.Plural);

    private static string ResourceId(string group, string version, string plural) => group + "/" + version + "/" + plural;

    private string NextResourceVersion() => Interlocked.Increment(ref _resourceVersion).ToString(CultureInfo.InvariantCulture);

    private string Now() => new KubeTime(Time.GetUtcNow()).ToString();

    private static JsonObject ToJson<T>(T resource) where T : class, IKubernetesResource<T>
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        new Formats.SimdJson.SimdJsonSerializer().Serialize(resource, buffer);
        return (JsonObject)JsonNode.Parse(buffer.WrittenSpan)!;
    }

    private static T FromJson<T>(JsonObject json) where T : class, IKubernetesResource<T>
        => new Formats.SimdJson.SimdJsonParser().Deserialize<T>(Encoding.UTF8.GetBytes(json.ToJsonString()))!;
}

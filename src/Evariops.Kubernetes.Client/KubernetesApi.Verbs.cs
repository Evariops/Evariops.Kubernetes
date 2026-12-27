using System.Net;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes;

public sealed partial class KubernetesApi
{
    private static readonly HttpMethod Patch = HttpMethod.Patch;

    /// <summary>Reads an object.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="ns">The namespace; <see langword="null"/> for a cluster-scoped resource.</param>
    /// <param name="name">The name.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The object; <see langword="null"/> when it does not exist (404).</returns>
    /// <exception cref="KubernetesApiException">The API server refused the request.</exception>
    public async ValueTask<T?> GetAsync<T>(string? ns, string name, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        using PooledBody? body = await ReadObjectAsync<T>(ns, name, cancellationToken).ConfigureAwait(false);
        return body is { } read ? JsonCodec.Deserialize<T>(read.Span) : null;
    }

    private ValueTask<PooledBody?> ReadObjectAsync<T>(string? ns, string name, CancellationToken cancellationToken)
        where T : class, IKubernetesResource<T>
    {
        ResourceDescriptor descriptor = T.Descriptor;
        return FetchAsync(RequestUri.Of(_server, descriptor, ns, name, null), "get", descriptor, ns, name, null,
            descriptor.IsMetadataOnly ? AcceptPartialObjectMetadata : null, cancellationToken);
    }

    /// <summary>Reads one page of a list.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="ns">The namespace; <see langword="null"/> for every namespace, or for a cluster-scoped resource.</param>
    /// <param name="options">The selectors and the page size.</param>
    /// <param name="continueToken">The token of the previous page's metadata; <see langword="null"/> for the first page.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The page; its <c>metadata.continue</c> is set when there are more.</returns>
    /// <exception cref="KubernetesApiException">The API server refused the request; 410 when the continue token expired.</exception>
    public async ValueTask<KubernetesList<T>> ListAsync<T>(string? ns = null, ListOptions? options = null, string? continueToken = null,
        CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        ResourceDescriptor descriptor = T.Descriptor;
        using PooledBody? body = await FetchAsync(RequestUri.Of(_server, descriptor, ns, null, null, ListQuery(options, continueToken)), "list", descriptor,
            ns, null, null, descriptor.IsMetadataOnly ? AcceptPartialObjectMetadataList : null, cancellationToken).ConfigureAwait(false);
        return JsonCodec.Deserialize<KubernetesList<T>>(body!.Value.Span);
    }

    // A page of a pager: its limit from the sizer, its size in bytes given back to it.
    private async ValueTask<KubernetesList<T>> ListPageAsync<T>(string? ns, ListOptions? options, string? continueToken, PageSizer pages,
        List<UnreadableItem>? unreadable, CancellationToken cancellationToken)
        where T : class, IKubernetesResource<T>
    {
        ResourceDescriptor descriptor = T.Descriptor;
        using PooledBody? fetched = await FetchAsync(RequestUri.Of(_server, descriptor, ns, null, null, ListQuery(options, continueToken, pages.Next)), "list",
            descriptor, ns, null, null, descriptor.IsMetadataOnly ? AcceptPartialObjectMetadataList : null, cancellationToken).ConfigureAwait(false);
        PooledBody body = fetched!.Value;
        KubernetesList<T> page;
        try
        {
            page = JsonCodec.Deserialize<KubernetesList<T>>(body.Span);
        }
        catch (KubernetesSerializationException) when (unreadable is not null)
        {
            page = UntypedList.Read<T>(body.Span, unreadable);
        }
        pages.Read(body.Span.Length, page.Items.Count);
        return page;
    }

    /// <summary>The limit of each page of a pager, from the bytes per object of the pages read (<see cref="ListOptions.PageBytes"/>).</summary>
    private sealed class PageSizer(ListOptions options)
    {
        private const int FirstPage = 100;
        private double _largest;

        public int Next => options.Limit <= 0 || options.PageBytes <= 0 ? options.Limit
            : _largest == 0 ? Math.Min(options.Limit, FirstPage)
            : (int)Math.Clamp(options.PageBytes / _largest, 1, options.Limit);

        public void Read(int bytes, int items)
        {
            if (items > 0)
            {
                _largest = Math.Max(_largest, (double)bytes / items);
            }
        }
    }

    /// <summary>
    /// Reads a whole list, page by page, as one consistent snapshot at the version of its first page. A continue token
    /// that expires half-way (410) restarts the list from the beginning, so that the result is never a mix of two
    /// snapshots.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="ns">The namespace; <see langword="null"/> for every namespace, or for a cluster-scoped resource.</param>
    /// <param name="options">The selectors and the page size.</param>
    /// <param name="cancellationToken">Cancels the requests.</param>
    /// <returns>Every item, and the version of the snapshot in <c>metadata.resourceVersion</c>.</returns>
    public ValueTask<KubernetesList<T>> ListAllAsync<T>(string? ns = null, ListOptions? options = null,
        CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
        => ListReadableAsync<T>(ns, options, null, cancellationToken);

    /// <summary>The whole list; the items that do not read go to <paramref name="unreadable"/> when it is given, and fail the list otherwise.</summary>
    internal async ValueTask<KubernetesList<T>> ListReadableAsync<T>(string? ns, ListOptions? options, List<UnreadableItem>? unreadable,
        CancellationToken cancellationToken)
        where T : class, IKubernetesResource<T>
    {
        for (int restart = 0; ; restart++)
        {
            unreadable?.Clear();
            var pages = new PageSizer(options ?? ListOptions.Default);
            KubernetesList<T> all = await ListPageAsync<T>(ns, options, null, pages, unreadable, cancellationToken).ConfigureAwait(false);
            string? next = all.Metadata?.Continue;
            try
            {
                while (!string.IsNullOrEmpty(next))
                {
                    KubernetesList<T> page = await ListPageAsync<T>(ns, options, next, pages, unreadable, cancellationToken).ConfigureAwait(false);
                    all.Items.AddRange(page.Items);
                    next = page.Metadata?.Continue;
                }
            }
            catch (KubernetesApiException exception) when (exception.IsGone && restart < 3)
            {
                _log.Information($"The list of {T.Descriptor} expired half-way (410); listing again from the start.");
                continue;
            }
            if (all.Metadata is not null)
            {
                all.Metadata.Continue = null;
                all.Metadata.RemainingItemCount = null;
            }
            return all;
        }
    }

    internal const string AcceptPartialObjectMetadata = "application/json;as=PartialObjectMetadata;g=meta.k8s.io;v=v1";
    private const string AcceptPartialObjectMetadataList = "application/json;as=PartialObjectMetadataList;g=meta.k8s.io;v=v1";

    /// <summary>
    /// Reads the metadata of an object, without the rest of it: a Secret's labels without its data, a Pod's owners
    /// without its spec (PLAN ALLOC-12).
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="ns">The namespace; <see langword="null"/> for a cluster-scoped resource.</param>
    /// <param name="name">The object's name.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The metadata; <see langword="null"/> when the object does not exist.</returns>
    public async ValueTask<V1PartialObjectMetadata?> GetMetadataAsync<T>(string? ns, string name, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        ResourceDescriptor descriptor = T.Descriptor;
        using PooledBody? body = await FetchAsync(RequestUri.Of(_server, descriptor, ns, name, null), "get", descriptor, ns, name, null,
            AcceptPartialObjectMetadata, cancellationToken).ConfigureAwait(false);
        return body is { } read ? JsonCodec.Deserialize<V1PartialObjectMetadata>(read.Span) : null;
    }

    /// <summary>Reads one page of a list as the metadata of its objects alone.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="ns">The namespace; <see langword="null"/> for every namespace, or for a cluster-scoped resource.</param>
    /// <param name="options">The selectors and the page size.</param>
    /// <param name="continueToken">The token of the previous page's metadata; <see langword="null"/> for the first page.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The page; its <c>metadata.continue</c> is set when there are more.</returns>
    public async ValueTask<V1PartialObjectMetadataList> ListMetadataAsync<T>(string? ns = null, ListOptions? options = null, string? continueToken = null,
        CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        ResourceDescriptor descriptor = T.Descriptor;
        using PooledBody? body = await FetchAsync(RequestUri.Of(_server, descriptor, ns, null, null, ListQuery(options, continueToken)), "list", descriptor,
            ns, null, null, AcceptPartialObjectMetadataList, cancellationToken).ConfigureAwait(false);
        return JsonCodec.Deserialize<V1PartialObjectMetadataList>(body!.Value.Span);
    }

    /// <summary>
    /// Reads a list page by page and yields its items as each page comes: one page in memory at a time, however long
    /// the list. Unlike <see cref="ListAllAsync"/>, a continue token that expires half-way (410) cannot start again
    /// without yielding items twice: it is thrown, and the caller decides.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="ns">The namespace; <see langword="null"/> for every namespace, or for a cluster-scoped resource.</param>
    /// <param name="options">The selectors and the page size.</param>
    /// <param name="cancellationToken">Cancels the requests.</param>
    /// <returns>The items.</returns>
    /// <exception cref="KubernetesApiException">The API server refused a page; <see cref="KubernetesApiException.IsGone"/> when the token expired.</exception>
    public async IAsyncEnumerable<T> EnumerateAsync<T>(string? ns = null, ListOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        string? next = null;
        var pages = new PageSizer(options ?? ListOptions.Default);
        do
        {
            KubernetesList<T> page = await ListPageAsync<T>(ns, options, next, pages, null, cancellationToken).ConfigureAwait(false);
            foreach (T item in page.Items)
            {
                yield return item;
            }
            next = page.Metadata?.Continue;
        }
        while (!string.IsNullOrEmpty(next));
    }

    /// <summary>Creates an object, in the namespace its metadata names.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="resource">The object.</param>
    /// <param name="options">The field manager and dry run.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The object as the API server stored it.</returns>
    /// <exception cref="KubernetesApiException">The API server refused it; <see cref="KubernetesApiException.IsAlreadyExists"/> when the name is taken.</exception>
    public async ValueTask<T> CreateAsync<T>(T resource, WriteOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(resource);
        ResourceDescriptor descriptor = T.Descriptor;
        string? ns = NamespaceOf(descriptor, resource);
        using var content = JsonBodyContent.Of(resource);
        using Response response = await SendAsync(HttpMethod.Post, RequestUri.Of(_server, descriptor, ns, null, null, WriteQuery(options, false)),
            content, RequestKind.Write, "create", descriptor.Plural, cancellationToken).ConfigureAwait(false);
        if (!response.Message.IsSuccessStatusCode)
        {
            throw await ErrorAsync(response, "CREATE", Describe(descriptor, ns, resource.Metadata?.Name)).ConfigureAwait(false);
        }
        return await ReadAsync<T>(response).ConfigureAwait(false);
    }

    /// <summary>Creates an object unless one of that name exists.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="resource">The object.</param>
    /// <param name="options">The field manager and dry run.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The object created; <see langword="null"/> when the name was taken (409 AlreadyExists).</returns>
    public async ValueTask<T?> CreateIfAbsentAsync<T>(T resource, WriteOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        try
        {
            return await CreateAsync(resource, options, cancellationToken).ConfigureAwait(false);
        }
        catch (KubernetesApiException exception) when (exception.IsAlreadyExists)
        {
            return null;
        }
    }

    /// <summary>
    /// Replaces a whole object (PUT). Prefer a patch or server-side apply: a model that lacks a field the API server
    /// knows erases it (PLAN §3.4). The write is guarded by the object's <c>metadata.resourceVersion</c>; without one, the
    /// API server replaces whatever is there, or refuses with a 422: a custom resource, a lease.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="resource">The object, with its name and version.</param>
    /// <param name="options">The field manager and dry run.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The object as stored.</returns>
    public ValueTask<T> ReplaceAsync<T>(T resource, WriteOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
        => PutAsync(resource, null, options, cancellationToken);

    /// <summary>
    /// Replaces an object, or creates it when there is none: its version is read, the replace is guarded by it, and a
    /// concurrent create, change or delete starts again, four times at most. The whole object is written, as by
    /// <see cref="ReplaceAsync{T}"/>: for an object the application owns entirely, a Secret it generates for instance.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="resource">The object, with its name; its <c>metadata.resourceVersion</c> is set to the version read.</param>
    /// <param name="options">The field manager and dry run.</param>
    /// <param name="cancellationToken">Cancels the requests.</param>
    /// <returns>The object as stored.</returns>
    public async ValueTask<T> ReplaceOrCreateAsync<T>(T resource, WriteOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(resource);
        string? ns = NamespaceOf(T.Descriptor, resource);
        string name = NameOf(resource);
        for (int attempt = 1; ; attempt++)
        {
            V1PartialObjectMetadata? current = await GetMetadataAsync<T>(ns, name, cancellationToken).ConfigureAwait(false);
            try
            {
                resource.Metadata!.ResourceVersion = current?.Metadata?.ResourceVersion;
                return current is null
                    ? await CreateAsync(resource, options, cancellationToken).ConfigureAwait(false)
                    : await ReplaceAsync(resource, options, cancellationToken).ConfigureAwait(false);
            }
            catch (KubernetesApiException exception) when (attempt < 4 && (exception.IsAlreadyExists || exception.IsConflict || exception.IsNotFound))
            {
            }
        }
    }

    /// <summary>Replaces the status of an object through <c>/status</c>, guarded by its <c>metadata.resourceVersion</c>.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="resource">The object, with its name, version and status.</param>
    /// <param name="options">The field manager and dry run.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The object as stored.</returns>
    public ValueTask<T> ReplaceStatusAsync<T>(T resource, WriteOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
        => PutAsync(resource, "status", options, cancellationToken);

    /// <summary>
    /// Replaces an object through one of its subresources (a CSR's <c>approval</c>), guarded by its
    /// <c>metadata.resourceVersion</c>: what the subresource takes of the object is the API server's rule.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="resource">The object, with its name and version.</param>
    /// <param name="subresource">The subresource: <c>approval</c>.</param>
    /// <param name="options">The field manager and dry run.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The object as stored.</returns>
    public ValueTask<T> ReplaceSubresourceAsync<T>(T resource, string subresource, WriteOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        ArgumentException.ThrowIfNullOrEmpty(subresource);
        return PutAsync(resource, subresource, options, cancellationToken);
    }

    private async ValueTask<T> PutAsync<T>(T resource, string? subresource, WriteOptions? options, CancellationToken cancellationToken)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(resource);
        ResourceDescriptor descriptor = T.Descriptor;
        string? ns = NamespaceOf(descriptor, resource);
        string name = NameOf(resource);
        using var content = JsonBodyContent.Of(resource);
        using Response response = await SendAsync(HttpMethod.Put, RequestUri.Of(_server, descriptor, ns, name, subresource, WriteQuery(options, false)),
            content, RequestKind.Write, "update", descriptor.Label(subresource), cancellationToken).ConfigureAwait(false);
        if (!response.Message.IsSuccessStatusCode)
        {
            throw await ErrorAsync(response, "REPLACE", Describe(descriptor, ns, name, subresource)).ConfigureAwait(false);
        }
        return await ReadAsync<T>(response).ConfigureAwait(false);
    }

    /// <summary>Patches an object.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="ns">The namespace; <see langword="null"/> for a cluster-scoped resource.</param>
    /// <param name="name">The name.</param>
    /// <param name="patch">The patch; a JSON patch with a <c>test</c>, or a merge patch carrying <c>metadata.resourceVersion</c>, is conditional.</param>
    /// <param name="options">The field manager and dry run.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The object as stored.</returns>
    public ValueTask<T> PatchAsync<T>(string? ns, string name, KubernetesPatch patch, WriteOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
        => PatchCoreAsync<T>(ns, name, null, patch, options, false, cancellationToken);

    /// <summary>Patches the status of an object through <c>/status</c>.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="ns">The namespace; <see langword="null"/> for a cluster-scoped resource.</param>
    /// <param name="name">The name.</param>
    /// <param name="patch">The patch.</param>
    /// <param name="options">The field manager and dry run.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The object as stored.</returns>
    public ValueTask<T> PatchStatusAsync<T>(string? ns, string name, KubernetesPatch patch, WriteOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
        => PatchCoreAsync<T>(ns, name, "status", patch, options, false, cancellationToken);

    /// <summary>A server-side apply already written, on <c>/status</c>, taking over the fields when <paramref name="force"/>.</summary>
    internal ValueTask<T> ApplyStatusPatchAsync<T>(string? ns, string name, KubernetesPatch apply, string fieldManager, bool force,
        CancellationToken cancellationToken)
        where T : class, IKubernetesResource<T>
        => PatchCoreAsync<T>(ns, name, "status", apply, new WriteOptions { FieldManager = fieldManager }, force, cancellationToken);

    /// <summary>
    /// Applies an object with server-side apply: the API server merges the fields this field manager owns, and records
    /// them as its own. The object names itself and carries its <c>apiVersion</c> and <c>kind</c>.
    /// </summary>
    /// <remarks>
    /// <para>What is applied is what the application wants, not what it read: an object as read carries its
    /// <c>managedFields</c>, which the API server refuses with a 400.</para>
    /// <para>An apply creates an object that is not there, whatever <c>resourceVersion</c> it names; a <c>uid</c> keeps it from
    /// that, for an object deleted meanwhile.</para>
    /// <para>On a custom resource, a map or an object that this manager filled, then applies empty, is refused with a 422: the
    /// API server makes a null of it. Leave it out (null) to remove it.</para>
    /// </remarks>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="resource">The fields to own, and their values.</param>
    /// <param name="fieldManager">The field manager, the application's name (PLAN F2).</param>
    /// <param name="force">Takes over fields another manager owns instead of failing with a conflict.</param>
    /// <param name="dryRun">Validates and admits without persisting.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The object as stored.</returns>
    public ValueTask<T> ApplyAsync<T>(T resource, string fieldManager, bool force = false, bool dryRun = false, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
        => ApplyCoreAsync(resource, null, fieldManager, force, dryRun, cancellationToken);

    /// <summary>Applies the status of an object with server-side apply, through <c>/status</c>.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="resource">The object, its name and the status fields to own.</param>
    /// <param name="fieldManager">The field manager.</param>
    /// <param name="force">Takes over fields another manager owns.</param>
    /// <param name="dryRun">Validates without persisting.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The object as stored.</returns>
    public ValueTask<T> ApplyStatusAsync<T>(T resource, string fieldManager, bool force = false, bool dryRun = false, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
        => ApplyCoreAsync(resource, "status", fieldManager, force, dryRun, cancellationToken);

    private async ValueTask<T> ApplyCoreAsync<T>(T resource, string? subresource, string fieldManager, bool force, bool dryRun,
        CancellationToken cancellationToken)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentException.ThrowIfNullOrEmpty(fieldManager);
        ResourceDescriptor descriptor = T.Descriptor;
        resource.ApiVersion ??= descriptor.ApiVersion;
        resource.Kind ??= descriptor.Kind;
        string? ns = NamespaceOf(descriptor, resource);
        string name = NameOf(resource);
        using var content = JsonBodyContent.ApplyOf(resource);
        using Response response = await SendAsync(Patch,
            RequestUri.Of(_server, descriptor, ns, name, subresource, WriteQuery(new WriteOptions { FieldManager = fieldManager, DryRun = dryRun }, force)),
            content, RequestKind.Write, "apply", descriptor.Label(subresource), cancellationToken).ConfigureAwait(false);
        if (!response.Message.IsSuccessStatusCode)
        {
            throw await ErrorAsync(response, "APPLY", Describe(descriptor, ns, name, subresource)).ConfigureAwait(false);
        }
        return await ReadAsync<T>(response).ConfigureAwait(false);
    }

    private async ValueTask<T> PatchCoreAsync<T>(string? ns, string name, string? subresource, KubernetesPatch patch, WriteOptions? options,
        bool force, CancellationToken cancellationToken)
        where T : class, IKubernetesResource<T>
    {
        ResourceDescriptor descriptor = T.Descriptor;
        if (patch.Type == PatchType.Apply && (options?.FieldManager ?? Options.FieldManager) is null)
        {
            throw new ArgumentException("Server-side apply needs a field manager: the write's, or the client's.", nameof(options));
        }
        using var content = JsonBodyContent.Of(patch);
        using Response response = await SendAsync(Patch, RequestUri.Of(_server, descriptor, ns, name, subresource, WriteQuery(options, force)),
            content, RequestKind.Write, patch.Type == PatchType.Apply ? "apply" : "patch", descriptor.Label(subresource), cancellationToken,
            // The API server patches the whole object, and answers what the caller reads of it.
            descriptor.IsMetadataOnly ? AcceptPartialObjectMetadata : null).ConfigureAwait(false);
        if (!response.Message.IsSuccessStatusCode)
        {
            throw await ErrorAsync(response, "PATCH", Describe(descriptor, ns, name, subresource)).ConfigureAwait(false);
        }
        return await ReadAsync<T>(response).ConfigureAwait(false);
    }

    /// <summary>
    /// Evicts a pod through its <c>eviction</c> subresource, as <c>kubectl drain</c> does: the API server checks its
    /// PodDisruptionBudgets before it deletes it. A 429, a budget's or the API server's own, is answered at once rather
    /// than tried again here.
    /// </summary>
    /// <param name="ns">The pod's namespace.</param>
    /// <param name="name">The pod's name.</param>
    /// <param name="gracePeriodSeconds">The grace period; the pod's own when left out.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>Evicted; blocked by a budget (429), to try again; or gone already.</returns>
    /// <exception cref="KubernetesApiException">The API server refused it otherwise.</exception>
    public async ValueTask<EvictionResult> EvictAsync(string ns, string name, long? gracePeriodSeconds = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(ns);
        ArgumentException.ThrowIfNullOrEmpty(name);
        var eviction = new V1Eviction
        {
            ApiVersion = "policy/v1",
            Kind = "Eviction",
            Metadata = new V1ObjectMeta { Name = name, Namespace = ns },
            DeleteOptions = gracePeriodSeconds is null ? null : new V1DeleteOptions { GracePeriodSeconds = gracePeriodSeconds },
        };
        using var content = JsonBodyContent.Of(eviction);
        using Response response = await SendAsync(HttpMethod.Post, RequestUri.Of(_server, V1Pod.Descriptor, ns, name, "eviction"), content,
            RequestKind.Write, "create", V1Pod.Descriptor.Label("eviction"), cancellationToken, retryThrottled: false).ConfigureAwait(false);
        return response.StatusCode switch
        {
            HttpStatusCode.NotFound => EvictionResult.Gone,
            HttpStatusCode.TooManyRequests => EvictionResult.Blocked,
            _ when response.Message.IsSuccessStatusCode => EvictionResult.Evicted,
            _ => throw await ErrorAsync(response, "EVICT", Describe(V1Pod.Descriptor, ns, name)).ConfigureAwait(false),
        };
    }

    /// <summary>Deletes an object.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="ns">The namespace; <see langword="null"/> for a cluster-scoped resource.</param>
    /// <param name="name">The name.</param>
    /// <param name="options">The preconditions (uid, version), the propagation, the grace period.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>
    /// <see langword="true"/> when the delete was accepted (an object with finalizers stays until they are removed);
    /// <see langword="false"/> when the object did not exist.
    /// </returns>
    /// <exception cref="KubernetesApiException">The API server refused it; 409 when a precondition failed.</exception>
    public async ValueTask<bool> DeleteAsync<T>(string? ns, string name, DeleteOptions? options = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        ResourceDescriptor descriptor = T.Descriptor;
        options ??= DeleteOptions.Default;
        JsonBodyContent? content = null;
        if (options.Uid is not null || options.ResourceVersion is not null || options.Propagation != PropagationPolicy.Default
            || options.GracePeriodSeconds is not null || options.DryRun)
        {
            var body = new V1DeleteOptions
            {
                ApiVersion = "v1",
                Kind = "DeleteOptions",
                GracePeriodSeconds = options.GracePeriodSeconds,
                PropagationPolicy = options.Propagation switch
                {
                    PropagationPolicy.Background => "Background",
                    PropagationPolicy.Foreground => "Foreground",
                    PropagationPolicy.Orphan => "Orphan",
                    _ => null,
                },
                DryRun = options.DryRun ? ["All"] : null,
                Preconditions = options.Uid is null && options.ResourceVersion is null
                    ? null
                    : new V1Preconditions { Uid = options.Uid, ResourceVersion = options.ResourceVersion },
            };
            content = JsonBodyContent.Of(body);
        }
        try
        {
            using Response response = await SendAsync(HttpMethod.Delete, RequestUri.Of(_server, descriptor, ns, name, null), content,
                RequestKind.Write, "delete", descriptor.Plural, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return false;
            }
            if (!response.Message.IsSuccessStatusCode)
            {
                throw await ErrorAsync(response, "DELETE", Describe(descriptor, ns, name)).ConfigureAwait(false);
            }
            return true;
        }
        finally
        {
            content?.Dispose();
        }
    }

    /// <summary>Reads the <c>/scale</c> subresource of an object.</summary>
    /// <typeparam name="T">The resource, which has a scale subresource.</typeparam>
    /// <param name="ns">The namespace.</param>
    /// <param name="name">The name.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The scale; <see langword="null"/> when the object does not exist.</returns>
    public async ValueTask<V1Scale?> GetScaleAsync<T>(string? ns, string name, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        ResourceDescriptor descriptor = T.Descriptor;
        if ((descriptor.Subresources & ResourceSubresources.Scale) == 0)
        {
            throw new NotSupportedException($"{descriptor} has no scale subresource.");
        }
        using PooledBody? body = await FetchAsync(RequestUri.Of(_server, descriptor, ns, name, "scale"), "get", descriptor, ns, name, "scale", null,
            cancellationToken).ConfigureAwait(false);
        return body is { } read ? JsonCodec.Deserialize<V1Scale>(read.Span) : null;
    }

    /// <summary>Sets the replica count of an object through <c>/scale</c>.</summary>
    /// <typeparam name="T">The resource, which has a scale subresource.</typeparam>
    /// <param name="ns">The namespace.</param>
    /// <param name="name">The name.</param>
    /// <param name="replicas">The replica count.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The scale as stored.</returns>
    public async ValueTask<V1Scale> ScaleAsync<T>(string? ns, string name, int replicas, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        ResourceDescriptor descriptor = T.Descriptor;
        if ((descriptor.Subresources & ResourceSubresources.Scale) == 0)
        {
            throw new NotSupportedException($"{descriptor} has no scale subresource.");
        }
        using var content = JsonBodyContent.Of(new KubernetesPatch(PatchType.Merge,
            System.Text.Encoding.UTF8.GetBytes("{\"spec\":{\"replicas\":" + replicas.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}}")));
        using Response response = await SendAsync(Patch, RequestUri.Of(_server, descriptor, ns, name, "scale"), content,
            RequestKind.Write, "patch", descriptor.Label("scale"), cancellationToken).ConfigureAwait(false);
        if (!response.Message.IsSuccessStatusCode)
        {
            throw await ErrorAsync(response, "PATCH", Describe(descriptor, ns, name) + "/scale").ConfigureAwait(false);
        }
        return await ReadAsync<V1Scale>(response).ConfigureAwait(false);
    }

    // The field manager of the write, or the client's (PLAN F2).
    private string? WriteQuery(WriteOptions? options, bool force)
    {
        string? fieldManager = options?.FieldManager ?? Options.FieldManager;
        if (options is null && !force && fieldManager is null)
        {
            return null;
        }
        var query = new QueryBuilder();
        query.Add("fieldManager", fieldManager);
        if (options?.DryRun == true)
        {
            query.Add("dryRun", "All");
        }
        query.Add("force", force);
        return query.ToString();
    }

    private static string? NamespaceOf<T>(ResourceDescriptor descriptor, T resource) where T : IKubernetesObject
    {
        string? ns = resource.Metadata?.Namespace;
        if (descriptor.IsNamespaced && string.IsNullOrEmpty(ns))
        {
            throw new ArgumentException($"{descriptor} is namespaced: set metadata.namespace.", nameof(resource));
        }
        return descriptor.IsNamespaced ? ns : null;
    }

    private static string NameOf<T>(T resource) where T : IKubernetesObject
        => resource.Metadata?.Name is { Length: > 0 } name ? name : throw new ArgumentException("Set metadata.name.", nameof(resource));

    private static string? ListQuery(ListOptions? options, string? continueToken, int? limit = null)
    {
        options ??= ListOptions.Default;
        var query = new QueryBuilder();
        query.Add("labelSelector", options.LabelSelector);
        query.Add("fieldSelector", options.FieldSelector);
        if ((limit ?? options.Limit) is > 0 and int pageLimit)
        {
            query.Add("limit", pageLimit);
        }
        query.Add("continue", continueToken);
        if (options.FromCache && continueToken is null)
        {
            query.Add("resourceVersion", "0");
            query.Add("resourceVersionMatch", "NotOlderThan");
        }
        return query.ToString();
    }

    private static string Describe(ResourceDescriptor descriptor, string? ns, string? name, string? subresource = null)
        => name is null
            ? (ns is null ? descriptor.ToString() : descriptor + " in " + ns)
            : descriptor + " " + (ns is null ? name : ns + "/" + name) + (subresource is null ? "" : "/" + subresource);
}

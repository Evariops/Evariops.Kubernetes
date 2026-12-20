using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Evariops.Kubernetes.Testing.Internal;

namespace Evariops.Kubernetes.Testing;

public sealed partial class FakeApiServer
{
    private FakeResult Handle(FakeRequest request)
    {
        if (request.Plural is null || !_resources.TryGetValue(ResourceId(request.Group, request.Version, request.Plural), out ResourceDescriptor? descriptor))
        {
            return StatusResult(HttpStatusCode.NotFound, "NotFound", "the server could not find the requested resource");
        }
        if (descriptor.IsNamespaced != (request.Namespace is not null) && request.Name is not null)
        {
            return StatusResult(HttpStatusCode.NotFound, "NotFound", "the server could not find the requested resource");
        }
        bool approval = request.Subresource == "approval" && descriptor.Group == "certificates.k8s.io" && descriptor.Plural == "certificatesigningrequests";
        bool eviction = request.Subresource == "eviction" && descriptor.Group.Length == 0 && descriptor.Plural == "pods";
        if (request.Subresource is not null and not "status" and not "scale" && !approval && !eviction)
        {
            return StatusResult(HttpStatusCode.NotFound, "NotFound", $"the server could not find the requested resource ({request.Subresource})");
        }
        if (request.Subresource == "status" && (descriptor.Subresources & ResourceSubresources.Status) == 0
            || request.Subresource == "scale" && (descriptor.Subresources & ResourceSubresources.Scale) == 0)
        {
            return StatusResult(HttpStatusCode.NotFound, "NotFound", "the server could not find the requested resource");
        }
        try
        {
            return (request.Method, request.Name) switch
            {
                ("GET", null) when request.QueryValue("watch") is "true" or "1" => Watch(descriptor, request),
                ("GET", null) => AsMetadata(List(descriptor, request), request, list: true),
                ("GET", { } name) => AsMetadata(Get(descriptor, request.Namespace, name, request.Subresource), request, list: false),
                ("POST", null) => Create(descriptor, request),
                ("POST", { } name) when eviction => Evict(descriptor, request, name),
                ("PUT", { } name) => Update(descriptor, request, name),
                ("PATCH", { } name) => PatchObject(descriptor, request, name),
                ("DELETE", { } name) => Delete(descriptor, request, name),
                _ => StatusResult(HttpStatusCode.MethodNotAllowed, "MethodNotAllowed", $"{request.Method} is not supported here"),
            };
        }
        catch (JsonException exception)
        {
            return StatusResult(HttpStatusCode.BadRequest, "BadRequest", exception.Message);
        }
    }

    private FakeResult Get(ResourceDescriptor descriptor, string? ns, string name, string? subresource)
    {
        if (!_objects.TryGetValue(new StoreKey(ResourceId(descriptor), ns, name), out JsonObject? stored))
        {
            return NotFound(descriptor, name);
        }
        JsonObject body = subresource == "scale" ? ScaleOf(descriptor, stored) : (JsonObject)stored.DeepClone();
        return new FakeResult(HttpStatusCode.OK, body, AfterRead: new ResourceKey(ns, name));
    }

    // As the API server answers an Accept of application/json;as=PartialObjectMetadata[List];g=meta.k8s.io;v=v1: the
    // metadata alone, each item typed; 406 when the form does not fit the request (seen on 1.38).
    private static FakeResult AsMetadata(FakeResult result, FakeRequest request, bool list)
    {
        string? asked = request.Accept is { } accept && accept.Contains("as=PartialObjectMetadataList", StringComparison.Ordinal) ? "PartialObjectMetadataList"
            : request.Accept is { } single && single.Contains("as=PartialObjectMetadata", StringComparison.Ordinal) ? "PartialObjectMetadata"
            : null;
        if (asked is null || result.Body is not { } body || result.Status != HttpStatusCode.OK)
        {
            return result;
        }
        if (list != (asked == "PartialObjectMetadataList"))
        {
            return StatusResult(HttpStatusCode.NotAcceptable, "NotAcceptable", list
                ? "you requested PartialObjectMetadata, but the requested object is a list"
                : "you requested PartialObjectMetadataList, but the requested object is not a list");
        }
        static JsonObject Partial(JsonNode? metadata) => new()
        {
            ["kind"] = "PartialObjectMetadata",
            ["apiVersion"] = "meta.k8s.io/v1",
            ["metadata"] = metadata?.DeepClone(),
        };
        if (!list)
        {
            return result with { Body = Partial(body["metadata"]) };
        }
        var items = new JsonArray();
        foreach (JsonNode? item in body["items"]!.AsArray())
        {
            items.Add((JsonNode)Partial(item?["metadata"]));
        }
        return result with
        {
            Body = new JsonObject
            {
                ["kind"] = "PartialObjectMetadataList",
                ["apiVersion"] = "meta.k8s.io/v1",
                ["metadata"] = body["metadata"]?.DeepClone(),
                ["items"] = items,
            },
        };
    }

    private FakeResult List(ResourceDescriptor descriptor, FakeRequest request)
    {
        LabelSelector labels = LabelSelector.Parse(request.QueryValue("labelSelector"));
        FieldSelector fields = FieldSelector.Parse(request.QueryValue("fieldSelector"));
        int limit = int.TryParse(request.QueryValue("limit"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int l) && l > 0 ? l : int.MaxValue;
        string? after = request.QueryValue("continue") is { Length: > 0 } token ? Encoding.UTF8.GetString(Convert.FromBase64String(token)) : null;
        string id = ResourceId(descriptor);
        var items = new JsonArray();
        string? last = null;
        bool more = false;
        foreach ((StoreKey key, JsonObject value) in _objects)
        {
            if (key.Resource != id || (request.Namespace is not null && key.Namespace != request.Namespace))
            {
                continue;
            }
            string position = key.Namespace + "/" + key.Name;
            if (after is not null && string.CompareOrdinal(position, after) <= 0)
            {
                continue;
            }
            if (!labels.Matches(value["metadata"]?["labels"] as JsonObject) || !fields.Matches(value))
            {
                continue;
            }
            if (items.Count == limit)
            {
                more = true;
                break;
            }
            items.Add(value.DeepClone());
            last = position;
        }
        var metadata = new JsonObject { ["resourceVersion"] = ResourceVersion.ToString(CultureInfo.InvariantCulture) };
        if (more)
        {
            metadata["continue"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(last!));
        }
        var list = new JsonObject
        {
            ["apiVersion"] = descriptor.ApiVersion,
            ["kind"] = descriptor.Kind + "List",
            ["metadata"] = metadata,
            ["items"] = items,
        };
        return new FakeResult(HttpStatusCode.OK, list, AfterList: descriptor);
    }

    private FakeResult Create(ResourceDescriptor descriptor, FakeRequest request)
    {
        if (JsonNode.Parse(request.Body) is not JsonObject json)
        {
            return StatusResult(HttpStatusCode.BadRequest, "BadRequest", "the body is not an object");
        }
        FakeResult result = CreateLocked(descriptor, request.Namespace, json, IsDryRun(request), keepStatus: false);
        if (result.Status == HttpStatusCode.Created && !IsDryRun(request))
        {
            Record("create", descriptor, null, request.Namespace, (string)result.Body!["metadata"]!["name"]!, request.QueryValue("fieldManager"));
        }
        return result;
    }

    private FakeResult CreateLocked(ResourceDescriptor descriptor, string? ns, JsonObject json, bool dryRun, bool keepStatus)
    {
        JsonObject metadata = json["metadata"] as JsonObject ?? new JsonObject();
        json["metadata"] = metadata;
        string? name = (string?)metadata["name"];
        if (string.IsNullOrEmpty(name))
        {
            if ((string?)metadata["generateName"] is { Length: > 0 } prefix)
            {
                name = prefix + Guid.NewGuid().ToString("N")[..5];
                metadata["name"] = name;
            }
            else
            {
                return Invalid(descriptor, "", "metadata.name: Required value: name or generateName is required");
            }
        }
        if (descriptor.IsNamespaced)
        {
            ns ??= (string?)metadata["namespace"];
            if (string.IsNullOrEmpty(ns))
            {
                return StatusResult(HttpStatusCode.BadRequest, "BadRequest", "the namespace of the provided object does not match the namespace sent on the request");
            }
            if ((string?)metadata["namespace"] is { } given && given != ns)
            {
                return StatusResult(HttpStatusCode.BadRequest, "BadRequest", "the namespace of the provided object does not match the namespace sent on the request");
            }
            metadata["namespace"] = ns;
        }
        else
        {
            metadata.Remove("namespace");
            ns = null;
        }
        if (Validation.CheckMetadata(metadata) is { } invalid)
        {
            return Invalid(descriptor, name, invalid);
        }
        var key = new StoreKey(ResourceId(descriptor), ns, name);
        if (_objects.ContainsKey(key))
        {
            return StatusResult(HttpStatusCode.Conflict, "AlreadyExists", $"{Describe(descriptor)} \"{name}\" already exists", descriptor, name);
        }
        json["apiVersion"] = descriptor.ApiVersion;
        json["kind"] = descriptor.Kind;
        metadata["uid"] = Guid.NewGuid().ToString();
        metadata["creationTimestamp"] = Now();
        metadata.Remove("deletionTimestamp");
        metadata.Remove("managedFields");
        if (TracksGeneration(descriptor, json))
        {
            metadata["generation"] = 1L;
        }
        if (!keepStatus && (descriptor.Subresources & ResourceSubresources.Status) != 0)
        {
            json.Remove("status");
        }
        if (dryRun)
        {
            metadata["resourceVersion"] = ResourceVersion.ToString(CultureInfo.InvariantCulture);
            return new FakeResult(HttpStatusCode.Created, json);
        }
        metadata["resourceVersion"] = NextResourceVersion();
        EstablishLocked(descriptor, json);
        _objects[key] = json;
        Emit("ADDED", descriptor, key, null, json);
        return new FakeResult(HttpStatusCode.Created, (JsonObject)json.DeepClone());
    }

    private FakeResult Update(ResourceDescriptor descriptor, FakeRequest request, string name)
    {
        if (JsonNode.Parse(request.Body) is not JsonObject incoming)
        {
            return StatusResult(HttpStatusCode.BadRequest, "BadRequest", "the body is not an object");
        }
        var key = new StoreKey(ResourceId(descriptor), request.Namespace, name);
        if (!_objects.TryGetValue(key, out JsonObject? stored))
        {
            return NotFound(descriptor, name);
        }
        if ((string?)incoming["metadata"]?["name"] is { } bodyName && bodyName != name)
        {
            return StatusResult(HttpStatusCode.BadRequest, "BadRequest", "the name of the object does not match the name on the URL");
        }
        if ((string?)incoming["metadata"]?["resourceVersion"] is { Length: > 0 } version && version != (string?)stored["metadata"]!["resourceVersion"])
        {
            return Conflict(descriptor, name);
        }
        return Commit(descriptor, request, key, stored, incoming, "update");
    }

    private FakeResult PatchObject(ResourceDescriptor descriptor, FakeRequest request, string name)
    {
        var key = new StoreKey(ResourceId(descriptor), request.Namespace, name);
        bool exists = _objects.TryGetValue(key, out JsonObject? stored);
        JsonNode? patch;
        try
        {
            patch = JsonNode.Parse(request.Body);
        }
        catch (JsonException exception)
        {
            return StatusResult(HttpStatusCode.BadRequest, "BadRequest", exception.Message);
        }
        if (request.ContentType == "application/apply-patch+yaml")
        {
            if (patch is not JsonObject applied)
            {
                return StatusResult(HttpStatusCode.BadRequest, "BadRequest", "the applied configuration is not an object");
            }
            string? manager = request.QueryValue("fieldManager");
            if (string.IsNullOrEmpty(manager))
            {
                return StatusResult(HttpStatusCode.BadRequest, "BadRequest", "PATCH requests with apply content type require fieldManager");
            }
            if (!exists)
            {
                if (request.Subresource is not null)
                {
                    return NotFound(descriptor, name);
                }
                applied["metadata"] ??= new JsonObject();
                applied["metadata"]!["name"] = name;
                FakeResult created = CreateLocked(descriptor, request.Namespace, applied, IsDryRun(request), keepStatus: false);
                if (created.Status == HttpStatusCode.Created && !IsDryRun(request))
                {
                    _objects[key]["metadata"]!["managedFields"] = new JsonArray(ManagedField(manager, "Apply", descriptor));
                    Record("apply", descriptor, null, request.Namespace, name, manager);
                    created = new FakeResult(HttpStatusCode.Created, (JsonObject)_objects[key].DeepClone());
                }
                return created;
            }
            // A version in the configuration applied is a precondition, as for the other writes.
            if ((string?)applied["metadata"]?["resourceVersion"] is { Length: > 0 } appliedVersion
                && appliedVersion != (string?)stored!["metadata"]!["resourceVersion"])
            {
                return Conflict(descriptor, name);
            }
            var merged = (JsonObject)JsonOps.MergePatch(stored!.DeepClone(), applied)!;
            return Commit(descriptor, request, key, stored!, merged, "apply");
        }
        if (!exists)
        {
            return NotFound(descriptor, name);
        }
        JsonNode? patched;
        switch (request.ContentType)
        {
            case "application/json-patch+json":
                if (patch is not JsonArray operations)
                {
                    return StatusResult(HttpStatusCode.BadRequest, "BadRequest", "a JSON patch is an array of operations");
                }
                try
                {
                    patched = JsonOps.ApplyJsonPatch(stored!, operations);
                }
                catch (JsonPatchException)
                {
                    return GenericInvalid();
                }
                break;
            case "application/merge-patch+json":
            case "application/strategic-merge-patch+json":
                patched = JsonOps.MergePatch(stored!.DeepClone(), patch);
                break;
            default:
                return StatusResult(HttpStatusCode.UnsupportedMediaType, "UnsupportedMediaType", $"the patch type {request.ContentType} is not supported");
        }
        if (patched is not JsonObject result)
        {
            return StatusResult(HttpStatusCode.UnprocessableEntity, "Invalid", "the patched object is not an object");
        }
        if ((string?)result["metadata"]?["resourceVersion"] is { Length: > 0 } version && version != (string?)stored!["metadata"]!["resourceVersion"])
        {
            return Conflict(descriptor, name);
        }
        return Commit(descriptor, request, key, stored!, result, "patch");
    }

    // Writes an updated object: the status subresource takes only the status, the object itself keeps its status;
    // identity and timestamps stay; generation counts spec changes; an object being deleted goes once its last
    // finalizer is removed.
    private FakeResult Commit(ResourceDescriptor descriptor, FakeRequest request, StoreKey key, JsonObject stored, JsonObject incoming, string verb)
    {
        bool hasStatus = (descriptor.Subresources & ResourceSubresources.Status) != 0;
        JsonObject next;
        if (request.Subresource == "status")
        {
            next = (JsonObject)stored.DeepClone();
            next.Remove("status");
            if (incoming["status"] is { } status)
            {
                next["status"] = status.DeepClone();
            }
        }
        else if (request.Subresource == "approval")
        {
            // A CSR's approval: its Approved, Denied conditions, and nothing else.
            next = (JsonObject)stored.DeepClone();
            JsonObject nextStatus = next["status"] as JsonObject ?? [];
            next["status"] = nextStatus;
            nextStatus.Remove("conditions");
            if (incoming["status"]?["conditions"] is { } conditions)
            {
                nextStatus["conditions"] = conditions.DeepClone();
            }
        }
        else if (request.Subresource == "scale")
        {
            next = (JsonObject)stored.DeepClone();
            if (incoming["spec"]?["replicas"] is { } replicas)
            {
                next["spec"] ??= new JsonObject();
                next["spec"]!["replicas"] = replicas.DeepClone();
            }
        }
        else
        {
            next = (JsonObject)incoming.DeepClone();
            next.Remove("status");
            if (!hasStatus && incoming["status"] is { } own)
            {
                next["status"] = own.DeepClone();
            }
            else if (hasStatus && stored["status"] is { } kept)
            {
                next["status"] = kept.DeepClone();
            }
        }

        var oldMetadata = (JsonObject)stored["metadata"]!;
        var metadata = next["metadata"] as JsonObject ?? new JsonObject();
        next["metadata"] = metadata;
        if (request.Subresource is not null)
        {
            metadata = (JsonObject)oldMetadata.DeepClone();
            next["metadata"] = metadata;
        }
        foreach (string immutable in new[] { "name", "namespace", "uid", "creationTimestamp", "deletionTimestamp", "deletionGracePeriodSeconds", "generation" })
        {
            metadata.Remove(immutable);
            if (oldMetadata[immutable] is { } value)
            {
                metadata[immutable] = value.DeepClone();
            }
        }
        next["apiVersion"] = descriptor.ApiVersion;
        next["kind"] = descriptor.Kind;

        if (Validation.CheckMetadata(metadata) is { } invalid)
        {
            return Invalid(descriptor, key.Name, invalid);
        }
        bool deleting = oldMetadata["deletionTimestamp"] is not null;
        if (deleting && Finalizers(metadata).Count > Finalizers(oldMetadata).Count)
        {
            foreach (string finalizer in Finalizers(metadata))
            {
                if (!Finalizers(oldMetadata).Contains(finalizer))
                {
                    return Invalid(descriptor, (string)oldMetadata["name"]!, "metadata.finalizers: Forbidden: no new finalizers can be added if the object is being deleted");
                }
            }
        }
        if (TracksGeneration(descriptor, next) && request.Subresource is null && !SpecEquals(stored, next))
        {
            metadata["generation"] = Generation(oldMetadata) + 1;
        }

        string? manager = request.QueryValue("fieldManager");
        metadata.Remove("managedFields");
        if (oldMetadata["managedFields"] is JsonArray fields)
        {
            metadata["managedFields"] = fields.DeepClone();
        }
        if (manager is not null)
        {
            var managed = metadata["managedFields"] as JsonArray ?? [];
            metadata["managedFields"] = managed;
            string operation = verb == "apply" ? "Apply" : "Update";
            bool known = false;
            foreach (JsonNode? entry in managed)
            {
                if ((string?)entry?["manager"] == manager && (string?)entry?["operation"] == operation)
                {
                    entry!["time"] = Now();
                    known = true;
                }
            }
            if (!known)
            {
                managed.Add((JsonNode)ManagedField(manager, operation, descriptor));
            }
        }

        if (IsDryRun(request))
        {
            metadata["resourceVersion"] = (string?)oldMetadata["resourceVersion"];
            return new FakeResult(HttpStatusCode.OK, next);
        }
        metadata["resourceVersion"] = NextResourceVersion();
        Record(verb, descriptor, request.Subresource, key.Namespace, key.Name, manager);
        if (deleting && Finalizers(metadata).Count == 0)
        {
            _objects.Remove(key);
            Emit("DELETED", descriptor, key, stored, next);
            CollectLocked(next, orphan: false);
            return new FakeResult(HttpStatusCode.OK, next);
        }
        if (request.Subresource is null)
        {
            EstablishLocked(descriptor, next);
        }
        _objects[key] = next;
        Emit("MODIFIED", descriptor, key, stored, next);
        return new FakeResult(HttpStatusCode.OK, (JsonObject)next.DeepClone());
    }

    /// <summary>
    /// A CRD written is served at once, as the API server's controller does it: its served versions are registered, and
    /// its status says its names accepted and itself established. A CRD that lacks what it needs is left as it is.
    /// </summary>
    private void EstablishLocked(ResourceDescriptor descriptor, JsonObject crd)
    {
        if (descriptor.Group != "apiextensions.k8s.io" || descriptor.Plural != "customresourcedefinitions"
            || crd["spec"] is not JsonObject spec || (string?)spec["group"] is not { Length: > 0 } group
            || spec["names"] is not JsonObject names || (string?)names["kind"] is not { Length: > 0 } kind
            || (string?)names["plural"] is not { Length: > 0 } plural || spec["versions"] is not JsonArray versions)
        {
            return;
        }
        ResourceScope scope = (string?)spec["scope"] == "Cluster" ? ResourceScope.Cluster : ResourceScope.Namespaced;
        string? storage = null;
        foreach (JsonNode? node in versions)
        {
            if (node is not JsonObject version || (string?)version["name"] is not { Length: > 0 } name)
            {
                continue;
            }
            if (version["storage"]?.GetValue<bool>() == true)
            {
                storage = name;
            }
            if (version["served"]?.GetValue<bool>() != true)
            {
                continue;
            }
            ResourceSubresources subresources = ResourceSubresources.None;
            if (version["subresources"]?["status"] is not null)
            {
                subresources |= ResourceSubresources.Status;
            }
            if (version["subresources"]?["scale"] is not null)
            {
                subresources |= ResourceSubresources.Scale;
            }
            _resources[ResourceId(group, name, plural)] = new ResourceDescriptor(group, name, kind, plural, scope, subresources);
        }
        string now = Time.GetUtcNow().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        crd["status"] = new JsonObject
        {
            ["acceptedNames"] = names.DeepClone(),
            ["storedVersions"] = storage is null ? new JsonArray() : new JsonArray(storage),
            ["conditions"] = new JsonArray(
                new JsonObject { ["type"] = "NamesAccepted", ["status"] = "True", ["reason"] = "NoConflicts", ["lastTransitionTime"] = now },
                new JsonObject { ["type"] = "Established", ["status"] = "True", ["reason"] = "InitialNamesAccepted", ["lastTransitionTime"] = now }),
        };
    }

    /// <summary>The garbage collector's work for an object removed: its dependents deleted, or orphaned.</summary>
    private void CollectLocked(JsonObject removed, bool orphan)
    {
        if (!GarbageCollection || (string?)removed["metadata"]?["uid"] is not { } uid)
        {
            return;
        }
        var alive = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonObject candidate in _objects.Values)
        {
            if ((string?)candidate["metadata"]?["uid"] is { } live)
            {
                alive.Add(live);
            }
        }
        var dependents = new List<StoreKey>();
        foreach (KeyValuePair<StoreKey, JsonObject> pair in _objects)
        {
            if (pair.Value["metadata"]?["ownerReferences"] is JsonArray owners && OwnedBy(owners, uid, alive: null))
            {
                dependents.Add(pair.Key);
            }
        }
        foreach (StoreKey key in dependents)
        {
            if (!_objects.TryGetValue(key, out JsonObject? dependent) || !_resources.TryGetValue(key.Resource, out ResourceDescriptor? descriptor))
            {
                continue;
            }
            var metadata = (JsonObject)dependent["metadata"]!;
            var owners = (JsonArray)metadata["ownerReferences"]!;
            JsonObject previous = (JsonObject)dependent.DeepClone();
            if (orphan)
            {
                for (int i = owners.Count - 1; i >= 0; i--)
                {
                    if ((string?)owners[i]?["uid"] == uid)
                    {
                        owners.RemoveAt(i);
                    }
                }
                metadata["resourceVersion"] = NextResourceVersion();
                Emit("MODIFIED", descriptor, key, previous, dependent);
                continue;
            }
            // Another owner still there keeps it.
            if (OwnedBy(owners, uid, alive))
            {
                continue;
            }
            Record("delete", descriptor, null, key.Namespace, key.Name, "garbage-collector");
            if (Finalizers(metadata).Count > 0)
            {
                if (metadata["deletionTimestamp"] is null)
                {
                    metadata["deletionTimestamp"] = Now();
                    metadata["deletionGracePeriodSeconds"] = 0;
                    metadata["resourceVersion"] = NextResourceVersion();
                    Emit("MODIFIED", descriptor, key, previous, dependent);
                }
                continue;
            }
            _objects.Remove(key);
            metadata["resourceVersion"] = NextResourceVersion();
            Emit("DELETED", descriptor, key, dependent, dependent);
            CollectLocked(dependent, orphan: false);
        }
    }

    /// <summary>Whether the references name <paramref name="uid"/>; with <paramref name="alive"/>, whether they name another owner still there.</summary>
    private static bool OwnedBy(JsonArray owners, string uid, HashSet<string>? alive)
    {
        foreach (JsonNode? owner in owners)
        {
            if ((string?)owner?["uid"] is not { } other)
            {
                continue;
            }
            if (alive is null ? other == uid : other != uid && alive.Contains(other))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>A pod's eviction: refused (429) when a budget blocks it (<see cref="FakeApiServer.BlockEviction"/>), a deletion otherwise.</summary>
    private FakeResult Evict(ResourceDescriptor descriptor, FakeRequest request, string name)
    {
        if (!_objects.ContainsKey(new StoreKey(ResourceId(descriptor), request.Namespace, name)))
        {
            return NotFound(descriptor, name);
        }
        if (BlockEviction?.Invoke(new ResourceKey(request.Namespace, name)) == true)
        {
            return StatusResult(HttpStatusCode.TooManyRequests, "TooManyRequests", "Cannot evict pod as it would violate the pod's disruption budget.", descriptor, name);
        }
        // The eviction's body has none of what a deletion reads (preconditions, propagation): it deletes as is.
        FakeResult deleted = Delete(descriptor, request, name);
        return deleted.Status == HttpStatusCode.OK
            ? new FakeResult(HttpStatusCode.Created, new JsonObject { ["kind"] = "Status", ["apiVersion"] = "v1", ["status"] = "Success" })
            : deleted;
    }

    private FakeResult Delete(ResourceDescriptor descriptor, FakeRequest request, string name)
    {
        var key = new StoreKey(ResourceId(descriptor), request.Namespace, name);
        if (!_objects.TryGetValue(key, out JsonObject? stored))
        {
            return NotFound(descriptor, name);
        }
        var metadata = (JsonObject)stored["metadata"]!;
        if (request.Body.Length > 0 && JsonNode.Parse(request.Body) is JsonObject options)
        {
            if (options["preconditions"] is JsonObject preconditions)
            {
                if ((string?)preconditions["uid"] is { } uid && uid != (string?)metadata["uid"])
                {
                    return StatusResult(HttpStatusCode.Conflict, "Conflict",
                        $"Operation cannot be fulfilled on {Describe(descriptor)} \"{name}\": Precondition failed: UID in precondition: {uid}, UID in object meta: {(string?)metadata["uid"]}",
                        descriptor, name);
                }
                if ((string?)preconditions["resourceVersion"] is { } version && version != (string?)metadata["resourceVersion"])
                {
                    return StatusResult(HttpStatusCode.Conflict, "Conflict",
                        $"Operation cannot be fulfilled on {Describe(descriptor)} \"{name}\": Precondition failed: ResourceVersion in precondition: {version}, ResourceVersion in object meta: {(string?)metadata["resourceVersion"]}",
                        descriptor, name);
                }
            }
            if (options["dryRun"] is JsonArray)
            {
                return new FakeResult(HttpStatusCode.OK, (JsonObject)stored.DeepClone());
            }
        }
        if (IsDryRun(request))
        {
            return new FakeResult(HttpStatusCode.OK, (JsonObject)stored.DeepClone());
        }
        Record("delete", descriptor, null, request.Namespace, name, null);
        if (Finalizers(metadata).Count > 0)
        {
            if (metadata["deletionTimestamp"] is null)
            {
                metadata["deletionTimestamp"] = Now();
                metadata["deletionGracePeriodSeconds"] = 0;
                metadata["resourceVersion"] = NextResourceVersion();
                Emit("MODIFIED", descriptor, key, stored, stored);
            }
            return new FakeResult(HttpStatusCode.OK, (JsonObject)stored.DeepClone());
        }
        _objects.Remove(key);
        // The deletion is a change of its own, at a version of its own, as etcd records it.
        metadata["resourceVersion"] = NextResourceVersion();
        Emit("DELETED", descriptor, key, stored, stored);
        CollectLocked(stored, orphan: request.Body.Length > 0 && JsonNode.Parse(request.Body) is JsonObject deletion && (string?)deletion["propagationPolicy"] == "Orphan");
        return new FakeResult(HttpStatusCode.OK, new JsonObject
        {
            ["kind"] = "Status",
            ["apiVersion"] = "v1",
            ["metadata"] = new JsonObject(),
            ["status"] = "Success",
            ["details"] = new JsonObject { ["name"] = name, ["group"] = descriptor.Group, ["kind"] = descriptor.Plural, ["uid"] = (string?)metadata["uid"] },
        });
    }

    private static JsonObject ScaleOf(ResourceDescriptor descriptor, JsonObject stored)
    {
        var metadata = (JsonObject)stored["metadata"]!;
        return new JsonObject
        {
            ["kind"] = "Scale",
            ["apiVersion"] = "autoscaling/v1",
            ["metadata"] = new JsonObject
            {
                ["name"] = (string?)metadata["name"],
                ["namespace"] = (string?)metadata["namespace"],
                ["uid"] = (string?)metadata["uid"],
                ["resourceVersion"] = (string?)metadata["resourceVersion"],
            },
            ["spec"] = new JsonObject { ["replicas"] = stored["spec"]?["replicas"]?.DeepClone() ?? 0 },
            ["status"] = new JsonObject { ["replicas"] = stored["status"]?["replicas"]?.DeepClone() ?? 0 },
        };
    }

    private static JsonObject ManagedField(string manager, string operation, ResourceDescriptor descriptor) => new()
    {
        ["manager"] = manager,
        ["operation"] = operation,
        ["apiVersion"] = descriptor.ApiVersion,
        ["fieldsType"] = "FieldsV1",
    };

    // A generation parsed from a body is a JSON number; one set by the fake is a long.
    private static long Generation(JsonObject metadata)
        => metadata["generation"] is JsonValue value && value.TryGetValue(out long generation) ? generation
            : metadata["generation"] is JsonValue other && other.TryGetValue(out int small) ? small : 0;

    private static List<string> Finalizers(JsonObject metadata)
    {
        var finalizers = new List<string>();
        if (metadata["finalizers"] is JsonArray array)
        {
            foreach (JsonNode? item in array)
            {
                if ((string?)item is { } finalizer)
                {
                    finalizers.Add(finalizer);
                }
            }
        }
        return finalizers;
    }

    // Custom resources and the built-in workloads count changes of their spec; other objects have no generation.
    private static bool TracksGeneration(ResourceDescriptor descriptor, JsonObject json)
        => json.ContainsKey("spec") && (descriptor.Subresources & ResourceSubresources.Status) != 0;

    private static bool SpecEquals(JsonObject before, JsonObject after)
    {
        foreach (KeyValuePair<string, JsonNode?> member in after)
        {
            if (member.Key is "metadata" or "status" or "apiVersion" or "kind")
            {
                continue;
            }
            if (!JsonNode.DeepEquals(member.Value, before[member.Key]))
            {
                return false;
            }
        }
        foreach (KeyValuePair<string, JsonNode?> member in before)
        {
            if (member.Key is not ("metadata" or "status" or "apiVersion" or "kind") && !after.ContainsKey(member.Key))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsDryRun(FakeRequest request) => request.QueryValue("dryRun") == "All";

    private void Record(string verb, ResourceDescriptor descriptor, string? subresource, string? ns, string name, string? fieldManager)
        => _writes.Add(new FakeWrite(verb, descriptor.Group, descriptor.Plural, subresource, ns, name, fieldManager));

    private static string Describe(ResourceDescriptor descriptor) => descriptor.ToString();

    private static FakeResult NotFound(ResourceDescriptor descriptor, string name)
        => StatusResult(HttpStatusCode.NotFound, "NotFound", $"{Describe(descriptor)} \"{name}\" not found", descriptor, name);

    private static FakeResult Conflict(ResourceDescriptor descriptor, string name)
        => StatusResult(HttpStatusCode.Conflict, "Conflict",
            $"Operation cannot be fulfilled on {Describe(descriptor)} \"{name}\": the object has been modified; please apply your changes to the latest version and try again",
            descriptor, name);

    private static FakeResult Invalid(ResourceDescriptor descriptor, string name, string detail)
        => StatusResult(HttpStatusCode.UnprocessableEntity, "Invalid", $"{descriptor.Kind} \"{name}\" is invalid: {detail}", descriptor, name);

    // The API server's answer to a JSON patch that does not apply, whatever the reason: a generic 422, empty details.
    private static FakeResult GenericInvalid()
    {
        FakeResult result = StatusResult(HttpStatusCode.UnprocessableEntity, "Invalid", "the server rejected our request due to an error in our request");
        result.Body!["details"] = new JsonObject();
        return result;
    }

    private static FakeResult StatusResult(HttpStatusCode code, string reason, string message, TimeSpan? retryAfter)
    {
        FakeResult result = StatusResult(code, reason, message);
        return result with { RetryAfter = retryAfter };
    }

    private static FakeResult StatusResult(HttpStatusCode code, string reason, string message, ResourceDescriptor? descriptor = null, string? name = null)
    {
        var status = new JsonObject
        {
            ["kind"] = "Status",
            ["apiVersion"] = "v1",
            ["metadata"] = new JsonObject(),
            ["status"] = "Failure",
            ["message"] = message,
            ["reason"] = reason,
            ["code"] = (int)code,
        };
        if (descriptor is not null)
        {
            status["details"] = new JsonObject { ["name"] = name, ["group"] = descriptor.Group, ["kind"] = descriptor.Plural };
        }
        return new FakeResult(code, status);
    }
}

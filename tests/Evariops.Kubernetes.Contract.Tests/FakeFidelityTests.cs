using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Contract.Tests;

/// <summary>
/// The fake API server beside a real one: the same writes, drawn at random, by several field managers, and the same answer
/// at each step — the status, the object, its generation, who owns which field, and whether a version was made. What a
/// test on the fake says of server-side apply holds because of this.
/// </summary>
public sealed partial class FakeFidelityTests(ApiServers servers)
{
    private const string Group = "fidelity.evariops.io";
    private const int Steps = 40;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Each kind of list and map: a set, lists keyed by one and by two members, an atomic list and an atomic object,
    // objects in objects, a map of scalars and one of objects, and the conditions of a status.
    private const string Schema = """
        {"type":"object","properties":{
          "spec":{"type":"object","properties":{
            "name":{"type":"string"},
            "size":{"type":"integer"},
            "tags":{"type":"array","x-kubernetes-list-type":"set","items":{"type":"string"}},
            "items":{"type":"array","x-kubernetes-list-type":"map","x-kubernetes-list-map-keys":["name"],"items":{"type":"object","required":["name"],"properties":{
              "name":{"type":"string"},"value":{"type":"string"},"options":{"type":"object","properties":{"a":{"type":"string"},"b":{"type":"string"}}}}}},
            "ports":{"type":"array","x-kubernetes-list-type":"map","x-kubernetes-list-map-keys":["port","protocol"],"items":{"type":"object","required":["port","protocol"],"properties":{
              "port":{"type":"integer"},"protocol":{"type":"string"},"target":{"type":"integer"}}}},
            "raw":{"type":"array","items":{"type":"string"}},
            "whole":{"type":"object","x-kubernetes-map-type":"atomic","properties":{"x":{"type":"string"},"y":{"type":"string"}}},
            "nested":{"type":"object","properties":{"a":{"type":"object","properties":{"b":{"type":"string"},"c":{"type":"string"}}},"d":{"type":"string"}}},
            "map":{"type":"object","additionalProperties":{"type":"string"}},
            "objects":{"type":"object","additionalProperties":{"type":"object","properties":{"v":{"type":"string"},"w":{"type":"string"}}}}}},
          "status":{"type":"object","properties":{
            "phase":{"type":"string"},
            "conditions":{"type":"array","x-kubernetes-list-type":"map","x-kubernetes-list-map-keys":["type"],"items":{"type":"object","required":["type"],"properties":{
              "type":{"type":"string"},"status":{"type":"string"},"reason":{"type":"string"}}}}}}}}
        """;

    public static TheoryData<string, int> Runs()
    {
        var runs = new TheoryData<string, int>();
        int seeds = int.TryParse(Environment.GetEnvironmentVariable("EVARIOPS_FIDELITY_SEEDS"), out int asked) ? asked : 4;
        foreach (string version in ApiServers.Versions)
        {
            for (int seed = 1; seed <= seeds; seed++)
            {
                runs.Add(version, seed);
            }
        }
        return runs;
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Runs))]
    public async Task The_same_writes_leave_the_same_object_and_the_same_owners(string version, int seed)
    {
        var random = new Random(seed);
        using var real = new KubernetesApi(servers[version].Options);
        using var server = new FakeApiServer();
        using KubernetesApi fake = server.CreateClient();
        string ns = "f-" + Guid.NewGuid().ToString("N")[..10];
        string plural = "thing" + Guid.NewGuid().ToString("N")[..6] + "s"; // a CRD of its own: the tests run side by side
        foreach (KubernetesApi api in (KubernetesApi[])[real, fake])
        {
            await api.CreateAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = ns } }, cancellationToken: Ct);
            await SendAsync(api, HttpMethod.Post, "/apis/apiextensions.k8s.io/v1/customresourcedefinitions", "application/json", Definition(plural));
        }
        string path = $"/apis/{Group}/v1/namespaces/{ns}/{plural}";
        try
        {
            while ((await SendAsync(real, HttpMethod.Get, path, null, null)).Status == HttpStatusCode.NotFound)
            {
                await Task.Delay(50, Ct);
            }
            string? realVersion = null, fakeVersion = null;
            string before = "";
            // An apply that leaves the labels empty, still owned, leaves them in what the API server stores for a custom
            // resource, though not in what it reads: the next write stores the object again without them, a version even
            // when it changes nothing.
            bool stale = false;
            for (int step = 0; step < Steps; step++)
            {
                (HttpMethod method, string target, string type, JsonObject body) = Draw(random, path, plural);
                string write = $"{method} {target[path.Length..]} {type.Split('/')[1]} {body.ToJsonString()}";
                Answer theirs = await SendAsync(real, method, target, type, At(body, method, realVersion));
                Answer ours = await SendAsync(fake, method, target, type, At(body, method, fakeVersion));

                bool rewritten = stale && VersionOf(theirs) != realVersion && VersionOf(ours) == fakeVersion;
                string expected = Describe(theirs, rewritten ? VersionOf(theirs) : realVersion), actual = Describe(ours, fakeVersion);
                Assert.True(expected == actual, $"Step {step} of seed {seed}\n{before}\n>>> {write}\n--- the API server\n{Missing(expected, actual)}\n--- the fake\n{Missing(actual, expected)}");
                before = (int)theirs.Status < 300 ? expected : before;
                if ((int)theirs.Status < 300 && VersionOf(theirs) != realVersion)
                {
                    stale = type.Contains("apply", StringComparison.Ordinal) && theirs.Body!["metadata"] is { } metadata && metadata["labels"] is null
                        && metadata["managedFields"]?.ToJsonString().Contains("f:labels", StringComparison.Ordinal) == true;
                }
                realVersion = VersionOf(theirs) ?? realVersion;
                fakeVersion = VersionOf(ours) ?? fakeVersion;
            }
        }
        finally
        {
            await real.DeleteAsync<V1CustomResourceDefinition>(null, plural + "." + Group, cancellationToken: CancellationToken.None);
        }
    }

    /// <summary>
    /// The three patches and an apply on a built-in type, whose lists the API's own rules merge: a Deployment as drawn, one
    /// write over it, and the same Deployment again. What the API server fills in by default is left out of what is compared.
    /// </summary>
    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Runs))]
    public async Task A_patch_of_a_built_in_type_leaves_the_same_object(string version, int seed)
    {
        var random = new Random(seed);
        using var real = new KubernetesApi(servers[version].Options);
        using var server = new FakeApiServer();
        using KubernetesApi fake = server.CreateClient();
        string ns = "f-" + Guid.NewGuid().ToString("N")[..10];
        await real.CreateAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = ns } }, cancellationToken: Ct);
        string path = $"/apis/apps/v1/namespaces/{ns}/deployments";
        for (int step = 0; step < Steps; step++)
        {
            string name = "d" + step;
            JsonObject drawn = Deployment(random, name, patch: false);
            Answer created = await SendAsync(real, HttpMethod.Post, path + "?fieldManager=alice", "application/json", drawn);
            Answer seeded = await SendAsync(fake, HttpMethod.Post, path + "?fieldManager=alice", "application/json", drawn);
            if ((int)created.Status >= 300)
            {
                continue; // The fake validates nothing of a pod: a drawn one that the API server refuses says nothing.
            }
            (string type, string query) = random.Next(6) switch
            {
                < 4 => ("application/strategic-merge-patch+json", "?fieldManager=bob"),
                4 => ("application/merge-patch+json", "?fieldManager=bob"),
                _ => ("application/apply-patch+yaml", "?fieldManager=bob&force=true"),
            };
            JsonObject body = Deployment(random, name, patch: type.Contains("strategic", StringComparison.Ordinal));
            Answer theirs = await SendAsync(real, HttpMethod.Patch, path + "/" + name + query, type, body);
            Answer ours = await SendAsync(fake, HttpMethod.Patch, path + "/" + name + query, type, body);
            if (theirs.Status == HttpStatusCode.UnprocessableEntity)
            {
                continue;
            }
            string expected = Describe(Undefaulted(theirs), VersionOf(created)), actual = Describe(Undefaulted(ours), VersionOf(seeded));
            Assert.True(expected == actual, $"Step {step} of seed {seed}\n{drawn.ToJsonString()}\n>>> {type} {body.ToJsonString()}\n--- the API server\n{Missing(expected, actual)}\n--- the fake\n{Missing(actual, expected)}");
        }
    }

    private static readonly HashSet<string> Defaults = new(StringComparer.Ordinal)
    {
        "replicas", "revisionHistoryLimit", "progressDeadlineSeconds", "terminationMessagePath", "terminationMessagePolicy", "imagePullPolicy", "resources",
        "restartPolicy", "terminationGracePeriodSeconds", "dnsPolicy", "securityContext", "schedulerName", "creationTimestamp", "status", "generation",
    };

    /// <summary>
    /// The objects an empty Deployment has once written by the API server, whose types are not pointers there: created
    /// with one, no manager owns them as such. The specification does not say which they are, and the fake gives them to
    /// the manager that wrote them first.
    /// </summary>
    private static readonly HashSet<string> AlwaysThere = new(StringComparer.Ordinal) { "f:spec", "f:strategy", "f:template", "f:metadata", "f:containers" };

    /// <summary>An answer without the members the API server fills in, nor their owners.</summary>
    private static Answer Undefaulted(Answer answer)
    {
        if ((int)answer.Status >= 300)
        {
            return answer;
        }
        var body = (JsonObject)answer.Body!.DeepClone();
        Strip(body);
        return answer with { Body = body };

        static void Strip(JsonNode? node)
        {
            if (node is JsonObject members)
            {
                foreach (KeyValuePair<string, JsonNode?> member in members.ToArray())
                {
                    if (Defaults.Contains(member.Key.StartsWith("f:", StringComparison.Ordinal) ? member.Key[2..] : member.Key))
                    {
                        members.Remove(member.Key);
                    }
                    else
                    {
                        if (AlwaysThere.Contains(member.Key))
                        {
                            (member.Value as JsonObject)?.Remove(".");
                        }
                        Strip(member.Value);
                        if (AlwaysThere.Contains(member.Key) && member.Value is JsonObject { Count: 0 })
                        {
                            members.Remove(member.Key);
                        }
                    }
                }
            }
            else if (node is JsonArray items)
            {
                foreach (JsonNode? item in items)
                {
                    Strip(item);
                }
            }
        }
    }

    /// <summary>The lines of a text that another does not have.</summary>
    private static string Missing(string text, string other) => string.Join('\n', text.Split('\n').Except(other.Split('\n')));

    private static JsonObject Definition(string plural) => new()
    {
        ["apiVersion"] = "apiextensions.k8s.io/v1",
        ["kind"] = "CustomResourceDefinition",
        ["metadata"] = new JsonObject { ["name"] = plural + "." + Group },
        ["spec"] = new JsonObject
        {
            ["group"] = Group,
            ["scope"] = "Namespaced",
            ["names"] = new JsonObject { ["kind"] = Kind(plural), ["plural"] = plural },
            ["versions"] = new JsonArray(new JsonObject
            {
                ["name"] = "v1",
                ["served"] = true,
                ["storage"] = true,
                ["subresources"] = new JsonObject { ["status"] = new JsonObject() },
                ["schema"] = new JsonObject { ["openAPIV3Schema"] = JsonNode.Parse(Schema) },
            }),
        },
    };

    private static string Kind(string plural) => "Thing" + plural[5..^1];

    // ---- The writes. ----

    private static (HttpMethod Method, string Path, string Type, JsonObject Body) Draw(Random random, string path, string plural)
    {
        string manager = "fieldManager=" + Pick(random, "alice", "bob", "carol");
        bool status = random.Next(5) == 0;
        string target = path + "/x" + (status ? "/status" : "") + "?" + manager;
        JsonObject body = status ? new JsonObject { ["status"] = Status(random) } : new JsonObject { ["spec"] = Spec(random, nulls: false) };
        if (!status && random.Next(3) == 0)
        {
            body["metadata"] = new JsonObject { ["labels"] = Map(random, "app", "tier", "team") };
        }
        switch (random.Next(10))
        {
            case < 6:
                return (HttpMethod.Patch, target + (random.Next(2) == 0 ? "&force=true" : ""), "application/apply-patch+yaml", Whole(body, plural));
            case < 9:
                if (!status)
                {
                    body["spec"] = Spec(random, nulls: true);
                }
                return (HttpMethod.Patch, target, "application/merge-patch+json", body);
            default:
                return (HttpMethod.Put, target, "application/json", Whole(body, plural));
        }
    }

    /// <summary>
    /// A Deployment, of the lists and the objects each strategy merges: containers and their variables by name, ports by
    /// number, volumes and the strategy with <c>$retainKeys</c>, a set of finalizers, tolerations replaced whole.
    /// </summary>
    private static JsonObject Deployment(Random random, string name, bool patch)
    {
        bool Directed() => patch && random.Next(4) == 0;
        JsonArray Keyed(int of, string key, Func<int, JsonNode> value, Func<int, JsonObject> item)
        {
            JsonArray list = List(random, of, i =>
            {
                if (Directed())
                {
                    var gone = new JsonObject { ["$patch"] = "delete", [key] = value(i) };
                    if (key == "containerPort")
                    {
                        gone["protocol"] = "TCP"; // Its default, should the item be added.
                    }
                    return gone;
                }
                JsonObject full = item(i);
                full[key] = value(i);
                return full;
            });
            if (patch && random.Next(8) == 0)
            {
                list.Add(new JsonObject { ["$patch"] = "replace" });
            }
            return list;
        }
        void Order(JsonObject of, string list, int count, string key, Func<int, JsonNode> value)
        {
            // The order names every item of the patch's list, in its order, and more: another one is a 500, as is that of
            // an empty list, or of one that replaces.
            if (!patch || random.Next(4) != 0 || of[list] is not JsonArray { Count: > 0 } items || items.Any(i => (i as JsonObject)?["$patch"]?.ToString() == "replace"))
            {
                return;
            }
            var names = new List<string>();
            foreach (JsonNode? item in items)
            {
                if ((key.Length == 0 ? item : item![key]) is { } named)
                {
                    names.Add((string)named!);
                }
            }
            for (int i = 0; i < count; i++)
            {
                if (!names.Contains((string)value(i)!))
                {
                    names.Insert(random.Next(names.Count + 1), (string)value(i)!);
                }
            }
            of["$setElementOrder/" + list] = new JsonArray([.. names.Select(n => key.Length == 0 ? JsonValue.Create(n) : (JsonNode)new JsonObject { [key] = n })]);
        }

        JsonObject Container(int i)
        {
            var container = new JsonObject { ["image"] = "registry.example/app:" + random.Next(2) };
            if (Some(random))
            {
                container["env"] = Keyed(3, "name", e => "E" + e, _ => new JsonObject { ["value"] = Pick(random, "1", "2") });
                Order(container, "env", 3, "name", e => "E" + e);
            }
            if (Some(random))
            {
                container["ports"] = Keyed(3, "containerPort", p => 80 + p, _ => new JsonObject { ["protocol"] = Pick(random, "TCP", "UDP") });
            }
            if (Some(random))
            {
                container["args"] = List(random, 3, a => "a" + a);
            }
            return container;
        }

        var spec = new JsonObject { ["containers"] = Keyed(3, "name", i => "c" + i, Container) };
        Order(spec, "containers", 3, "name", i => "c" + i);
        if (Some(random))
        {
            spec["volumes"] = Keyed(2, "name", i => "v" + i, _ =>
            {
                string source = Pick(random, "emptyDir", "nfs");
                var volume = new JsonObject { [source] = source == "nfs" ? new JsonObject { ["server"] = "s", ["path"] = "/" + random.Next(2) } : new JsonObject { ["medium"] = "Memory" } };
                if (patch && random.Next(4) != 0)
                {
                    volume["$retainKeys"] = new JsonArray("name", source);
                }
                return volume;
            });
        }
        if (Some(random))
        {
            spec["tolerations"] = List(random, 2, i => new JsonObject { ["key"] = "k" + i, ["operator"] = "Exists" });
        }
        if (Some(random))
        {
            spec["nodeSelector"] = Map(random, "zone", "arch");
            if (Directed())
            {
                spec["nodeSelector"]!["$patch"] = "replace";
            }
        }
        var metadata = new JsonObject { ["name"] = name };
        if (Some(random))
        {
            metadata["labels"] = Map(random, "app", "tier");
        }
        if (Some(random))
        {
            metadata["finalizers"] = List(random, 3, i => "e.io/f" + i);
            Order(metadata, "finalizers", 3, "", i => "e.io/f" + i);
        }
        if (patch && random.Next(4) == 0 && metadata["finalizers"] is null)
        {
            // Beside items to add, which comes first is the order of a Go map: none.
            metadata["$deleteFromPrimitiveList/finalizers"] = List(random, 3, i => "e.io/f" + i);
        }
        bool recreate = random.Next(2) == 0;
        JsonObject strategy = recreate ? new JsonObject { ["type"] = "Recreate" }
            : new JsonObject { ["type"] = "RollingUpdate", ["rollingUpdate"] = new JsonObject { ["maxSurge"] = random.Next(1, 3), ["maxUnavailable"] = 0 } };
        if (patch && recreate)
        {
            strategy["$retainKeys"] = new JsonArray("type");
        }
        return new JsonObject
        {
            ["apiVersion"] = "apps/v1",
            ["kind"] = "Deployment",
            ["metadata"] = metadata,
            ["spec"] = new JsonObject
            {
                ["selector"] = new JsonObject { ["matchLabels"] = new JsonObject { ["app"] = "x" } },
                ["strategy"] = strategy,
                ["template"] = new JsonObject { ["metadata"] = new JsonObject { ["labels"] = new JsonObject { ["app"] = "x" } }, ["spec"] = spec },
            },
        };
    }

    private static JsonObject Whole(JsonObject body, string plural)
    {
        JsonNode metadata = body["metadata"]?.DeepClone() ?? new JsonObject();
        metadata["name"] = "x";
        var whole = new JsonObject { ["apiVersion"] = Group + "/v1", ["kind"] = Kind(plural), ["metadata"] = metadata };
        foreach (KeyValuePair<string, JsonNode?> member in body)
        {
            if (member.Key != "metadata")
            {
                whole[member.Key] = member.Value?.DeepClone();
            }
        }
        return whole;
    }

    private static string Pick(Random random, params string[] of) => of[random.Next(of.Length)];

    private static bool Some(Random random) => random.Next(3) == 0;

    private static JsonObject Map(Random random, params string[] keys)
    {
        var map = new JsonObject();
        foreach (string key in keys)
        {
            if (random.Next(2) == 0)
            {
                map[key] = Pick(random, "1", "2");
            }
        }
        return map;
    }

    private static JsonObject Spec(Random random, bool nulls)
    {
        var spec = new JsonObject();
        void Set(string name, Func<JsonNode> value)
        {
            if (Some(random))
            {
                spec[name] = nulls && random.Next(4) == 0 ? null : value();
            }
        }
        Set("name", () => Pick(random, "n1", "n2"));
        Set("size", () => random.Next(3));
        Set("tags", () => List(random, 3, i => "t" + i));
        Set("items", () => List(random, 3, i =>
        {
            JsonObject item = Map(random, "value");
            item["name"] = "i" + i;
            if (Some(random))
            {
                item["options"] = Map(random, "a", "b");
            }
            return item;
        }));
        Set("ports", () => List(random, 3, i =>
        {
            var port = new JsonObject { ["port"] = 80 + i / 2, ["protocol"] = i % 2 == 0 ? "TCP" : "UDP" };
            if (Some(random))
            {
                port["target"] = random.Next(2);
            }
            return port;
        }));
        Set("raw", () => List(random, 2, i => "r" + i));
        Set("whole", () => Map(random, "x", "y"));
        Set("nested", () =>
        {
            JsonObject nested = Map(random, "d");
            if (random.Next(2) == 0)
            {
                nested["a"] = Map(random, "b", "c");
            }
            return nested;
        });
        Set("map", () => Map(random, "k1", "k2", "k.3"));
        Set("objects", () =>
        {
            var objects = new JsonObject();
            foreach (string key in (string[])["o1", "o2"])
            {
                if (random.Next(2) == 0)
                {
                    objects[key] = Map(random, "v", "w");
                }
            }
            return objects;
        });
        return spec;
    }

    private static JsonObject Status(Random random)
    {
        var status = new JsonObject();
        if (random.Next(2) == 0)
        {
            status["phase"] = Pick(random, "p1", "p2");
        }
        if (random.Next(2) == 0)
        {
            status["conditions"] = List(random, 3, i =>
            {
                JsonObject condition = Map(random, "status", "reason");
                condition["type"] = "c" + i;
                return condition;
            });
        }
        return status;
    }

    /// <summary>Some of <paramref name="of"/> items, each once, in an order of its own.</summary>
    private static JsonArray List(Random random, int of, Func<int, JsonNode> item)
    {
        int[] order = [.. Enumerable.Range(0, of)];
        random.Shuffle(order);
        var list = new JsonArray();
        foreach (int i in order)
        {
            if (random.Next(2) == 0)
            {
                list.Add(item(i));
            }
        }
        return list;
    }

    /// <summary>A replace names the version it read, each server its own.</summary>
    private static JsonObject At(JsonObject body, HttpMethod method, string? version)
    {
        var sent = (JsonObject)body.DeepClone();
        if (method == HttpMethod.Put)
        {
            sent["metadata"]!["resourceVersion"] = version ?? "1";
        }
        return sent;
    }

    // ---- The answers. ----

    private readonly record struct Answer(HttpStatusCode Status, JsonObject? Body);

    private static async Task<Answer> SendAsync(KubernetesApi api, HttpMethod method, string path, string? type, JsonObject? body)
    {
        using StringContent? content = body is null ? null : new StringContent(body.ToJsonString(), Encoding.UTF8, type!);
        if (content is not null)
        {
            content.Headers.ContentType!.CharSet = null;
        }
        using HttpResponseMessage response = await api.SendAsync(method, path, content, Ct);
        // A group the API server does not serve yet is a "404 page not found" in plain text.
        bool isJson = response.Content.Headers.ContentType?.MediaType == "application/json";
        return new Answer(response.StatusCode, isJson ? JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct)) as JsonObject : null);
    }

    private static string? VersionOf(Answer answer) => (int)answer.Status < 300 ? (string?)answer.Body?["metadata"]?["resourceVersion"] : null;

    [GeneratedRegex(@" at \d{4}-[^:]+:\d\d:\d\dZ")]
    private static partial Regex Dates();

    /// <summary>What of an answer the two servers owe to share, in one text.</summary>
    private static string Describe(Answer answer, string? previous)
    {
        if ((int)answer.Status >= 300)
        {
            string message = Dates().Replace((string?)answer.Body?["message"] ?? "", "");
            // Neither the managers of a conflict nor the causes of a refusal come in an order of the API server's.
            string[] parts = answer.Status == HttpStatusCode.Conflict
                ? message.Replace("conflicts: ", "conflicts:\n", StringComparison.Ordinal).Split('\n')
                : message.Replace(": [", ": [, ", StringComparison.Ordinal).Replace("\"]", "\", ]", StringComparison.Ordinal).Split(", ");
            return $"{(int)answer.Status} {(string?)answer.Body?["reason"]}\n{string.Join('\n', parts.Order(StringComparer.Ordinal))}";
        }
        var body = (JsonObject)answer.Body!.DeepClone();
        var metadata = (JsonObject)body["metadata"]!;
        bool written = (string?)metadata["resourceVersion"] != previous;
        var owners = new List<string>();
        foreach (JsonNode? entry in metadata["managedFields"] as JsonArray ?? [])
        {
            owners.Add($"{entry!["operation"]} {entry["manager"]} {entry["subresource"]} {Sorted(entry["fieldsV1"])!.ToJsonString()}");
        }
        owners.Sort(StringComparer.Ordinal);
        foreach (string own in (string[])["managedFields", "uid", "creationTimestamp", "resourceVersion"])
        {
            metadata.Remove(own);
        }
        return $"{(int)answer.Status} written: {written}\n{Sorted(body)!.ToJsonString()}\n{string.Join('\n', owners)}";
    }

    private static JsonNode? Sorted(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject members:
                var sorted = new JsonObject();
                foreach (KeyValuePair<string, JsonNode?> member in members.OrderBy(m => m.Key, StringComparer.Ordinal))
                {
                    sorted[member.Key] = Sorted(member.Value);
                }
                return sorted;
            case JsonArray items:
                var array = new JsonArray();
                foreach (JsonNode? item in items)
                {
                    array.Add(Sorted(item));
                }
                return array;
            default:
                return node?.DeepClone();
        }
    }
}

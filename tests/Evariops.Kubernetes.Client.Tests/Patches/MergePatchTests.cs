using System.Text;
using System.Text.Json.Nodes;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Client.Tests.Patches;

public sealed class MergePatchTests
{
    private static V1ConfigMap Map(Action<V1ConfigMap>? change = null)
    {
        var map = new V1ConfigMap
        {
            Metadata = new V1ObjectMeta
            {
                Name = "a",
                Namespace = "default",
                ResourceVersion = "42",
                Labels = new Dictionary<string, string> { ["app"] = "x", ["acme.com/tier"] = "web" },
                ManagedFields = [new V1ManagedFieldsEntry { Manager = "kubectl", Operation = "Update" }],
            },
            Data = new Dictionary<string, string> { ["k"] = "v", ["gone"] = "soon" },
        };
        change?.Invoke(map);
        return map;
    }

    private static string Json(KubernetesPatch? patch) => Encoding.UTF8.GetString(Assert.NotNull(patch).Body.Span);

    [Fact]
    public void Two_equal_states_give_no_patch() => Assert.Null(MergePatch.Diff(Map(), Map()));

    [Fact]
    public void Managed_fields_and_resource_version_are_not_changes()
        => Assert.Null(MergePatch.Diff(Map(), Map(m =>
        {
            m.Metadata!.ResourceVersion = "43";
            m.Metadata.ManagedFields = [new V1ManagedFieldsEntry { Manager = "other" }];
        })));

    [Fact]
    public void Changed_added_and_removed_members()
    {
        KubernetesPatch? patch = MergePatch.Diff(Map(), Map(m =>
        {
            m.Data!.Remove("gone");
            m.Data["k"] = "w";
            m.Data["new"] = "n";
            m.Metadata!.Labels!.Remove("acme.com/tier");
        }));
        Assert.Equal(PatchType.Merge, patch?.Type);
        Assert.Equal("""{"data":{"gone":null,"k":"w","new":"n"},"metadata":{"labels":{"acme.com/tier":null}}}""", Json(patch));
    }

    [Fact]
    public void A_removed_object_is_null_and_a_new_one_is_whole()
    {
        Assert.Equal("""{"data":null}""", Json(MergePatch.Diff(Map(), Map(m => m.Data = null))));
        Assert.Equal("""{"binaryData":{"b":"AQI="}}""", Json(MergePatch.Diff(Map(), Map(m => m.BinaryData = new() { ["b"] = [1, 2] }))));
    }

    [Fact]
    public void Arrays_are_replaced_whole()
    {
        V1ConfigMap before = Map(m => m.Metadata!.Finalizers = ["a", "b"]);
        Assert.Equal("""{"metadata":{"finalizers":["a"]}}""", Json(MergePatch.Diff(before, Map(m => m.Metadata!.Finalizers = ["a"]))));
        Assert.Null(MergePatch.Diff(before, Map(m => m.Metadata!.Finalizers = ["a", "b"])));
    }

    [Fact]
    public void An_empty_collection_differs_from_none()
        => Assert.Equal("""{"metadata":{"finalizers":[]}}""", Json(MergePatch.Diff(Map(), Map(m => m.Metadata!.Finalizers = []))));

    [Fact]
    public void A_guarded_patch_carries_the_original_version()
    {
        Assert.Equal("""{"data":{"k":"w"},"metadata":{"resourceVersion":"42"}}""",
            Json(MergePatch.DiffGuarded(Map(), Map(m => m.Data!["k"] = "w"))));
        Assert.Equal("""{"metadata":{"labels":{"app":"y"},"resourceVersion":"42"}}""",
            Json(MergePatch.DiffGuarded(Map(), Map(m => m.Metadata!.Labels!["app"] = "y"))));
        Assert.Null(MergePatch.DiffGuarded(Map(), Map(m => m.Metadata!.ResourceVersion = "50")));
    }

    [Fact]
    public void A_guard_needs_a_version()
        => Assert.Throws<ArgumentException>(() => MergePatch.DiffGuarded(Map(m => m.Metadata!.ResourceVersion = null), Map()));

    [Fact]
    public void Names_and_values_are_escaped()
        => Assert.Equal("""{"data":{"quote\"key":"line\nbreak"}}""", Json(MergePatch.Diff(Map(), Map(m => m.Data!["quote\"key"] = "line\nbreak"))));

    [Fact]
    public void The_status_scope_keeps_status_alone_and_the_main_scope_leaves_it_out()
    {
        var before = new V1Deployment { Metadata = new V1ObjectMeta { Name = "d", ResourceVersion = "7" }, Spec = new V1DeploymentSpec { Replicas = 1 }, Status = new V1DeploymentStatus { Replicas = 1 } };
        var after = new V1Deployment { Metadata = new V1ObjectMeta { Name = "d", ResourceVersion = "7" }, Spec = new V1DeploymentSpec { Replicas = 3 }, Status = new V1DeploymentStatus { Replicas = 2 } };
        Assert.Equal("""{"status":{"replicas":2},"metadata":{"resourceVersion":"7"}}""", Json(MergePatch.Diff(before, after, MergeScope.StatusOnly, "7")));
        Assert.Equal("""{"spec":{"replicas":3},"metadata":{"resourceVersion":"7"}}""", Json(MergePatch.Diff(before, after, MergeScope.WithoutStatus, "7")));
        var statusOnly = new V1Deployment { Metadata = new V1ObjectMeta { Name = "d", ResourceVersion = "7" }, Spec = new V1DeploymentSpec { Replicas = 1 }, Status = new V1DeploymentStatus { Replicas = 5 } };
        Assert.Null(MergePatch.Diff(before, statusOnly, MergeScope.WithoutStatus, "7"));
    }

    [Fact]
    public void Numbers_compare_by_value()
    {
        var before = new V1Deployment { Spec = new V1DeploymentSpec { Replicas = 2, ProgressDeadlineSeconds = 600 } };
        Assert.Null(MergePatch.Diff(before, new V1Deployment { Spec = new V1DeploymentSpec { Replicas = 2, ProgressDeadlineSeconds = 600 } }));
        Assert.Equal("""{"spec":{"replicas":0}}""", Json(MergePatch.Diff(before, new V1Deployment { Spec = new V1DeploymentSpec { Replicas = 0, ProgressDeadlineSeconds = 600 } })));
    }

    /// <summary>A map of <paramref name="count"/> keys, in the order of <paramref name="order"/> when given.</summary>
    private static V1ConfigMap Large(int count, Random? order = null)
    {
        int[] keys = [.. Enumerable.Range(0, count)];
        order?.Shuffle(keys);
        var data = new Dictionary<string, string>();
        foreach (int key in keys)
        {
            data["key-" + key] = "value " + key;
        }
        return Map(m => m.Data = data);
    }

    // The API server sorts the keys; a caller that computes the map again gives them in its own order.
    [Fact]
    public void A_large_dictionary_built_again_in_another_order_is_compared_by_its_keys()
    {
        V1ConfigMap before = Large(1_000);
        Assert.Null(MergePatch.Diff(before, Large(1_000, new Random(1))));

        V1ConfigMap after = Large(1_000, new Random(2));
        after.Data!.Remove("key-500");
        after.Data["key-7"] = "other";
        after.Data["key-new"] = "n";
        JsonObject data = JsonNode.Parse(Json(MergePatch.Diff(before, after)))!["data"]!.AsObject();
        Assert.Equal(["key-500", "key-7", "key-new"], data.Select(d => d.Key).Order(StringComparer.Ordinal));
        Assert.Null(data["key-500"]);
        Assert.Equal("other", (string?)data["key-7"]);
        Assert.Equal("n", (string?)data["key-new"]);
    }

    // Each key was scanned for from the first: 40,000 keys, a ConfigMap near its limit, took over twenty seconds.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_dictionary_of_forty_thousand_keys_is_compared_at_once(bool shuffled)
    {
        V1ConfigMap before = Large(40_000);
        V1ConfigMap after = Large(40_000, shuffled ? new Random(3) : null);
        after.Data!["key-39999"] = "other";
        var clock = System.Diagnostics.Stopwatch.StartNew();

        Assert.Equal("""{"data":{"key-39999":"other"}}""", Json(MergePatch.Diff(before, after)));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"{clock.Elapsed}");
    }

    [Fact]
    public void A_patch_applied_to_the_first_state_gives_the_second()
    {
        var random = new Random(8);
        for (int i = 0; i < 400; i++)
        {
            JsonObject before = Tree(random, 3);
            JsonObject after = Changed(before, random);

            KubernetesPatch? patch = MergePatch.Diff(Encoding.UTF8.GetBytes(before.ToJsonString()), Encoding.UTF8.GetBytes(after.ToJsonString()), MergeScope.All, null);

            JsonNode merged = patch is null ? before.DeepClone() : Merge(before.DeepClone(), JsonNode.Parse(patch.Value.Body.Span));
            Assert.True(JsonNode.DeepEquals(after, merged), $"{before}\n{after}\n{(patch is null ? "no patch" : Json(patch))}");
            Assert.Equal(JsonNode.DeepEquals(before, after), patch is null);
        }
    }

    // Objects of a few members or of dozens: each is looked for in its own way.
    private static JsonObject Tree(Random random, int depth)
    {
        var tree = new JsonObject();
        for (int i = random.Next(3) == 0 ? random.Next(17, 60) : random.Next(0, 6); i > 0; i--)
        {
            tree["m" + random.Next(100)] = Value(random, depth);
        }
        return tree;
    }

    private static JsonNode Value(Random random, int depth) => random.Next(depth > 0 ? 5 : 3) switch
    {
        0 => random.Next(5),
        1 => "s" + random.Next(5),
        2 => new JsonArray(random.Next(3), "i"),
        _ => Tree(random, depth - 1),
    };

    private static JsonObject Changed(JsonObject tree, Random random)
    {
        var members = new List<KeyValuePair<string, JsonNode?>>();
        foreach ((string name, JsonNode? value) in tree)
        {
            if (random.Next(40) > 0)
            {
                members.Add(new(name, random.Next(40) == 0 ? Value(random, 1) : value is JsonObject nested ? Changed(nested, random) : value!.DeepClone()));
            }
        }
        if (random.Next(8) == 0)
        {
            members.Insert(random.Next(members.Count + 1), new("new" + random.Next(10), Value(random, 1)));
        }
        if (random.Next(4) == 0)
        {
            KeyValuePair<string, JsonNode?>[] shuffled = [.. members];
            random.Shuffle(shuffled);
            members = [.. shuffled];
        }
        return new JsonObject(members);
    }

    /// <summary>RFC 7386, as its pseudocode writes it.</summary>
    private static JsonNode Merge(JsonNode target, JsonNode? patch)
    {
        if (patch is not JsonObject members)
        {
            return patch!.DeepClone();
        }
        JsonObject result = target as JsonObject ?? [];
        foreach ((string name, JsonNode? value) in members)
        {
            if (value is null)
            {
                result.Remove(name);
            }
            else
            {
                JsonNode? there = result[name];
                result.Remove(name);
                result[name] = Merge(there ?? new JsonObject(), value);
            }
        }
        return result;
    }
}

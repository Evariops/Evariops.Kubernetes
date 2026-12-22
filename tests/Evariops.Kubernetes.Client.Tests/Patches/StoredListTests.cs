using System.Text;
using System.Text.Json.Nodes;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Client.Tests.Patches;

/// <summary>
/// A list is patched whole: its items keep what the API server sent and the model does not know, here <c>future</c>.
/// </summary>
public sealed class StoredListTests
{
    private const string App = """{"name":"app","image":"app:1","future":{"kept":true},"ports":[{"containerPort":80,"future":1},{"containerPort":81,"future":2}]}""";
    private const string Side = """{"name":"side","image":"side:1","future":"side"}""";

    private static readonly byte[] Stored = Encoding.UTF8.GetBytes(
        """{"spec":{"replicas":1,"future":1,"template":{"spec":{"containers":[""" + App + "," + Side
        + """],"tolerations":[{"key":"a","effect":"NoSchedule","future":1},{"key":"a","effect":"NoExecute","future":2}]}}}}""");

    private static JsonNode? Patch(Action<V1PodSpec> change)
    {
        V1Deployment deployment = JsonCodec.Deserialize<V1Deployment>(Stored);
        using var before = new PooledBufferWriter();
        JsonCodec.Serialize(deployment, before);
        change(deployment.Spec!.Template!.Spec!);
        using var after = new PooledBufferWriter();
        JsonCodec.Serialize(deployment, after);
        KubernetesPatch? patch = MergePatch.Diff(before.WrittenSpan, after.WrittenSpan, MergeScope.All, null, Stored);
        return patch is { } written ? JsonNode.Parse(written.Body.Span) : null;
    }

    private static void Expect(string containers, Action<List<V1Container>> change)
    {
        JsonNode expected = JsonNode.Parse("""{"spec":{"template":{"spec":{"containers":[""" + containers + "]}}}}")!;
        JsonNode? patch = Patch(pod => change(pod.Containers!));
        Assert.True(JsonNode.DeepEquals(expected, patch), patch?.ToJsonString());
    }

    [Fact]
    public void An_item_that_changes_keeps_what_the_model_does_not_know()
    {
        Assert.Null(Patch(_ => { }));
        Expect(App.Replace("app:1", "app:2", StringComparison.Ordinal) + "," + Side, c => c[0].Image = "app:2");
        // An item of its own lists too.
        Expect(App.Replace("81,", "81,\"name\":\"http\",", StringComparison.Ordinal) + "," + Side, c => c[0].Ports![1].Name = "http");
        Expect("""{"name":"app","future":{"kept":true},"ports":[{"containerPort":81,"future":2}]}""" + "," + Side, c =>
        {
            c[0].Image = null;
            c[0].Ports!.RemoveAt(0);
        });
    }

    [Fact]
    public void Items_added_removed_and_moved_are_found_again()
    {
        Expect(Side, c => c.RemoveAt(0));
        Expect(Side + "," + App, c => c.Reverse());
        Expect(App + """,{"name":"new"},""" + Side, c => c.Insert(1, new V1Container { Name = "new" }));
        Expect(Side.Replace("side:1", "side:2", StringComparison.Ordinal) + "," + App, c =>
        {
            c.Reverse();
            c[0].Image = "side:2";
        });
    }

    [Fact]
    public void Another_item_in_the_same_place_is_not_the_one_that_was_there()
        => Expect(App + """,{"name":"other","image":"side:1"}""", c => c[1] = new V1Container { Name = "other", Image = "side:1" });

    // Two tolerations of one key: nothing but their place tells them apart.
    [Fact]
    public void Items_without_an_identity_of_their_own_are_told_by_their_place()
    {
        JsonNode? patch = Patch(pod => pod.Tolerations!.ForEach(t => t.TolerationSeconds = 5));

        Assert.Equal([1, 2], patch!["spec"]!["template"]!["spec"]!["tolerations"]!.AsArray().Select(t => t!["future"]!.GetValue<int>()));
    }
}

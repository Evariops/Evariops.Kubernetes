using System.Text;
using System.Text.Json.Nodes;
using Evariops.Kubernetes.Admission;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Tests.Operators;

namespace Evariops.Kubernetes.Tests.Admission;

/// <summary>AdmissionReviews answered by typed delegates (PLAN L7).</summary>
public sealed class AdmissionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Template = """
        {"apiVersion":"admission.k8s.io/v1","kind":"AdmissionReview","request":{"uid":"u-42","kind":{"group":"tests.evariops.io","version":"v1","kind":"Gadget"},
         "resource":{"group":"tests.evariops.io","version":"v1","resource":"gadgets"},"name":"a","namespace":"shop","operation":"OPERATION",
         "userInfo":{"username":"alice","groups":["devs"]}OBJECTS,"dryRun":false}}
        """;

    // As the API server sends it: the absent object is a JSON null, the object of a deletion, the old one of a creation.
    private static byte[] Review(string operation, string? @object, string? oldObject = null) => Encoding.UTF8.GetBytes(Template
        .Replace("OPERATION", operation, StringComparison.Ordinal)
        .Replace("OBJECTS", ",\"object\":" + (@object ?? "null") + ",\"oldObject\":" + (oldObject ?? "null"), StringComparison.Ordinal));

    private const string Gadget = """{"apiVersion":"tests.evariops.io/v1","kind":"Gadget","metadata":{"name":"a","namespace":"shop"},"spec":{"size":3},"unknownField":{"kept":true}}""";

    private static JsonNode Response(byte[] review) => JsonNode.Parse(review)!["response"]!;

    [Fact]
    public async Task A_validator_allows_with_warnings_or_denies_with_its_message()
    {
        AdmissionValidator<Gadget> validator = (request, _) => new(request.Object!.Spec!.Size > 2
            ? AdmissionVerdict.Deny($"size {request.Object.Spec.Size} is too big for {request.User!.Username}", 422)
            : AdmissionVerdict.Allow("small is fine"));

        JsonNode denied = Response(await AdmissionHandler.ValidateAsync(Review("CREATE", Gadget), validator, cancellationToken: Ct));
        Assert.Equal("u-42", denied["uid"]!.GetValue<string>());
        Assert.False(denied["allowed"]!.GetValue<bool>());
        Assert.Equal((422, "size 3 is too big for alice"), (denied["status"]!["code"]!.GetValue<int>(), denied["status"]!["message"]!.GetValue<string>()));

        JsonNode allowed = Response(await AdmissionHandler.ValidateAsync(Review("CREATE", Gadget.Replace("\"size\":3", "\"size\":1", StringComparison.Ordinal)), validator, cancellationToken: Ct));
        Assert.True(allowed["allowed"]!.GetValue<bool>());
        Assert.Equal("small is fine", allowed["warnings"]![0]!.GetValue<string>());
        Assert.Null(allowed["status"]);
    }

    [Fact]
    public async Task A_delete_is_seen_through_its_old_object()
    {
        AdmissionContext<Gadget>? seen = null;
        AdmissionValidator<Gadget> validator = (request, _) =>
        {
            seen = request;
            return new(AdmissionVerdict.Allow());
        };

        await AdmissionHandler.ValidateAsync(Review("DELETE", null, Gadget), validator, cancellationToken: Ct);

        Assert.Equal((AdmissionOperation.Delete, null, 3), (seen!.Operation, seen.Object, seen.OldObject!.Spec!.Size));
    }

    private sealed class Captured : IKubernetesLog
    {
        public List<(string Message, Exception? Exception)> Entries { get; } = [];

        public bool IsEnabled(KubernetesLogLevel level) => true;

        public void Write(KubernetesLogLevel level, string category, string message, Exception? exception) => Entries.Add((message, exception));
    }

    [Fact]
    public async Task A_failing_validator_denies_without_saying_why_and_logs_it()
    {
        var log = new Captured();
        AdmissionValidator<Gadget> validator = (_, _) => throw new InvalidOperationException("password=hunter2");

        JsonNode response = Response(await AdmissionHandler.ValidateAsync(Review("CREATE", Gadget), validator, log, Ct));

        Assert.False(response["allowed"]!.GetValue<bool>());
        Assert.Equal(500, response["status"]!["code"]!.GetValue<int>());
        Assert.DoesNotContain("hunter2", response.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains("u-42", response["status"]!["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("password=hunter2", Assert.Single(log.Entries).Exception!.Message);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"apiVersion":"admission.k8s.io/v1","kind":"AdmissionReview"}""")]
    [InlineData("""{"request":{"uid":"u","operation":"PATCH"}}""")]
    public async Task A_review_that_does_not_read_is_refused(string body)
        => await Assert.ThrowsAsync<AdmissionReviewException>(async () =>
            await AdmissionHandler.ValidateAsync<Gadget>(Encoding.UTF8.GetBytes(body), (_, _) => new(AdmissionVerdict.Allow()), cancellationToken: Ct));

    [Fact]
    public async Task A_mutation_is_the_json_patch_of_the_changes_and_leaves_unknown_members_alone()
    {
        AdmissionMutator<Gadget> mutator = (_, gadget, _) =>
        {
            gadget.Spec!.Size = 5;
            gadget.Metadata!.Labels = new() { ["app.kubernetes.io/managed-by"] = "gadgets" };
            return new(AdmissionVerdict.Allow());
        };

        JsonNode response = Response(await AdmissionHandler.MutateAsync(Review("CREATE", Gadget), mutator, cancellationToken: Ct));

        Assert.True(response["allowed"]!.GetValue<bool>());
        Assert.Equal("JSONPatch", response["patchType"]!.GetValue<string>());
        string patch = Encoding.UTF8.GetString(Convert.FromBase64String(response["patch"]!.GetValue<string>()));
        Assert.Equal("""[{"op":"add","path":"/metadata/labels","value":{"app.kubernetes.io/managed-by":"gadgets"}},{"op":"add","path":"/spec/size","value":5}]""", patch);
        Assert.DoesNotContain("unknownField", patch, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_mutation_that_denies_or_changes_nothing_sends_no_patch()
    {
        JsonNode unchanged = Response(await AdmissionHandler.MutateAsync<Gadget>(Review("CREATE", Gadget), (_, _, _) => new(AdmissionVerdict.Allow()), cancellationToken: Ct));
        Assert.Null(unchanged["patch"]);

        JsonNode denied = Response(await AdmissionHandler.MutateAsync<Gadget>(Review("CREATE", Gadget), (_, gadget, _) =>
        {
            gadget.Spec!.Size = 9;
            return new(AdmissionVerdict.Deny("no"));
        }, cancellationToken: Ct));
        Assert.Null(denied["patch"]);
        Assert.False(denied["allowed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_member_name_with_a_slash_is_escaped_in_the_patch()
    {
        string labelled = Gadget.Replace("\"namespace\":\"shop\"", "\"namespace\":\"shop\",\"labels\":{\"a/b\":\"1\",\"c~d\":\"2\"}", StringComparison.Ordinal);
        AdmissionMutator<Gadget> mutator = (_, gadget, _) =>
        {
            gadget.Metadata!.Labels!.Remove("a/b");
            gadget.Metadata.Labels["c~d"] = "3";
            return new(AdmissionVerdict.Allow());
        };

        JsonNode response = Response(await AdmissionHandler.MutateAsync(Review("UPDATE", labelled, labelled), mutator, cancellationToken: Ct));

        string patch = Encoding.UTF8.GetString(Convert.FromBase64String(response["patch"]!.GetValue<string>()));
        Assert.Equal("""[{"op":"remove","path":"/metadata/labels/a~1b"},{"op":"add","path":"/metadata/labels/c~0d","value":"3"}]""", patch);
    }

    // The model gives a spec its defaults; the object received has none of it: no operation may count on it.
    [Fact]
    public async Task A_member_that_only_the_model_holds_is_added_whole()
    {
        const string bare = """{"apiVersion":"tests.evariops.io/v1","kind":"Defaulted","metadata":{"name":"a"}}""";

        Assert.Equal("""[{"op":"add","path":"/spec","value":{"size":2,"color":"red"}}]""", await PatchAsync<Defaulted>(bare, d => d.Spec!.Color = "red"));
        // What the object never had is not removed: the API server refuses it (422).
        Assert.Null(await PatchAsync<Defaulted>(bare, d => d.Spec = null));
        Assert.Equal("""[{"op":"remove","path":"/spec"}]""", await PatchAsync<Defaulted>(bare.Replace("}}", "},\"spec\":{\"size\":2}}", StringComparison.Ordinal), d => d.Spec = null));
    }

    [Fact]
    public async Task A_list_that_changes_keeps_what_the_model_does_not_know()
    {
        const string pod = """{"apiVersion":"v1","kind":"Pod","metadata":{"name":"a"},"spec":{"containers":[{"name":"c","image":"c:1","future":1},{"name":"d","future":2}]}}""";

        string patch = (await PatchAsync<V1Pod>(pod, p => p.Spec!.Containers![0].Image = "c:2"))!;

        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse("""[{"op":"add","path":"/spec/containers","value":[{"name":"c","image":"c:2","future":1},{"name":"d","future":2}]}]"""), JsonNode.Parse(patch)), patch);
    }

    private static async Task<string?> PatchAsync<T>(string json, Action<T> change)
        where T : class, IKubernetesResource<T>
    {
        JsonNode response = Response(await AdmissionHandler.MutateAsync<T>(Review("CREATE", json), (_, value, _) =>
        {
            change(value);
            return new(AdmissionVerdict.Allow());
        }, cancellationToken: Ct));
        return response["patch"] is { } patch ? Encoding.UTF8.GetString(Convert.FromBase64String(patch.GetValue<string>())) : null;
    }
}

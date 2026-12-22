namespace Evariops.Kubernetes.Client.Tests.Patches;

public sealed class JsonPointerTests
{
    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("example.com/owner", "example.com~1owner")]
    [InlineData("a~b", "a~0b")]
    [InlineData("~/", "~0~1")]
    [InlineData("~1", "~01")]
    public void Segments_escape_tilde_then_slash(string segment, string escaped)
        => Assert.Equal(escaped, JsonPointer.Escape(segment));

    [Fact]
    public void Pointers_join_escaped_segments()
    {
        Assert.Equal("/metadata/annotations/example.com~1owner", JsonPointer.Annotation("example.com/owner"));
        Assert.Equal("/metadata/labels/app", JsonPointer.Label("app"));
        Assert.Equal("/spec/containers/0/image", JsonPointer.Of("spec", "containers", "0", "image"));
    }

    [Fact]
    public void The_builder_writes_operations_and_reopens_after_build()
    {
        using var builder = new JsonPatchBuilder().Test("/metadata/resourceVersion", "42").Remove("/data/old");
        Assert.Equal("""[{"op":"test","path":"/metadata/resourceVersion","value":"42"},{"op":"remove","path":"/data/old"}]""",
            System.Text.Encoding.UTF8.GetString(builder.Build().Body.Span));
        builder.Replace("/data/k", (string?)null);
        Assert.Equal("""[{"op":"test","path":"/metadata/resourceVersion","value":"42"},{"op":"remove","path":"/data/old"},{"op":"replace","path":"/data/k","value":null}]""",
            System.Text.Encoding.UTF8.GetString(builder.Build().Body.Span));
        Assert.Throws<ArgumentException>(() => builder.Add("no-slash", "x"));
    }

    // It read the builder's buffer, back in the pool: another request's bytes went to the API server.
    [Fact]
    public void A_patch_outlives_its_builder()
    {
        KubernetesPatch patch;
        using (var builder = new JsonPatchBuilder().Remove("/data/old"))
        {
            patch = builder.Build();
            builder.Remove("/data/other");
        }
        Assert.Equal("""[{"op":"remove","path":"/data/old"}]""", System.Text.Encoding.UTF8.GetString(patch.Body.Span));
    }
}

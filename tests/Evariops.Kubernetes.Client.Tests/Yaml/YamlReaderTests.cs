using Evariops.Kubernetes.Yaml;

namespace Evariops.Kubernetes.Client.Tests.Yaml;

public sealed class YamlReaderTests
{
    private static YamlMapping Map(string yaml) => Assert.IsType<YamlMapping>(YamlReader.Read(yaml));

    [Fact]
    public void Block_mappings_and_sequences_of_mappings()
    {
        YamlMapping root = Map("""
            apiVersion: v1   # a comment
            kind: Config
            clusters:
            - name: kind-dev
              cluster:
                server: https://127.0.0.1:6443
                insecure-skip-tls-verify: true
            -   name: other
                cluster:
                  server: "https://10.0.0.1"
            contexts:
              - name: dev
                context: {cluster: kind-dev, user: admin, namespace: "team-a"}
            current-context: dev
            """);
        Assert.Equal("v1", root.Scalar("apiVersion"));
        var clusters = Assert.IsType<YamlSequence>(root["clusters"]);
        Assert.Equal(2, clusters.Items.Count);
        var first = Assert.IsType<YamlMapping>(clusters.Items[0]);
        Assert.Equal("kind-dev", first.Scalar("name"));
        var cluster = Assert.IsType<YamlMapping>(first["cluster"]);
        Assert.Equal("https://127.0.0.1:6443", cluster.Scalar("server"));
        Assert.True(Assert.IsType<YamlScalar>(cluster["insecure-skip-tls-verify"]).AsBoolean());
        Assert.Equal("https://10.0.0.1", ((YamlMapping)((YamlMapping)clusters.Items[1])["cluster"]!).Scalar("server"));
        var context = Assert.IsType<YamlMapping>(((YamlMapping)((YamlSequence)root["contexts"]!).Items[0])["context"]);
        Assert.Equal("team-a", context.Scalar("namespace"));
        Assert.Equal("dev", root.Scalar("current-context"));
    }

    [Fact]
    public void Scalars_quoted_plain_null_and_block()
    {
        YamlMapping root = Map("""
            single: 'it''s'
            double: "a\tb \"c\" \u00e9"
            plain: hello world: not a key
            empty:
            tilde: ~
            url: http://example.com/a#b
            literal: |
              line one
              line two
            folded: >-
              folded
              text
            args: [get-token, "--cluster", 'x y']
            """);
        Assert.Equal("it's", root.Scalar("single"));
        Assert.Equal("a\tb \"c\" é", root.Scalar("double"));
        Assert.Equal("hello world: not a key", root.Scalar("plain"));
        Assert.Null(root.Scalar("empty"));
        Assert.Null(root.Scalar("tilde"));
        Assert.Equal("http://example.com/a#b", root.Scalar("url"));
        Assert.Equal("line one\nline two\n", root.Scalar("literal"));
        Assert.Equal("folded text", root.Scalar("folded"));
        var args = Assert.IsType<YamlSequence>(root["args"]);
        Assert.Equal(["get-token", "--cluster", "x y"], args.Items.ConvertAll(i => ((YamlScalar)i).Value));
    }

    [Fact]
    public void Json_is_read_as_flow_yaml()
    {
        YamlMapping root = Map("""
            {
              "apiVersion": "v1",
              "clusters": [ { "name": "c", "cluster": { "server": "https://h:443" } } ],
              "preferences": {}
            }
            """);
        Assert.Equal("https://h:443", ((YamlMapping)((YamlMapping)((YamlSequence)root["clusters"]!).Items[0])["cluster"]!).Scalar("server"));
    }

    [Fact]
    public void A_sequence_at_the_key_indentation_belongs_to_the_key()
    {
        YamlMapping root = Map("""
            users:
            - name: a
            - name: b
            next: x
            """);
        Assert.Equal(2, Assert.IsType<YamlSequence>(root["users"]).Items.Count);
        Assert.Equal("x", root.Scalar("next"));
    }

    [Theory]
    [InlineData("a: &anchor x", "anchors")]
    [InlineData("a: *alias", "aliases")]
    [InlineData("a: !!str x", "tags")]
    [InlineData("a: 1\n---\nb: 2", "several documents")]
    [InlineData("a: 1\na: 2", "twice")]
    [InlineData("a: \"unclosed", "unclosed")]
    [InlineData("a:\n  - x\n   y: z", "indentation")]
    public void Unsupported_or_malformed_documents_are_refused_with_their_line(string yaml, string reason)
    {
        var exception = Assert.Throws<YamlException>(() => YamlReader.Read(yaml));
        Assert.Contains(reason, exception.Message, StringComparison.Ordinal);
        Assert.StartsWith("Line ", exception.Message, StringComparison.Ordinal);
    }
}

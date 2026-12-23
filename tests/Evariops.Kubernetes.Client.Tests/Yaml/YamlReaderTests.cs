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
            plain: say "hello #1" to the world:all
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
        Assert.Equal("say \"hello", root.Scalar("plain")); // a quote within a plain scalar opens nothing: a comment follows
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
    [InlineData("a: b: c", "second")]
    [InlineData("a:\n\tb: c", "tabs")]
    [InlineData("a: 1\n... b", "document marker")]
    [InlineData("%YAML 1.2\n---\na: 1", "directives")]
    [InlineData("<<: x", "merge keys")]
    [InlineData("1.10: x", "would read '1.1'")]
    [InlineData("yes: x", "would read 'true'")]
    [InlineData("a: {b: 1, b: 2}", "twice")]
    [InlineData("a: x\u2028y", "line separator")]
    [InlineData("{\"a\": 1,", "unclosed")]
    [InlineData("a: \"\\uZZZZ\"", "does not read")]
    public void Unsupported_or_malformed_documents_are_refused_with_their_line(string yaml, string reason)
    {
        var exception = Assert.Throws<YamlException>(() => YamlReader.Read(yaml));
        Assert.Contains(reason, exception.Message, StringComparison.Ordinal);
        Assert.StartsWith("Line ", exception.Message, StringComparison.Ordinal);
    }

    // The values are kubectl's own reading of the same text (annotate --local -o json).
    [Theory]
    [InlineData("a: |\n  x\n  ...\n  ---\n  %d\n  \ty\nb: z", "x\n...\n---\n%d\n\ty\n")]
    [InlineData("a: |-\n  x\n     \n  y\n", "x\n   \ny")]
    [InlineData("a: |2-\n   x\n  y\n", " x\ny")]
    [InlineData("a: |+\n  x\n\n\nb: z", "x\n\n\n")]
    [InlineData("a: >\n  x\n  y\n\n  z\n    w\n  v\n", "x y\nz\n  w\nv\n")]
    [InlineData("a: x\n  y\n\n  z\n", "x y\nz")]
    [InlineData("a: x # c\n# d\nb: y", "x")]
    [InlineData("a: 'x\n  y''s'\n", "x y's")]
    [InlineData("a: \"x\\\n  \\ y\\\\\" # c", "x y\\")]
    [InlineData("a: \"\\x41\\u00e9\\U0001F44D\\e\\_\"", "Aé\U0001F44D\u001b\u00a0")]
    [InlineData("a: \u00a0x\u00a0", "\u00a0x\u00a0")]
    [InlineData("a:\n  \"b # c\"", "b # c")]
    [InlineData("a: it's # c", "it's")]
    public void A_text_reads_as_kubectl_reads_it(string yaml, string value) => Assert.Equal(value, Map(yaml).Scalar("a"));

    [Fact]
    public void A_collection_starts_on_the_line_of_a_dash_or_below_its_key()
    {
        var items = Assert.IsType<YamlSequence>(YamlReader.Read("- - b\n  - c\n- \"k\": v\n  l: w\n-\n- {m: n}\n-\n  - o"));

        Assert.Equal(["b", "c"], Assert.IsType<YamlSequence>(items.Items[0]).Items.Select(i => ((YamlScalar)i).Value));
        Assert.Equal("w", Assert.IsType<YamlMapping>(items.Items[1]).Scalar("l"));
        Assert.True(Assert.IsType<YamlScalar>(items.Items[2]).IsNull);
        Assert.Equal("n", Assert.IsType<YamlMapping>(items.Items[3]).Scalar("m"));
        Assert.Single(Assert.IsType<YamlSequence>(items.Items[4]).Items);
        Assert.Equal("c", Assert.IsType<YamlMapping>(Map("a:\n  {b: c}")["a"]).Scalar("b"));
    }

    [Fact]
    public void A_stream_ends_its_documents_at_the_markers_of_the_first_column()
    {
        List<YamlNode> documents = YamlReader.ReadStream("---\na: 1\n...\n# nothing\n---\n---\nb: 2\n--- # c\nc: 3");

        Assert.Equal(["a", "b", "c"], documents.Select(d => ((YamlMapping)d).Entries[0].Key));
        Assert.Equal([2, 7, 9], documents.Select(d => d.Line));
    }

    // CRDs exported in JSON: each node counted its line from the first, 5 s for 800 KB.
    [Fact]
    public void A_long_flow_collection_keeps_the_line_of_each_node()
    {
        const int Count = 40_000;
        string text = "# a list\n[\n" + string.Concat(Enumerable.Range(0, Count).Select(i => $"  {{\"n\": {i},\n   plain: x{i} }},\n")) + "]\n";
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var items = Assert.IsType<YamlSequence>(YamlReader.Read(text));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"{clock.Elapsed}");
        Assert.Equal(Count, items.Items.Count);
        for (int i = 0; i < Count; i++)
        {
            var item = (YamlMapping)items.Items[i];
            Assert.Equal((3 + 2 * i, 3 + 2 * i, 4 + 2 * i), (item.Line, item.Entries[0].Value.Line, item.Entries[1].Value.Line));
        }
        Assert.StartsWith("Line 5:", Assert.Throws<YamlException>(() => YamlReader.Read("[\n1,\n2,\n3,\n *a, 4,\n5]")).Message, StringComparison.Ordinal);
    }

    // Reading is recursive: a stack that overflows takes the process with it.
    [Fact]
    public void A_document_nested_too_deep_is_refused()
    {
        Assert.Contains("deep", Assert.Throws<YamlException>(() => YamlReader.Read(new string('[', 100_000) + new string(']', 100_000))).Message, StringComparison.Ordinal);
        Assert.Contains("deep", Assert.Throws<YamlException>(() => YamlReader.Read(string.Concat(Enumerable.Repeat("- ", 100_000)) + "x")).Message, StringComparison.Ordinal);
    }
}

using System.Buffers;
using System.Text;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Operators;

namespace Evariops.Kubernetes.Tests.Operators;

/// <summary>What a status applied leaves out: an object it names empty, stored with members (EmptiedObjects).</summary>
public sealed class EmptiedObjectsTests
{
    private static string Write(string status, string stored, params string[] others)
    {
        byte[][] names = [.. others.Select(Encoding.UTF8.GetBytes)];
        var parser = new SimdJsonParser();
        SimdJsonElement value = parser.Parse(Encoding.UTF8.GetBytes(status));
        if (!EmptiedObjects.In(value, names))
        {
            return "as it is";
        }
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new SimdJsonWriter(buffer);
        EmptiedObjects.WriteStatus(value, Encoding.UTF8.GetBytes(stored), names, ref writer);
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    [Theory]
    [InlineData("""{"phase":"Up","zones":{"a":"1"}}""", """{"status":{}}""", "as it is")]
    [InlineData("""{"phase":"Up","zones":{}}""", """{"status":{"zones":{"a":"1"}}}""", ""","status":{"phase":"Up"}""")]
    [InlineData("""{"phase":"Up","zones":{}}""", """{"status":{"zones":{}}}""", ""","status":{"phase":"Up","zones":{}}""")]
    [InlineData("""{"phase":"Up","zones":{}}""", """{"spec":{}}""", ""","status":{"phase":"Up","zones":{}}""")]
    [InlineData("""{"zones":{}}""", """{"status":{"zones":{"a":"1"}}}""", "")]
    [InlineData("{}", """{"status":{"phase":"Up"}}""", "")]
    [InlineData("{}", """{"status":{}}""", ""","status":{}""")]
    public void An_object_that_lost_its_content_is_left_out(string status, string stored, string expected)
        => Assert.Equal(expected, Write(status, stored));

    [Fact]
    public void An_object_left_without_a_member_goes_with_what_it_held()
        => Assert.Equal(""","status":{"phase":"Up"}""", Write("""{"phase":"Up","net":{"routes":{}}}""", """{"status":{"net":{"routes":{"a":"1"}}}}"""));

    // Which stored item an item is, its keys say, which the writer does not know: any item that has members there counts.
    [Fact]
    public void An_item_of_a_list_leaves_out_what_a_stored_item_has()
        => Assert.Equal(""","status":{"shards":[{"name":"a"},{"name":"b","labels":{"x":"1"},"note":{}}]}""",
            Write("""{"shards":[{"name":"a","labels":{}},{"name":"b","labels":{"x":"1"},"note":{}}]}""",
                """{"status":{"shards":[{"name":"b"},{"name":"a","labels":{"x":"1"}}]}}"""));

    // Each member of each item was looked for in every item stored, a list built for each: 33 MB for 400 items.
    [Fact]
    public void A_long_list_is_read_once()
    {
        string Shards(string labels) => string.Join(",", Enumerable.Range(0, 2_000).Select(i => $$"""{"name":"s{{i}}","ready":true,"labels":{{labels}},"weight":{{i}},"zone":"a"}"""));
        string status = $$"""{"zones":{},"shards":[{{Shards("{}")}}]}""";
        string stored = $$$"""{"status":{"zones":{"a":"1"},"shards":[{{{Shards("""{"x":"1"}""")}}}]}}""";
        Write(status, stored);

        long before = GC.GetAllocatedBytesForCurrentThread();
        string written = Write(status, stored);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal($$""","status":{"shards":[{{Shards("").Replace("\"labels\":,", "", StringComparison.Ordinal)}}]}""", written);
        Assert.True(allocated < 8_000_000, $"{allocated} B");
    }

    [Fact]
    public void Another_writers_members_are_neither_written_nor_a_reason_to_write()
    {
        Assert.Equal("", Write("""{"conditions":[{"type":"Ready"}]}""", """{"status":{"phase":"Up","conditions":[{"type":"Ready"}]}}""", "conditions"));
        Assert.Equal("as it is", Write("""{"phase":"Up","conditions":[{"extra":{}}]}""", """{"status":{}}""", "conditions"));
    }
}

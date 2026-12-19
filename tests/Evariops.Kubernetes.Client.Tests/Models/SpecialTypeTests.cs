using System.Text;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Client.Tests.Models;

public sealed class SpecialTypeTests
{
    [Theory]
    [InlineData("100m", "100m", "0.1")]
    [InlineData("1Gi", "1Gi", "1073741824")]
    [InlineData("1024Mi", "1Gi", "1073741824")]
    [InlineData("1.5Gi", "1536Mi", "1610612736")]
    [InlineData("0.5", "500m", "0.5")]
    [InlineData("1500", "1500", "1500")]
    [InlineData("2000", "2k", "2000")]
    [InlineData("1e3", "1e3", "1000")]
    [InlineData("1E", "1E", "1000000000000000000")]
    [InlineData("2", "2", "2")]
    [InlineData("0", "0", "0")]
    [InlineData("-3m", "-3m", "-0.003")]
    [InlineData("100Ki", "100Ki", "102400")]
    [InlineData("1n", "1n", "0.000000001")]
    [InlineData("0.0000000001", "1n", "0.000000001")]
    public void Quantities_read_by_value_and_write_in_canonical_form(string text, string canonical, string value)
    {
        ResourceQuantity quantity = ResourceQuantity.Parse(text);
        Assert.Equal(canonical, quantity.ToString());
        Assert.Equal(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture), ResourceQuantity.Parse(canonical).Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("m")]
    [InlineData("1Xi")]
    [InlineData("1.2.3")]
    [InlineData("1e")]
    [InlineData("1kk")]
    public void Malformed_quantities_are_refused(string text)
        => Assert.False(ResourceQuantity.TryParse(Encoding.UTF8.GetBytes(text), out _));

    [Fact]
    public void Quantities_compare_by_value()
    {
        Assert.Equal(ResourceQuantity.Parse("1Gi"), ResourceQuantity.Parse("1073741824"));
        Assert.True(ResourceQuantity.Parse("500m") < ResourceQuantity.Parse("1"));
    }

    [Fact]
    public void Times_round_trip_at_the_second_and_at_the_microsecond()
    {
        var instant = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.FromHours(1)).AddTicks(1_234_567);
        Assert.Equal("2026-12-19T09:00:00Z", new KubeTime(instant).ToString());
        Assert.Equal("\"2026-12-19T09:00:00.123456Z\"", Json.Write(new MicroTime(instant)));
        Assert.Equal(new KubeTime(instant), Json.Read<KubeTime>("\"2026-12-19T09:00:00Z\""));
        Assert.Equal(new KubeTime(instant), Json.Read<KubeTime>("\"2026-12-19T10:00:00.9+01:00\""));
        Assert.Equal(new MicroTime(instant), Json.Read<MicroTime>("\"2026-12-19T09:00:00.1234567Z\""));
    }

    [Fact]
    public void Int_or_string_keeps_its_kind()
    {
        Assert.Equal("8080", Json.Write<IntOrString>(8080));
        Assert.Equal("\"http\"", Json.Write<IntOrString>("http"));
        Assert.True(Json.Read<IntOrString>("8080").IsInt);
        Assert.Equal("25%", Json.Read<IntOrString>("\"25%\"").StringValue);
    }

    [Fact]
    public void Raw_json_keeps_any_value()
    {
        var holder = Json.Read<V1ManagedFieldsEntry>("""{"fieldsType":"FieldsV1","fieldsV1":{"f:metadata":{"f:labels":{".":{},"f:app":{}}}},"manager":"m"}""");
        Assert.Equal("""{"f:metadata":{"f:labels":{".":{},"f:app":{}}}}""", holder.FieldsV1!.ToString());
        Json.AssertEquivalent("""{"fieldsType":"FieldsV1","fieldsV1":{"f:metadata":{"f:labels":{".":{},"f:app":{}}}},"manager":"m"}""", Json.Write(holder));
    }
}

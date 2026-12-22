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
    [InlineData("79228162514264337593543950336")]
    [InlineData("79228162514264337593543950335.5")]
    [InlineData("100000000000000000000000000000")]
    public void Malformed_quantities_are_refused(string text)
        => Assert.False(ResourceQuantity.TryParse(Encoding.UTF8.GetBytes(text), out _));

    // What reads must write: an object that holds such a quantity could not be copied, compared nor sent.
    [Fact]
    public void Whatever_quantity_reads_also_writes_and_reads_back_the_same()
    {
        var random = new Random(20261222);
        string[] suffixes = ["", "n", "u", "m", "k", "M", "G", "T", "P", "E", "Ki", "Mi", "Gi", "Ti", "Pi", "Ei", "e-9", "e-3", "e3", "e9"];
        for (int i = 0; i < 100_000; i++)
        {
            string text = Digits(random, 1, 20) + (random.Next(2) == 0 ? "" : "." + Digits(random, 1, 12)) + suffixes[random.Next(suffixes.Length)];
            if (!ResourceQuantity.TryParse(text, out ResourceQuantity quantity))
            {
                continue;
            }
            string canonical = quantity.ToString();
            Assert.True(ResourceQuantity.TryParse(canonical, out ResourceQuantity again), $"{text} is written {canonical}, which does not read");
            Assert.Equal(canonical, again.ToString());
            Assert.True(again >= quantity, $"{text} is written {canonical}, which is less");
        }

        static string Digits(Random random, int min, int max)
            => string.Concat(Enumerable.Range(0, random.Next(min, max + 1)).Select(_ => (char)('0' + random.Next(10))));
    }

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

    [Theory]
    [InlineData("100E", "100E")]
    [InlineData("-100E", "-100E")]
    [InlineData("100Ei", "100Ei")]
    [InlineData("1000E", "1e21")]
    [InlineData("10000E", "10e21")]
    [InlineData("1e25", "10e24")]
    [InlineData("5E-3", "5e-3")]
    [InlineData("1e-9", "1e-9")]
    [InlineData("12345678901234567890.12345678", "12345678901234567890123456780n")]
    [InlineData("0.3333333333333333333333333333333333", "333333334n")]
    [InlineData("0.00000000000000000000000000000000000000001", "1n")]
    [InlineData("00000000000000000000000000000000001", "1")]
    [InlineData("9999999999999999999.9999999999", "10E")]
    [InlineData("104911551000.1110Pi", "118119905497740171639483532")]
    [InlineData("99999999999999999999999999.99", "100e24")]
    [InlineData("-99999999999999999999999999.99", "-100e24")]
    [InlineData("100000000000000000000000.0001", "100000000000000000000000001m")]
    [InlineData("12345678901234567890123456780n", "12345678901234567890123456780n")]
    [InlineData("79228162514264337593543950335", "79228162514264337593543950335")]
    [InlineData("50000000000000000000.0000001Gi", "53687091200000000000000000107")]
    public void Quantities_at_the_edges_of_a_decimal_read_and_write(string text, string canonical)
    {
        ResourceQuantity quantity = ResourceQuantity.Parse(text);
        Assert.Equal(canonical, quantity.ToString());
        Assert.Equal("\"" + canonical + "\"", Json.Write(quantity));
    }

    [Theory]
    [InlineData("2026-12-19T10:00:00+15:00", "2026-12-18T19:00:00Z")]
    [InlineData("2026-12-19T10:00:00-23:59", "2026-12-20T09:59:00Z")]
    [InlineData("0001-01-01T00:00:00Z", "0001-01-01T00:00:00Z")]
    [InlineData("9999-12-31T23:59:59.9999999Z", "9999-12-31T23:59:59Z")]
    public void Times_read_with_any_offset(string text, string expected)
        => Assert.Equal(expected, Json.Read<KubeTime>("\"" + text + "\"").ToString());

    [Theory]
    [InlineData("0000-01-01T00:00:00Z")]
    [InlineData("0001-01-01T00:00:00+01:00")]
    [InlineData("9999-12-31T23:59:59-01:00")]
    [InlineData("2026-12-19T10:00:00+24:00")]
    [InlineData("2026-12-19T10:00:00+01:60")]
    [InlineData("2026-02-30T10:00:00Z")]
    public void Times_that_cannot_be_held_are_refused_as_json_is(string text)
        => Assert.Throws<Evariops.Formats.SimdJson.SimdJsonException>(() => Json.Read<KubeTime>("\"" + text + "\""));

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

    // What the API server holds is the value, not its text: the first migration compared the two.
    [Theory]
    [InlineData("""{"b":1,"a":{"x":[true,null]},"c":"é"}""", null)]
    [InlineData("9007199254740993", null)]
    [InlineData("18446744073709551615", null)]
    [InlineData("1.0", null)]
    [InlineData("1.50", "1.5")]
    [InlineData(""" { "a" : "\u00e9\/" } """, """{"a":"é/"}""")]
    public void A_raw_value_read_is_the_same_value_in_its_order(string json, string? written)
    {
        RawJson value = Json.Read<RawJson>(json);

        Assert.Equal(written ?? json, value.ToString());
        Assert.Equal(value, Json.Read<RawJson>(value.ToString()));
        Assert.Equal(json, RawJson.Parse(json).ToString());
    }
}

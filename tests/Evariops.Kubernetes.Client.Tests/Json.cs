using System.Text;
using System.Text.Json;
using Evariops.Formats.SimdJson;

namespace Evariops.Kubernetes.Client.Tests;

/// <summary>Reads and writes through SimdJson, and compares JSON by meaning rather than by bytes.</summary>
internal static class Json
{
    public static T Read<T>(string json) where T : ISimdJsonSerializable<T>
        => new SimdJsonParser().Deserialize<T>(Encoding.UTF8.GetBytes(json))!;

    public static string Write<T>(T value) where T : ISimdJsonSerializable<T>
        => Encoding.UTF8.GetString(new SimdJsonSerializer().Serialize(value));

    public static void AssertEquivalent(string expected, string actual)
    {
        using JsonDocument left = JsonDocument.Parse(expected);
        using JsonDocument right = JsonDocument.Parse(actual);
        Assert.True(JsonElement.DeepEquals(left.RootElement, right.RootElement), $"Expected {expected}\nActual   {actual}");
    }
}

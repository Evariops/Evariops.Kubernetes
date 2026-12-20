using System.Text;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Client.Tests;

/// <summary>What a response that does not read says (FR-2 of Evariops.Formats: one parse, SimdJson's exception inside).</summary>
public sealed class JsonErrorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_malformed_document_names_the_path_at_fault_with_simdjsons_exception_inside(bool large)
    {
        string padding = large ? new string(' ', JsonCodec.SmallDocument) : "";
        byte[] json = Encoding.UTF8.GetBytes("""{"metadata":{"name":"a","generation":"two"}""" + padding + "}");

        var exception = Assert.Throws<KubernetesSerializationException>(() => JsonCodec.Deserialize<V1ConfigMap>(json));

        SimdJsonException inner = Assert.IsType<SimdJsonException>(exception.InnerException);
        Assert.Contains(inner.Message, exception.Message, StringComparison.Ordinal);
        Assert.Contains("generation", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_null_document_says_so()
    {
        var exception = Assert.Throws<KubernetesSerializationException>(() => JsonCodec.Deserialize<V1ConfigMap>("null"u8));

        Assert.EndsWith("it is null.", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_malformed_watch_event_names_the_path_at_fault()
    {
        var exception = Assert.Throws<KubernetesSerializationException>(() => KubernetesApi.Decode<V1ConfigMap>(new SimdJsonParser(),
            """{"type":"ADDED","object":{"metadata":{"generation":"two"}}}"""u8));

        Assert.IsType<SimdJsonException>(exception.InnerException);
        Assert.Contains("generation", exception.Message, StringComparison.Ordinal);
    }
}

using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes;

/// <summary>
/// The base of a custom resource without a status: metadata and a spec, each read and written by its own codec. One with a
/// status derives from <see cref="CustomResource{TSpec, TStatus}"/>.
/// </summary>
/// <remarks>
/// The codec is written by hand here, since SimdJson's generator does not take generic types; the class's generator
/// only writes the descriptor and delegates to <see cref="ReadJson{TSelf}"/> and <see cref="WriteJson{TSelf}"/>. Fields
/// of the object other than <c>apiVersion</c>, <c>kind</c>, <c>metadata</c> and <c>spec</c> are skipped.
/// </remarks>
/// <typeparam name="TSpec">What the object should be.</typeparam>
public abstract class CustomResource<TSpec> : IKubernetesObject
    where TSpec : class, ISimdJsonSerializable<TSpec>
{
    /// <summary>The group and version; written from the descriptor when left unset.</summary>
    public string? ApiVersion { get; set; }

    /// <summary>The kind; written from the descriptor when left unset.</summary>
    public string? Kind { get; set; }

    /// <summary>The object's metadata.</summary>
    public V1ObjectMeta? Metadata { get; set; }

    /// <summary>What the object should be.</summary>
    public TSpec? Spec { get; set; }

    private protected virtual bool ReadStatus(ref SimdJsonReader reader)
    {
        reader.Skip();
        return true;
    }

    private protected virtual void WriteStatus(ref SimdJsonWriter writer)
    {
    }

    /// <summary>Reads a custom resource; the generated implementation of <see cref="ISimdJsonSerializable{T}"/> calls it.</summary>
    /// <typeparam name="TSelf">The resource.</typeparam>
    /// <param name="reader">The reader, on the value.</param>
    /// <param name="value">The object; <see langword="null"/> for a JSON <c>null</c>.</param>
    /// <returns>Whether the value was read.</returns>
    protected static bool ReadJson<TSelf>(ref SimdJsonReader reader, out TSelf? value)
        where TSelf : CustomResource<TSpec>, new()
    {
        value = null;
        if (reader.TokenType != SimdJsonTokenType.StartObject)
        {
            return reader.TokenType == SimdJsonTokenType.Null || reader.Fail(SimdJsonValueKind.Object, "CustomResource");
        }
        var resource = new TSelf();
        while (reader.Read() && reader.TokenType == SimdJsonTokenType.PropertyName)
        {
            ReadOnlySpan<byte> name = reader.GetUtf8String();
            reader.Read();
            if (name.SequenceEqual("spec"u8))
            {
                if (!Read(ref reader, out TSpec? spec))
                {
                    return false;
                }
                resource.Spec = spec;
            }
            else if (name.SequenceEqual("status"u8))
            {
                if (!resource.ReadStatus(ref reader))
                {
                    return false;
                }
            }
            else if (name.SequenceEqual("metadata"u8))
            {
                if (!Read(ref reader, out V1ObjectMeta? metadata))
                {
                    return false;
                }
                resource.Metadata = metadata;
            }
            else if (name.SequenceEqual("apiVersion"u8) && reader.TokenType == SimdJsonTokenType.String)
            {
                resource.ApiVersion = reader.GetString();
            }
            else if (name.SequenceEqual("kind"u8) && reader.TokenType == SimdJsonTokenType.String)
            {
                resource.Kind = reader.GetString();
            }
            else
            {
                reader.Skip();
            }
        }
        value = resource;
        return true;
    }

    /// <summary>Writes a custom resource; the generated implementation of <see cref="ISimdJsonSerializable{T}"/> calls it.</summary>
    /// <typeparam name="TSelf">The resource.</typeparam>
    /// <param name="writer">The writer.</param>
    /// <param name="value">The object.</param>
    /// <param name="descriptor">The resource's descriptor, for an unset <c>apiVersion</c> or <c>kind</c>.</param>
    protected static void WriteJson<TSelf>(ref SimdJsonWriter writer, TSelf? value, ResourceDescriptor descriptor)
        where TSelf : CustomResource<TSpec>
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (value is null)
        {
            writer.WriteNull();
            return;
        }
        writer.WriteRaw("{\"apiVersion\":"u8);
        writer.WriteString(value.ApiVersion ?? descriptor.ApiVersion);
        writer.WriteRaw(",\"kind\":"u8);
        writer.WriteString(value.Kind ?? descriptor.Kind);
        if (value.Metadata is not null)
        {
            writer.WriteRaw(",\"metadata\":"u8);
            Write(ref writer, value.Metadata);
        }
        if (value.Spec is not null)
        {
            writer.WriteRaw(",\"spec\":"u8);
            Write(ref writer, value.Spec);
        }
        value.WriteStatus(ref writer);
        writer.WriteRaw("}"u8);
    }

    // Through a generic constraint: the generated codecs implement the interface explicitly.
    private protected static bool Read<T>(ref SimdJsonReader reader, out T? value) where T : ISimdJsonSerializable<T>
        => T.TryReadJson(ref reader, out value);

    private protected static void Write<T>(ref SimdJsonWriter writer, T value) where T : ISimdJsonSerializable<T>
        => T.WriteJson(ref writer, value);
}

/// <summary>
/// The base of a custom resource: metadata, a spec and a status, each read and written by its own codec. The
/// application writes the class and its attribute, the generators write the rest (PLAN §3.4):
/// <code>
/// [KubernetesResource(Group = "garnet.io", Version = "v1alpha1", Plural = "garnetclusters")]
/// public sealed partial class GarnetCluster : CustomResource&lt;GarnetClusterSpec, GarnetClusterStatus&gt;;
///
/// [SimdJsonSerializable] public sealed partial class GarnetClusterSpec { /* ... */ }
/// [SimdJsonSerializable] public sealed partial class GarnetClusterStatus { /* ... */ }
/// </code>
/// </summary>
/// <remarks>Fields of the object other than <c>apiVersion</c>, <c>kind</c>, <c>metadata</c>, <c>spec</c> and <c>status</c> are skipped.</remarks>
/// <typeparam name="TSpec">What the object should be.</typeparam>
/// <typeparam name="TStatus">What the object is.</typeparam>
public abstract class CustomResource<TSpec, TStatus> : CustomResource<TSpec>
    where TSpec : class, ISimdJsonSerializable<TSpec>
    where TStatus : class, ISimdJsonSerializable<TStatus>
{
    /// <summary>What the object is.</summary>
    public TStatus? Status { get; set; }

    private protected override bool ReadStatus(ref SimdJsonReader reader)
    {
        if (!Read(ref reader, out TStatus? status))
        {
            return false;
        }
        Status = status;
        return true;
    }

    private protected override void WriteStatus(ref SimdJsonWriter writer)
    {
        if (Status is not null)
        {
            writer.WriteRaw(",\"status\":"u8);
            Write(ref writer, Status);
        }
    }
}

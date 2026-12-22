using Evariops.Kubernetes.Internal;

namespace Evariops.Kubernetes;

/// <summary>What every resource can do.</summary>
public static class KubernetesResources
{
    /// <summary>
    /// A copy that shares nothing with the original, to modify while the original stays as read: the cache's instance, or
    /// the base a status is compared with. It is made through the resource's JSON, so that a member the JSON does not
    /// have is not copied.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="resource">The original.</param>
    /// <returns>The copy.</returns>
    public static T DeepCopy<T>(this T resource) where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(resource);
        using var json = new PooledBufferWriter();
        JsonCodec.Serialize(resource, json);
        return JsonCodec.Deserialize<T>(json.WrittenSpan);
    }
}

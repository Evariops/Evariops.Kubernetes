using System.Runtime.CompilerServices;

namespace Evariops.Kubernetes.Operators;

/// <summary>
/// The status writers of a resource, by client: a controller makes its own, and the runtime over the same client tells
/// them what is gone. Held weakly, both ways.
/// </summary>
/// <typeparam name="T">The resource.</typeparam>
internal static class StatusWriters<T>
    where T : class, IKubernetesResource<T>
{
    private static readonly ConditionalWeakTable<KubernetesApi, List<WeakReference<StatusWriter<T>>>> s_writers = [];

    public static void Add(KubernetesApi api, StatusWriter<T> writer)
    {
        List<WeakReference<StatusWriter<T>>> writers = s_writers.GetValue(api, static _ => []);
        lock (writers)
        {
            if (writers.Count == writers.Capacity)
            {
                // Before it grows: a writer made at each pass would otherwise leave its reference here for good.
                writers.RemoveAll(static reference => !reference.TryGetTarget(out _));
            }
            writers.Add(new WeakReference<StatusWriter<T>>(writer));
        }
    }

    public static void Forget(KubernetesApi api, ResourceKey key)
    {
        if (!s_writers.TryGetValue(api, out List<WeakReference<StatusWriter<T>>>? writers))
        {
            return;
        }
        lock (writers)
        {
            foreach (WeakReference<StatusWriter<T>> reference in writers)
            {
                if (reference.TryGetTarget(out StatusWriter<T>? writer))
                {
                    writer.Forget(key);
                }
            }
        }
    }
}

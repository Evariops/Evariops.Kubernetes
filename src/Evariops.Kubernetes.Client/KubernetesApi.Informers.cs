using Evariops.Kubernetes.Diagnostics;

namespace Evariops.Kubernetes;

public sealed partial class KubernetesApi
{
    private readonly Dictionary<InformerKey, object> _informers = [];
    private readonly Lock _informersLock = new();

    internal KubernetesLog Log => _log;

    /// <summary>
    /// The informer of a resource: a cache kept up to date by a list and a watch (PLAN L2). Shared: one watch per
    /// (resource, namespace, selectors, managed fields kept or not) and per client, however many ask for it; each caller
    /// disposes its share, and the last one stops it.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="options">The scope, the selectors and how to list; the first caller's choice of list mode, page size
    /// and watchdog applies to every sharer.</param>
    /// <returns>The informer, started; <see cref="ResourceInformer{T}.WaitForSyncAsync"/> waits for its first list.</returns>
    public ResourceInformer<T> Informer<T>(InformerOptions? options = null)
        where T : class, IKubernetesResource<T>
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        options ??= InformerOptions.Default;
        if (!string.IsNullOrEmpty(options.Namespace) && !T.Descriptor.IsNamespaced)
        {
            throw new ArgumentException($"{T.Descriptor} is cluster-scoped: its informer takes no namespace.", nameof(options));
        }
        var key = new InformerKey(T.Descriptor, string.IsNullOrEmpty(options.Namespace) ? null : options.Namespace,
            options.LabelSelector, options.FieldSelector, options.KeepManagedFields);
        lock (_informersLock)
        {
            if (_informers.TryGetValue(key, out object? existing))
            {
                var shared = (ResourceInformer<T>)existing;
                shared.AddReference();
                return shared;
            }
            var informer = new ResourceInformer<T>(this, options, key);
            informer.AddReference();
            _informers.Add(key, informer);
            informer.Start();
            return informer;
        }
    }

    // The informers stop with their client: their loops would otherwise go on against a disposed connection.
    private void StopInformers()
    {
        object[] informers;
        lock (_informersLock)
        {
            informers = [.. _informers.Values];
            _informers.Clear();
        }
        foreach (object informer in informers)
        {
            _ = ((IStoppable)informer).StopAsync();
        }
    }

    internal void Forget(InformerKey key, object informer)
    {
        lock (_informersLock)
        {
            if (_informers.TryGetValue(key, out object? current) && ReferenceEquals(current, informer))
            {
                _informers.Remove(key);
            }
        }
    }
}

/// <summary>Something the client stops when it is disposed.</summary>
internal interface IStoppable
{
    Task StopAsync();
}

/// <summary>What makes two informers the same one.</summary>
internal readonly record struct InformerKey(ResourceDescriptor Resource, string? Namespace, string? LabelSelector, string? FieldSelector, bool KeepManagedFields);

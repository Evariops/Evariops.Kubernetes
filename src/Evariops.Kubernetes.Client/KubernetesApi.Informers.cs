using Evariops.Kubernetes.Diagnostics;

namespace Evariops.Kubernetes;

public sealed partial class KubernetesApi
{
    private readonly Dictionary<InformerKey, IInformerCore> _informers = [];
    private readonly Lock _informersLock = new();

    internal KubernetesLog Log => _log;

    /// <summary>
    /// The informer of a resource: a cache kept up to date by a list and a watch (PLAN L2). Shared: one list, one watch and
    /// one cache per (resource, namespace, selectors, managed fields kept or not) and per client, however many ask for
    /// them; each caller disposes its share, and the last one stops the watch.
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
        var key = new InformerKey(typeof(T), T.Descriptor, string.IsNullOrEmpty(options.Namespace) ? null : options.Namespace,
            options.LabelSelector, options.FieldSelector, options.KeepManagedFields);
        lock (_informersLock)
        {
            InformerCore<T> core;
            if (_informers.TryGetValue(key, out IInformerCore? existing))
            {
                core = (InformerCore<T>)existing;
            }
            else
            {
                core = new InformerCore<T>(this, options, key);
                _informers.Add(key, core);
                core.Start();
            }
            core.References++;
            if (!options.Optional)
            {
                core.Require();
            }
            return new ResourceInformer<T>(this, core, options);
        }
    }

    // The informers stop with their client: their loops would otherwise go on against a disposed connection.
    private void StopInformers()
    {
        IInformerCore[] informers;
        lock (_informersLock)
        {
            informers = [.. _informers.Values];
            _informers.Clear();
        }
        foreach (IInformerCore informer in informers)
        {
            _ = informer.StopAsync();
        }
    }

    /// <summary>Gives a share back. Counted under the lock that shares: an informer about to stop is never handed out.</summary>
    internal async Task ReleaseAsync<T>(InformerCore<T> core)
        where T : class, IKubernetesResource<T>
    {
        lock (_informersLock)
        {
            if (--core.References > 0)
            {
                return;
            }
            if (_informers.TryGetValue(core.Key, out IInformerCore? current) && ReferenceEquals(current, core))
            {
                _informers.Remove(core.Key);
            }
        }
        await core.StopAsync().ConfigureAwait(false);
    }
}

/// <summary>What makes two informers the same one. The type too: a resource may be read as several, a projection beside its model.</summary>
internal readonly record struct InformerKey(Type Type, ResourceDescriptor Resource, string? Namespace, string? LabelSelector, string? FieldSelector, bool KeepManagedFields);

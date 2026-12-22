namespace Evariops.Kubernetes.Internal;

/// <summary>
/// A named index of an informer: the objects filed under each key, kept up to date by difference (PLAN L2): an update
/// whose keys did not change touches nothing and allocates nothing. Used under the informer's lock.
/// </summary>
internal sealed class ResourceIndex<T>(string name, ResourceIndexer<T> indexer)
    where T : class, IKubernetesResource<T>
{
    public string Name => name;

    private readonly Dictionary<string, HashSet<ResourceKey>> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<ResourceKey, string[]> _keysOf = [];
    private readonly List<string> _scratch = [];

    public void Update(ResourceKey item, T value)
    {
        _scratch.Clear();
        indexer(value, _scratch);
        if (_keysOf.TryGetValue(item, out string[]? previous) && Same(previous, _scratch))
        {
            return;
        }
        Remove(item);
        if (_scratch.Count == 0)
        {
            return;
        }
        string[] keys = [.. _scratch];
        _keysOf[item] = keys;
        foreach (string key in keys)
        {
            if (!_byKey.TryGetValue(key, out HashSet<ResourceKey>? items))
            {
                _byKey[key] = items = [];
            }
            items.Add(item);
        }
    }

    public void Remove(ResourceKey item)
    {
        if (!_keysOf.Remove(item, out string[]? keys))
        {
            return;
        }
        foreach (string key in keys)
        {
            if (_byKey.TryGetValue(key, out HashSet<ResourceKey>? items))
            {
                items.Remove(item);
                if (items.Count == 0)
                {
                    _byKey.Remove(key);
                }
            }
        }
    }

    public IReadOnlyCollection<ResourceKey> Get(string key)
        => _byKey.TryGetValue(key, out HashSet<ResourceKey>? items) ? items : [];

    private static bool Same(string[] previous, List<string> current)
    {
        if (previous.Length != current.Count)
        {
            return false;
        }
        for (int i = 0; i < previous.Length; i++)
        {
            if (!string.Equals(previous[i], current[i], StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }
}

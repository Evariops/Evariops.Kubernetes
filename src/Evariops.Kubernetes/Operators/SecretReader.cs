using System.Text;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Operators;

/// <summary>
/// Reads keys of Secrets through the API (PLAN L4, GA-10: the read Garnet.Operator copied five times). A Secret is read
/// once for the reader's life, so that a pass reading the same Secret twice asks once (Garnet's SCA-3): a reader lives for
/// one pass, and sees the Secrets as they were when it first read them.
/// </summary>
/// <remarks>
/// A missing Secret, or a missing key, reads <see langword="null"/>: the application decides whether that is an error.
/// Any other failure (a role without <c>get</c> on Secrets, the API server unreachable) is thrown, never taken for an
/// absent Secret. For a Secret mounted in the pod, see <c>Evariops.Kubernetes.Pods.MountedSecret</c>.
/// </remarks>
public sealed class SecretReader
{
    private readonly KubernetesApi _api;
    private readonly Lock _gate = new();
    private readonly Dictionary<(string? Namespace, string Name), V1Secret?> _read = [];

    /// <summary>A reader for one pass.</summary>
    /// <param name="api">The client.</param>
    public SecretReader(KubernetesApi api)
    {
        ArgumentNullException.ThrowIfNull(api);
        _api = api;
    }

    /// <summary>The value of a key of a Secret.</summary>
    /// <param name="ns">The Secret's namespace.</param>
    /// <param name="name">The Secret's name.</param>
    /// <param name="key">The key.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The value; <see langword="null"/> when the Secret or the key is missing.</returns>
    public async ValueTask<byte[]?> ReadAsync(string ns, string name, string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        V1Secret? secret = await SecretAsync(ns, name, cancellationToken).ConfigureAwait(false);
        return secret?.Data is { } data && data.TryGetValue(key, out byte[]? value) ? value : null;
    }

    /// <summary>The value of a key of a Secret, as UTF-8 text: a password, a PEM.</summary>
    /// <param name="ns">The Secret's namespace.</param>
    /// <param name="name">The Secret's name.</param>
    /// <param name="key">The key.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The text; <see langword="null"/> when the Secret or the key is missing.</returns>
    public async ValueTask<string?> ReadStringAsync(string ns, string name, string key, CancellationToken cancellationToken = default)
        => await ReadAsync(ns, name, key, cancellationToken).ConfigureAwait(false) is { } value ? Encoding.UTF8.GetString(value) : null;

    /// <summary>The Secret, read once; <see langword="null"/> when it is missing.</summary>
    /// <param name="ns">The Secret's namespace.</param>
    /// <param name="name">The Secret's name.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The Secret, or <see langword="null"/>.</returns>
    public async ValueTask<V1Secret?> SecretAsync(string ns, string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(ns);
        ArgumentException.ThrowIfNullOrEmpty(name);
        lock (_gate)
        {
            if (_read.TryGetValue((ns, name), out V1Secret? known))
            {
                return known;
            }
        }
        // Two concurrent first reads of one Secret both ask: the cache saves the repeated reads, not the concurrent ones.
        V1Secret? secret = await _api.GetAsync<V1Secret>(ns, name, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            _read.TryAdd((ns, name), secret);
            return _read[(ns, name)];
        }
    }
}

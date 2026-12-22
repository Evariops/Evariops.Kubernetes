namespace Evariops.Kubernetes.Operators;

/// <summary>
/// The finalizers of a resource, one implementation for both scopes (PLAN L4): changed by a JSON patch guarded by a
/// <c>test</c> of <c>resourceVersion</c>, so that a finalizer of a third party is never removed nor brought back. A 409
/// or a failed test reads the resource again and tries again, three times at most.
/// </summary>
public static class Finalizers
{
    private const int MaxAttempts = 4;

    /// <summary>Whether a resource carries a finalizer.</summary>
    /// <param name="resource">The resource.</param>
    /// <param name="identifier">The finalizer.</param>
    /// <returns>Whether it is there.</returns>
    public static bool Has(IKubernetesObject resource, string identifier)
    {
        ArgumentNullException.ThrowIfNull(resource);
        List<string>? finalizers = resource.Metadata?.Finalizers;
        return finalizers is not null && finalizers.Contains(identifier);
    }

    /// <summary>Whether a resource carries the finalizer or one of its legacy identifiers.</summary>
    /// <param name="resource">The resource.</param>
    /// <param name="identifier">The finalizer.</param>
    /// <param name="legacy">Its legacy identifiers.</param>
    /// <returns>Whether one of them is there.</returns>
    public static bool HasAny(IKubernetesObject resource, string identifier, IReadOnlyList<string> legacy)
    {
        ArgumentNullException.ThrowIfNull(legacy);
        if (Has(resource, identifier))
        {
            return true;
        }
        foreach (string old in legacy)
        {
            if (Has(resource, old))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Sets the finalizer, and removes its legacy identifiers in the same patch. Nothing is written, and nothing
    /// allocated, when it is there alone already.
    /// </summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="api">The client.</param>
    /// <param name="resource">The resource, as read.</param>
    /// <param name="identifier">The finalizer.</param>
    /// <param name="legacy">Its legacy identifiers.</param>
    /// <param name="cancellationToken">Cancels the patch.</param>
    /// <returns>The resource as written, or as read when nothing changed; <see langword="null"/> when it is gone.</returns>
    public static ValueTask<T?> EnsureAsync<T>(KubernetesApi api, T resource, string identifier, IReadOnlyList<string>? legacy = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        legacy ??= [];
        if (Has(resource, identifier) && !HasLegacy(resource, legacy))
        {
            return ValueTask.FromResult<T?>(resource);
        }
        return PatchAsync(api, resource, identifier, legacy, add: true, cancellationToken);
    }

    /// <summary>Removes the finalizer and its legacy identifiers; the others stay.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="api">The client.</param>
    /// <param name="resource">The resource, as read.</param>
    /// <param name="identifier">The finalizer.</param>
    /// <param name="legacy">Its legacy identifiers.</param>
    /// <param name="cancellationToken">Cancels the patch.</param>
    /// <returns>The resource as written; <see langword="null"/> when it is gone.</returns>
    public static ValueTask<T?> RemoveAsync<T>(KubernetesApi api, T resource, string identifier, IReadOnlyList<string>? legacy = null, CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        legacy ??= [];
        if (!HasAny(resource, identifier, legacy))
        {
            return ValueTask.FromResult<T?>(resource);
        }
        return PatchAsync(api, resource, identifier, legacy, add: false, cancellationToken);
    }

    private static bool HasLegacy(IKubernetesObject resource, IReadOnlyList<string> legacy)
    {
        foreach (string old in legacy)
        {
            if (Has(resource, old))
            {
                return true;
            }
        }
        return false;
    }

    private static async ValueTask<T?> PatchAsync<T>(KubernetesApi api, T resource, string identifier, IReadOnlyList<string> legacy, bool add, CancellationToken cancellationToken)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentException.ThrowIfNullOrEmpty(identifier);
        string ns = resource.Metadata?.Namespace ?? "";
        string name = resource.Metadata?.Name ?? throw new ArgumentException("The resource has no name.", nameof(resource));
        T current = resource;
        for (int attempt = 1; ; attempt++)
        {
            var finalizers = new List<string>(current.Metadata?.Finalizers ?? []);
            bool changed = false;
            for (int i = finalizers.Count - 1; i >= 0; i--)
            {
                if ((!add && finalizers[i] == identifier) || Contains(legacy, finalizers[i]))
                {
                    finalizers.RemoveAt(i);
                    changed = true;
                }
            }
            if (add && !finalizers.Contains(identifier))
            {
                finalizers.Add(identifier);
                changed = true;
            }
            if (!changed)
            {
                return current;
            }
            using var patch = new JsonPatchBuilder();
            patch.Test("/metadata/resourceVersion", current.Metadata?.ResourceVersion)
                .Add("/metadata/finalizers", finalizers);
            try
            {
                return await api.PatchAsync<T>(ns.Length == 0 ? null : ns, name, patch.Written(), null, cancellationToken).ConfigureAwait(false);
            }
            catch (KubernetesApiException exception) when ((exception.IsConflict || exception.IsPatchNotApplicable) && attempt < MaxAttempts)
            {
                // Written meanwhile: read it again, and change only what is ours.
                T? fresh = await api.GetAsync<T>(ns.Length == 0 ? null : ns, name, cancellationToken).ConfigureAwait(false);
                if (fresh is null)
                {
                    return null;
                }
                current = fresh;
            }
            catch (KubernetesApiException exception) when (exception.IsNotFound)
            {
                return null;
            }
        }
    }

    private static bool Contains(IReadOnlyList<string> list, string value)
    {
        foreach (string item in list)
        {
            if (item == value)
            {
                return true;
            }
        }
        return false;
    }
}

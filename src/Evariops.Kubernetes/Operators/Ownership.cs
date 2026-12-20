using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Operators;

/// <summary>Whether a parent may take a child (PLAN L4, the adoption guard).</summary>
public enum Adoption
{
    /// <summary>The child is the parent's already.</summary>
    Owned,

    /// <summary>The child has no controller: the parent may take it.</summary>
    Free,

    /// <summary>Another controls the child: the parent must not take it.</summary>
    Foreign,
}

/// <summary>
/// Owner references (PLAN L4, the ownership kit): the controller reference of a parent, the controller of a child,
/// and the adoption guard. A child is its parent's by group, kind <b>and uid</b>: a child of a parent deleted and
/// created again under its name is not the new one's.
/// </summary>
public static class OwnerReferences
{
    /// <summary>The controller reference to a parent: <c>controller</c> and <c>blockOwnerDeletion</c> set.</summary>
    /// <typeparam name="TParent">The parent's resource.</typeparam>
    /// <param name="parent">The parent, as read: it has a uid.</param>
    /// <returns>The reference.</returns>
    public static V1OwnerReference ControllerReferenceTo<TParent>(TParent parent)
        where TParent : class, IKubernetesResource<TParent>
    {
        ArgumentNullException.ThrowIfNull(parent);
        V1ObjectMeta metadata = parent.Metadata ?? throw new ArgumentException("The parent has no metadata.", nameof(parent));
        return new V1OwnerReference
        {
            ApiVersion = TParent.Descriptor.ApiVersion,
            Kind = TParent.Descriptor.Kind,
            Name = metadata.Name ?? throw new ArgumentException("The parent has no name.", nameof(parent)),
            Uid = metadata.Uid ?? throw new ArgumentException("The parent has no uid: pass it as read.", nameof(parent)),
            Controller = true,
            BlockOwnerDeletion = true,
        };
    }

    /// <summary>The controller reference of a child; <see langword="null"/> when none.</summary>
    /// <param name="child">The child.</param>
    /// <returns>The reference, or <see langword="null"/>.</returns>
    public static V1OwnerReference? ControllerOf(IKubernetesObject child)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (child.Metadata?.OwnerReferences is { } references)
        {
            foreach (V1OwnerReference reference in references)
            {
                if (reference.Controller == true)
                {
                    return reference;
                }
            }
        }
        return null;
    }

    /// <summary>The uid of a child's controller if it is of the descriptor's group and kind; <see langword="null"/> otherwise.</summary>
    /// <param name="child">The child.</param>
    /// <param name="parent">The parent's resource.</param>
    /// <returns>The parent's uid, or <see langword="null"/>.</returns>
    public static string? ControllerUid(IKubernetesObject child, ResourceDescriptor parent)
    {
        ArgumentNullException.ThrowIfNull(parent);
        return ControllerOf(child) is { } reference && reference.Kind == parent.Kind && GroupOf(reference.ApiVersion) == parent.Group ? reference.Uid : null;
    }

    /// <summary>Whether a parent may take a child.</summary>
    /// <typeparam name="TParent">The parent's resource.</typeparam>
    /// <param name="child">The child.</param>
    /// <param name="parent">The parent, as read.</param>
    /// <returns>The verdict.</returns>
    public static Adoption CanAdopt<TParent>(IKubernetesObject child, TParent parent)
        where TParent : class, IKubernetesResource<TParent>
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (ControllerOf(child) is not { } reference)
        {
            return Adoption.Free;
        }
        return reference.Uid == parent.Metadata?.Uid && reference.Kind == TParent.Descriptor.Kind ? Adoption.Owned : Adoption.Foreign;
    }

    /// <summary>Sets the parent as the child's controller, keeping its other references.</summary>
    /// <typeparam name="TParent">The parent's resource.</typeparam>
    /// <param name="child">The child, before it is written.</param>
    /// <param name="parent">The parent, as read.</param>
    /// <returns>Whether the child changed.</returns>
    /// <exception cref="InvalidOperationException">Another controls the child.</exception>
    public static bool SetController<TParent>(IKubernetesObject child, TParent parent)
        where TParent : class, IKubernetesResource<TParent>
    {
        ArgumentNullException.ThrowIfNull(child);
        switch (CanAdopt(child, parent))
        {
            case Adoption.Owned:
                return false;
            case Adoption.Foreign:
                throw new InvalidOperationException(
                    $"{child.Kind} {child.Metadata?.Name} is controlled by {ControllerOf(child)!.Kind} {ControllerOf(child)!.Name}: {TParent.Descriptor.Kind} {parent.Metadata?.Name} does not take it.");
        }
        child.Metadata ??= new V1ObjectMeta();
        (child.Metadata.OwnerReferences ??= []).Add(ControllerReferenceTo(parent));
        return true;
    }

    private static string GroupOf(string? apiVersion)
    {
        int slash = apiVersion?.IndexOf('/') ?? -1;
        return slash < 0 ? "" : apiVersion![..slash];
    }
}

/// <summary>The children of a parent (PLAN L4, the ownership kit): pruning those it no longer wants.</summary>
public static class Children
{
    /// <summary>
    /// Deletes the children the parent controls and no longer wants, each under its uid: a child created again under
    /// the same name meanwhile stays. A child without a controller reference (a Secret kept on purpose) is never
    /// pruned, nor another controller's.
    /// </summary>
    /// <typeparam name="TChild">The children's resource.</typeparam>
    /// <typeparam name="TParent">The parent's resource.</typeparam>
    /// <param name="api">The client.</param>
    /// <param name="parent">The parent, as read.</param>
    /// <param name="children">The children found, from a cache or a list.</param>
    /// <param name="wanted">Whether the parent still wants a child.</param>
    /// <param name="cancellationToken">Cancels the deletions.</param>
    /// <returns>The children deleted.</returns>
    public static async ValueTask<int> PruneAsync<TChild, TParent>(KubernetesApi api, TParent parent, IEnumerable<TChild> children, Func<TChild, bool> wanted,
        CancellationToken cancellationToken = default)
        where TChild : class, IKubernetesResource<TChild>
        where TParent : class, IKubernetesResource<TParent>
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(children);
        ArgumentNullException.ThrowIfNull(wanted);
        int pruned = 0;
        foreach (TChild child in children)
        {
            if (OwnerReferences.CanAdopt(child, parent) != Adoption.Owned || wanted(child) || child.Metadata?.Name is not { } name)
            {
                continue;
            }
            try
            {
                if (await api.DeleteAsync<TChild>(child.Metadata.Namespace, name, new DeleteOptions { Uid = child.Metadata.Uid, Propagation = PropagationPolicy.Background },
                    cancellationToken).ConfigureAwait(false))
                {
                    pruned++;
                }
            }
            catch (KubernetesApiException exception) when (exception.IsConflict)
            {
                // Another incarnation under the name: not the one found.
            }
        }
        return pruned;
    }
}

using System.Security.Claims;
using Evariops.Kubernetes.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Evariops.Kubernetes.Hosting;

/// <summary>
/// A client per request that acts as the request's user (PLAN L7): the application authenticates its people, the API
/// server authorizes and admits the identity they map to, and its audit names it. A console's writes then meet the
/// admission policies as their author, not as the console's ServiceAccount.
/// </summary>
public static class KubernetesImpersonation
{
    private static readonly object ItemKey = new();

    /// <summary>
    /// How the request's user maps to the identity the API server sees: <see langword="null"/> for none (refused).
    /// Map to fixed names, one per role, never the people's own: the <c>impersonate</c> verb is then granted on these names
    /// alone (<c>RbacRules.Impersonates</c>), and the people stay in the application's own audit.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="map">The map, from the request's user.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddKubernetesImpersonation(this IServiceCollection services, Func<ClaimsPrincipal, Impersonation?> map)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(map);
        services.AddSingleton(new ImpersonationMap(map));
        return services;
    }

    /// <summary>
    /// The client that acts as the request's user, by the application's map, over the application's client's
    /// connections; the same for the whole request, and disposed with it. <see langword="null"/> when the map gives no
    /// one: answer 403.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <returns>The client, or <see langword="null"/>.</returns>
    public static KubernetesApi? KubernetesAsUser(this HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Items.TryGetValue(ItemKey, out object? cached))
        {
            return (KubernetesApi?)cached;
        }
        ImpersonationMap map = context.RequestServices.GetService<ImpersonationMap>()
            ?? throw new InvalidOperationException("KubernetesAsUser needs the map of the users: AddKubernetesImpersonation(map).");
        KubernetesApi? api = null;
        if (map.Map(context.User) is { } impersonation)
        {
            api = context.RequestServices.GetRequiredService<KubernetesApi>().Impersonating(impersonation);
            context.Response.RegisterForDispose(api);
        }
        context.Items[ItemKey] = api;
        return api;
    }

    private sealed class ImpersonationMap(Func<ClaimsPrincipal, Impersonation?> map)
    {
        public Func<ClaimsPrincipal, Impersonation?> Map { get; } = map;
    }
}

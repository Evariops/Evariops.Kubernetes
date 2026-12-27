using System.Text;
using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Manifests;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Pods;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Evariops.Kubernetes.Hosting;

/// <summary>The operator's endpoints (PLAN L7): its health, and the leader's filter.</summary>
public static class OperatorEndpoints
{
    /// <summary>
    /// <c>/healthz</c>, the liveness: the queues' ages, the leader-scoped services' heartbeats. <c>/readyz</c>, the
    /// readiness: the API server reachable, the informers synced and fresh, the certificate of
    /// <c>UseOperatorCertificate</c> opened, the application not stopping. 200 or 503, with a line per probe, and 503 once
    /// the pod drains. Without request delegate generation: Native AOT as is. The
    /// webhooks declared on the builder are mapped too, served by every replica, leader or not; and with
    /// <c>AddDrain</c>, the preStop endpoint (<c>/prestop</c>) on the health port. The health and the preStop endpoint are
    /// exempt from the drain.
    /// </summary>
    /// <param name="endpoints">The routes.</param>
    /// <param name="healthPort">The port the health answers on alone; any port when left out.</param>
    /// <param name="webhookPort">The port the webhooks answer on alone (HTTPS, <c>UseOperatorCertificate</c>); any port when left out.</param>
    /// <returns>The routes.</returns>
    public static IEndpointRouteBuilder MapOperatorEndpoints(this IEndpointRouteBuilder endpoints, int? healthPort = null, int? webhookPort = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        IEndpointConventionBuilder liveness = endpoints.MapGet("/healthz", static context => WriteAsync(context, readiness: false)).ExemptFromDrain();
        IEndpointConventionBuilder readiness = endpoints.MapGet("/readyz", static context => WriteAsync(context, readiness: true)).ExemptFromDrain();
        IEndpointConventionBuilder? drain = endpoints.ServiceProvider.GetService<DrainCoordinator>() is null ? null : endpoints.MapDrainEndpoint();
        if (healthPort is { } health)
        {
            liveness.ServedOn(health);
            readiness.ServedOn(health);
            drain?.ServedOn(health);
        }
        if (endpoints.ServiceProvider.GetService<OperatorState>() is { } state)
        {
            foreach (WebhookRegistration webhook in state.Webhooks)
            {
                IEndpointConventionBuilder mapped = webhook.Map(endpoints, webhook.Path);
                if (webhookPort is { } port)
                {
                    mapped.ServedOn(port);
                }
            }
        }
        return endpoints;
    }

    /// <summary>
    /// The endpoint answers 503 in a process that does not lead (PLAN L7): an action only the leader takes. The end of the
    /// leadership cancels the requests in flight (<c>HttpContext.RequestAborted</c>, answered 503 if nothing was sent yet):
    /// like a pass, they have the delay before the forced exit to stop.
    /// </summary>
    /// <typeparam name="TBuilder">The endpoint's builder.</typeparam>
    /// <param name="builder">The endpoint.</param>
    /// <returns>The endpoint.</returns>
    public static TBuilder RequireLeader<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Add(static endpoint =>
        {
            RequestDelegate? next = endpoint.RequestDelegate;
            endpoint.RequestDelegate = context =>
            {
                if (next is null)
                {
                    return Task.CompletedTask;
                }
                return context.RequestServices.GetService<ILeadership>() is { } leadership ? AsLeaderAsync(context, leadership, next) : next(context);
            };
        });
        return builder;
    }

    private static async Task AsLeaderAsync(HttpContext context, ILeadership leadership, RequestDelegate next)
    {
        // The end before the check: a leadership that ends between the two has cancelled it.
        CancellationToken ended = leadership.LeadershipEnded;
        OperatorState? state = context.RequestServices.GetService<OperatorState>();
        state?.EnterLeaderRequest();
        try
        {
            if (!leadership.IsLeader)
            {
                await NotLeaderAsync(context).ConfigureAwait(false);
                return;
            }
            CancellationToken aborted = context.RequestAborted;
            using var leading = CancellationTokenSource.CreateLinkedTokenSource(aborted, ended);
            context.RequestAborted = leading.Token;
            try
            {
                await next(context).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ended.IsCancellationRequested && !aborted.IsCancellationRequested && !context.Response.HasStarted)
            {
                context.RequestAborted = aborted;
                await NotLeaderAsync(context).ConfigureAwait(false);
            }
            finally
            {
                context.RequestAborted = aborted;
            }
        }
        finally
        {
            state?.ExitLeaderRequest();
        }
    }

    private static Task NotLeaderAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return context.Response.WriteAsync("not the leader\n", context.RequestAborted);
    }

    private static async Task WriteAsync(HttpContext context, bool readiness)
    {
        OperatorState? state = context.RequestServices.GetService<OperatorState>();
        var text = new StringBuilder();
        bool healthy = true;
        if (readiness && context.RequestServices.GetService<DrainCoordinator>() is { IsDraining: true } drain)
        {
            healthy = false;
            text.Append("drain: Unhealthy, the pod is draining (").Append(drain.InFlight).Append(" requests in flight)\n");
        }
        var probes = new List<IProbe>();
        if (readiness && context.RequestServices.GetService<ServingCertificate>() is { } certificate)
        {
            probes.Add(certificate);
        }
        if (state is not null)
        {
            if (readiness && state.Stopping)
            {
                healthy = false;
                text.Append("operator: stopping\n");
            }
            foreach (OperatorPart part in state.Running)
            {
                if ((readiness ? part.Readiness : part.Liveness) is { } probe)
                {
                    probes.Add(probe);
                }
            }
            if (readiness && state.ApiServer is { } api)
            {
                probes.Add(api);
            }
        }
        foreach (IProbe probe in probes)
        {
            ProbeResult result = await probe.CheckAsync(context.RequestAborted).ConfigureAwait(false);
            healthy &= result.Status != ProbeStatus.Unhealthy;
            text.Append(probe.Name).Append(": ").Append(result.Status).Append(", ").Append(result.Description).Append('\n');
        }
        context.Response.StatusCode = healthy ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(healthy ? "ok\n" + text : text.ToString(), context.RequestAborted).ConfigureAwait(false);
    }
}

/// <summary>Runs the operator, or writes its manifests (PLAN L7).</summary>
public static class OperatorApplication
{
    /// <summary>
    /// <c>generate &lt;dir&gt;</c> writes the operator's manifests and chart (its RBAC rules derived from the registrations, its
    /// CRDs those it installs) and returns. <c>drain [url]</c> asks the running operator of the same pod to drain, through
    /// its preStop endpoint (<c>http://127.0.0.1:8080/prestop</c> by default), and returns once it is drained: the
    /// preStop hook of the manifests runs it. Any other arguments run the host until it stops.
    /// </summary>
    /// <param name="host">The built host.</param>
    /// <param name="args">The program's arguments.</param>
    /// <returns>
    /// The exit code: 0 when the host was asked to stop (SIGTERM), 1 when a part of the operator ended on its own, 3 when
    /// the leadership was lost; for <c>generate</c> and <c>drain</c>, theirs.
    /// </returns>
    public static async Task<int> RunOperatorAsync(this IHost host, string[] args)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length > 0 && args[0] == "drain")
        {
            return await OperatorDrain.AskAsync(args.Length > 1 ? args[1] : "http://127.0.0.1:8080" + OperatorDrain.DefaultPath).ConfigureAwait(false);
        }
        if (args.Length > 0 && args[0] == "generate")
        {
            OperatorState state = host.Services.GetRequiredService<OperatorState>();
            OperatorManifestOptions manifests = state.Options.ManifestOptions
                ?? throw new InvalidOperationException("The generate verb needs the image and the namespace: AddOperator(o => o.Manifests(image, ns)).");
            state.Options.ElectionRole?.Invoke(state.Rbac);
            manifests = manifests with
            {
                Name = state.Options.FieldManagerName!,
                Rbac = state.Rbac,
                CustomResourceDefinitions = manifests.CustomResourceDefinitions.Count > 0 ? manifests.CustomResourceDefinitions : state.Options.Crds ?? [],
                Webhooks = manifests.Webhooks.Count > 0 ? manifests.Webhooks : Webhooks(state),
            };
            return OperatorManifests.Generate(args, manifests) ?? 2;
        }
        // Read before the run: RunAsync disposes the host as it returns.
        OperatorState? operatorState = host.Services.GetService<OperatorState>();
        await host.RunAsync().ConfigureAwait(false);
        return operatorState?.ExitCode ?? 0;
    }

    private static List<WebhookManifest> Webhooks(OperatorState state)
    {
        var webhooks = new List<WebhookManifest>();
        foreach (WebhookRegistration webhook in state.Webhooks)
        {
            webhooks.Add(webhook.Manifest());
        }
        return webhooks;
    }
}

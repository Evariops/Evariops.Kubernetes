using Evariops.Kubernetes.Pods;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Evariops.Kubernetes.Hosting;

/// <summary>An endpoint served to the end of a drain and not counted by it: the probes, the preStop hook, the metrics.</summary>
public sealed class DrainExemptMetadata
{
    private DrainExemptMetadata()
    {
    }

    /// <summary>The metadata.</summary>
    public static DrainExemptMetadata Instance { get; } = new();
}

/// <summary>
/// The drain of the pod, in the host (PLAN L7), on the <see cref="DrainCoordinator"/>: one middleware, one preStop
/// endpoint, the readiness that falls, and a drain started by SIGTERM when no hook asked for one.
/// </summary>
public static class OperatorDrain
{
    /// <summary>
    /// Registers the <see cref="DrainCoordinator"/>, and starts the drain when the host stops without a preStop hook having
    /// asked for it (SIGTERM alone): the work that can be redone is abandoned at once. <see cref="UseDrain"/> counts the
    /// requests; <c>MapOperatorEndpoints</c> maps the preStop endpoint and makes the readiness fall.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="options">The drain's options; the defaults when left out.</param>
    /// <returns>The services.</returns>
    public static IServiceCollection AddDrain(this IServiceCollection services, DrainOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(_ => new DrainCoordinator(options));
        services.AddSingleton<IHostedService>(provider => new DrainOnStop(
            provider.GetRequiredService<DrainCoordinator>(), provider.GetRequiredService<IHostApplicationLifetime>()));
        return services;
    }

    /// <summary>
    /// The middleware of the drain: it counts the requests the drain waits for, refuses with 503 the ones that come once
    /// the pod refuses, and answers 503 for work the drain abandoned (<see cref="DrainingException"/>). The endpoints
    /// marked <see cref="ExemptFromDrain"/> are served to the end and not counted. It reads the endpoint the routing
    /// chose: a <c>WebApplication</c> routes before any middleware.
    /// </summary>
    /// <param name="app">The application.</param>
    /// <returns>The application.</returns>
    public static IApplicationBuilder UseDrain(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        DrainCoordinator coordinator = app.ApplicationServices.GetRequiredService<DrainCoordinator>();
        return app.Use((context, next) => GateAsync(context, next, coordinator));
    }

    private static async Task GateAsync(HttpContext context, RequestDelegate next, DrainCoordinator coordinator)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<DrainExemptMetadata>() is not null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }
        using DrainTicket ticket = coordinator.Enter();
        if (!ticket.Admitted)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch (DrainingException) when (!context.Response.HasStarted)
        {
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        }
    }

    /// <summary>The endpoint is served to the end of a drain and not counted by it.</summary>
    /// <typeparam name="TBuilder">The endpoint's builder.</typeparam>
    /// <param name="builder">The endpoint.</param>
    /// <returns>The endpoint.</returns>
    public static TBuilder ExemptFromDrain<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(DrainExemptMetadata.Instance);
    }

    /// <summary>
    /// The preStop hook's endpoint: a GET drains, and answers once the drain is over, complete or not (the kubelet sends
    /// SIGTERM either way). Only from this host (<see cref="OperatorWebhooks.FromThisHostOnly"/>): a drain cannot be
    /// undone. The hook asks for it with the <c>drain</c> verb of <c>RunOperatorAsync</c>, run in the pod.
    /// </summary>
    /// <param name="endpoints">The routes.</param>
    /// <param name="path">The path: <c>/prestop</c> by default.</param>
    /// <returns>The endpoint.</returns>
    public static IEndpointConventionBuilder MapDrainEndpoint(this IEndpointRouteBuilder endpoints, string path = DefaultPath)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.MapGet(path, static async context =>
            {
                DrainCoordinator coordinator = context.RequestServices.GetRequiredService<DrainCoordinator>();
                ILogger logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Evariops.Kubernetes.Hosting.Drain") ?? NullLogger.Instance;
                HostLog.DrainAsked(logger, coordinator.InFlight);
                DrainResult result = await coordinator.DrainAsync(context.RequestAborted).ConfigureAwait(false);
                if (result.Complete)
                {
                    HostLog.Drained(logger, result.Elapsed);
                }
                else
                {
                    HostLog.DrainTimedOut(logger, result.Elapsed, result.InFlight);
                }
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync(result.Complete ? "drained\n" : $"timed out: {result.InFlight} requests in flight\n", context.RequestAborted).ConfigureAwait(false);
            })
            .FromThisHostOnly()
            .ExemptFromDrain();
    }

    /// <summary>The preStop endpoint's path.</summary>
    public const string DefaultPath = "/prestop";

    internal static async Task<int> AskAsync(string url)
    {
        // The kubelet bounds the hook by the grace period: no timeout here.
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            using HttpResponseMessage response = await client.GetAsync(new Uri(url)).ConfigureAwait(false);
            await Console.Out.WriteAsync(await response.Content.ReadAsStringAsync().ConfigureAwait(false)).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (HttpRequestException exception)
        {
            await Console.Error.WriteLineAsync($"The drain could not be asked of {url}: {exception.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    /// <summary>Starts the drain when the host stops, without waiting for it: Kestrel's own stop waits for the requests.</summary>
    private sealed class DrainOnStop(DrainCoordinator coordinator, IHostApplicationLifetime lifetime) : IHostedService
    {
        private CancellationTokenRegistration _stopping;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _stopping = lifetime.ApplicationStopping.Register(static state => _ = ((DrainCoordinator)state!).DrainAsync(), coordinator);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _stopping.Dispose();
            return Task.CompletedTask;
        }
    }
}

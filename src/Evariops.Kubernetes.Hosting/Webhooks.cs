using System.Buffers;
using System.Net;
using System.Net.Security;
using Evariops.Kubernetes.Admission;
using Evariops.Kubernetes.Certificates;
using Evariops.Kubernetes.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Evariops.Kubernetes.Hosting;

/// <summary>How an admission webhook of the operator is registered (PLAN L7).</summary>
public sealed record WebhookOptions
{
    /// <summary>The operations it is called on.</summary>
    public IReadOnlyList<AdmissionOperation> Operations { get; init; } = [AdmissionOperation.Create, AdmissionOperation.Update];

    /// <summary>
    /// <c>Fail</c> (the default): the API server refuses the request when the webhook does not answer — with at least two
    /// replicas, since a stopping leader leaves the Service first. <c>Ignore</c>: it lets the request through.
    /// </summary>
    public string FailurePolicy { get; init; } = "Fail";

    /// <summary>How long the API server waits, in seconds.</summary>
    public int TimeoutSeconds { get; init; } = 10;

    /// <summary>Its path; <c>/validate/&lt;group&gt;/&lt;version&gt;/&lt;plural&gt;</c> or <c>/mutate/…</c> by default.</summary>
    public string? Path { get; init; }
}

/// <summary>The webhooks' endpoints and the operator's Kestrel (PLAN L7).</summary>
public static class OperatorWebhooks
{
    private const int MaxReviewBytes = 3 * 1024 * 1024;

    /// <summary>The default path of a webhook.</summary>
    /// <param name="mutating">Whether it mutates.</param>
    /// <param name="descriptor">The resource.</param>
    /// <returns><c>/validate/tests.evariops.io/v1/gadgets</c>.</returns>
    public static string DefaultPath(bool mutating, ResourceDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return $"/{(mutating ? "mutate" : "validate")}/{(descriptor.Group.Length == 0 ? "core" : descriptor.Group)}/{descriptor.Version}/{descriptor.Plural}";
    }

    /// <summary>A validating webhook of <typeparamref name="T"/>, served by every replica, leader or not.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="endpoints">The routes.</param>
    /// <param name="validator">The validator.</param>
    /// <param name="path">The path; the default path when left out.</param>
    /// <returns>The endpoint.</returns>
    public static IEndpointConventionBuilder MapValidatingWebhook<T>(this IEndpointRouteBuilder endpoints, AdmissionValidator<T> validator, string? path = null)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(validator);
        return endpoints.MapPost(path ?? DefaultPath(false, T.Descriptor),
            context => AnswerAsync(context, (body, log, ct) => AdmissionHandler.ValidateAsync(body, validator, log, ct)));
    }

    /// <summary>A mutating webhook of <typeparamref name="T"/>, served by every replica, leader or not.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="endpoints">The routes.</param>
    /// <param name="mutator">The mutator.</param>
    /// <param name="path">The path; the default path when left out.</param>
    /// <returns>The endpoint.</returns>
    public static IEndpointConventionBuilder MapMutatingWebhook<T>(this IEndpointRouteBuilder endpoints, AdmissionMutator<T> mutator, string? path = null)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(mutator);
        return endpoints.MapPost(path ?? DefaultPath(true, T.Descriptor),
            context => AnswerAsync(context, (body, log, ct) => AdmissionHandler.MutateAsync(body, mutator, log, ct)));
    }

    private static async Task AnswerAsync(HttpContext context, Func<ReadOnlyMemory<byte>, IKubernetesLog?, CancellationToken, ValueTask<byte[]>> answer)
    {
        byte[] review;
        // The review is read into its objects, which keep nothing of the buffer, before the answer waits for anything.
        byte[] buffer = [];
        try
        {
            int length = 0;
            // A review announced larger than the bound is refused unread; one sent in chunks is read up to the bound.
            bool more = context.Request.ContentLength is not > MaxReviewBytes;
            while (more)
            {
                if (length == buffer.Length)
                {
                    buffer = Grow(buffer, length, context.Request.ContentLength);
                }
                int read = await context.Request.Body.ReadAsync(buffer.AsMemory(length), context.RequestAborted).ConfigureAwait(false);
                length += read;
                if (read == 0)
                {
                    break;
                }
                more = length <= MaxReviewBytes;
            }
            if (!more)
            {
                HostLog.ReviewTooLarge(Logger(context), context.Request.Path, MaxReviewBytes);
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            review = await answer(buffer.AsMemory(0, length), context.RequestServices.GetService<IKubernetesLog>(), context.RequestAborted).ConfigureAwait(false);
        }
        catch (AdmissionReviewException exception)
        {
            // The API server only says "rejected for an unknown reason": the reason is here, in the operator's log.
            HostLog.ReviewRefused(Logger(context), context.Request.Path, exception.Message, exception);
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync(exception.Message, context.RequestAborted).ConfigureAwait(false);
            return;
        }
        finally
        {
            Return(buffer);
        }
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength = review.Length;
        await context.Response.Body.WriteAsync(review, context.RequestAborted).ConfigureAwait(false);
    }

    // At the length announced, and one byte more, in which the end is read. Above 64 KiB, only as the bytes come: anyone who
    // reaches the port announces what they like.
    private static byte[] Grow(byte[] buffer, int length, long? announced)
    {
        byte[] larger = ArrayPool<byte>.Shared.Rent(length > 0 ? length * 2 : (int)Math.Min(announced ?? 8 * 1024, 64 * 1024) + 1);
        buffer.AsSpan(0, length).CopyTo(larger);
        Return(buffer);
        return larger;
    }

    private static void Return(byte[] buffer)
    {
        if (buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static ILogger Logger(HttpContext context)
        => context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Evariops.Kubernetes.Hosting.Webhooks") ?? NullLogger.Instance;

    /// <summary>
    /// The endpoint answers on this port alone, the one the connection was accepted on: the webhooks on the HTTPS port,
    /// the health on the probes' port; 404 on any other. Not the <c>Host</c> header's port: behind a Service, the API
    /// server calls <c>https://name.namespace.svc:443</c> and the pod listens on its target port.
    /// </summary>
    /// <typeparam name="TBuilder">The endpoint's builder.</typeparam>
    /// <param name="builder">The endpoint.</param>
    /// <param name="port">The port.</param>
    /// <returns>The endpoint.</returns>
    public static TBuilder ServedOn<TBuilder>(this TBuilder builder, int port) where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Add(endpoint =>
        {
            RequestDelegate? next = endpoint.RequestDelegate;
            endpoint.RequestDelegate = context =>
            {
                if (context.Connection.LocalPort != port)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return Task.CompletedTask;
                }
                return next is null ? Task.CompletedTask : next(context);
            };
        });
        return builder;
    }

    /// <summary>
    /// The endpoint answers 403 to any caller but this host: the loopback (the <c>drain</c> verb run in the pod by its
    /// preStop hook), or the address the connection was accepted on, where the kubelet connects from to a pod on the
    /// host's network. The drain, which cannot be undone, is refused to anyone else reaching the port.
    /// </summary>
    /// <typeparam name="TBuilder">The endpoint's builder.</typeparam>
    /// <param name="builder">The endpoint.</param>
    /// <returns>The endpoint.</returns>
    public static TBuilder FromThisHostOnly<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Add(static endpoint =>
        {
            RequestDelegate? next = endpoint.RequestDelegate;
            endpoint.RequestDelegate = context =>
            {
                if (!IsThisHost(context.Connection.RemoteIpAddress, context.Connection.LocalIpAddress))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                }
                return next is null ? Task.CompletedTask : next(context);
            };
        });
        return builder;
    }

    private static bool IsThisHost(IPAddress? remote, IPAddress? local)
    {
        if (remote is null)
        {
            return false;
        }
        if (IPAddress.IsLoopback(remote))
        {
            return true;
        }
        return local is not null && Normalize(remote).Equals(Normalize(local));
    }

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>
    /// HTTPS on <paramref name="port"/> with the certificate mounted from a Secret, watched: a certificate rotated by the
    /// kubelet's swap of the Secret's files serves the next handshakes, without a restart. Until a certificate opens, the
    /// pod is not ready (<c>/readyz</c>, <c>serving-certificate</c>, with the reason) and every handshake fails. HTTPS
    /// only on that port: the health stays on its own port, in HTTP, for the kubelet's probes.
    /// </summary>
    /// <param name="builder">The web host.</param>
    /// <param name="directory">Where the Secret is mounted: <c>tls.crt</c> and <c>tls.key</c>.</param>
    /// <param name="port">The HTTPS port: 8443 by default.</param>
    /// <param name="healthPort">The probes' HTTP port: 8080 by default.</param>
    /// <param name="options">The files' names and how they are watched.</param>
    /// <returns>The web host.</returns>
    public static IWebHostBuilder UseOperatorCertificate(this IWebHostBuilder builder, string directory, int port = 8443, int healthPort = 8080,
        MountedCertificateOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        builder.ConfigureServices(services =>
        {
            services.AddSingleton(_ => MountedCertificate.Open(directory, options));
            services.AddSingleton(provider => new ServingCertificate(provider, directory, provider.GetRequiredService<ILogger<ServingCertificate>>()));
        });
        builder.ConfigureKestrel((context, kestrel) =>
        {
            kestrel.ListenAnyIP(healthPort);
            kestrel.ListenAnyIP(port, listen => listen.UseHttps(new TlsHandshakeCallbackOptions
            {
                OnConnection = connection =>
                {
                    MountedCertificate mounted = kestrel.ApplicationServices.GetRequiredService<ServingCertificate>().Open();
                    return new ValueTask<SslServerAuthenticationOptions>(new SslServerAuthenticationOptions
                    {
                        ServerCertificateContext = mounted.ServerCertificateSelection(),
                    });
                },
            }));
        });
        return builder;
    }
}

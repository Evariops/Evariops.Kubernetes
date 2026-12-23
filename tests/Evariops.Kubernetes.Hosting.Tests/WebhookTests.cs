using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Evariops.Kubernetes.Admission;
using Evariops.Kubernetes.Certificates;
using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Pods;
using Evariops.Kubernetes.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Evariops.Kubernetes.Hosting.Tests;

/// <summary>The webhooks served by the host, and its TLS (PLAN L7).</summary>
public sealed class WebhookTests : IAsyncDisposable
{
    private readonly FakeApiServer _server = new() { BookmarkInterval = null };
    private WebApplication? _app;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Review(string operation, int size) => """
        {"apiVersion":"admission.k8s.io/v1","kind":"AdmissionReview","request":{"uid":"u-1","operation":"OPERATION","name":"a","namespace":"shop",
         "object":{"apiVersion":"hosting.evariops.io/v1","kind":"Thing","metadata":{"name":"a","namespace":"shop"},"spec":{"size":SIZE}}}}
        """.Replace("OPERATION", operation, StringComparison.Ordinal).Replace("SIZE", size.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    private static AdmissionValidator<Thing> Validator => (request, _) => new(request.Object!.Spec!.Size > 2
        ? AdmissionVerdict.Deny("too big")
        : AdmissionVerdict.Allow());

    private static AdmissionMutator<Thing> Mutator => (_, thing, _) =>
    {
        thing.Spec!.Size ??= 1;
        thing.Spec.Size *= 2;
        return new(AdmissionVerdict.Allow());
    };

    private async Task StartAsync(Action<WebApplicationBuilder>? configure = null, Action<WebApplication>? map = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_server.CreateClient());
        configure?.Invoke(builder);
        builder.Services.AddOperator(o => o.FieldManager("things-operator"))
            .AddValidatingWebhook(_ => Validator)
            .AddMutatingWebhook(_ => Mutator, new WebhookOptions { Path = "/mutate-things" });
        _app = builder.Build();
        _app.MapOperatorEndpoints();
        map?.Invoke(_app);
        await _app.StartAsync(Ct);
    }

    private async Task<(HttpStatusCode Status, string Body)> PostAsync(string path, string body, string? host = null)
    {
        using HttpClient client = _app!.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (host is not null)
        {
            request.Headers.Host = host;
        }
        using HttpResponseMessage response = await client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Webhooks_declared_on_the_builder_answer_reviews_even_in_a_follower()
    {
        await StartAsync(builder => builder.Services.AddSingleton<ILeadership>(new FakeLeadership()));

        (HttpStatusCode status, string body) = await PostAsync("/validate/hosting.evariops.io/v1/things", Review("CREATE", 5));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(JsonNode.Parse(body)!["response"]!["allowed"]!.GetValue<bool>());
        Assert.True(JsonNode.Parse((await PostAsync("/validate/hosting.evariops.io/v1/things", Review("CREATE", 1))).Body)!["response"]!["allowed"]!.GetValue<bool>());

        JsonNode mutated = JsonNode.Parse((await PostAsync("/mutate-things", Review("CREATE", 3))).Body)!["response"]!;
        Assert.Equal("""[{"op":"add","path":"/spec/size","value":6}]""", Encoding.UTF8.GetString(Convert.FromBase64String(mutated["patch"]!.GetValue<string>())));

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("/mutate-things", "{}")).Status);
    }

    /// <summary>A review of about <paramref name="length"/> bytes, sent in <paramref name="chunk"/>s.</summary>
    private Task<HttpContext> SendAsync(int length, int chunk, bool announced, Stream? body = null)
    {
        byte[] review = Encoding.UTF8.GetBytes(Review("CREATE", 1));
        byte[] padded = [.. review.AsSpan(..^1), .. Enumerable.Repeat((byte)' ', Math.Max(0, length - review.Length)), (byte)'}'];
        return _app!.GetTestServer().SendAsync(context =>
        {
            context.Request.Method = "POST";
            context.Request.Path = "/validate/hosting.evariops.io/v1/things";
            context.Request.ContentLength = announced ? length : null;
            context.Request.Body = body ?? new Chunks(padded, chunk);
        }, Ct);
    }

    private sealed class Chunks(byte[] body, int size) : MemoryStream(body, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer.Length > size ? buffer[..size] : buffer, cancellationToken);
    }

    /// <summary>A body that must not be read.</summary>
    private sealed class Unread : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The body was read.");
    }

    [Theory]
    [InlineData(1_000, 100, true)]
    [InlineData(1_000, 100, false)]
    [InlineData(8 * 1024, 8 * 1024, true)]
    [InlineData(8 * 1024, 8 * 1024, false)]
    [InlineData(200_000, 16_000, true)]
    [InlineData(200_000, 16_000, false)]
    [InlineData(3 * 1024 * 1024, 1 << 20, true)]
    [InlineData(3 * 1024 * 1024, 1 << 20, false)]
    public async Task A_review_of_any_length_is_read_whole_and_answered_at_its_length(int length, int chunk, bool announced)
    {
        await StartAsync();

        HttpContext context = await SendAsync(length, chunk, announced);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        using var answer = new MemoryStream();
        await context.Response.Body.CopyToAsync(answer, Ct);
        Assert.True(JsonNode.Parse(answer.ToArray())!["response"]!["allowed"]!.GetValue<bool>());
        Assert.Equal(answer.Length, context.Response.ContentLength);
    }

    [Fact]
    public async Task A_review_too_large_is_refused_unread_when_it_says_so()
    {
        await StartAsync();

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, (await SendAsync(3 * 1024 * 1024 + 1, 1 << 20, announced: false)).Response.StatusCode);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, (await SendAsync(3 * 1024 * 1024 + 1, 1 << 20, announced: true, new Unread())).Response.StatusCode);
    }

    [Fact]
    public async Task An_endpoint_served_on_a_port_ignores_the_others_and_a_local_one_refuses_remote_clients()
    {
        await StartAsync(map: app =>
        {
            app.MapPost("/on-8443", static context => context.Response.WriteAsync("ok")).ServedOn(8443);
            app.MapGet("/drain", static context => context.Response.WriteAsync("drained")).FromThisHostOnly();
        });

        TestServer server = _app!.GetTestServer();
        // The port the connection came in on, not the Host header's: behind a Service, the API server names port 443 and
        // the pod listens on 8443 (found on a real cluster: every admission answered 404).
        HttpContext throughService = await server.SendAsync(context =>
        {
            context.Request.Method = "POST";
            context.Request.Path = "/on-8443";
            context.Request.Host = new HostString("things-webhooks.ops.svc", 443);
            context.Connection.LocalPort = 8443;
        }, Ct);
        Assert.Equal(StatusCodes.Status200OK, throughService.Response.StatusCode);
        HttpContext otherPort = await server.SendAsync(context =>
        {
            context.Request.Method = "POST";
            context.Request.Path = "/on-8443";
            context.Request.Host = new HostString("localhost", 8443);
            context.Connection.LocalPort = 8080;
        }, Ct);
        Assert.Equal(StatusCodes.Status404NotFound, otherPort.Response.StatusCode);

        HttpContext remote = await server.SendAsync(context =>
        {
            context.Request.Path = "/drain";
            context.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.7");
        }, Ct);
        Assert.Equal(StatusCodes.Status403Forbidden, remote.Response.StatusCode);
        HttpContext local = await server.SendAsync(context =>
        {
            context.Request.Path = "/drain";
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
        }, Ct);
        Assert.Equal(StatusCodes.Status200OK, local.Response.StatusCode);
    }

    [Fact]
    public async Task Generate_writes_the_webhooks_their_service_and_the_certificate_volume()
    {
        string directory = Path.Combine(Path.GetTempPath(), "evk-webhooks-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
            builder.Services.AddSingleton(_server.CreateClient());
            builder.Services.AddOperator(o => o.FieldManager("things-operator")
                    .Manifests("registry.example.com/things:1.0.0", "ops", m => m with { WebhookCertificateSecret = "things-webhooks-tls", InjectCaFrom = "ops/things-webhooks" }))
                .AddValidatingWebhook(_ => Validator, new WebhookOptions { Operations = [AdmissionOperation.Create, AdmissionOperation.Delete] });
            await using WebApplication app = builder.Build();

            Assert.Equal(0, await app.RunOperatorAsync(["generate", directory]));

            string webhooks = await File.ReadAllTextAsync(Path.Combine(directory, "manifests", "webhooks.yaml"), Ct);
            V1ValidatingWebhookConfiguration configuration = Manifests.YamlManifests.Read<V1ValidatingWebhookConfiguration>(webhooks).Single(d => d.Kind == "ValidatingWebhookConfiguration");
            V1ValidatingWebhook webhook = Assert.Single(configuration.Webhooks!);
            Assert.Equal("validate.things.hosting.evariops.io", webhook.Name);
            Assert.Equal(("things-operator-webhooks", "ops", "/validate/hosting.evariops.io/v1/things"), (webhook.ClientConfig!.Service!.Name, webhook.ClientConfig.Service.Namespace, webhook.ClientConfig.Service.Path));
            Assert.Equal(["CREATE", "DELETE"], webhook.Rules![0].Operations!);
            Assert.Equal("ops/things-webhooks", configuration.Metadata!.Annotations!["cert-manager.io/inject-ca-from"]);
            V1Deployment deployment = Manifests.YamlManifests.Read<V1Deployment>(await File.ReadAllTextAsync(Path.Combine(directory, "manifests", "deployment.yaml"), Ct)).Single();
            Assert.Contains(deployment.Spec!.Template!.Spec!.Containers![0].Ports!, p => p.Name == "webhooks" && p.ContainerPort == 8443);
            Assert.Equal("things-webhooks-tls", deployment.Spec.Template.Spec.Volumes![0].Secret!.SecretName);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static Dictionary<string, byte[]> Tls(PemPair leaf, CertificateAuthority authority) => new()
    {
        ["tls.crt"] = Encoding.UTF8.GetBytes(leaf.CertificatePem),
        ["tls.key"] = Encoding.UTF8.GetBytes(leaf.KeyPem),
        ["ca.crt"] = Encoding.UTF8.GetBytes(authority.Pem.CertificatePem),
    };

    [Fact]
    public async Task The_webhooks_are_served_in_tls_and_a_rotated_certificate_serves_the_next_handshake()
    {
        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        using CertificateAuthority authority = CertificateAuthority.Create("CN=webhooks test CA", TimeSpan.FromDays(1), now);
        var request = new LeafRequest("CN=localhost") { DnsNames = ["localhost"], IpAddresses = [IPAddress.Loopback] };
        using var volume = new FakeSecretVolume(Tls(authority.Issue(request, now), authority));
        int port = FreePort();
        int health = FreePort();

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseOperatorCertificate(volume.Directory, port, health,
            new MountedCertificateOptions { Watch = MountedSecretOptions.Default with { PollInterval = TimeSpan.FromMilliseconds(50) } });
        builder.Services.AddSingleton(_server.CreateClient());
        builder.Services.AddOperator(o => o.FieldManager("things-operator")).AddValidatingWebhook(_ => Validator);
        _app = builder.Build();
        _app.MapOperatorEndpoints(healthPort: health, webhookPort: port);
        await _app.StartAsync(Ct);

        string? seen = null;
        using var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.Zero,
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    seen = (certificate as X509Certificate2)?.Thumbprint;
                    using var chain = new X509Chain();
                    chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    chain.ChainPolicy.CustomTrustStore.Add(authority.Certificate);
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    return chain.Build((X509Certificate2)certificate!);
                },
            },
        };
        using var client = new HttpClient(handler);
        async Task<HttpStatusCode> PostAsync()
        {
            using var content = new StringContent(Review("CREATE", 1), Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await client.PostAsync($"https://localhost:{port}/validate/hosting.evariops.io/v1/things", content, Ct);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await PostAsync());
        string? first = seen;
        Assert.NotNull(first);
        // As the API server calls it behind a Service: the Service's host and port in the Host header, the pod's port on
        // the connection.
        using (var throughService = new HttpRequestMessage(HttpMethod.Post, $"https://localhost:{port}/validate/hosting.evariops.io/v1/things")
        {
            Content = new StringContent(Review("CREATE", 1), Encoding.UTF8, "application/json"),
        })
        {
            throughService.Headers.Host = "things-webhooks.ops.svc:443";
            using HttpResponseMessage response = await client.SendAsync(throughService, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        // The health is plain HTTP on its own port; the webhook is not served there.
        using (HttpResponseMessage healthz = await new HttpClient().GetAsync($"http://localhost:{health}/healthz", Ct))
        {
            Assert.Equal(HttpStatusCode.OK, healthz.StatusCode);
        }

        // The kubelet swaps the Secret's files: the next handshake shows the new certificate, no restart.
        volume.Write(Tls(authority.Issue(request, now.AddMinutes(1)), authority));
        for (int i = 0; i < 200 && seen == first; i++)
        {
            await Task.Delay(25, Ct);
            Assert.Equal(HttpStatusCode.OK, await PostAsync());
        }
        Assert.NotEqual(first, seen);
    }

    // The pod said it was ready, every handshake was cut, and nothing in the log said why.
    [Fact]
    public async Task Without_a_certificate_that_opens_the_pod_is_not_ready_says_why_and_serves_as_soon_as_it_has_one()
    {
        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        using CertificateAuthority authority = CertificateAuthority.Create("CN=webhooks test CA", TimeSpan.FromDays(1), now);
        var request = new LeafRequest("CN=localhost") { DnsNames = ["localhost"] };
        PemPair leaf = authority.Issue(request, now);
        PemPair another = authority.Issue(request, now);
        using var volume = new FakeSecretVolume(Tls(new PemPair(leaf.CertificatePem, another.KeyPem), authority));
        int port = FreePort();
        int health = FreePort();
        var log = new Lines();

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(log);
        builder.WebHost.UseOperatorCertificate(volume.Directory, port, health);
        builder.Services.AddSingleton(_server.CreateClient());
        builder.Services.AddOperator(o => o.FieldManager("things-operator")).AddValidatingWebhook(_ => Validator);
        _app = builder.Build();
        _app.MapOperatorEndpoints(healthPort: health, webhookPort: port);
        await _app.StartAsync(Ct);
        using var client = new HttpClient();
        async Task<(HttpStatusCode Status, string Text)> GetAsync(string path)
        {
            using HttpResponseMessage response = await client.GetAsync($"http://localhost:{health}{path}", Ct);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
        }

        (HttpStatusCode status, string text) = await GetAsync("/readyz");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Contains("serving-certificate: Unhealthy", text, StringComparison.Ordinal);
        await GetAsync("/readyz");
        // Said once, not at each probe; and the liveness holds: a restart would not bring the certificate.
        Assert.Single(log.Messages, m => m.Contains(volume.Directory, StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("/healthz")).Status);

        volume.Write(Tls(leaf, authority));
        (status, text) = await GetAsync("/readyz");
        Assert.Contains("serving-certificate: Healthy", text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, status);
    }

    private sealed class Lines : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Messages.Enqueue(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }
}

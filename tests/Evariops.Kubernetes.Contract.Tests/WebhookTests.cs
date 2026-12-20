using System.Net;
using System.Net.Sockets;
using System.Text;
using Evariops.Kubernetes.Admission;
using Evariops.Kubernetes.Certificates;
using Evariops.Kubernetes.Hosting;
using Evariops.Kubernetes.Manifests;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;

namespace Evariops.Kubernetes.Contract.Tests;

/// <summary>
/// The webhooks of the host called by each real API server, in TLS (PLAN L7, T3): the configurations the
/// <c>generate</c> verb writes are accepted as they are, only their Service changed into a URL (no cluster DNS here);
/// a validation refuses with its message, a mutation's patch is applied, an update carries the old object.
/// </summary>
public sealed class WebhookTests(ApiServers servers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Versions() => new(ApiServers.Versions);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static AdmissionValidator<Widget> Validator => static (request, _) =>
    {
        int size = request.Object!.Spec?.Size ?? 0;
        if (size > 100)
        {
            return new(AdmissionVerdict.Deny($"size {size} is over 100"));
        }
        if (request.Operation == AdmissionOperation.Update && size < (request.OldObject!.Spec?.Size ?? 0))
        {
            return new(AdmissionVerdict.Deny($"size cannot shrink from {request.OldObject.Spec!.Size} to {size}", 422));
        }
        return new(AdmissionVerdict.Allow());
    };

    private static AdmissionMutator<Widget> Mutator => static (_, widget, _) =>
    {
        widget.Spec ??= new WidgetSpec();
        widget.Spec.Replicas ??= 1;
        return new(AdmissionVerdict.Allow());
    };

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Versions))]
    public async Task The_api_server_calls_the_generated_webhooks_in_tls(string version)
    {
        RealServer server = servers[version];
        string ns = "wh-" + Guid.NewGuid().ToString("N")[..10];
        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        using CertificateAuthority authority = CertificateAuthority.Create("CN=contract webhooks CA", TimeSpan.FromDays(1), now);
        PemPair leaf = authority.Issue(new LeafRequest("CN=127.0.0.1") { IpAddresses = [IPAddress.Loopback], DnsNames = ["localhost"] }, now);
        using var volume = new FakeSecretVolume(new Dictionary<string, byte[]>
        {
            ["tls.crt"] = Encoding.UTF8.GetBytes(leaf.CertificatePem),
            ["tls.key"] = Encoding.UTF8.GetBytes(leaf.KeyPem),
        });
        int port = FreePort();
        int health = FreePort();
        string generated = Path.Combine(Path.GetTempPath(), "evk-" + ns);

        // No appsettings.json watched: the inotify instances are few, and the suite runs servers in parallel.
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = ["--hostBuilder:reloadConfigOnChange=false"] });
        builder.Logging.ClearProviders();
        builder.WebHost.UseOperatorCertificate(volume.Directory, port, health);
        builder.Services.AddKubernetes(_ => server.Options);
        builder.Services.AddOperator(o => o.FieldManager("contract-webhooks")
                .Manifests("registry.example.com/contract-webhooks:0.1.0", ns, m => m with { ClusterWide = false, CaBundle = authority.Pem.CertificatePem }))
            .AddValidatingWebhook(_ => Validator)
            .AddMutatingWebhook(_ => Mutator);
        await using WebApplication app = builder.Build();
        app.MapOperatorEndpoints(health, port);

        using var api = new KubernetesApi(server.Options);
        await api.CreateAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = ns } }, cancellationToken: Ct);
        Assert.Equal(0, await app.RunOperatorAsync(["generate", generated]));
        string webhooks = await File.ReadAllTextAsync(Path.Combine(generated, "manifests", "webhooks.yaml"), Ct);
        Directory.Delete(generated, recursive: true);
        V1ValidatingWebhookConfiguration validating = YamlManifests.Read<V1ValidatingWebhookConfiguration>(webhooks).Single(d => d.Kind == "ValidatingWebhookConfiguration");
        V1MutatingWebhookConfiguration mutating = YamlManifests.Read<V1MutatingWebhookConfiguration>(webhooks).Single(d => d.Kind == "MutatingWebhookConfiguration");
        foreach (Admissionregistrationv1WebhookClientConfig client in validating.Webhooks!.Select(w => w.ClientConfig!).Concat(mutating.Webhooks!.Select(w => w.ClientConfig!)))
        {
            client.Url = $"https://127.0.0.1:{port}{client.Service!.Path}";
            client.Service = null;
        }

        await app.StartAsync(Ct);
        try
        {
            await api.CreateAsync(validating, cancellationToken: Ct);
            await api.CreateAsync(mutating, cancellationToken: Ct);

            // The API server reads the configurations from its own informer: the first creations may pass unseen.
            KubernetesApiException? refused = null;
            for (int i = 0; i < 100 && refused is null; i++)
            {
                try
                {
                    await api.CreateAsync(new Widget { Metadata = new V1ObjectMeta { Name = "big-" + i, Namespace = ns }, Spec = new WidgetSpec { Size = 1000 } }, cancellationToken: Ct);
                    await Task.Delay(100, Ct);
                }
                catch (KubernetesApiException e) when (e.StatusCode == HttpStatusCode.Forbidden)
                {
                    refused = e;
                }
            }
            Assert.NotNull(refused);
            Assert.Contains("size 1000 is over 100", refused.Message, StringComparison.Ordinal);

            Widget? mutated = null;
            for (int i = 0; i < 100 && mutated?.Spec?.Replicas is null; i++)
            {
                mutated = await api.CreateAsync(new Widget { Metadata = new V1ObjectMeta { Name = "small-" + i, Namespace = ns }, Spec = new WidgetSpec { Size = 5 } }, cancellationToken: Ct);
                if (mutated.Spec?.Replicas is null)
                {
                    await Task.Delay(100, Ct);
                }
            }
            Assert.Equal((5, 1), (mutated!.Spec!.Size, mutated.Spec.Replicas));

            // An update: the old object comes with the review.
            mutated.Spec.Size = 3;
            KubernetesApiException shrink = await Assert.ThrowsAsync<KubernetesApiException>(async () => await api.ReplaceAsync(mutated, cancellationToken: Ct));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, shrink.StatusCode);
            Assert.Contains("size cannot shrink from 5 to 3", shrink.Message, StringComparison.Ordinal);
            mutated.Spec.Size = 8;
            Assert.Equal(8, (await api.ReplaceAsync(mutated, cancellationToken: Ct)).Spec!.Size);
        }
        finally
        {
            // Never a failing webhook left behind, even for this namespace alone.
            await api.DeleteAsync<V1ValidatingWebhookConfiguration>(null, validating.Metadata!.Name!, cancellationToken: CancellationToken.None);
            await api.DeleteAsync<V1MutatingWebhookConfiguration>(null, mutating.Metadata!.Name!, cancellationToken: CancellationToken.None);
            await app.StopAsync(CancellationToken.None);
        }
    }
}

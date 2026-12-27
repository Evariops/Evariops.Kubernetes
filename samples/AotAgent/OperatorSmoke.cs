using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Evariops.Kubernetes;
using Evariops.Kubernetes.Certificates;
using Evariops.Kubernetes.Manifests;
using Evariops.Kubernetes.Models;

namespace AotAgent;

/// <summary>A greeting as the smoke test sees it: its spec and status left as JSON.</summary>
[KubernetesResource(Group = "samples.evariops.io", Version = "v1", Plural = "greetings")]
public sealed partial class Greeting : CustomResource<RawJson, RawJson>;

/// <summary>
/// samples/AotOperator, published in Native AOT, run against a real API server (PLAN L7, end criterion): its manifests
/// generated, its readiness, its CRD installed when it leads, its webhooks called in TLS by the API server, its
/// reconcile (a ConfigMap and a status), its lease, its drain, and its stop on SIGTERM.
/// </summary>
internal static class OperatorSmoke
{
    private const string PodUid = "0f8fad5b-d9cb-469f-a165-70867728950e";

    public static async Task<int> RunAsync(KubernetesApi api, string kubeconfig, string context, string binary, CancellationToken ct)
    {
        long started = Stopwatch.GetTimestamp();
        string ns = "greetings-" + Guid.NewGuid().ToString("N")[..8];
        string work = Directory.CreateTempSubdirectory("evk-operator-smoke-").FullName;
        int health = FreePort();
        int webhooks = FreePort();
        Process? process = null;
        var log = new StringBuilder();
        V1ValidatingWebhookConfiguration? validating = null;
        V1MutatingWebhookConfiguration? mutating = null;
        try
        {
            // 1. generate, offline: no kubeconfig given.
            (int generated, string generateOutput) = await RunToEndAsync(binary, ["generate", Path.Combine(work, "out")], [], ct);
            Expect(generated == 0, $"generate exited {generated}: {generateOutput}");
            string manifests = Path.Combine(work, "out", "manifests");
            foreach (string file in (string[])["crds/greetings.samples.evariops.io.yaml", "rbac.yaml", "deployment.yaml", "webhooks.yaml", "certificates.yaml", "apf.yaml"])
            {
                Expect(File.Exists(Path.Combine(manifests, file)), $"generate wrote no {file}");
            }

            // 2. Its serving certificate, from a CA of the test's own.
            DateTimeOffset now = TimeProvider.System.GetUtcNow();
            using CertificateAuthority authority = CertificateAuthority.Create("CN=greetings smoke CA", TimeSpan.FromDays(1), now);
            PemPair leaf = authority.Issue(new LeafRequest("CN=127.0.0.1") { IpAddresses = [IPAddress.Loopback], DnsNames = ["localhost"] }, now);
            string certificates = Directory.CreateDirectory(Path.Combine(work, "certs")).FullName;
            await File.WriteAllTextAsync(Path.Combine(certificates, "tls.crt"), leaf.CertificatePem, ct);
            await File.WriteAllTextAsync(Path.Combine(certificates, "tls.key"), leaf.KeyPem, ct);

            // 3. The operator, in its own process, as in a pod.
            await api.CreateAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = ns } }, cancellationToken: ct);
            process = Start(binary, [], new Dictionary<string, string>
            {
                ["KUBECONFIG"] = kubeconfig, ["KUBE_CONTEXT"] = context, ["HEALTH_PORT"] = Text(health), ["WEBHOOK_PORT"] = Text(webhooks),
                ["WEBHOOK_CERT_DIR"] = certificates, ["LEASE_NAMESPACE"] = ns, ["POD_NAME"] = "greetings-0", ["POD_NAMESPACE"] = ns,
                ["POD_UID"] = PodUid,
            }, log);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            long ready = await WaitAsync(async () => (await TryGetAsync(http, $"http://127.0.0.1:{health}/readyz", ct)) == HttpStatusCode.OK, "the readiness", log, ct);

            // 4. The webhooks the operator declared, as generated, called by URL (no cluster DNS here) and limited to the
            // test's namespace.
            string yaml = await File.ReadAllTextAsync(Path.Combine(manifests, "webhooks.yaml"), ct);
            validating = YamlManifests.Read<V1ValidatingWebhookConfiguration>(yaml).Single(d => d.Kind == "ValidatingWebhookConfiguration");
            mutating = YamlManifests.Read<V1MutatingWebhookConfiguration>(yaml).Single(d => d.Kind == "MutatingWebhookConfiguration");
            var selector = new V1LabelSelector { MatchLabels = new Dictionary<string, string> { ["kubernetes.io/metadata.name"] = ns } };
            byte[] ca = Encoding.UTF8.GetBytes(authority.Pem.CertificatePem);
            foreach (V1ValidatingWebhook webhook in validating.Webhooks!)
            {
                webhook.ClientConfig = new Admissionregistrationv1WebhookClientConfig { Url = $"https://127.0.0.1:{webhooks}{webhook.ClientConfig!.Service!.Path}", CaBundle = ca };
                webhook.NamespaceSelector = selector;
            }
            foreach (V1MutatingWebhook webhook in mutating.Webhooks!)
            {
                webhook.ClientConfig = new Admissionregistrationv1WebhookClientConfig { Url = $"https://127.0.0.1:{webhooks}{webhook.ClientConfig!.Service!.Path}", CaBundle = ca };
                webhook.NamespaceSelector = selector;
            }
            validating.Metadata!.Name += "-" + ns;
            mutating.Metadata!.Name += "-" + ns;
            await api.CreateAsync(validating, cancellationToken: ct);
            await api.CreateAsync(mutating, cancellationToken: ct);

            // 5. A greeting that shouts is refused by the validating webhook; the API server sees the configuration soon.
            string? refusal = null;
            for (int i = 0; i < 100 && refusal is null; i++)
            {
                try
                {
                    await api.CreateAsync(NewGreeting(ns, "loud-" + Text(i), """{"message":"hello!"}"""), cancellationToken: ct);
                    await Task.Delay(100, ct);
                }
                catch (KubernetesApiException e) when (e.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    refusal = e.Message;
                }
            }
            Expect(refusal?.Contains("does not shout", StringComparison.Ordinal) == true, $"no refusal from the validating webhook: {refusal}");

            // 6. The mutating webhook says once; the controller writes the ConfigMap and the status.
            Greeting? greeting = null;
            for (int i = 0; i < 100 && greeting?.Spec?.ToString().Contains("\"times\":1", StringComparison.Ordinal) != true; i++)
            {
                greeting = await api.CreateAsync(NewGreeting(ns, "quiet-" + Text(i), """{"message":"hello"}"""), cancellationToken: ct);
            }
            string name = greeting!.Metadata!.Name!;
            Expect(greeting.Spec!.ToString().Contains("\"times\":1", StringComparison.Ordinal), "the mutating webhook did not default times");
            long reconciled = await WaitAsync(async () =>
                (await api.GetAsync<V1ConfigMap>(ns, name, ct))?.Data?.GetValueOrDefault("greeting") == "hello"
                && (await api.GetAsync<Greeting>(ns, name, ct))?.Status?.ToString().Contains("\"phase\":\"Written\"", StringComparison.Ordinal) == true,
                "the ConfigMap and the status", log, ct);
            V1Lease? lease = await api.GetAsync<V1Lease>(ns, "greetings-operator", ct);
            // The pod's incarnation: a pod recreated under its name does not take its lease at once.
            Expect(lease?.Spec?.HolderIdentity == "greetings-0_" + PodUid, $"the lease is held by {lease?.Spec?.HolderIdentity ?? "nobody"}");

            // 7. The preStop hook's verb, then SIGTERM.
            (int drained, string drainOutput) = await RunToEndAsync(binary, ["drain", $"http://127.0.0.1:{health}/prestop"], [], ct);
            Expect(drained == 0 && drainOutput.Contains("drained", StringComparison.Ordinal), $"drain exited {drained}: {drainOutput}");
            Expect(await TryGetAsync(http, $"http://127.0.0.1:{health}/readyz", ct) == HttpStatusCode.ServiceUnavailable, "the readiness did not fall with the drain");
            long stopping = Stopwatch.GetTimestamp();
            await SignalAsync(process.Id, "TERM", ct);
            using (var exit = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                exit.CancelAfter(TimeSpan.FromSeconds(30));
                await process.WaitForExitAsync(exit.Token);
            }
            Expect(process.ExitCode == 0, $"the operator exited {process.ExitCode} on SIGTERM");

            Console.WriteLine($"operator smoke: ready after {ready} ms, webhooks and reconcile after {reconciled} ms, drained, stopped {Stopwatch.GetElapsedTime(stopping).TotalMilliseconds:0} ms after SIGTERM, {Stopwatch.GetElapsedTime(started).TotalSeconds:0.0} s in all");
            return 0;
        }
        catch (Exception exception) when (exception is SmokeException or KubernetesApiException or OperationCanceledException or InvalidOperationException)
        {
            Console.WriteLine($"operator smoke FAILED: {exception.Message}");
            Console.WriteLine("--- operator log ---");
            Console.WriteLine(log.ToString());
            return 1;
        }
        finally
        {
            if (process is { HasExited: false })
            {
                process.Kill();
            }
            process?.Dispose();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            if (validating?.Metadata?.Name is { } validatingName)
            {
                await api.DeleteAsync<V1ValidatingWebhookConfiguration>(null, validatingName, cancellationToken: cleanup.Token);
            }
            if (mutating?.Metadata?.Name is { } mutatingName)
            {
                await api.DeleteAsync<V1MutatingWebhookConfiguration>(null, mutatingName, cancellationToken: cleanup.Token);
            }
            Directory.Delete(work, recursive: true);
        }
    }

    private sealed class SmokeException(string message) : Exception(message);

    private static void Expect(bool condition, string failure)
    {
        if (!condition)
        {
            throw new SmokeException(failure);
        }
    }

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static Greeting NewGreeting(string ns, string name, string spec)
        => new() { Metadata = new V1ObjectMeta { Name = name, Namespace = ns }, Spec = RawJson.Parse(spec) };

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<HttpStatusCode?> TryGetAsync(HttpClient http, string url, CancellationToken ct)
    {
        try
        {
            using HttpResponseMessage response = await http.GetAsync(new Uri(url), ct);
            return response.StatusCode;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    /// <summary>Waits up to 30 s for a condition; the milliseconds it took.</summary>
    private static async Task<long> WaitAsync(Func<Task<bool>> condition, string what, StringBuilder log, CancellationToken ct)
    {
        long started = Stopwatch.GetTimestamp();
        while (!await condition())
        {
            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(30))
            {
                throw new SmokeException($"{what}: not after 30 s");
            }
            await Task.Delay(100, ct);
        }
        return (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    private static Process Start(string binary, string[] arguments, Dictionary<string, string> environment, StringBuilder log)
    {
        var start = new ProcessStartInfo(binary) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        // Nothing of the machine's own connection: the kubeconfig given, or none.
        start.Environment.Remove("KUBECONFIG");
        start.Environment.Remove("KUBERNETES_SERVICE_HOST");
        foreach (KeyValuePair<string, string> variable in environment)
        {
            start.Environment[variable.Key] = variable.Value;
        }
        Process process = Process.Start(start)!;
        process.OutputDataReceived += (_, e) => Append(log, e.Data);
        process.ErrorDataReceived += (_, e) => Append(log, e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static void Append(StringBuilder log, string? line)
    {
        if (line is not null)
        {
            lock (log)
            {
                log.AppendLine(line);
            }
        }
    }

    private static async Task<(int ExitCode, string Output)> RunToEndAsync(string binary, string[] arguments, Dictionary<string, string> environment, CancellationToken ct)
    {
        var log = new StringBuilder();
        using Process process = Start(binary, arguments, environment, log);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(timeout.Token);
        process.WaitForExit();
        return (process.ExitCode, log.ToString());
    }

    private static async Task SignalAsync(int pid, string signal, CancellationToken ct)
    {
        using Process kill = Process.Start(new ProcessStartInfo("kill", ["-" + signal, Text(pid)]))!;
        await kill.WaitForExitAsync(ct);
    }
}

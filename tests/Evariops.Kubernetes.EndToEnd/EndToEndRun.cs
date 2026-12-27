using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Evariops.Kubernetes.Certificates;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;

namespace Evariops.Kubernetes.EndToEnd;

/// <summary>What a run is given.</summary>
/// <param name="Kubeconfig">The kubeconfig file, named explicitly.</param>
/// <param name="Context">Its context, named explicitly.</param>
/// <param name="Image">The operator's image: <c>repository:tag</c>.</param>
/// <param name="Chart">The chart samples/AotOperator generated.</param>
/// <param name="Work">Where the logs go.</param>
public sealed record EndToEndSettings(string Kubeconfig, string Context, string Image, string Chart, string Work);

/// <summary>A step that did not hold.</summary>
public sealed class EndToEndException(string message) : Exception(message);

/// <summary>
/// samples/AotOperator on a real cluster (T4b, PLAN §6.2), in a namespace of its own. Every object it creates outside
/// that namespace is named here and deleted at the end: the CRD <c>greetings.samples.evariops.io</c>, the ClusterRole and
/// ClusterRoleBinding <c>greetings-operator</c>, the two webhook configurations <c>greetings-operator</c> (they match
/// greetings only), and two CSRs of a signer of the test's own. The cluster's CA signs nothing.
/// </summary>
public sealed class EndToEndRun(KubernetesApi api, EndToEndSettings settings)
{
    private const string Operator = "greetings-operator";
    private const string Crd = "greetings.samples.evariops.io";
    private const string Release = "greetings";
    private const string PullSecret = "ghcr-credentials";
    // Where the pull secret of the organisation's images is on the cluster (spdk-operator's): copied, data only.
    private const string PullSecretNamespace = "spdk-operator-controlplane";
    private const string Busybox = "docker.io/library/busybox:1.37.0@sha256:5b0da975d434fb4475a57a353c505122dffbe8b066b7414a3a4391e20bc41028";
    private const string Selector = "app.kubernetes.io/name=" + Operator;

    private readonly string _namespace = "evk-e2e-" + Guid.NewGuid().ToString("N")[..8];
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromMinutes(30));
    private readonly List<string> _requests = [];
    private bool _created;

    private CancellationToken Ct => _timeout.Token;

    /// <summary>Runs every step, then deletes what it made unless told to keep it.</summary>
    /// <param name="keep">Leave the namespace and the cluster's objects for a look.</param>
    /// <returns>0 when every step held.</returns>
    public async Task<int> RunAsync(bool keep)
    {
        long started = Stopwatch.GetTimestamp();
        int status = 0;
        try
        {
            await StepAsync("preflight: none of the cluster's objects the run makes exists", PreflightAsync);
            await StepAsync($"install: namespace {_namespace}, pull secret, chart", InstallAsync);
            await StepAsync("webhooks: a shout refused, a greeting said once", WebhooksAsync);
            await StepAsync("entity model: a ConfigMap and a status, by the leader", ReconcileAsync);
            await StepAsync("Observe → Decide → Act: the namespace's roster", RosterAsync);
            await StepAsync("rollout with drain: every admission answered", RolloutAsync);
            await StepAsync("certificate rotation: cert-manager renews, every admission answered", RotationAsync);
            await StepAsync("CSR: a signer of the test's own, approved and signed", CertificateRequestAsync);
            await StepAsync("leader frozen (SIGSTOP): another leads, the old one stops when it wakes", FreezeAsync);
            Console.WriteLine($"PASSED in {Stopwatch.GetElapsedTime(started).TotalSeconds:0} s");
        }
        catch (Exception e) when (e is EndToEndException or KubernetesException or OperationCanceledException or InvalidOperationException or IOException)
        {
            Console.WriteLine($"FAILED: {e.Message}");
            status = 1;
            await SaveLogsAsync();
        }
        finally
        {
            if (keep)
            {
                Console.WriteLine($"kept: namespace {_namespace}, CRD {Crd}, ClusterRole/ClusterRoleBinding and webhook configurations {Operator}");
            }
            else
            {
                status = await CleanupAsync() ? status : 1;
            }
            _timeout.Dispose();
        }
        return status;
    }

    private static async Task StepAsync(string name, Func<Task> step)
    {
        long started = Stopwatch.GetTimestamp();
        Console.WriteLine($"… {name}");
        await step();
        Console.WriteLine($"✓ {name} ({Stopwatch.GetElapsedTime(started).TotalSeconds:0.0} s)");
    }

    // ---- The steps. ----

    private async Task PreflightAsync()
    {
        // A previous run's leftovers, or someone else's: never overwritten, never deleted by this run.
        await AbsentAsync<V1CustomResourceDefinition>(Crd);
        await AbsentAsync<V1ClusterRole>(Operator);
        await AbsentAsync<V1ClusterRoleBinding>(Operator);
        await AbsentAsync<V1ValidatingWebhookConfiguration>(Operator);
        await AbsentAsync<V1MutatingWebhookConfiguration>(Operator);
        if (await api.GetAsync<V1Secret>(PullSecretNamespace, PullSecret, Ct) is null)
        {
            throw new EndToEndException($"no pull secret {PullSecretNamespace}/{PullSecret} to copy");
        }
    }

    private async Task AbsentAsync<T>(string name) where T : class, IKubernetesResource<T>
    {
        if (await api.GetAsync<T>(null, name, Ct) is not null)
        {
            throw new EndToEndException($"{T.Descriptor.Kind} {name} exists already: another run, or a run's leftovers to delete by hand");
        }
    }

    private async Task InstallAsync()
    {
        await api.CreateAsync(new V1Namespace
        {
            Metadata = new V1ObjectMeta { Name = _namespace, Labels = new Dictionary<string, string> { ["evariops.io/end-to-end"] = "true" } },
        }, cancellationToken: Ct);
        _created = true;
        V1Secret source = (await api.GetAsync<V1Secret>(PullSecretNamespace, PullSecret, Ct))!;
        await api.CreateAsync(new V1Secret
        {
            Metadata = new V1ObjectMeta { Name = PullSecret, Namespace = _namespace },
            Type = source.Type,
            Data = source.Data,
        }, cancellationToken: Ct);

        int colon = settings.Image.LastIndexOf(':');
        await HelmAsync("upgrade", "--install", Release, settings.Chart, "--namespace", _namespace,
            "--set", "image.repository=" + settings.Image[..colon], "--set", "image.tag=" + settings.Image[(colon + 1)..],
            "--set", "imagePullSecrets[0].name=" + PullSecret, "--wait", "--timeout", "5m");
        await RolloutDoneAsync(TimeSpan.FromMinutes(3));
        await UntilAsync("a leader", TimeSpan.FromMinutes(1), async () => await LeaderAsync() is not null);
    }

    private async Task WebhooksAsync()
    {
        // cert-manager injects the CA into the configurations shortly after the install: until then, the API server
        // cannot call them.
        Greeting? said = null;
        string? last = null;
        try
        {
            await UntilAsync("the webhooks to answer", TimeSpan.FromMinutes(2), async () =>
            {
                try
                {
                    said = await api.CreateAsync(NewGreeting("probe", "hello"), new WriteOptions { DryRun = true }, Ct);
                    return true;
                }
                catch (KubernetesApiException e) when (e.StatusCode == HttpStatusCode.InternalServerError)
                {
                    last = e.Message;
                    return false;
                }
            });
        }
        catch (EndToEndException e)
        {
            throw new EndToEndException($"{e.Message}; the API server said: {last}");
        }
        Expect(said?.Spec?.Times == 1, "the mutating webhook did not say the greeting once");
        try
        {
            await api.CreateAsync(NewGreeting("loud", "hello!"), new WriteOptions { DryRun = true }, Ct);
            throw new EndToEndException("a shout was admitted");
        }
        catch (KubernetesApiException e) when (e.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            Expect(e.Message.Contains("does not shout", StringComparison.Ordinal), $"the refusal says {e.Message}");
        }
    }

    private async Task ReconcileAsync()
    {
        await api.CreateAsync(NewGreeting("hello", "hello"), cancellationToken: Ct);
        await WrittenAsync("hello", "hello", 1);
    }

    private async Task RosterAsync()
    {
        await api.CreateAsync(NewGreeting("roster-a", "hi"), cancellationToken: Ct);
        await api.CreateAsync(NewGreeting("roster-b", "hi"), cancellationToken: Ct);
        await RosterIsAsync("hello,roster-a,roster-b");
        await api.DeleteAsync<Greeting>(_namespace, "roster-a", cancellationToken: Ct);
        await RosterIsAsync("hello,roster-b");
    }

    private async Task RosterIsAsync(string names)
        => await UntilAsync($"the roster to name {names}", TimeSpan.FromMinutes(1), async () =>
            (await api.GetAsync<V1ConfigMap>(_namespace, "greetings-roster", Ct))?.Data?.GetValueOrDefault("names") == names);

    // A rolling restart: each old pod's preStop drains it (its readiness falls, the endpoints follow, it stops), and the
    // API server's calls to the webhooks find a pod that answers all along. The restart is the change the freeze needs: the
    // pod shares its process namespace, so that the operator is not its PID 1, which a signal from within ignores; and its
    // liveness waits two minutes instead of thirty seconds, so that the kubelet does not kill the frozen leader before it
    // wakes (it does otherwise: exit code 137, the other ending of a hung leader).
    private async Task RolloutAsync()
    {
        string before = (await LeaderAsync())!;
        await using var prober = AdmissionProber.Start(api, _namespace);
        await api.PatchAsync<V1Deployment>(_namespace, Operator, KubernetesPatch.FromJson(PatchType.StrategicMerge,
            """{"spec":{"template":{"spec":{"shareProcessNamespace":true,"containers":[{"name":"greetings-operator","livenessProbe":{"failureThreshold":12}}]}}}}"""),
            cancellationToken: Ct);
        await RolloutDoneAsync(TimeSpan.FromMinutes(4));
        await UntilAsync("a leader among the new pods", TimeSpan.FromMinutes(1), async () =>
            await LeaderAsync() is { } now && now != before && (await PodsAsync()).Exists(p => p.Metadata!.Name == now));
        await Task.Delay(TimeSpan.FromSeconds(10), Ct);
        AdmissionProber.Result result = await prober.StopAsync();
        Console.WriteLine($"  {result}");
        Expect(result.Failed == 0, $"admissions failed during the rollout: {result}");
        await api.CreateAsync(NewGreeting("after-rollout", "hello"), cancellationToken: Ct);
        await WrittenAsync("after-rollout", "hello", 1);
    }

    // cert-manager issues a new serving certificate from the same CA (the chart's CA outlives its leaves), the kubelet
    // swaps the Secret's files in the pods, and the operator reads them at the next handshake: the API server, which trusts
    // the CA, keeps calling the webhooks. What is served cannot be seen from outside the cluster (the API server's proxy
    // does not check a pod's certificate): the step holds the Secret's rotation, the CA unchanged, and no failed admission
    // over the kubelet's sync of the volume.
    private async Task RotationAsync()
    {
        V1Deployment deployment = (await api.GetAsync<V1Deployment>(_namespace, Operator, Ct))!;
        string secretName = deployment.Spec!.Template!.Spec!.Volumes!.Find(v => v.Name == "webhook-certs")!.Secret!.SecretName!;
        V1Secret before = (await api.GetAsync<V1Secret>(_namespace, secretName, Ct))!;
        string serialBefore = Serial(before);
        byte[] caBefore = before.Data!["ca.crt"];
        await using var prober = AdmissionProber.Start(api, _namespace);
        // What `cmctl renew` does: the Issuing condition, on the status.
        using (HttpResponseMessage response = await api.SendAsync(HttpMethod.Patch,
            $"/apis/cert-manager.io/v1/namespaces/{_namespace}/certificates/{Operator}-webhooks/status",
            JsonPatch("""[{"op":"add","path":"/status/conditions/-","value":{"type":"Issuing","status":"True","reason":"ManuallyTriggered","message":"Certificate re-issuance manually triggered by the end-to-end tests"}}]"""),
            Ct))
        {
            Expect(response.IsSuccessStatusCode, $"the renewal was refused: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        }
        string serialAfter = serialBefore;
        await UntilAsync("a new serving certificate in the Secret", TimeSpan.FromMinutes(2), async () =>
        {
            V1Secret now = (await api.GetAsync<V1Secret>(_namespace, secretName, Ct))!;
            serialAfter = Serial(now);
            Expect(now.Data!["ca.crt"].AsSpan().SequenceEqual(caBefore), "the CA changed with its leaf");
            return serialAfter != serialBefore;
        });
        // The kubelet syncs a Secret volume within its sync period and the cache's TTL: about a minute, and up to two.
        await Task.Delay(TimeSpan.FromSeconds(120), Ct);
        AdmissionProber.Result result = await prober.StopAsync();
        Console.WriteLine($"  serial {serialBefore} → {serialAfter}; {result}");
        Expect(result.Failed == 0, $"admissions failed during the rotation: {result}");
    }

    private static string Serial(V1Secret secret)
    {
        using X509Certificate2 certificate = X509Certificate2.CreateFromPem(Encoding.UTF8.GetString(secret.Data!["tls.crt"]));
        return certificate.SerialNumber;
    }

    private async Task CertificateRequestAsync()
    {
        string signerName = "e2e.evariops.io/" + _namespace;
        string subject = "CN=agent-" + _namespace;
        using CertificateAuthority authority = CertificateAuthority.Create("CN=end-to-end agents", TimeSpan.FromDays(1), TimeProvider.System.GetUtcNow());
        await using ResourceInformer<V1CertificateSigningRequest> requests = api.Informer<V1CertificateSigningRequest>();
        await requests.WaitForSyncAsync(Ct);
        var signer = new CertificateSigner(api, requests, new CertificateSignerOptions
        {
            SignerName = signerName,
            SubjectOf = _ => subject,
            NamesOf = static _ => ["agent.e2e.svc"],
            Authority = _ => new(authority),
            FieldManager = "evariops-e2e",
        }, new ReconcilerOptions { DampingBurst = 0 });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task signing = signer.RunAsync(stop.Token);
        try
        {
            var options = new CertificateRequesterOptions
            {
                SignerName = signerName,
                Name = "agent-" + _namespace,
                Subject = subject,
                DnsNames = ["agent.e2e.svc"],
                Lifetime = TimeSpan.FromHours(1),
            };
            _requests.Add(options.Name);
            using var requester = new CertificateRequester(api, options);
            using X509Certificate2 issued = await requester.RequestAsync(Ct);
            Expect(issued.Subject == subject && issued.HasPrivateKey && authority.Issued(issued, TimeProvider.System.GetUtcNow()),
                "the certificate is not the test authority's, for its subject, with its key");
            V1CertificateSigningRequest stored = (await api.GetAsync<V1CertificateSigningRequest>(null, options.Name, Ct))!;
            Expect(CertificateSigningRequests.Condition(stored, "Approved")?.Reason == "Verified", "not approved through /approval");

            _requests.Add("greedy-" + _namespace);
            using var greedy = new CertificateRequester(api, options with { Name = "greedy-" + _namespace, DnsNames = ["kubernetes.default.svc"] });
            try
            {
                using X509Certificate2 _ = await greedy.RequestAsync(Ct);
                throw new EndToEndException("a certificate for kubernetes.default.svc was signed");
            }
            catch (CertificateRequestRefusedException refused)
            {
                Expect(refused.Message.Contains("is not the requestor's", StringComparison.Ordinal), $"the denial says {refused.Message}");
            }
        }
        finally
        {
            await stop.CancelAsync();
            await signing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // The leader stopped by SIGSTOP from an ephemeral container of its pod (same user, so no capability), for longer than
    // its lease: another pod leads and reconciles; the old one, woken, finds its lease taken and stops (exit code 3), and
    // its container restarts as a follower.
    private async Task FreezeAsync()
    {
        string leader = (await LeaderAsync())!;
        V1Pod pod = (await api.GetAsync<V1Pod>(_namespace, leader, Ct))!;
        int restarts = pod.Status?.ContainerStatuses?.Find(c => c.Name == Operator)?.RestartCount ?? 0;
        pod.Spec!.EphemeralContainers = [new V1EphemeralContainer
        {
            Name = "freeze",
            Image = Busybox,
            TargetContainerName = Operator,
            Command = ["sh", "-c", "pid=$(pidof AotOperator) && kill -STOP $pid && sleep 60 && kill -CONT $pid"],
            SecurityContext = new V1SecurityContext
            {
                RunAsUser = 1654,
                RunAsNonRoot = true,
                AllowPrivilegeEscalation = false,
                Capabilities = new V1Capabilities { Drop = ["ALL"] },
                SeccompProfile = new V1SeccompProfile { Type = "RuntimeDefault" },
            },
        }];
        long frozen = Stopwatch.GetTimestamp();
        await api.ReplaceSubresourceAsync(pod, "ephemeralcontainers", cancellationToken: Ct);
        string? next = null;
        await UntilAsync("another leader", TimeSpan.FromSeconds(60), async () => (next = await LeaderAsync()) is { } now && now != leader);
        Console.WriteLine($"  {next} leads {Stopwatch.GetElapsedTime(frozen).TotalSeconds:0.0} s after {leader} was frozen");
        // The frozen pod stays an endpoint of the webhooks' Service until its readiness fails, and the API server keeps its
        // connection to it: an admission may wait out its 10 s there. What this step holds is the new leader reconciling;
        // the admissions lost on the way are counted, not failed on.
        int lost = 0;
        long creating = Stopwatch.GetTimestamp();
        await UntilAsync("a greeting admitted during the freeze", TimeSpan.FromSeconds(90), async () =>
        {
            try
            {
                await api.CreateAsync(NewGreeting("during-freeze", "hello"), cancellationToken: Ct);
                return true;
            }
            catch (KubernetesApiException e) when (e.StatusCode == HttpStatusCode.InternalServerError)
            {
                lost++;
                return false;
            }
        });
        Console.WriteLine($"  admitted after {Stopwatch.GetElapsedTime(creating).TotalSeconds:0.0} s, {lost} admission(s) lost to the frozen pod");
        await WrittenAsync("during-freeze", "hello", 1);
        int exitCode = -1;
        await UntilAsync($"{leader} to stop once woken", TimeSpan.FromSeconds(150), async () =>
        {
            V1ContainerStatus? container = (await api.GetAsync<V1Pod>(_namespace, leader, Ct))?.Status?.ContainerStatuses?.Find(c => c.Name == Operator);
            if (container is null || container.RestartCount <= restarts)
            {
                return false;
            }
            exitCode = container.LastState?.Terminated?.ExitCode ?? -1;
            return true;
        });
        Console.WriteLine($"  {leader} stopped with exit code {exitCode}");
        Expect(exitCode == 3, $"{leader} stopped with exit code {exitCode}, not 3 (leadership lost)");
        Expect(await LeaderAsync() == next, "the leadership moved again");
        await RolloutDoneAsync(TimeSpan.FromMinutes(2));
    }

    // ---- Cleanup and diagnostics. ----

    private async Task<bool> CleanupAsync()
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        CancellationToken ct = cleanup.Token;
        bool clean = true;
        Console.WriteLine("… cleanup");
        try
        {
            foreach (string request in _requests)
            {
                await api.DeleteAsync<V1CertificateSigningRequest>(null, request, cancellationToken: ct);
            }
            if (_created)
            {
                await HelmAsync(ct, "uninstall", Release, "--namespace", _namespace, "--wait", "--timeout", "3m", "--ignore-not-found");
                await api.DeleteAsync<V1Namespace>(null, _namespace, cancellationToken: ct);
                // The chart's CRD (helm leaves crds/ behind), and with it the greetings, which were all in the namespace.
                await api.DeleteAsync<V1CustomResourceDefinition>(null, Crd, cancellationToken: ct);
                // Deleted by the uninstall; deleted again in case it failed halfway.
                await api.DeleteAsync<V1ClusterRoleBinding>(null, Operator, cancellationToken: ct);
                await api.DeleteAsync<V1ClusterRole>(null, Operator, cancellationToken: ct);
                await api.DeleteAsync<V1ValidatingWebhookConfiguration>(null, Operator, cancellationToken: ct);
                await api.DeleteAsync<V1MutatingWebhookConfiguration>(null, Operator, cancellationToken: ct);
                for (int i = 0; i < 120 && await api.GetAsync<V1Namespace>(null, _namespace, ct) is not null; i++)
                {
                    await Task.Delay(1000, ct);
                }
                clean = await api.GetAsync<V1Namespace>(null, _namespace, ct) is null
                    && await api.GetAsync<V1CustomResourceDefinition>(null, Crd, ct) is null;
            }
        }
        catch (Exception e) when (e is KubernetesException or OperationCanceledException or InvalidOperationException or IOException)
        {
            Console.WriteLine($"cleanup failed: {e.Message}");
            clean = false;
        }
        Console.WriteLine(clean
            ? "✓ cleanup: namespace, CRD, cluster roles, webhook configurations and CSRs deleted"
            : $"✗ cleanup incomplete: namespace {_namespace}, CRD {Crd}, {Operator} cluster objects, CSRs {string.Join(", ", _requests)}");
        return clean;
    }

    private async Task SaveLogsAsync()
    {
        try
        {
            using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            foreach (V1Pod pod in await PodsAsync())
            {
                string name = pod.Metadata!.Name!;
                foreach (string previous in (string[])["false", "true"])
                {
                    using HttpResponseMessage response = await api.SendAsync(HttpMethod.Get,
                        $"/api/v1/namespaces/{_namespace}/pods/{name}/log?container={Operator}&previous={previous}", cancellationToken: bounded.Token);
                    if (response.IsSuccessStatusCode)
                    {
                        string file = Path.Combine(settings.Work, $"{name}{(previous == "true" ? ".previous" : "")}.log");
                        await File.WriteAllTextAsync(file, await response.Content.ReadAsStringAsync(bounded.Token), bounded.Token);
                        Console.WriteLine($"  log: {file}");
                    }
                }
            }
        }
        catch (Exception e) when (e is KubernetesException or OperationCanceledException or IOException or HttpRequestException)
        {
            Console.WriteLine($"  no logs: {e.Message}");
        }
    }

    // ---- Helpers. ----

    private Greeting NewGreeting(string name, string message) => new()
    {
        Metadata = new V1ObjectMeta { Name = name, Namespace = _namespace },
        Spec = new GreetingSpec { Message = message },
    };

    private async Task WrittenAsync(string name, string text, long generation)
        => await UntilAsync($"{name}'s ConfigMap and status", TimeSpan.FromMinutes(1), async () =>
            (await api.GetAsync<V1ConfigMap>(_namespace, name, Ct))?.Data?.GetValueOrDefault("greeting") == text
            && (await api.GetAsync<Greeting>(_namespace, name, Ct))?.Status is { Phase: "Written", ObservedGeneration: long seen } && seen >= generation);

    // The leader's pod: the lease's holder is its incarnation, `{name}_{uid}`, and a pod's name holds no '_'.
    private async Task<string?> LeaderAsync()
        => (await api.GetAsync<V1Lease>(_namespace, Operator, Ct))?.Spec?.HolderIdentity is { Length: > 0 } holder ? holder.Split('_')[0] : null;

    private async Task<List<V1Pod>> PodsAsync()
        => (await api.ListAsync<V1Pod>(_namespace, new ListOptions { LabelSelector = Selector }, cancellationToken: Ct)).Items;

    private async Task RolloutDoneAsync(TimeSpan bound)
        => await UntilAsync("the Deployment's rollout", bound, async () =>
        {
            V1Deployment deployment = (await api.GetAsync<V1Deployment>(_namespace, Operator, Ct))!;
            int wanted = deployment.Spec?.Replicas ?? 1;
            V1DeploymentStatus? s = deployment.Status;
            return s is not null && s.ObservedGeneration >= deployment.Metadata!.Generation
                && s.UpdatedReplicas == wanted && s.AvailableReplicas == wanted && s.ReadyReplicas == wanted && s.Replicas == wanted
                && (await PodsAsync()).Count == wanted;
        });

    private async Task UntilAsync(string what, TimeSpan bound, Func<Task<bool>> condition)
    {
        long started = Stopwatch.GetTimestamp();
        while (!await condition())
        {
            if (Stopwatch.GetElapsedTime(started) > bound)
            {
                throw new EndToEndException($"no {what} after {bound.TotalSeconds:0} s");
            }
            await Task.Delay(500, Ct);
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new EndToEndException(message);
        }
    }

    private static ByteArrayContent JsonPatch(string json)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json-patch+json");
        return content;
    }

    private Task HelmAsync(params string[] arguments) => HelmAsync(Ct, arguments);

    // helm, given the run's kubeconfig and context every time: never its own defaults.
    private async Task HelmAsync(CancellationToken ct, params string[] arguments)
    {
        var start = new ProcessStartInfo("helm") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        start.ArgumentList.Add("--kubeconfig");
        start.ArgumentList.Add(settings.Kubeconfig);
        start.ArgumentList.Add("--kube-context");
        start.ArgumentList.Add(settings.Context);
        using Process process = Process.Start(start) ?? throw new EndToEndException("helm did not start");
        Task<string> output = process.StandardOutput.ReadToEndAsync(ct);
        Task<string> error = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
        {
            throw new EndToEndException($"helm {arguments[0]} exited {process.ExitCode.ToString(CultureInfo.InvariantCulture)}: {await error}{await output}");
        }
    }
}

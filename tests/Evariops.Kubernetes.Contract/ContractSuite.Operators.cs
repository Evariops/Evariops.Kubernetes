using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;

namespace Evariops.Kubernetes.Contract;

/// <summary>The operator engine's cases (PLAN L4): what it writes must pass the real API servers' validation.</summary>
public static partial class ContractSuite
{
    private const string EventController = "contract.evariops.io/operator";

    private static async Task<Eventsv1Event> SingleEventAsync(ContractContext c, string ns, string regarding)
    {
        KubernetesList<Eventsv1Event> events = await c.Api.ListAsync<Eventsv1Event>(ns, cancellationToken: c.CancellationToken);
        Eventsv1Event[] found = [.. events.Items.Where(e => e.Regarding?.Name == regarding && e.ReportingController == EventController)];
        Check.Equal(1, found.Length, $"the Events about {regarding}");
        return found[0];
    }

    private static async Task EventsCase(ContractContext c)
    {
        Widget widget = await c.Api.CreateAsync(NewWidget(c, "events"), cancellationToken: c.CancellationToken);
        var recorder = new EventRecorder(c.Api, new EventRecorderOptions { ReportingController = EventController, ReportingInstance = "contract-0" });

        recorder.Warning(widget, "FailoverFailed", "the replica did not answer");
        await recorder.FlushAsync(c.CancellationToken);
        Eventsv1Event created = await SingleEventAsync(c, c.Namespace, "events");
        Check.Equal("Warning", created.Type, "the type");
        Check.Equal(widget.Metadata!.Uid, created.Regarding!.Uid, "the object's uid");
        Check.Equal("Widget", created.Regarding.Kind, "the object's kind");
        Check.True(created.Series is null, "no series for a first occurrence");

        // Repeated: the series, which the API server checks is at least 2.
        recorder.Warning(widget, "FailoverFailed", "the replica did not answer");
        recorder.Warning(widget, "FailoverFailed", "the replica did not answer");
        await recorder.FlushAsync(c.CancellationToken);
        Check.Equal(3, (await SingleEventAsync(c, c.Namespace, "events")).Series?.Count, "the series' count");

        // Another note: the note of an events.k8s.io/v1 Event cannot be updated, the Event is replaced.
        recorder.Warning(widget, "FailoverFailed", "the replica refused the promotion");
        await recorder.FlushAsync(c.CancellationToken);
        Eventsv1Event replaced = await SingleEventAsync(c, c.Namespace, "events");
        Check.Equal("the replica refused the promotion", replaced.Note, "the note replaced");
        Check.True(replaced.Series is null, "the replacement starts its own count");

        // Another process of the controller continues the stored Event.
        var next = new EventRecorder(c.Api, new EventRecorderOptions { ReportingController = EventController, ReportingInstance = "contract-1" });
        next.Warning(widget, "FailoverFailed", "the replica refused the promotion");
        await next.FlushAsync(c.CancellationToken);
        Check.Equal(2, (await SingleEventAsync(c, c.Namespace, "events")).Series?.Count, "the series continued");

        // A note past the limit is cut, not refused; a cluster-scoped object's Events live in default.
        V1Namespace ns = (await c.Api.GetAsync<V1Namespace>(null, c.Namespace, c.CancellationToken))!;
        recorder.Normal(ns, "Inventoried", new string('x', 1500));
        await recorder.FlushAsync(c.CancellationToken);
        Eventsv1Event cluster = await SingleEventAsync(c, "default", c.Namespace);
        Check.Equal(1024, cluster.Note?.Length, "the note cut to 1 KiB");
        Check.Equal(0L, recorder.Dropped + next.Dropped, "nothing dropped");
        await c.Api.DeleteAsync<Eventsv1Event>("default", cluster.Metadata!.Name!, cancellationToken: c.CancellationToken);
    }

    private static Widget WithPhase(Widget read, string phase)
    {
        Widget copy = read.DeepCopy();
        copy.Status ??= new WidgetStatus();
        copy.Status.Phase = phase;
        return copy;
    }

    private static async Task StatusWriterMergeCase(ContractContext c)
    {
        var writer = new StatusWriter<Widget>(c.Api);
        Widget read = await c.Api.CreateAsync(NewWidget(c, "status"), cancellationToken: c.CancellationToken);

        StatusWriteResult<Widget> first = await writer.WriteAsync(read, WithPhase(read, "Starting"), c.CancellationToken);
        Check.Equal(StatusWrite.Written, first.Outcome, "the first write");
        Check.Equal(StatusWrite.Skipped, (await writer.WriteAsync(read, WithPhase(read, "Starting"), c.CancellationToken)).Outcome, "the same status");

        // An annotation moves the version: the status is still ours, the write goes over it.
        Widget annotated = (await c.Api.GetAsync<Widget>(c.Namespace, "status", c.CancellationToken))!;
        annotated.Metadata!.Annotations = new() { ["note"] = "x" };
        await c.Api.ReplaceAsync(annotated, cancellationToken: c.CancellationToken);
        Check.Equal(StatusWrite.Written, (await writer.WriteAsync(first.Resource, WithPhase(first.Resource, "Running"), c.CancellationToken)).Outcome,
            "a write over an annotation");

        // Another writer's status: a conflict, and the stored resource to read again.
        Widget theirs = (await c.Api.GetAsync<Widget>(c.Namespace, "status", c.CancellationToken))!;
        theirs.Status!.Phase = "Degraded";
        await c.Api.ReplaceStatusAsync(theirs, cancellationToken: c.CancellationToken);
        StatusWriteResult<Widget> conflict = await writer.WriteAsync(first.Resource, WithPhase(first.Resource, "Ready"), c.CancellationToken);
        Check.Equal(StatusWrite.Conflict, conflict.Outcome, "a write over another writer's status");
        Check.Equal("Degraded", conflict.Resource.Status?.Phase, "the stored status returned");
    }

    private static async Task StatusWriterApplyCase(ContractContext c)
    {
        var writer = new StatusWriter<Widget>(c.Api, new StatusWriterOptions { FieldManager = "contract-operator" });
        Widget read = await c.Api.CreateAsync(NewWidget(c, "applied"), cancellationToken: c.CancellationToken);
        StatusWriteResult<Widget> first = await writer.WriteAsync(read, WithPhase(read, "Starting"), c.CancellationToken);
        Check.Equal(StatusWrite.Written, first.Outcome, "an applied status");
        Check.Equal("Starting", (await c.Api.GetAsync<Widget>(c.Namespace, "applied", c.CancellationToken))!.Status?.Phase, "the applied phase");

        // The version read guards the apply: an annotation moves it, the status is still ours, the apply goes over it.
        Widget annotated = (await c.Api.GetAsync<Widget>(c.Namespace, "applied", c.CancellationToken))!;
        annotated.Metadata!.Annotations = new() { ["note"] = "x" };
        await c.Api.ReplaceAsync(annotated, cancellationToken: c.CancellationToken);
        Check.Equal(StatusWrite.Written, (await writer.WriteAsync(first.Resource, WithPhase(first.Resource, "Running"), c.CancellationToken)).Outcome,
            "an apply over an annotation");

        // A status computed for a resource deleted since does not go on the one recreated under its name: the API server
        // ignores a uid on /status, the version is what keeps it off.
        await c.Api.DeleteAsync<Widget>(c.Namespace, "applied", cancellationToken: c.CancellationToken);
        Widget again = await c.Api.CreateAsync(NewWidget(c, "applied"), cancellationToken: c.CancellationToken);
        StatusWriteResult<Widget> stale = await writer.WriteAsync(first.Resource, WithPhase(first.Resource, "Stale"), c.CancellationToken);
        Check.Equal(StatusWrite.Conflict, stale.Outcome, "an apply computed for the deleted widget");
        Widget recreated = (await c.Api.GetAsync<Widget>(c.Namespace, "applied", c.CancellationToken))!;
        Check.Equal(again.Metadata!.Uid, recreated.Metadata!.Uid, "the recreated widget");
        Check.True(recreated.Status?.Phase is null, "the recreated widget's status untouched");

        if (c.IsReal)
        {
            // Without force, a field another manager set is a conflict; with force (the default), it is taken over.
            recreated.Status = new WidgetStatus { Phase = "Theirs" };
            Widget theirs = await c.Api.ReplaceStatusAsync(recreated, new WriteOptions { FieldManager = "another-writer" }, c.CancellationToken);
            var polite = new StatusWriter<Widget>(c.Api, new StatusWriterOptions { FieldManager = "contract-operator", Force = false });
            Check.Equal(StatusWrite.Conflict, (await polite.WriteAsync(theirs, WithPhase(theirs, "Ours"), c.CancellationToken)).Outcome,
                "an apply without force over another manager's field");
            Check.Equal(StatusWrite.Written, (await writer.WriteAsync(theirs, WithPhase(theirs, "Ours"), c.CancellationToken)).Outcome,
                "an apply with force over another manager's field");
            Check.Equal("Ours", (await c.Api.GetAsync<Widget>(c.Namespace, "applied", c.CancellationToken))!.Status?.Phase, "the field taken over");
        }
    }

    /// <summary>A controller that applies its status, under the field manager the runtime writes the pause with.</summary>
    private sealed class PausedController(KubernetesApi api) : IEntityController<Widget>
    {
        private readonly StatusWriter<Widget> _writer = new(api, new StatusWriterOptions { FieldManager = "contract-operator" });

        public async ValueTask<ReconcileResult> ReconcileAsync(Widget entity, ReconcileContext context)
        {
            Widget next = WithPhase(entity, "Running");
            Operators.Conditions.Set(next.GetConditions(create: true)!, "Ready", Operators.Conditions.True, "Up", null, entity.Metadata!.Generation,
                TimeProvider.System.GetUtcNow());
            StatusWriteResult<Widget> written = await _writer.WriteAsync(entity, next, context.CancellationToken);
            return written.Outcome == StatusWrite.Conflict ? ReconcileResult.Failure("the status changed meanwhile") : ReconcileResult.Done;
        }
    }

    // A real API server removes what an apply no longer sends: the pause, applied under the operator's own manager, had
    // left of the status nothing but itself.
    private static async Task PauseCase(ContractContext c)
    {
        await using var runtime = new EntityRuntime<Widget>(c.Api, new PausedController(c.Api), options: new EntityRuntimeOptions
        {
            Watch = new InformerOptions { Namespace = c.Namespace, FieldSelector = c.IsReal ? "metadata.name=paused" : null },
            PauseAnnotation = "contract.evariops.io/paused",
            PausedCondition = "ReconcilePaused",
            ReadyCondition = "Ready",
            FieldManager = "contract-operator",
        });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(c.CancellationToken);
        Task run = runtime.RunAsync(stop.Token);
        await c.Api.CreateAsync(NewWidget(c, "paused"), cancellationToken: c.CancellationToken);
        await StatusAsync("running", s => s.Phase == "Running" && Operators.Conditions.IsTrue(s.Conditions, "Ready"));

        await AnnotateAsync(KubernetesPatch.FromJson(PatchType.Merge, """{"metadata":{"annotations":{"contract.evariops.io/paused":"true"}}}"""));
        await StatusAsync("paused, the phase kept, no longer ready", s => s.Phase == "Running" && Operators.Conditions.IsTrue(s.Conditions, "ReconcilePaused")
            && Operators.Conditions.Find(s.Conditions, "Ready") is { Status: "False", Reason: "Paused" });

        await AnnotateAsync(KubernetesPatch.FromJson(PatchType.Merge, """{"metadata":{"annotations":{"contract.evariops.io/paused":null}}}"""));
        await StatusAsync("resumed and ready", s => s.Phase == "Running" && Operators.Conditions.IsTrue(s.Conditions, "Ready")
            && Operators.Conditions.Find(s.Conditions, "ReconcilePaused") is { Status: "False" });
        await stop.CancelAsync();
        await run;

        async Task AnnotateAsync(KubernetesPatch patch) => await c.Api.PatchAsync<Widget>(c.Namespace, "paused", patch, cancellationToken: c.CancellationToken);

        async Task StatusAsync(string what, Func<WidgetStatus, bool> expected)
        {
            WidgetStatus? status = null;
            for (int i = 0; i < 500; i++)
            {
                status = (await c.Api.GetAsync<Widget>(c.Namespace, "paused", c.CancellationToken))!.Status;
                if (status is not null && expected(status))
                {
                    return;
                }
                await Task.Delay(20, c.CancellationToken);
            }
            Check.True(false, $"{what}: {status?.Phase}, {string.Join(", ", (status?.Conditions ?? []).Select(x => x.Type + "=" + x.Status))}");
        }
    }

    private static async Task ReplaceOrCreateCase(ContractContext c)
    {
        var secret = new V1Secret { Metadata = new V1ObjectMeta { Name = "generated", Namespace = c.Namespace }, Data = new() { ["password"] = [1] } };
        V1Secret created = await c.Api.ReplaceOrCreateAsync(secret, cancellationToken: c.CancellationToken);

        var next = new V1Secret { Metadata = new V1ObjectMeta { Name = "generated", Namespace = c.Namespace }, Data = new() { ["password"] = [2] } };
        V1Secret replaced = await c.Api.ReplaceOrCreateAsync(next, cancellationToken: c.CancellationToken);
        Check.Equal(created.Metadata!.Uid, replaced.Metadata!.Uid, "the same Secret");
        Check.True(created.Metadata.ResourceVersion != replaced.Metadata.ResourceVersion, "a new version");

        var reader = new SecretReader(c.Api);
        byte[]? password = await reader.ReadAsync(c.Namespace, "generated", "password", c.CancellationToken);
        Check.Equal<byte?>(2, password?[0], "the replaced value read back");
        Check.True(await reader.ReadAsync(c.Namespace, "absent", "password", c.CancellationToken) is null, "a missing Secret read as null");
    }

    private static V1CustomResourceDefinition GizmoDefinition(string version) => Formats.SimdJson.SimdJsonSerializer.Deserialize<V1CustomResourceDefinition>(
        System.Text.Encoding.UTF8.GetBytes($$"""
        {
          "apiVersion": "apiextensions.k8s.io/v1",
          "kind": "CustomResourceDefinition",
          "metadata": { "name": "gizmos.contract.evariops.io", "labels": { "app.kubernetes.io/version": "{{version}}" } },
          "spec": {
            "group": "contract.evariops.io",
            "scope": "Namespaced",
            "names": { "kind": "Gizmo", "plural": "gizmos", "singular": "gizmo", "listKind": "GizmoList" },
            "versions": [ {
              "name": "v1", "served": true, "storage": true,
              "schema": { "openAPIV3Schema": { "type": "object", "x-kubernetes-preserve-unknown-fields": true } }
            } ]
          }
        }
        """))!;

    private static async Task CrdInstallerCase(ContractContext c)
    {
        var installer = new CrdInstaller(c.Api, [GizmoDefinition("1")], new CrdInstallerOptions { FieldManager = "contract-operator" });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(c.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await installer.RunAsync(timeout.Token);
        Check.True(installer.Gate.IsOpen, "the gate open once the CRD is served");
        V1CustomResourceDefinition stored = (await c.Api.GetAsync<V1CustomResourceDefinition>(null, "gizmos.contract.evariops.io", c.CancellationToken))!;
        Check.True(stored.Metadata?.ManagedFields?.Any(f => f.Manager == "contract-operator" && f.Operation == "Apply") == true, "applied under the field manager");

        if (c.IsReal)
        {
            // Another owner (a GitOps tool) sets the version label: without force, the installer leaves it to it.
            await c.Api.ApplyAsync(GizmoDefinition("0"), "gitops", force: true, cancellationToken: c.CancellationToken);
            var polite = new CrdInstaller(c.Api, [GizmoDefinition("1")], new CrdInstallerOptions { FieldManager = "contract-operator" });
            await polite.RunAsync(timeout.Token);
            Check.True(polite.Gate.IsOpen, "the gate open, the CRD left to its other owner");
            V1CustomResourceDefinition kept = (await c.Api.GetAsync<V1CustomResourceDefinition>(null, "gizmos.contract.evariops.io", c.CancellationToken))!;
            Check.Equal("0", kept.Metadata?.Labels?["app.kubernetes.io/version"], "the other owner's label kept");
            await c.Api.ApplyAsync(GizmoDefinition("1"), "contract-operator", force: true, cancellationToken: c.CancellationToken);
        }
    }

    private static async Task<HttpResponseMessage> PostSprocketAsync(ContractContext c, string json)
        => await c.Api.SendAsync(HttpMethod.Post, $"/apis/contract.evariops.io/v1/namespaces/{c.Namespace}/sprockets",
            new StringContent(json, System.Text.Encoding.UTF8, "application/json"), c.CancellationToken);

    private static async Task RefusedPostAsync(ContractContext c, string json, string what, string? message = null)
    {
        using HttpResponseMessage response = await PostSprocketAsync(c, json);
        string body = await response.Content.ReadAsStringAsync(c.CancellationToken);
        Check.Equal(System.Net.HttpStatusCode.UnprocessableEntity, response.StatusCode, $"{what} refused ({body})");
        Check.True(message is null || body.Contains(message, StringComparison.Ordinal), $"{what}: the refusal says '{message}' ({body})");
    }

    private static async Task GeneratedCrdCase(ContractContext c)
    {
        var installer = new CrdInstaller(c.Api, [Sprocket.CustomResourceDefinition()], new CrdInstallerOptions { FieldManager = "contract-operator", Force = true });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(c.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await installer.RunAsync(timeout.Token);
        Check.True(installer.Gate.IsOpen, "the generated CRD accepted and served");
        Check.Equal("lastTurn", Sprocket.ExcludedFromStatusHash.Single(), "the status member left out of the hash");

        var sprocket = new Sprocket
        {
            Metadata = new V1ObjectMeta { Name = "s1", Namespace = c.Namespace },
            Spec = new SprocketSpec { Model = "gear-12", Teeth = 20, Port = new IntOrString("http"), Memory = ResourceQuantity.Parse("1Gi"), Gears = [new Gear { Name = "a", Ratio = 1.5 }] },
        };
        Sprocket created = await c.Api.CreateAsync(sprocket, cancellationToken: c.CancellationToken);
        created.Status = new SprocketStatus { Phase = "Turning", Conditions = [] };
        Operators.Conditions.Set(created.Status.Conditions, "Ready", Operators.Conditions.True, "Turning", null, created.Metadata!.Generation, TimeProvider.System.GetUtcNow());
        await c.Api.ReplaceStatusAsync(created, cancellationToken: c.CancellationToken);
        if (!c.IsReal)
        {
            return;
        }

        // Defaults, as the schema states them.
        using (HttpResponseMessage response = await PostSprocketAsync(c, """{"apiVersion":"contract.evariops.io/v1","kind":"Sprocket","metadata":{"name":"s2"},"spec":{"model":"plain"}}"""))
        {
            Check.True(response.IsSuccessStatusCode, $"a sprocket with its defaults ({await response.Content.ReadAsStringAsync(c.CancellationToken)})");
        }
        Sprocket defaulted = (await c.Api.GetAsync<Sprocket>(c.Namespace, "s2", c.CancellationToken))!;
        Check.Equal(12, defaulted.Spec!.Teeth, "the default teeth");
        Check.Equal(Finish.Matte, defaulted.Spec.Finish, "the default finish, by name");

        // Every facet, enforced.
        static string Spec(string spec) => """{"apiVersion":"contract.evariops.io/v1","kind":"Sprocket","metadata":{"name":"bad"},"spec":""" + spec + "}";
        await RefusedPostAsync(c, Spec("""{"teeth":3}"""), "a missing required model", "model");
        await RefusedPostAsync(c, Spec("""{"model":"Bad_Model"}"""), "a model off its pattern", "model");
        await RefusedPostAsync(c, Spec("""{"model":"m","teeth":0}"""), "teeth below the range", "teeth");
        await RefusedPostAsync(c, Spec("""{"model":"m","teeth":30,"maxTeeth":20}"""), "the class rule", "teeth exceed maxTeeth");
        await RefusedPostAsync(c, Spec("""{"model":"m","finish":"rusty"}"""), "a finish off its enum", "finish");
        await RefusedPostAsync(c, Spec("""{"model":"m","memory":"lots"}"""), "a quantity off its pattern", "memory");
        await RefusedPostAsync(c, Spec("""{"model":"m","gears":[{"ratio":2}]}"""), "a gear without its key", "name");
        await RefusedPostAsync(c, Spec("""{"model":"m","gears":[{"name":"a"},{"name":"a"}]}"""), "two gears under one key", "gears");
        await RefusedPostAsync(c, Spec("""{"model":"m","tags":{"a":"1","b":"2","c":"3","d":"4","e":"5","f":"6","g":"7","h":"8","i":"9"}}"""), "too many tags", "tags");

        // Immutable: the model cannot change.
        Sprocket current = (await c.Api.GetAsync<Sprocket>(c.Namespace, "s1", c.CancellationToken))!;
        current.Spec!.Model = "gear-13";
        await Check.RefusedAsync(async () => await c.Api.ReplaceAsync(current, cancellationToken: c.CancellationToken),
            e => e.IsInvalid && e.Message.Contains("model is immutable", StringComparison.Ordinal), "a changed model refused");

        V1CustomResourceDefinition stored = (await c.Api.GetAsync<V1CustomResourceDefinition>(null, "sprockets.contract.evariops.io", c.CancellationToken))!;
        Check.Equal(2, stored.Spec!.Versions![0].AdditionalPrinterColumns?.Count, "the printer columns");
        Check.Equal("spk", stored.Spec.Names!.ShortNames?.Single(), "the short name");
    }

    private static async Task NoStatusCase(ContractContext c)
    {
        var installer = new CrdInstaller(c.Api, [Cog.CustomResourceDefinition()], new CrdInstallerOptions { FieldManager = "contract-operator", Force = true });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(c.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await installer.RunAsync(timeout.Token);
        var cog = new Cog { Metadata = new V1ObjectMeta { Name = "c1", Namespace = c.Namespace }, Spec = new CogSpec { Spare = 2 } };
        await c.Api.ApplyAsync(cog, "contract-operator", cancellationToken: c.CancellationToken);
        Cog stored = (await c.Api.GetAsync<Cog>(c.Namespace, "c1", c.CancellationToken))!;
        Check.Equal(2, stored.Spec!.Spare, "the spec read back");
        Cog changed = (await c.Api.OptimisticUpdateAsync<Cog>(c.Namespace, "c1", x => x.Spec!.Spare = 3, cancellationToken: c.CancellationToken))!;
        Check.Equal(3, changed.Spec!.Spare, "an optimistic update");
        if (!c.IsReal)
        {
            return;
        }
        using HttpResponseMessage response = await c.Api.SendAsync(HttpMethod.Post, $"/apis/contract.evariops.io/v1/namespaces/{c.Namespace}/cogs",
            new StringContent("""{"apiVersion":"contract.evariops.io/v1","kind":"Cog","metadata":{"name":"c2"},"spec":{}}""", System.Text.Encoding.UTF8, "application/json"),
            c.CancellationToken);
        string body = await response.Content.ReadAsStringAsync(c.CancellationToken);
        Check.True(response.IsSuccessStatusCode, $"a cog with its defaults ({body})");
        Check.True(body.Contains("\"spare\":0", StringComparison.Ordinal) && body.Contains("\"greased\":false", StringComparison.Ordinal), $"its zero defaults stored ({body})");
    }

    private static async Task GeneratedManifestsCase(ContractContext c)
    {
        string name = "op-" + c.Namespace;
        var options = new Manifests.OperatorManifestOptions
        {
            Name = name,
            Namespace = c.Namespace,
            Image = "registry.example.com/contract-operator:0.1.0",
            ClusterWide = false,
            Rbac = new Manifests.RbacRules().Reconciles<Sprocket>().Owns<V1ConfigMap>().LeaderElection(name).Events().InstallsCrds("sprockets.contract.evariops.io"),
            CustomResourceDefinitions = [Sprocket.CustomResourceDefinition()],
            Executable = "/app/contract-operator",
            ApiPriority = new Manifests.ApiPriority(),
        };
        IReadOnlyDictionary<string, string> files = Manifests.OperatorManifests.Files(options);
        foreach (byte[] json in Manifests.YamlManifests.ToJson(files["rbac.yaml"]))
        {
            V1PartialObjectMetadata document = Formats.SimdJson.SimdJsonSerializer.Deserialize<V1PartialObjectMetadata>(json)!;
            switch (document.Kind)
            {
                case "ServiceAccount":
                    await c.Api.CreateAsync(Formats.SimdJson.SimdJsonSerializer.Deserialize<V1ServiceAccount>(json)!, cancellationToken: c.CancellationToken);
                    break;
                case "Role":
                    await c.Api.CreateAsync(Formats.SimdJson.SimdJsonSerializer.Deserialize<V1Role>(json)!, cancellationToken: c.CancellationToken);
                    break;
                case "RoleBinding":
                    await c.Api.CreateAsync(Formats.SimdJson.SimdJsonSerializer.Deserialize<V1RoleBinding>(json)!, cancellationToken: c.CancellationToken);
                    break;
                case "ClusterRole":
                    await c.Api.CreateAsync(Formats.SimdJson.SimdJsonSerializer.Deserialize<V1ClusterRole>(json)!, cancellationToken: c.CancellationToken);
                    break;
                case "ClusterRoleBinding":
                    await c.Api.CreateAsync(Formats.SimdJson.SimdJsonSerializer.Deserialize<V1ClusterRoleBinding>(json)!, cancellationToken: c.CancellationToken);
                    break;
                default:
                    throw new ContractException($"An unexpected {document.Kind} in rbac.yaml");
            }
        }
        V1Deployment deployment = Manifests.YamlManifests.Read<V1Deployment>(files["deployment.yaml"]).Single();
        V1Deployment stored = await c.Api.CreateAsync(deployment, cancellationToken: c.CancellationToken);
        Check.Equal(true, stored.Spec?.Template?.Spec?.Containers?[0].SecurityContext?.ReadOnlyRootFilesystem, "the hardened container accepted");
        Check.Equal("drain", stored.Spec?.Template?.Spec?.Containers?[0].Lifecycle?.PreStop?.Exec?.Command?[1], "the preStop hook accepted");
        // API Priority and Fairness: the levels first, the schemas that name them after.
        foreach (byte[] json in Manifests.YamlManifests.ToJson(files["apf.yaml"]))
        {
            V1PartialObjectMetadata document = Formats.SimdJson.SimdJsonSerializer.Deserialize<V1PartialObjectMetadata>(json)!;
            if (document.Kind == "PriorityLevelConfiguration")
            {
                await c.Api.CreateAsync(Formats.SimdJson.SimdJsonSerializer.Deserialize<PriorityLevelShell>(json)!, cancellationToken: c.CancellationToken);
            }
        }
        foreach (byte[] json in Manifests.YamlManifests.ToJson(files["apf.yaml"]))
        {
            V1PartialObjectMetadata document = Formats.SimdJson.SimdJsonSerializer.Deserialize<V1PartialObjectMetadata>(json)!;
            if (document.Kind == "FlowSchema")
            {
                await c.Api.CreateAsync(Formats.SimdJson.SimdJsonSerializer.Deserialize<FlowSchemaShell>(json)!, cancellationToken: c.CancellationToken);
            }
        }
        FlowSchemaShell control = (await c.Api.GetAsync<FlowSchemaShell>(null, name + "-" + c.Namespace + "-control", c.CancellationToken))!;
        Check.True(control.Spec!.ToString().Contains("\"matchingPrecedence\":950", StringComparison.Ordinal), "the control schema accepted");
        await c.Api.DeleteAsync<FlowSchemaShell>(null, name + "-" + c.Namespace + "-control", cancellationToken: c.CancellationToken);
        await c.Api.DeleteAsync<FlowSchemaShell>(null, name + "-" + c.Namespace + "-events", cancellationToken: c.CancellationToken);
        await c.Api.DeleteAsync<PriorityLevelShell>(null, name + "-" + c.Namespace + "-control", cancellationToken: c.CancellationToken);
        await c.Api.DeleteAsync<PriorityLevelShell>(null, name + "-" + c.Namespace + "-events", cancellationToken: c.CancellationToken);
        V1Role role = (await c.Api.GetAsync<V1Role>(c.Namespace, name, c.CancellationToken))!;
        Check.True(role.Rules!.Any(r => r.Resources!.Contains("sprockets/status")), "the role's rules accepted");
        await c.Api.DeleteAsync<V1ClusterRole>(null, name + "-" + c.Namespace, cancellationToken: c.CancellationToken);
        await c.Api.DeleteAsync<V1ClusterRoleBinding>(null, name + "-" + c.Namespace, cancellationToken: c.CancellationToken);
    }

    private static async Task ImpersonationCase(ContractContext c)
    {
        // The right comes from the group alone: the group header has to reach the API server as one group.
        string user = "contract:viewer";
        string group = "contract:viewers-" + c.Namespace;
        await c.Api.CreateAsync(new V1Role
        {
            Metadata = new V1ObjectMeta { Name = "viewer", Namespace = c.Namespace },
            Rules = [new V1PolicyRule { ApiGroups = [""], Resources = ["configmaps"], Verbs = ["get"] }],
        }, cancellationToken: c.CancellationToken);
        await c.Api.CreateAsync(new V1RoleBinding
        {
            Metadata = new V1ObjectMeta { Name = "viewer", Namespace = c.Namespace },
            RoleRef = new V1RoleRef { ApiGroup = "rbac.authorization.k8s.io", Kind = "Role", Name = "viewer" },
            Subjects = [new Rbacv1Subject { Kind = "Group", ApiGroup = "rbac.authorization.k8s.io", Name = group }],
        }, cancellationToken: c.CancellationToken);
        await c.Api.CreateAsync(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "seen", Namespace = c.Namespace }, Data = new() { ["a"] = "1" } },
            cancellationToken: c.CancellationToken);

        using (KubernetesApi viewer = c.Api.Impersonating(new Authentication.Impersonation(user, [group])))
        {
            // The authorizer reads the bindings from its own informer: the first reads may come before it sees this one.
            V1ConfigMap? read = null;
            for (int i = 0; i < 50 && read is null; i++)
            {
                try
                {
                    read = await viewer.GetAsync<V1ConfigMap>(c.Namespace, "seen", c.CancellationToken);
                }
                catch (KubernetesApiException e) when (e.StatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    await Task.Delay(100, c.CancellationToken);
                }
            }
            Check.Equal("1", read?.Data?["a"], "the read the group allows");
            KubernetesApiException refused = await Check.RefusedAsync(
                () => viewer.DeleteAsync<V1ConfigMap>(c.Namespace, "seen", cancellationToken: c.CancellationToken).AsTask(),
                e => e.StatusCode == System.Net.HttpStatusCode.Forbidden, "403 for a delete the group does not allow");
            Check.True(refused.Message.Contains("\"" + user + "\"", StringComparison.Ordinal), "the refusal names the impersonated user");
        }
        using (KubernetesApi alone = c.Api.Impersonating(new Authentication.Impersonation(user)))
        {
            await Check.RefusedAsync(() => alone.GetAsync<V1ConfigMap>(c.Namespace, "seen", c.CancellationToken).AsTask(),
                e => e.StatusCode == System.Net.HttpStatusCode.Forbidden, "403 for the user without the group");
        }
        // The client it came from keeps its connections, and its own identity.
        Check.True(await c.Api.DeleteAsync<V1ConfigMap>(c.Namespace, "seen", cancellationToken: c.CancellationToken), "the delete as the client itself");
    }

    private static async Task CertificateSigningCase(ContractContext c)
    {
        string signerName = "contract.evariops.io/" + c.Namespace;
        string subject = "CN=agent-" + c.Namespace;
        using Certificates.CertificateAuthority authority = Certificates.CertificateAuthority.Create("CN=contract agents", TimeSpan.FromDays(1), TimeProvider.System.GetUtcNow());
        string? requestor = null;
        await using ResourceInformer<V1CertificateSigningRequest> requests = c.Api.Informer<V1CertificateSigningRequest>();
        await requests.WaitForSyncAsync(c.CancellationToken);
        var signer = new Certificates.CertificateSigner(c.Api, requests, new Certificates.CertificateSignerOptions
        {
            SignerName = signerName,
            SubjectOf = who =>
            {
                requestor = who.Username;
                return subject;
            },
            NamesOf = static _ => ["agent.contract.svc"],
            Authority = _ => new(authority),
        }, new ReconcilerOptions { DampingBurst = 0 });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(c.CancellationToken);
        Task signing = signer.RunAsync(stop.Token);
        try
        {
            var options = new Certificates.CertificateRequesterOptions
            {
                SignerName = signerName,
                Name = "agent-" + c.Namespace,
                Subject = subject,
                DnsNames = ["agent.contract.svc"],
                Lifetime = TimeSpan.FromHours(1),
            };
            using var requester = new Certificates.CertificateRequester(c.Api, options);
            using System.Security.Cryptography.X509Certificates.X509Certificate2 issued = await requester.RequestAsync(c.CancellationToken);
            Check.Equal(subject, issued.Subject, "the subject signed");
            Check.True(issued.HasPrivateKey && authority.Issued(issued, TimeProvider.System.GetUtcNow()), "a certificate of the authority, with its key");
            V1CertificateSigningRequest stored = (await c.Api.GetAsync<V1CertificateSigningRequest>(null, options.Name, c.CancellationToken))!;
            Check.Equal("Verified", Certificates.CertificateSigningRequests.Condition(stored, "Approved")?.Reason, "approved through /approval");
            if (c.IsReal)
            {
                // The requestor is the API server's word, not the request's.
                Check.True(requestor is { Length: > 0 } && requestor == stored.Spec?.Username, "the requestor stamped by the API server");
            }

            // A name it may not have: denied.
            using var greedy = new Certificates.CertificateRequester(c.Api, options with { Name = "greedy-" + c.Namespace, DnsNames = ["kubernetes.default.svc"] });
            try
            {
                using var _ = await greedy.RequestAsync(c.CancellationToken);
                throw new ContractException("a certificate for kubernetes.default.svc was signed");
            }
            catch (Certificates.CertificateRequestRefusedException refused)
            {
                Check.True(refused.Message.Contains("'kubernetes.default.svc' is not the requestor's", StringComparison.Ordinal), "the denial says why");
            }
        }
        finally
        {
            await stop.CancelAsync();
            await signing;
            await c.Api.DeleteAsync<V1CertificateSigningRequest>(null, "agent-" + c.Namespace, cancellationToken: CancellationToken.None);
            await c.Api.DeleteAsync<V1CertificateSigningRequest>(null, "greedy-" + c.Namespace, cancellationToken: CancellationToken.None);
        }
    }
}

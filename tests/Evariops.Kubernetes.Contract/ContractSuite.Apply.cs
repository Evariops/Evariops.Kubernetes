using System.Net;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;

namespace Evariops.Kubernetes.Contract;

// Server-side apply and the ownership of fields, which the fake keeps as the API server does (docs/testing.md); the
// fidelity test compares the two on random writes, these cases say what an operator counts on.
public static partial class ContractSuite
{
    private static V1ConfigMap Configuration(ContractContext c, params (string Key, string Value)[] data)
    {
        var map = new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "a", Namespace = c.Namespace }, Data = [] };
        foreach ((string key, string value) in data)
        {
            map.Data[key] = value;
        }
        return map;
    }

    private static async Task ApplyPrunes(ContractContext c)
    {
        await c.Api.ApplyAsync(Configuration(c, ("mine", "1"), ("shared", "1"), ("dropped", "1")), "first", cancellationToken: c.CancellationToken);
        await c.Api.ApplyAsync(Configuration(c, ("theirs", "1"), ("shared", "1")), "second", cancellationToken: c.CancellationToken);
        await c.Api.PatchAsync<V1ConfigMap>(c.Namespace, "a", KubernetesPatch.FromJson(PatchType.Merge, """{"data":{"patched":"1"}}"""),
            cancellationToken: c.CancellationToken);

        V1ConfigMap applied = await c.Api.ApplyAsync(Configuration(c, ("mine", "2")), "first", cancellationToken: c.CancellationToken);

        Check.Equal("mine=2,patched=1,shared=1,theirs=1", Text(applied.Data), "what is left: only what no one else owns went");
    }

    private static string Text(Dictionary<string, string>? map)
    {
        var entries = new List<string>();
        foreach (KeyValuePair<string, string> entry in map ?? [])
        {
            entries.Add(entry.Key + "=" + entry.Value);
        }
        entries.Sort(StringComparer.Ordinal);
        return string.Join(",", entries);
    }

    // The ports of a Service are keyed by their number and their protocol, TCP when none is said.
    private static async Task ApplyKeyedList(ContractContext c)
    {
        await c.Api.ApplyAsync(Service(new V1ServicePort { Name = "web", Port = 80 }), "first", cancellationToken: c.CancellationToken);
        await c.Api.ApplyAsync(Service(new V1ServicePort { Name = "metrics", Port = 9090, Protocol = "TCP" }), "second", cancellationToken: c.CancellationToken);
        V1Service both = await c.Api.ApplyAsync(Service(new V1ServicePort { Name = "web", Port = 80, Protocol = "TCP", AppProtocol = "http" }), "first",
            cancellationToken: c.CancellationToken);
        Check.Equal("metrics:9090:,web:80:http", Ports(both), "each manager's port, once");

        V1Service left = await c.Api.ApplyAsync(Service(new V1ServicePort { Name = "alt", Port = 8080 }), "first", cancellationToken: c.CancellationToken);
        Check.Equal("alt:8080:,metrics:9090:", Ports(left), "the port a manager replaced gone, the other's in place");

        V1Service Service(V1ServicePort port) => new()
        {
            Metadata = new V1ObjectMeta { Name = "ports", Namespace = c.Namespace },
            Spec = new V1ServiceSpec { Ports = [port] },
        };

        static string Ports(V1Service service)
        {
            var ports = new List<string>();
            foreach (V1ServicePort port in service.Spec?.Ports ?? [])
            {
                ports.Add($"{port.Name}:{port.Port}:{port.AppProtocol}");
            }
            ports.Sort(StringComparer.Ordinal);
            return string.Join(",", ports);
        }
    }

    private static async Task ApplyStatusApart(ContractContext c)
    {
        Widget widget = NewWidget(c, "apart", size: 3);
        await c.Api.ApplyAsync(widget, "operator", cancellationToken: c.CancellationToken);
        Widget status = NewWidget(c, "apart", size: 9);
        status.Status = new WidgetStatus { Phase = "Ready" };
        Widget written = await c.Api.ApplyStatusAsync(status, "operator", cancellationToken: c.CancellationToken);
        Check.Equal(3, written.Spec?.Size, "the spec an apply on /status names, ignored");
        Check.Equal("Ready", written.Status?.Phase, "the status applied");

        widget.Spec!.Size = 4;
        Widget again = await c.Api.ApplyAsync(widget, "operator", cancellationToken: c.CancellationToken);
        Check.Equal(4, again.Spec?.Size, "the spec applied again");
        Check.Equal("Ready", again.Status?.Phase, "the status, under the same manager, left by an apply that does not name it");
    }

    private static async Task StrategicMergePatch(ContractContext c)
    {
        await c.Api.CreateAsync(new V1Deployment
        {
            Metadata = new V1ObjectMeta { Name = "app", Namespace = c.Namespace },
            Spec = new V1DeploymentSpec
            {
                Selector = new V1LabelSelector { MatchLabels = new() { ["app"] = "app" } },
                Template = new V1PodTemplateSpec
                {
                    Metadata = new V1ObjectMeta { Labels = new() { ["app"] = "app" } },
                    Spec = new V1PodSpec
                    {
                        Containers =
                        [
                            new V1Container { Name = "main", Image = "registry.example/app:1", Env = [new V1EnvVar { Name = "A", Value = "1" }, new V1EnvVar { Name = "B", Value = "1" }] },
                            new V1Container { Name = "side", Image = "registry.example/side:1", Args = [] },
                        ],
                    },
                },
            },
        }, cancellationToken: c.CancellationToken);

        V1Deployment patched = await c.Api.PatchAsync<V1Deployment>(c.Namespace, "app", KubernetesPatch.FromJson(PatchType.StrategicMerge, """
            {"spec":{"template":{"spec":{"containers":[
              {"name":"main","image":"registry.example/app:2","env":[{"name":"A","$patch":"delete"},{"name":"C","value":"1"}]},
              {"name":"side","$patch":"delete"}]}}}}
            """), cancellationToken: c.CancellationToken);

        List<V1Container> containers = patched.Spec!.Template!.Spec!.Containers!;
        Check.Equal(1, containers.Count, "the container deleted, the other kept");
        Check.Equal("registry.example/app:2", containers[0].Image, "the image patched");
        var names = new List<string>();
        foreach (V1EnvVar variable in containers[0].Env ?? [])
        {
            names.Add(variable.Name!);
        }
        names.Sort(StringComparer.Ordinal);
        Check.Equal("B,C", string.Join(",", names), "the variables merged by name");

        await c.Api.CreateAsync(NewWidget(c, "app"), cancellationToken: c.CancellationToken);
        await Check.RefusedAsync(() => c.Api.PatchAsync<Widget>(c.Namespace, "app", KubernetesPatch.FromJson(PatchType.StrategicMerge, """{"spec":{"size":2}}"""),
            cancellationToken: c.CancellationToken).AsTask(), e => e.StatusCode == HttpStatusCode.UnsupportedMediaType, "415 for a strategic merge patch of a custom resource");
    }

    // The API's own types do not write a list or a map left empty: a program that compares what it sent finds a difference for ever.
    private static async Task EmptiesNotKept(ContractContext c)
    {
        V1ConfigMap created = await c.Api.CreateAsync(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "empty", Namespace = c.Namespace, Labels = [] }, Data = [] },
            cancellationToken: c.CancellationToken);
        Check.True(created.Data is null && created.Metadata!.Labels is null, "no empty map in a ConfigMap as stored");
        Widget widget = NewWidget(c, "empty");
        widget = await c.Api.CreateAsync(widget, cancellationToken: c.CancellationToken);
        widget.Status = new WidgetStatus { Zones = [], Conditions = [] };
        Widget written = await c.Api.ReplaceStatusAsync(widget, cancellationToken: c.CancellationToken);
        Check.True(written.Status is { Zones.Count: 0, Conditions.Count: 0 }, "the empty map and list of a custom resource as they were written");
    }

    // Without a version, the last writer wins, where the API server lets it: not on a custom resource, nor on a lease.
    private static async Task ReplaceWithoutVersion(ContractContext c)
    {
        V1ConfigMap map = await c.Api.CreateAsync(ConfigMap(c, "a"), cancellationToken: c.CancellationToken);
        map.Metadata!.ResourceVersion = null;
        map.Data!["k"] = "v2";
        Check.Equal("v2", (await c.Api.ReplaceAsync(map, cancellationToken: c.CancellationToken)).Data?["k"], "a ConfigMap replaced");

        Widget widget = await c.Api.CreateAsync(NewWidget(c, "a"), cancellationToken: c.CancellationToken);
        widget.Metadata!.ResourceVersion = null;
        await Check.RefusedAsync(() => c.Api.ReplaceAsync(widget, cancellationToken: c.CancellationToken).AsTask(), e => e.IsInvalid, "422 for a custom resource");
        await Check.RefusedAsync(() => c.Api.ReplaceStatusAsync(widget, cancellationToken: c.CancellationToken).AsTask(), e => e.IsInvalid, "422 for its status");
        V1Lease lease = await c.Api.CreateAsync(new V1Lease { Metadata = new V1ObjectMeta { Name = "a", Namespace = c.Namespace }, Spec = new V1LeaseSpec() }, cancellationToken: c.CancellationToken);
        lease.Metadata!.ResourceVersion = null;
        await Check.RefusedAsync(() => c.Api.ReplaceAsync(lease, cancellationToken: c.CancellationToken).AsTask(), e => e.IsInvalid, "422 for a lease");
    }

    private static async Task WritesWithoutEffect(ContractContext c)
    {
        V1ConfigMap first = await c.Api.ApplyAsync(Configuration(c, ("k", "v")), "first", cancellationToken: c.CancellationToken);
        V1ConfigMap applied = await c.Api.ApplyAsync(Configuration(c, ("k", "v")), "first", cancellationToken: c.CancellationToken);
        Check.Equal(first.Metadata!.ResourceVersion, applied.Metadata!.ResourceVersion, "the version after the same apply");
        V1ConfigMap patched = await c.Api.PatchAsync<V1ConfigMap>(c.Namespace, "a", KubernetesPatch.FromJson(PatchType.Merge, """{"data":{"k":"v","none":null}}"""),
            cancellationToken: c.CancellationToken);
        Check.Equal(first.Metadata.ResourceVersion, patched.Metadata!.ResourceVersion, "the version after a patch without effect");
        V1ConfigMap owned = await c.Api.ApplyAsync(Configuration(c, ("k", "v")), "second", cancellationToken: c.CancellationToken);
        Check.True(first.Metadata.ResourceVersion != owned.Metadata!.ResourceVersion, "a version for a new owner, though the data is the same");
    }

    // A uid says which object a write was computed for: one deleted since, and created again under its name, is another.
    private static async Task AnotherUid(ContractContext c)
    {
        const string uid = "00000000-0000-4000-8000-000000000000";
        KubernetesPatch merge = KubernetesPatch.FromJson(PatchType.Merge, """{"metadata":{"uid":"00000000-0000-4000-8000-000000000000"},"status":{"phase":"Ready"}}""");
        Widget stored = await c.Api.CreateAsync(NewWidget(c, "a"), cancellationToken: c.CancellationToken);
        Widget applied = NewWidget(c, "a", size: 2);
        applied.Metadata!.Uid = uid;
        applied.Status = new WidgetStatus { Phase = "Applied" };
        stored.Metadata!.Uid = uid;

        await Check.RefusedAsync(() => c.Api.ReplaceAsync(stored, cancellationToken: c.CancellationToken).AsTask(), e => e.IsConflict, "409 for a replace");
        await Check.RefusedAsync(() => c.Api.ReplaceStatusAsync(stored, cancellationToken: c.CancellationToken).AsTask(), e => e.IsConflict, "409 for a replace of the status");
        await Check.RefusedAsync(() => c.Api.PatchAsync<Widget>(c.Namespace, "a", merge, cancellationToken: c.CancellationToken).AsTask(),
            e => e.IsInvalid && e.Message.Contains("metadata.uid", StringComparison.Ordinal), "422 for a merge patch");
        await Check.RefusedAsync(() => c.Api.ApplyAsync(applied, "first", force: true, cancellationToken: c.CancellationToken).AsTask(),
            e => e.IsInvalid && e.Message.Contains("metadata.uid", StringComparison.Ordinal), "422 for an apply");

        // On /status, nothing checks it: only a version keeps such a write off (StatusWriter sends one).
        Check.Equal("Ready", (await c.Api.PatchStatusAsync<Widget>(c.Namespace, "a", merge, cancellationToken: c.CancellationToken)).Status?.Phase, "a merge patch of the status");
        Check.Equal("Applied", (await c.Api.ApplyStatusAsync(applied, "first", force: true, cancellationToken: c.CancellationToken)).Status?.Phase, "an apply of the status");

        applied.Metadata.Name = "absent";
        await Check.RefusedAsync(() => c.Api.ApplyAsync(applied, "first", cancellationToken: c.CancellationToken).AsTask(), e => e.IsConflict, "409 for an apply that finds nothing");
        applied.Metadata.Uid = null;
        applied.Metadata.ResourceVersion = stored.Metadata.ResourceVersion;
        Widget created = await c.Api.ApplyAsync(applied, "first", cancellationToken: c.CancellationToken);
        Check.True(!string.IsNullOrEmpty(created.Metadata?.Uid), "a version that does not keep an apply from creating: a uid does");
    }

    private static async Task ApplyOfWhatWasRead(ContractContext c)
    {
        V1ConfigMap read = await c.Api.ApplyAsync(Configuration(c, ("k", "v")), "first", cancellationToken: c.CancellationToken);
        await Check.RefusedAsync(() => c.Api.ApplyAsync(read, "first", cancellationToken: c.CancellationToken).AsTask(),
            e => e.StatusCode == HttpStatusCode.BadRequest && e.Message.Contains("managedFields", StringComparison.Ordinal), "400 for an apply that carries managedFields");
    }

    // An apply that names an object empty, of which it owned the content, leaves a null, which a CRD's schema refuses.
    private static async Task ApplyEmptied(ContractContext c)
    {
        Widget widget = NewWidget(c, "emptied");
        await c.Api.ApplyAsync(widget, "operator", cancellationToken: c.CancellationToken);
        widget.Status = new WidgetStatus { Phase = "Ready", Zones = new() { ["a"] = "1" } };
        await c.Api.ApplyStatusAsync(widget, "operator", cancellationToken: c.CancellationToken);

        widget.Status.Zones = [];
        KubernetesApiException refused = await Check.RefusedAsync(() => c.Api.ApplyStatusAsync(widget, "operator", cancellationToken: c.CancellationToken).AsTask(),
            e => e.IsInvalid, "422 for a map named empty whose entries this manager owned");
        Check.True(refused.Message.Contains("status.zones", StringComparison.Ordinal), "the field named: " + refused.Message);

        widget.Status.Zones = null;
        Widget left = await c.Api.ApplyStatusAsync(widget, "operator", cancellationToken: c.CancellationToken);
        Check.True(left.Status is { Phase: "Ready", Zones: null }, "a map left out gone");
    }

    private static async Task StatusWriterEmptied(ContractContext c)
    {
        var writer = new StatusWriter<Widget>(c.Api, new StatusWriterOptions { FieldManager = "contract-operator" });
        Widget read = await c.Api.CreateAsync(NewWidget(c, "emptied"), cancellationToken: c.CancellationToken);
        Widget next = WithPhase(read, "Ready");
        next.Status!.Zones = new() { ["a"] = "1" };
        Widget written = (await writer.WriteAsync(read, next, c.CancellationToken)).Resource;
        Check.Equal("1", written.Status?.Zones?["a"], "the zone written");

        next = written.DeepCopy();
        next.Status!.Zones = [];
        StatusWriteResult<Widget> emptied = await writer.WriteAsync(written, next, c.CancellationToken);
        Check.Equal(StatusWrite.Written, emptied.Outcome, "a map that lost its last entry");
        Check.True(emptied.Resource.Status is { Phase: "Ready", Zones: null or { Count: 0 } }, "the zone gone, the phase kept");
        Check.Equal(StatusWrite.Skipped, (await writer.WriteAsync(emptied.Resource, next, c.CancellationToken)).Outcome, "the same status again");

        next = emptied.Resource.DeepCopy();
        next.Status = new WidgetStatus();
        StatusWriteResult<Widget> reset = await writer.WriteAsync(emptied.Resource, next, c.CancellationToken);
        Check.Equal(StatusWrite.Written, reset.Outcome, "a status reset");
        Check.True(reset.Resource.Status?.Phase is null, "the phase gone");
        Check.Equal(StatusWrite.Skipped, (await writer.WriteAsync(reset.Resource, next, c.CancellationToken)).Outcome, "the same empty status again");
    }
}

using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

using var server = new FakeApiServer();
server.Register<Gizmo>();
using KubernetesApi api = server.CreateClient();
await api.CreateAsync(new Gizmo { Metadata = new V1ObjectMeta { Name = "g", Namespace = "demo" }, Spec = new GizmoSpec { Size = 1 } });
Gizmo? updated = await api.OptimisticUpdateStatusAsync<Gizmo>("demo", "g", g => g.Status = new GizmoStatus { Ready = true });
V1ConfigMap map = await api.CreateAsync(new V1ConfigMap { Metadata = new V1ObjectMeta { Name = "m", Namespace = "demo" }, Data = new() { ["k"] = "v" } });
bool ok = updated?.Status?.Ready == true && updated.Spec?.Size == 1 && map.Metadata?.Uid is not null
    && Gizmo.Descriptor.ToString() == "gizmos.consumer.example.com";
Console.WriteLine(ok ? "consumer: ok" : "consumer: FAILED");
return ok ? 0 : 1;

[KubernetesResource(Group = "consumer.example.com", Version = "v1", Plural = "gizmos")]
public sealed partial class Gizmo : CustomResource<GizmoSpec, GizmoStatus>;

[SimdJsonSerializable]
public sealed partial class GizmoSpec
{
    [JsonPropertyName("size")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Size { get; set; }
}

[SimdJsonSerializable]
public sealed partial class GizmoStatus
{
    [JsonPropertyName("ready")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Ready { get; set; }
}

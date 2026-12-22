using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Client.Tests.Models;

public sealed class GeneratedModelTests
{
    private const string Pod = """
        {
          "apiVersion": "v1",
          "kind": "Pod",
          "metadata": {
            "name": "garnet-0",
            "namespace": "cache",
            "uid": "4f1c1b8e-8a8d-4c55-9a0f-0b3c6c2f1d2e",
            "resourceVersion": "123456",
            "generation": 2,
            "creationTimestamp": "2026-12-19T09:00:00Z",
            "labels": { "app": "garnet", "statefulset.kubernetes.io/pod-name": "garnet-0" },
            "ownerReferences": [
              { "apiVersion": "apps/v1", "kind": "StatefulSet", "name": "garnet", "uid": "0d9b2a3c-1111-2222-3333-444455556666", "controller": true, "blockOwnerDeletion": true }
            ],
            "finalizers": ["garnet.io/garnetclusterfinalizer"]
          },
          "spec": {
            "nodeName": "rk1-2",
            "containers": [
              {
                "name": "garnet",
                "image": "ghcr.io/microsoft/garnet:1.0",
                "ports": [ { "name": "resp", "containerPort": 6379, "protocol": "TCP" } ],
                "resources": { "requests": { "cpu": "500m", "memory": "1Gi" }, "limits": { "memory": "2Gi" } },
                "readinessProbe": { "tcpSocket": { "port": "resp" }, "periodSeconds": 5 }
              }
            ]
          },
          "status": {
            "phase": "Running",
            "podIP": "10.0.1.7",
            "conditions": [ { "type": "Ready", "status": "True", "lastTransitionTime": "2026-12-19T09:00:30Z" } ]
          }
        }
        """;

    [Fact]
    public void A_pod_reads_every_field_and_writes_back_the_same_json()
    {
        V1Pod pod = Json.Read<V1Pod>(Pod);

        Assert.Equal("garnet-0", pod.Metadata!.Name);
        Assert.Equal(new ResourceKey("cache", "garnet-0"), ResourceKey.Of(pod));
        Assert.Equal(2, pod.Metadata.Generation);
        Assert.Equal("garnet", pod.Metadata.Labels!["app"]);
        Assert.True(pod.Metadata.OwnerReferences![0].Controller);
        V1Container container = Assert.Single(pod.Spec!.Containers!);
        Assert.Equal(ResourceQuantity.Parse("0.5"), container.Resources!.Requests!["cpu"]);
        Assert.Equal("resp", container.ReadinessProbe!.TcpSocket!.Port!.Value.StringValue);
        Assert.Equal(new KubeTime(new DateTimeOffset(2026, 12, 19, 9, 0, 30, TimeSpan.Zero)), pod.Status!.Conditions![0].LastTransitionTime);

        Json.AssertEquivalent(Pod, Json.Write(pod));
    }

    [Fact]
    public void A_new_object_carries_its_api_version_and_kind_and_omits_what_is_unset()
    {
        var lease = new V1Lease { Metadata = new V1ObjectMeta { Name = "garnet-operator-leader" } };
        Json.AssertEquivalent("""{"apiVersion":"coordination.k8s.io/v1","kind":"Lease","metadata":{"name":"garnet-operator-leader"}}""", Json.Write(lease));
    }

    [Fact]
    public void Secret_data_is_base64()
    {
        V1Secret secret = Json.Read<V1Secret>("""{"apiVersion":"v1","kind":"Secret","metadata":{"name":"s"},"data":{"password":"c2VjcmV0"}}""");
        Assert.Equal("secret"u8.ToArray(), secret.Data!["password"]);
    }

    [Fact]
    public void Unknown_fields_are_skipped()
        => Assert.Equal("p", Json.Read<V1Pod>("""{"metadata":{"name":"p","someFutureField":{"a":[1,2]}},"futureTop":true}""").Metadata!.Name);

    [Fact]
    public void Descriptors_come_from_the_paths_of_the_api()
    {
        AssertDescriptor<V1Pod>("", "v1", "Pod", "pods", ResourceScope.Namespaced, ResourceSubresources.Status);
        AssertDescriptor<V1Deployment>("apps", "v1", "Deployment", "deployments", ResourceScope.Namespaced, ResourceSubresources.Status | ResourceSubresources.Scale);
        AssertDescriptor<V1Node>("", "v1", "Node", "nodes", ResourceScope.Cluster, ResourceSubresources.Status);
        AssertDescriptor<V1Lease>("coordination.k8s.io", "v1", "Lease", "leases", ResourceScope.Namespaced, ResourceSubresources.None);
        AssertDescriptor<V1CustomResourceDefinition>("apiextensions.k8s.io", "v1", "CustomResourceDefinition", "customresourcedefinitions", ResourceScope.Cluster, ResourceSubresources.Status);
        AssertDescriptor<Eventsv1Event>("events.k8s.io", "v1", "Event", "events", ResourceScope.Namespaced, ResourceSubresources.None);
        Assert.Equal("apps/v1", V1Deployment.Descriptor.ApiVersion);
        Assert.Equal("deployments.apps", V1Deployment.Descriptor.ToString());
    }

    private static void AssertDescriptor<T>(string group, string version, string kind, string plural, ResourceScope scope, ResourceSubresources subresources)
        where T : class, IKubernetesResource<T>
    {
        ResourceDescriptor descriptor = T.Descriptor;
        Assert.Equal((group, version, kind, plural, scope, subresources),
            (descriptor.Group, descriptor.Version, descriptor.Kind, descriptor.Plural, descriptor.Scope, descriptor.Subresources));
    }
}

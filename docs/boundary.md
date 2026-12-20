# The boundary: what the library decides, and what your application decides

The library provides building blocks: talking to the API, observing, coordinating, reconciling, describing resources and
producing manifests. Every application that uses it defines its own CRDs, in its own API group, and runs them in its own
namespaces. The library imposes nothing on the cluster: no name, no namespace, no CRD, no installation.

| The library provides | Your application decides |
|---|---|
| The client, its verbs, its patches, server-side apply | What it reads and writes, under which field manager |
| `[KubernetesResource]`, the schema generator, the validation attributes | Its CRDs: group, versions, kind, scope, schema |
| Informers, namespace or cluster scope, selectors | The namespaces it watches |
| Leader election, leases, `CasRegister` | The name and the namespace of each lease |
| Finalizers, Conditions, Events, the pause annotation, the leader label | Their identifiers: finalizer names, condition types, `reportingController`, label and annotation keys |
| The manifest, RBAC and Helm chart generator | Whether to use it, where the output is versioned, and who applies it: Helm, Argo CD, or the application itself |
| `CrdInstaller` | Whether it runs: it is off unless you turn it on |

## The rules

| # | Rule |
|---|---|
| F1 | The library has no API group, CRD or namespace of its own. It creates no resource for its own use. |
| F2 | Every identifier written to the cluster comes from the application, directly or derived from what it declared (its operator's name, its group). Nothing defaults to a domain of the library. |
| F3 | Nothing is written to the cluster without an explicit call or option from the application: no implicit CRD installation, no leader label by default, no Event without an `EventRecorder`. |
| F4 | No namespace is assumed. It comes from a parameter, from the downward API or from the kubeconfig context, and the application chooses the scope of each watch. |
| F5 | Generated manifests are proposals: written to a folder of the application, never applied by the library. |
| F6 | Generated RBAC covers only what the application declares and calls. The library grants itself no right. |
| F7 | No static or global state. Several clients, operators, CRDs and groups can live in one process; two applications using the library in one cluster do not see each other. |
| F8 | The analyzers flag risks (a whole-object PUT, a patch built by interpolation…). They impose no domain convention: rules that belong to one application stay in that application. |

## Field managers

Every write the API server records carries a field manager in `managedFields`. A write that names none gets one from
the client's `User-Agent`: the API server takes what comes before its first `/`. Two defaults keep the library's name out
of your objects:

- `KubernetesApiOptions.FieldManager` names the writes that name none: creates, replaces, patches and status writes. A
  server-side apply always names its own. With `AddOperator(o => o.FieldManager("my-operator"))` and the client from
  `AddKubernetes`, the operator's field manager becomes the client's, so the lease, the Events and the finalizer patches
  are written under it.
- The default `User-Agent` is `<process>/Evariops.Kubernetes`: even an unnamed write is attributed to your program, as
  with client-go.

If you register your own `KubernetesApi` instead of calling `AddKubernetes`, set `FieldManager` on its options yourself.

## How it is checked

`BoundaryAudit` in `Evariops.Kubernetes.Testing` checks what applications wrote against the names they declared
(`BoundaryNames`: namespaces, key domains, field managers, cluster-scoped objects). It reads either the fake API server's
log of writes or the objects listed from a real cluster:

```csharp
var declared = new BoundaryNames
{
    Application = "shop-operator",
    Namespaces = ["shop"],
    Domains = ["shop.example.com"],          // label, annotation and finalizer keys, Events' reportingController
    FieldManagers = ["shop-operator"],
    ClusterObjects = ["carts.shop.example.com"],
};
Assert.Empty(BoundaryAudit.Writes(fake.Writes, declared));
Assert.Empty(BoundaryAudit.Objects(objectsListedFromTheCluster, declared));
```

Each object belongs to the application of its namespace (or of its name, when cluster-scoped) and may carry only that
application's names. Kubernetes' own domains (`kubernetes.io`, `k8s.io`) and components (`kube-apiserver`, …) are always
allowed; a key without a domain never is, since unprefixed keys belong to the cluster's users.

The library's own check runs two operators in one process, in two groups and two namespaces, each with its CRD, lease,
finalizer, Events, owned child and status, against the fake and against Kubernetes 1.36, 1.37 and 1.38
(`tests/Evariops.Kubernetes.Contract.Tests/BoundaryTests.cs`). Its first run found the leak the field-manager defaults above
now prevent.

# tools/apiserver

A real Kubernetes API server for the contract tests (PLAN §6.2, levels T3, T4a, T5, T9), started in a few seconds
without Docker, kind or kubelet, the way controller-runtime's envtest does, from upstream binaries pinned by sha256.

| Script | What it does |
|---|---|
| `fetch.sh <version>` | Downloads `kube-apiserver`, `kube-controller-manager` and `etcd` into `bin/` (ignored by git) and checks them against `versions.txt`. Idempotent. |
| `start.sh <version> <workdir> [--controller-manager]` | Creates a throwaway CA, the serving certificate, the service account keys, an admin token and an admin client certificate (both in `system:masters`, RBAC on), starts etcd and kube-apiserver, and with `--controller-manager` the controller manager too. Waits until the API server is ready. Writes `<workdir>/kubeconfig` (context `test`: inline CA and token; context `test-cert`: CA and client certificate as relative files) and `<workdir>/env`. |
| `stop.sh <workdir>` | Stops what `start.sh` started, by its PID files only. The logs stay in `<workdir>/logs`. |

Versions: Kubernetes v1.36.8, v1.37.4, v1.38.0, etcd v3.7.5, for linux-amd64 and linux-arm64.

**Never against a real cluster.** The scripts only read and write the work directory; use
`kubectl --kubeconfig <workdir>/kubeconfig`, never the default context.

## What is there, and what is not

- With the API server alone: every resource, CRDs and their validation (CEL included), RBAC, admission, watches,
  server-side apply. Nothing reconciles: a namespace never finishes deleting, an owner's dependents stay.
- With `--controller-manager`: garbage collection of dependents, namespace deletion, service accounts and their token
  secrets, CSR signing and approval, the `kube-root-ca.crt` config map in every namespace.
- Never: pods running, scheduling, node status, a kubelet's answers. Those need kind (T4b).

## Notes

- `--endpoint-reconciler-type none`: the API server refuses to advertise 127.0.0.1 to its `kubernetes` service
  otherwise, and nothing here needs that service's endpoints.
- etcd runs with `--unsafe-no-fsync`: the data is thrown away after the tests.
- Measured on a workstation (32 cores): the API server is ready about 2 s after start, the controller manager adds
  less than a second. The first `fetch.sh` downloads about 180 MB per version.

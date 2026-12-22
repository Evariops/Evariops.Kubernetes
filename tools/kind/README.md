# tools/kind

A throwaway kind cluster for the end-to-end tests (T4b, PLAN §6.2): the only level that needs a kubelet (pods, drain,
mounted Secrets). Everything else runs against `tools/apiserver`.

| Script | What it does |
|---|---|
| `fetch.sh` | Downloads kind into `bin/` (ignored by git) and checks it against `versions.txt`. Idempotent. |
| `start.sh <workdir>` | Creates a cluster from the node image `versions.txt` pins (by digest), named `evk-e2e-<random>`, and writes its kubeconfig to `<workdir>/kubeconfig`. |
| `stop.sh <workdir>` | Deletes the cluster named in `<workdir>/name`, and only that one. |

**Never against a real cluster.** kind is always given `--kubeconfig <workdir>/kubeconfig`: neither `~/.kube/config` nor
`$KUBECONFIG` is read or written, and no context is switched.

Docker when there is one, else rootless podman (`KIND_EXPERIMENTAL_PROVIDER=podman`, cgroup v2 delegated). Rootless,
the node's processes count against the user's inotify instances, with the desktop's: `start.sh` refuses below
`fs.inotify.max_user_instances=512` (kind's own advice), which takes `sudo sysctl` once.

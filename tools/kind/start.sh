#!/usr/bin/env bash
# Creates a throwaway kind cluster for the end-to-end tests (T4b) and writes its kubeconfig to <workdir>/kubeconfig,
# and nowhere else: kind is always given --kubeconfig, so neither ~/.kube/config nor $KUBECONFIG is read or written.
# Docker when there is one, else rootless podman (KIND_EXPERIMENTAL_PROVIDER=podman, cgroup v2 delegated).
#
#   tools/kind/start.sh <workdir>       the cluster's name is in <workdir>/name; tools/kind/stop.sh <workdir> deletes it
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
work=${1:?usage: start.sh <workdir>}
mkdir -p "$work"
work=$(cd "$work" && pwd)
kind=$("$here/fetch.sh")
image=$(awk '$1 == "node" { print $4; exit }' "$here/versions.txt")
if ! command -v docker > /dev/null && command -v podman > /dev/null; then
  export KIND_EXPERIMENTAL_PROVIDER=podman
  # Rootless, every process of the node (containerd, the kubelet, the pods) counts against this user's inotify instances,
  # with those of the desktop: below 512, containerd's CRI fails to start ("too many open files") and kubeadm times out.
  instances=$(sysctl -n fs.inotify.max_user_instances)
  if [ "$instances" -lt 512 ]; then
    echo "fs.inotify.max_user_instances is $instances; kind on rootless podman needs 512:" >&2
    echo "  sudo sysctl fs.inotify.max_user_instances=512   (and a file in /etc/sysctl.d to keep it)" >&2
    exit 1
  fi
fi
name="evk-e2e-$(od -An -N4 -tx4 /dev/urandom | tr -d ' ')"
echo "$name" > "$work/name"
"$kind" create cluster --name "$name" --image "$image" --kubeconfig "$work/kubeconfig" --wait 120s > "$work/create.log" 2>&1 \
  || { cat "$work/create.log" >&2; exit 1; }
echo "$work/kubeconfig"

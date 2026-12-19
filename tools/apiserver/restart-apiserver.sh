#!/usr/bin/env bash
# Stops the kube-apiserver of a workdir that start.sh prepared and starts it again, with the same command on the same
# etcd, then waits until it is ready: the chaos tests restart a server under a watch with it.
#
#   tools/apiserver/restart-apiserver.sh <workdir>
set -euo pipefail
export LC_ALL=C

work=$(cd "${1:?usage: restart-apiserver.sh <workdir>}" && pwd)
pid=$(cat "$work/kube-apiserver.pid")
kill "$pid" 2> /dev/null || true
for _ in $(seq 1 300); do
  kill -0 "$pid" 2> /dev/null || break
  sleep 0.1
done
kill -9 "$pid" 2> /dev/null || true

# The words of the command into an array, then the command itself in the background: $! is then kube-apiserver's
# pid. Backgrounding the eval would give the pid of a subshell, which a SIGSTOP would freeze instead of the server.
eval "command=($(cat "$work/kube-apiserver.cmd"))"
"${command[@]}" >> "$work/logs/kube-apiserver.log" 2>&1 &
echo $! > "$work/kube-apiserver.pid"

server=$(sed -n 's/^KUBERNETES_SERVER=//p' "$work/env")
token=$(sed -n 's/^KUBERNETES_TOKEN=//p' "$work/env")
for _ in $(seq 1 600); do
  if curl --silent --fail --cacert "$work/pki/ca.crt" -H "Authorization: Bearer $token" "$server/readyz" > /dev/null 2>&1; then
    exit 0
  fi
  sleep 0.1
done
echo "kube-apiserver is not ready 60 s after its restart" >&2
exit 1

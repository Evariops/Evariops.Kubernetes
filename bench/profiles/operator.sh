#!/usr/bin/env bash
# samples/AotOperator under evprof, in Native AOT on .NET 11, against a throwaway API server (tools/apiserver): the
# scenario of PLAN LP that runs the whole operator, its informers, queue, reconciles, status writes and lease.
#
#   bench/profiles/operator.sh [count] [kubernetes version] [output]    (defaults: 500, v1.38.0, .evprof/runs)
#
# Three windows, one per load: create (count greetings, each reconciled to a ConfigMap and a status), update (each
# greeting's message changed, each reconciled again), steady (15 s with nothing to do: the lease and the watches).
# The client's default rate limit (20 requests a second) sets the pace: a change costs three requests (the ConfigMap,
# the status, then the ConfigMap again when its own change comes back through Owns), so count/7 seconds a window.
# No webhooks are registered: the API server would call them in TLS, which profiles the TLS stack more than the library.
# The API server is real, so the CPU and the wall time depend on it; the operator's bytes per reconcile do not.
set -euo pipefail
export LC_ALL=C

root=$(cd "$(dirname "$0")/../.." && pwd)
count=${1:-500}
version=${2:-v1.38.0}
output=${3:-$root/.evprof/runs}
work=$(mktemp -d)
# An --aot build restores the referenced projects with a runtime, which adds a section to their lock files: they are
# put back as they were before the run.
(cd "$root" && tar -cf "$work/locks.tar" src/*/packages.lock.json samples/*/packages.lock.json)
cleanup() {
  "$root/tools/apiserver/stop.sh" "$work/server" > /dev/null 2>&1 || true
  tar -xf "$work/locks.tar" -C "$root"
  rm -rf "$work"
}
trap cleanup EXIT

free_port() { python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])'; }

"$root/tools/apiserver/fetch.sh" "$version" > /dev/null
"$root/tools/apiserver/start.sh" "$version" "$work/server" > /dev/null
kubeconfig="$work/server/kubeconfig"

# The operator serves its webhooks in TLS even when none is registered: a self-signed certificate of its own.
mkdir -p "$work/certs"
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -days 1 -subj /CN=127.0.0.1 \
  -addext subjectAltName=IP:127.0.0.1 -keyout "$work/certs/tls.key" -out "$work/certs/tls.crt" 2> /dev/null

# The load runs beside the profiled program, built as it is.
dotnet build "$root/bench/profiles" -c Release -f net11.0 -nologo -v quiet > /dev/null
load="dotnet $root/bench/profiles/bin/Release/net11.0/Evariops.Kubernetes.Profiles.dll greetings $kubeconfig"

health=$(free_port)
export KUBECONFIG=$kubeconfig KUBE_CONTEXT=test HEALTH_PORT=$health WEBHOOK_PORT=$(free_port) \
  WEBHOOK_CERT_DIR=$work/certs LEASE_NAMESPACE=default POD_NAME=greetings-0 POD_NAMESPACE=default
# The ledger's budget lifted: under the default (5 %), which methods evprof only counts to hold it changes from one run
# to the next (79, then 94 of them), the bytes of those it stops framing leave the reconcile's tree, and its per-call
# bytes moved by 40 % between two runs of the same code. Lifted, it counts only the smallest methods, always the same
# four or five: 14.2 and 14.0 KiB per reconcile, the same in two runs. The CPU it reports is the dearer for it.
# shellcheck disable=SC2086 # EVPROF_ARGS is a list of words on purpose
dotnet evprof run "$root/samples/AotOperator" --aot -f net11.0 -q -o "$output" ${EVPROF_ARGS:---max-overhead 1} \
  --ready-port "$health" --warmup 2 --per GreetingController.ReconcileAsync \
  --load create="$load create $count" --load update="$load update $count" --load steady="sleep 15"

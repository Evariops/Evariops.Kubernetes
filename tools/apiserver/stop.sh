#!/usr/bin/env bash
# Stops what start.sh started in a work directory, by its PID files only (never by process name), and waits for it.
# The logs stay.
#
#   tools/apiserver/stop.sh /tmp/k8s-1.38
set -euo pipefail

work=${1:?usage: stop.sh <workdir>}
for component in kube-controller-manager kube-apiserver etcd; do
  pidfile="$work/$component.pid"
  [ -f "$pidfile" ] || continue
  pid=$(cat "$pidfile")
  if kill -0 "$pid" 2> /dev/null; then
    kill "$pid" 2> /dev/null || true
    for _ in $(seq 1 100); do
      kill -0 "$pid" 2> /dev/null || break
      sleep 0.1
    done
    kill -9 "$pid" 2> /dev/null || true
  fi
  rm -f "$pidfile"
done

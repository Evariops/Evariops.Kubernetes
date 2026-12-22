#!/usr/bin/env bash
# Deletes the kind cluster that start.sh created in a work directory, by the name it recorded there only.
#
#   tools/kind/stop.sh <workdir>
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
work=${1:?usage: stop.sh <workdir>}
[ -f "$work/name" ] || exit 0
kind=$("$here/fetch.sh")
if ! command -v docker > /dev/null && command -v podman > /dev/null; then
  export KIND_EXPERIMENTAL_PROVIDER=podman
fi
"$kind" delete cluster --name "$(cat "$work/name")" --kubeconfig "$work/kubeconfig" > /dev/null 2>&1 || true
rm -f "$work/name"

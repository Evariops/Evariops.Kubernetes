#!/usr/bin/env bash
# The end-to-end tests (T4b, PLAN §6.2): samples/AotOperator's image, as a pull request labelled build-images publishes
# it (pr-images.yml), installed with the chart the sample generates at this commit, on the cluster these arguments name
# and no other. What the run makes and deletes: tests/Evariops.Kubernetes.EndToEnd/EndToEndRun.cs.
#
#   tools/e2e/run.sh --kubeconfig <file> --context <name> --image ghcr.io/evariops/greetings-operator:pr-<n>-<commit> [--keep]
#
# The kubeconfig and its context are required: neither ~/.kube/config nor a current context is ever taken by default.
# The chart's API Priority and Fairness objects are left out: priority levels share the API server's seats by their
# shares, and adding some takes seats from every other level of the cluster.
set -euo pipefail
export LC_ALL=C

root=$(cd "$(dirname "$0")/../.." && pwd)
kubeconfig= context= image= keep=()
while [ $# -gt 0 ]; do
  case $1 in
    --kubeconfig) kubeconfig=$2; shift 2 ;;
    --context) context=$2; shift 2 ;;
    --image) image=$2; shift 2 ;;
    --keep) keep=(--keep); shift ;;
    *) echo "unknown argument $1" >&2; exit 2 ;;
  esac
done
if [ -z "$kubeconfig" ] || [ -z "$context" ] || [ -z "$image" ]; then
  echo "usage: tools/e2e/run.sh --kubeconfig <file> --context <name> --image <repository:tag> [--keep]" >&2
  exit 2
fi

work=$(mktemp -d -t evk-e2e-XXXXXX)
# Offline: generating the chart reads no cluster.
KUBECONFIG=/dev/null dotnet run --project "$root/samples/AotOperator" -c Release -f net10.0 -- generate "$work/generated" > /dev/null
rm -f "$work/generated/chart/templates/apf.yaml"
dotnet build "$root/tests/Evariops.Kubernetes.EndToEnd" -c Release -nologo -v quiet > /dev/null
dotnet "$root/tests/Evariops.Kubernetes.EndToEnd/bin/Release/net10.0/Evariops.Kubernetes.EndToEnd.dll" \
  --kubeconfig "$kubeconfig" --context "$context" --image "$image" --chart "$work/generated/chart" --work "$work" "${keep[@]}"

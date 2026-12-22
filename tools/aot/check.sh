#!/usr/bin/env bash
# Publishes samples/AotAgent and samples/AotOperator in Native AOT, starts a throwaway API server (tools/apiserver), runs
# the contract suite with the published agent through both kubeconfig contexts (token, client certificate), then the
# published operator against the same server (its webhooks called in TLS, its reconcile, its lease, its drain, its stop:
# PLAN L7), and reports the binaries' sizes and the agent's time to a first answer: the AOT budgets of PLAN annex C. A
# binary more than 10 % above its size in sizes.txt fails.
#
#   tools/aot/check.sh [framework] [kubernetes version]     (defaults: net10.0, v1.38.0)
#
# A warning of the AOT compiler fails the publish (TreatWarningsAsErrors).
set -euo pipefail
export LC_ALL=C

root=$(cd "$(dirname "$0")/../.." && pwd)
framework=${1:-net10.0}
version=${2:-v1.38.0}
case "$(uname -m)" in
  x86_64) rid=linux-x64 ;;
  aarch64) rid=linux-arm64 ;;
  *) echo "unsupported machine $(uname -m)" >&2; exit 1 ;;
esac
work=$(mktemp -d)
trap '"$root/tools/apiserver/stop.sh" "$work/server" > /dev/null 2>&1 || true; rm -rf "$work"' EXIT

# Restored without -r, then published without restoring: -r would apply to the whole restore graph, and every library's
# lock file would then name a runtime that a build's restore does not, which a locked restore refuses (NU1004).
# AotAgent declares its runtimes (RuntimeIdentifiers), so this restore covers the publish.
dotnet restore "$root/samples/AotAgent" -nologo -v quiet
dotnet publish "$root/samples/AotAgent" -c Release -f "$framework" -r "$rid" --no-restore -o "$work/bin" -nologo -v quiet
binary="$work/bin/AotAgent"
size=$(stat -c %s "$binary")
dotnet restore "$root/samples/AotOperator" -nologo -v quiet
dotnet publish "$root/samples/AotOperator" -c Release -f "$framework" -r "$rid" --no-restore -o "$work/operator" -nologo -v quiet
operator="$work/operator/AotOperator"
operator_size=$(stat -c %s "$operator")

"$root/tools/apiserver/start.sh" "$version" "$work/server" > /dev/null
"$binary" "$work/server/kubeconfig" test > "$work/token.log"
"$binary" "$work/server/kubeconfig" test-cert > "$work/cert.log"
"$binary" "$work/server/kubeconfig" test --operator "$operator" > "$work/operator.log" || { cat "$work/operator.log" >&2; exit 1; }

echo "framework:     $framework ($rid), Kubernetes $version"
echo "binary:        $(awk -v s="$size" 'BEGIN { printf "%.1f MiB (%d bytes)", s / 1048576, s }')"
echo "first answer:  $(sed -n 's/^first request after \([0-9]*\) ms.*/\1 ms/p' "$work/token.log") (token), $(sed -n 's/^first request after \([0-9]*\) ms.*/\1 ms/p' "$work/cert.log") (client certificate)"
echo "contract:      $(tail -n 1 "$work/token.log") (token); $(tail -n 1 "$work/cert.log") (client certificate)"
echo "operator:      $(awk -v s="$operator_size" 'BEGIN { printf "%.1f MiB (%d bytes)", s / 1048576, s }')"
echo "$(tail -n 1 "$work/operator.log")"

# The sizes against their references. arm64 has none until its runner gives one: it is said, and does not fail.
failed=0
budget() { # program bytes
  local reference
  reference=$(awk -v f="$framework" -v r="$rid" -v p="$1" '$1 == f && $2 == r && $3 == p { print $4 }' "$root/tools/aot/sizes.txt")
  if [[ -z "$reference" ]]; then
    echo "size:          $1 has no reference for $framework $rid in tools/aot/sizes.txt"
    [[ "$rid" != linux-x64 ]] || failed=1
    return
  fi
  echo "size:          $1 $(awk -v s="$2" -v r="$reference" 'BEGIN { printf "%+.1f %% from its reference", 100 * (s - r) / r }')"
  if (( $2 * 10 > reference * 11 )); then
    echo "::error::$1 is $2 bytes on $framework $rid, more than 10 % above the $reference of tools/aot/sizes.txt" >&2
    failed=1
  fi
}
budget AotAgent "$size"
budget AotOperator "$operator_size"
exit $failed

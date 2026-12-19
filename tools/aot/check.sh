#!/usr/bin/env bash
# Publishes samples/AotAgent in Native AOT, starts a throwaway API server (tools/apiserver), runs the contract suite
# with the published binary through both kubeconfig contexts (token, client certificate), and reports the binary's
# size and its time to a first answer: the AOT budgets of PLAN annex C.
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

"$root/tools/apiserver/start.sh" "$version" "$work/server" > /dev/null
"$binary" "$work/server/kubeconfig" test > "$work/token.log"
"$binary" "$work/server/kubeconfig" test-cert > "$work/cert.log"

echo "framework:     $framework ($rid), Kubernetes $version"
echo "binary:        $(awk -v s="$size" 'BEGIN { printf "%.1f MiB (%d bytes)", s / 1048576, s }')"
echo "first answer:  $(sed -n 's/^first request after \([0-9]*\) ms.*/\1 ms/p' "$work/token.log") (token), $(sed -n 's/^first request after \([0-9]*\) ms.*/\1 ms/p' "$work/cert.log") (client certificate)"
echo "contract:      $(tail -n 1 "$work/token.log") (token); $(tail -n 1 "$work/cert.log") (client certificate)"

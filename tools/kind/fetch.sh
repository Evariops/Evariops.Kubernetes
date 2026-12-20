#!/usr/bin/env bash
# Downloads kind into tools/kind/bin and checks it against the sha256 that versions.txt records. Idempotent.
#
#   tools/kind/fetch.sh            prints the binary's path
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
case $(uname -m) in
  x86_64) arch=amd64 ;;
  aarch64 | arm64) arch=arm64 ;;
  *) echo "unsupported architecture $(uname -m)" >&2; exit 1 ;;
esac
read -r version sum < <(awk -v a="$arch" '$1 == "kind" && $3 == a { print $2, $4; exit }' "$here/versions.txt")
[ -n "${sum:-}" ] || { echo "versions.txt pins no kind for $arch" >&2; exit 1; }
binary="$here/bin/kind-$version"
if ! { [ -x "$binary" ] && echo "$sum  $binary" | sha256sum --check --quiet --status; }; then
  mkdir -p "$here/bin"
  tmp=$(mktemp "$binary.XXXXXX")
  curl --fail --silent --show-error --location --retry 3 -o "$tmp" \
    "https://github.com/kubernetes-sigs/kind/releases/download/$version/kind-linux-$arch"
  echo "$sum  $tmp" | sha256sum --check --quiet --status || { rm -f "$tmp"; echo "sha256 mismatch for kind $version" >&2; exit 1; }
  chmod +x "$tmp"
  mv "$tmp" "$binary"
fi
echo "$binary"

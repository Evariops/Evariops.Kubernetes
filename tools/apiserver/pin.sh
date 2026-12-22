#!/usr/bin/env bash
# Adds a Kubernetes version to versions.txt, with the sha256 its publisher gives beside each binary, for the two
# architectures. For a new version to support, and for the nightly's run against the next minor.
#
#   tools/apiserver/pin.sh v1.39.0
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
version=${1:?usage: pin.sh <kubernetes version, e.g. v1.39.0>}
if grep -qE "^kube-apiserver +$version " "$here/versions.txt"; then
  echo "$version is already pinned"
  exit 0
fi
lines=()
for arch in amd64 arm64; do
  for component in kube-apiserver kube-controller-manager; do
    sum=$(curl --fail --silent --show-error --location --retry 3 "https://dl.k8s.io/$version/bin/linux/$arch/$component.sha256")
    [[ "$sum" =~ ^[0-9a-f]{64}$ ]] || { echo "no sha256 for $component $version $arch" >&2; exit 1; }
    lines+=("$(printf '%-23s  %-8s  %s  %s' "$component" "$version" "$arch" "$sum")")
  done
done
# Before etcd, which stays last.
temporary=$(mktemp "$here/versions.txt.XXXXXX")
{
  grep -v '^etcd ' "$here/versions.txt"
  printf '%s\n' "${lines[@]}"
  grep '^etcd ' "$here/versions.txt"
} > "$temporary"
mv "$temporary" "$here/versions.txt"
printf '%s\n' "${lines[@]}"

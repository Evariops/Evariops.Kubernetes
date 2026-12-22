#!/usr/bin/env bash
# Downloads the binaries one Kubernetes version needs (kube-apiserver, kube-controller-manager, etcd) into
# tools/apiserver/bin, and checks each against the sha256 that versions.txt records. Idempotent: a binary already there
# and verified is kept.
#
#   tools/apiserver/fetch.sh v1.38.0
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
version=${1:?usage: fetch.sh <kubernetes version, e.g. v1.38.0>}
case $(uname -m) in
  x86_64) arch=amd64 ;;
  aarch64 | arm64) arch=arm64 ;;
  *) echo "unsupported architecture $(uname -m)" >&2; exit 1 ;;
esac

# The recorded sha256 of a component at a version, for this architecture.
pinned() {
  awk -v c="$1" -v v="$2" -v a="$arch" '$1 == c && $2 == v && $3 == a { print $4 }' "$here/versions.txt"
}

verify() { # file sha256
  echo "$2  $1" | sha256sum --check --quiet --status
}

download() { # url destination sha256
  local tmp
  tmp=$(mktemp "$2.XXXXXX")
  curl --fail --silent --show-error --location --retry 3 -o "$tmp" "$1"
  if ! verify "$tmp" "$3"; then
    rm -f "$tmp"
    echo "sha256 mismatch for $1" >&2
    exit 1
  fi
  mv "$tmp" "$2"
}

bin="$here/bin/$version"
mkdir -p "$bin"
for component in kube-apiserver kube-controller-manager; do
  sum=$(pinned "$component" "$version")
  [ -n "$sum" ] || { echo "versions.txt pins no $component $version for $arch" >&2; exit 1; }
  if [ -f "$bin/$component" ] && verify "$bin/$component" "$sum"; then
    continue
  fi
  download "https://dl.k8s.io/$version/bin/linux/$arch/$component" "$bin/$component" "$sum"
  chmod +x "$bin/$component"
done

etcd_version=$(awk '$1 == "etcd" { print $2; exit }' "$here/versions.txt")
etcd_dir="$here/bin/etcd-$etcd_version"
if [ ! -x "$etcd_dir/etcd" ]; then
  mkdir -p "$etcd_dir"
  archive="$etcd_dir/etcd.tar.gz"
  download "https://github.com/etcd-io/etcd/releases/download/$etcd_version/etcd-$etcd_version-linux-$arch.tar.gz" \
    "$archive" "$(pinned etcd "$etcd_version")"
  tar -xzf "$archive" -C "$etcd_dir" --strip-components=1 "etcd-$etcd_version-linux-$arch/etcd"
  rm -f "$archive"
fi
ln -sfn "../etcd-$etcd_version/etcd" "$bin/etcd"
echo "$bin"

#!/usr/bin/env bash
# Packs Evariops.Formats.SimdJson from a checkout of Evariops.Formats into local-feed, at the version
# 0.1.0-local.<commit>, and writes that version into Directory.Packages.props.
#
#   tools/simdjson/pack-local.sh [path to Evariops.Formats]    (default: ../Evariops.Formats)
#
# A checkout with uncommitted changes gets a version of its own (-dirty.<time>), so that NuGet's global cache, which
# keys a package by its id and version, never serves an older build under the same number.
set -euo pipefail

root=$(cd "$(dirname "$0")/../.." && pwd)
formats=$(cd "${1:-$root/../Evariops.Formats}" && pwd)

commit=$(git -C "$formats" rev-parse --short=7 HEAD)
# "g" before the commit, as git describe writes it: a commit of digits alone with a leading zero is not a valid SemVer
# identifier, and NuGet refuses the version.
version="0.1.0-local.g$commit"
if [ -n "$(git -C "$formats" status --porcelain --untracked-files=no)" ]; then
  version="$version.dirty.$(date -u +%Y%m%d%H%M%S)"
fi

dotnet pack "$formats/src/Evariops.Formats.SimdJson/Evariops.Formats.SimdJson.csproj" -c Release \
  -p:Version="$version" -p:IncludeSymbols=false -o "$root/local-feed"

sed -i -E "s|(<PackageVersion Include=\"Evariops.Formats.SimdJson\" Version=\")[^\"]*(\")|\1$version\2|" \
  "$root/Directory.Packages.props"
echo "Evariops.Formats.SimdJson $version in local-feed"

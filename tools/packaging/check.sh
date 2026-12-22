#!/usr/bin/env bash
# Packs the four packages and checks what a consumer gets (PLAN L0, "Check the package"):
#   - both frameworks, with their XML documentation;
#   - the source generators where they belong (analyzers/dotnet/cs), in Client and in the base package;
#   - the readme and the license in each package, and a symbols package beside it;
#   - the dependencies, exactly: Client -> SimdJson; base -> Client; Hosting -> base; Testing -> Client and base;
#     the packages of this repository at their exact version, since they read each other's internals.
#
#   [PACKAGE_VERSION=0.1.0-preview.1] tools/packaging/check.sh [output directory]   (default: 0.1.0-check, a temporary directory)
#
# A pack warning is an error (TreatWarningsAsErrors), so a readme that stops being found fails here.
set -euo pipefail
export LC_ALL=C

root=$(cd "$(dirname "$0")/../.." && pwd)
output=${1:-$(mktemp -d)}
version=${PACKAGE_VERSION:-0.1.0-check}
mkdir -p "$output"
rm -f "$output"/Evariops.Kubernetes*.nupkg "$output"/Evariops.Kubernetes*.snupkg
dotnet pack "$root/Evariops.Kubernetes.slnx" -c Release -o "$output" -p:Version="$version" -nologo -v quiet

failed=0
fail() {
  echo "error: $1" >&2
  failed=1
}

check() {
  local id=$1 generator=$2 expected=$3
  local package="$output/$id.$version.nupkg"
  [ -f "$package" ] || { fail "$id: no package"; return; }
  [ -f "$output/$id.$version.snupkg" ] || fail "$id: no symbols package"
  local files
  files=$(unzip -Z1 "$package")
  for framework in net10.0 net11.0; do
    grep -qx "lib/$framework/$id.dll" <<< "$files" || fail "$id: no lib/$framework/$id.dll"
    grep -qx "lib/$framework/$id.xml" <<< "$files" || fail "$id: no XML documentation for $framework"
  done
  grep -qx "README.md" <<< "$files" || fail "$id: no readme"
  grep -qx "LICENSE" <<< "$files" || fail "$id: no license"
  if [ -n "$generator" ]; then
    grep -qx "analyzers/dotnet/cs/$generator.dll" <<< "$files" || fail "$id: no analyzers/dotnet/cs/$generator.dll"
  elif grep -q "^analyzers/" <<< "$files"; then
    fail "$id: an analyzer it should not carry"
  fi
  local actual
  actual=$(unzip -p "$package" '*.nuspec' | grep -o '<dependency id="[^"]*" version="[^"]*"' \
    | sed -E 's/<dependency id="([^"]*)" version="([^"]*)"/\1 \2/' | sort -u | paste -sd ';' -)
  if [ "$actual" != "$expected" ]; then
    fail "$id: dependencies are '$actual', expected '$expected'"
  fi
  echo "$id: ok ($actual)"
}

simdjson=$(sed -n 's/.*<PackageVersion Include="Evariops.Formats.SimdJson" Version="\([^"]*\)".*/\1/p' "$root/Directory.Packages.props")
check Evariops.Kubernetes.Client Evariops.Kubernetes.Client.SourceGeneration "Evariops.Formats.SimdJson $simdjson"
check Evariops.Kubernetes Evariops.Kubernetes.SourceGeneration "Evariops.Kubernetes.Client [$version]"
check Evariops.Kubernetes.Hosting "" "Evariops.Kubernetes [$version]"
check Evariops.Kubernetes.Testing "" "Evariops.Kubernetes [$version];Evariops.Kubernetes.Client [$version]"
exit $failed

#!/usr/bin/env bash
# Packs evprof (Evariops.Profiling.Cli) from a checkout of Evariops/profile-line into local-feed, with the ledger's piece
# of C built for this machine, at the version <profile-line's version>-local.<commit>, pins it in
# .config/dotnet-tools.json, and restores it: `dotnet evprof ...` then runs it (PLAN L0, phase LP).
#
#   tools/evprof/pack-local.sh [path to profile-line]    (default: ../profile-line)
#
# Until profile-line publishes the tool to GitHub Packages, this is how the repository gets it. A checkout with
# uncommitted changes gets a version of its own (-dirty.<time>), so that NuGet's cache never serves an older build.
set -euo pipefail
export LC_ALL=C

root=$(cd "$(dirname "$0")/../.." && pwd)
profile=$(cd "${1:-$root/../profile-line}" && pwd)
project="$profile/src/Evariops.Profiling.Cli/Evariops.Profiling.Cli.csproj"

base=$(sed -n 's|.*<Version>\([^<]*\)</Version>.*|\1|p' "$project" | head -n 1)
commit=$(git -C "$profile" rev-parse --short=7 HEAD)
# "g" before the commit, as git describe writes it: a commit of digits alone with a leading zero (0762202) is not a
# valid SemVer identifier, and NuGet refuses the version.
version="$base-local.g$commit"
if [ -n "$(git -C "$profile" status --porcelain --untracked-files=no)" ]; then
  version="$version.dirty.$(date -u +%Y%m%d%H%M%S)"
fi

# The piece of C the ledger reads its clock through under the JIT, for this machine (CI builds both architectures).
case "$(uname -m)" in
  x86_64) rid=linux-x64 ;;
  aarch64) rid=linux-arm64 ;;
  *) echo "unsupported machine $(uname -m)" >&2; exit 1 ;;
esac
native=$(mktemp -d)
trap 'rm -rf "$native"' EXIT
mkdir -p "$native/$rid"
gcc -O2 -fPIC -shared -Wall "$profile/src/Evariops.Profiling/build/native/clock.c" -o "$native/$rid/libevariops_clock.so" -lm -ldl

# From profile-line's own folder: its global.json and nuget.config, as its CI packs it.
(cd "$profile" && dotnet pack "$project" -c Release -p:Version="$version" -p:EvariopsProfilingNativeDir="$native" -o "$root/local-feed" -nologo -v quiet)

mkdir -p "$root/.config"
cat > "$root/.config/dotnet-tools.json" << JSON
{
  "version": 1,
  "isRoot": true,
  "tools": {
    "evariops.profiling.cli": {
      "version": "$version",
      "commands": [
        "evprof"
      ],
      "rollForward": false
    }
  }
}
JSON
dotnet tool restore > /dev/null
echo "evprof $version in local-feed, pinned in .config/dotnet-tools.json"

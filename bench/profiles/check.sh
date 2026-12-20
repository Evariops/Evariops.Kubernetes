#!/usr/bin/env bash
# The profiling scenarios under evprof (PLAN LP, T13), in Native AOT on .NET 11.
#   bench/profiles/check.sh            runs each scenario and compares it with its reference: fails when its bytes grow
#                                      by more than 10 %, or its CPU doubles (bytes are exact; CPU depends on the machine)
#   bench/profiles/check.sh record     runs each scenario and records it as the new reference
#   bench/profiles/check.sh <name>...  only these scenarios
# The references keep the tables a comparison reads (places, methods, types, GC, threads), not the allocation sites and
# CPU stacks, which a run of its own gives when a place needs reading.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
cd "$root"
references=bench/profiles/reference
runs=$(mktemp -d)
trap 'rm -rf "$runs"' EXIT

declare -A operations=(
  [watch-storm]=200000 [idle-passes]=2000000 [status-unchanged]=500000 [status-changed]=200000
  [lease-renewals]=200000 [paged-list]=30 [events-deduplicated]=1000000 [events-distinct]=100000
)
declare -A bytes_threshold=()
record=false
names=()
for argument in "$@"; do
  if [[ $argument == record ]]; then record=true; else names+=("$argument"); fi
done
if [[ ${#names[@]} -eq 0 ]]; then names=(watch-storm idle-passes status-unchanged status-changed lease-renewals paged-list events-deduplicated events-distinct); fi

failed=0
for name in "${names[@]}"; do
  dotnet evprof run bench/profiles --aot -f net11.0 -q -o "$runs/$name" -- "$name" "${operations[$name]}" > "$runs/$name.log" 2>&1 \
    || { echo "$name: the run failed"; cat "$runs/$name.log"; exit 1; }
  trace=$(readlink -f "$runs/$name/latest")
  grep -E "^$name:" "$runs/$name.log" || true
  if $record; then
    rm -rf "${references:?}/$name" && mkdir -p "$references/$name"
    for file in "$trace"/*; do
      case $(basename "$file") in alloc-sites.tsv|cpu-stacks.tsv|README.md) ;; *) cp -r "$file" "$references/$name/" ;; esac
    done
    echo "$name: recorded"
  else
    dotnet evprof diff "$references/$name" "$trace" --by bytes --fail-above "${bytes_threshold[$name]:-10%}" -n 10 || { echo "$name: more bytes than its reference"; failed=1; }
    dotnet evprof diff "$references/$name" "$trace" --by cpu --fail-above 100% -n 5 || { echo "$name: twice the CPU of its reference"; failed=1; }
  fi
done
exit $failed

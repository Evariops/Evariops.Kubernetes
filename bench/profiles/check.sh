#!/usr/bin/env bash
# The profiling scenarios under evprof (PLAN LP, T13), in Native AOT on .NET 11.
#   bench/profiles/check.sh            runs each scenario and compares it with its reference: fails when its bytes grow
#                                      by more than 10 %, or its CPU doubles (bytes are exact; CPU depends on the machine)
#   bench/profiles/check.sh record     runs each scenario and records it as the new reference
#   bench/profiles/check.sh <name>...  only these scenarios; `operator` is samples/AotOperator against a real API server
#                                      (operator.sh, about three minutes): its create and update windows are compared
# The references keep the tables a comparison reads (places, methods, types, GC, threads), not the allocation sites and
# CPU stacks, which a run of its own gives when a place needs reading.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
cd "$root"
references=bench/profiles/reference
runs=$(mktemp -d)
# An --aot build restores the referenced projects with a runtime, which adds a section to their lock files: they are
# put back as they were before the run.
tar -cf "$runs/locks.tar" src/*/packages.lock.json bench/profiles/packages.lock.json
trap 'tar -xf "$runs/locks.tar" -C "$root"; rm -rf "$runs"' EXIT

declare -A operations=(
  [watch-storm]=200000 [idle-passes]=2000000 [status-unchanged]=500000 [status-changed]=200000
  [lease-renewals]=200000 [paged-list]=30 [events-deduplicated]=1000000 [events-distinct]=100000
)
declare -A bytes_threshold=()
# The operator's CPU is sampled from about 100 ms of passes a window, against a real API server: two runs differ by up to
# twice. Its bytes are exact (within 0.2 % from one run to the next) and are the check that matters.
declare -A cpu_threshold=([operator-create]=300% [operator-update]=300%)
record=false
names=()
for argument in "$@"; do
  if [[ $argument == record ]]; then record=true; else names+=("$argument"); fi
done
if [[ ${#names[@]} -eq 0 ]]; then names=(watch-storm idle-passes status-unchanged status-changed lease-renewals paged-list events-deduplicated events-distinct operator); fi

# What a comparison reads: the trace, or with `record` its copy, without the allocation sites and CPU stacks.
compare() {
  local name=$1 trace=$2
  if $record; then
    rm -rf "${references:?}/$name" && mkdir -p "$references/$name"
    for file in "$trace"/*; do
      case $(basename "$file") in alloc-sites.tsv|cpu-stacks.tsv|README.md|windows|load.log) ;; *) cp -r "$file" "$references/$name/" ;; esac
    done
    # The repository is public: no machine's paths in what it keeps.
    sed -i "s#$root#<repo>#g; s#$HOME#~#g" "$references/$name"/*.json "$references/$name"/*.md
    echo "$name: recorded"
  else
    dotnet evprof diff "$references/$name" "$trace" --by bytes --fail-above "${bytes_threshold[$name]:-10%}" -n 10 || { echo "$name: more bytes than its reference"; failed=1; }
    dotnet evprof diff "$references/$name" "$trace" --by cpu --fail-above "${cpu_threshold[$name]:-100%}" -n 5 || { echo "$name: more CPU than its reference allows"; failed=1; }
  fi
}

failed=0
for name in "${names[@]}"; do
  if [[ $name == operator ]]; then
    bench/profiles/operator.sh 500 v1.38.0 "$runs/operator" > "$runs/operator.log" 2>&1 \
      || { echo "operator: the run failed"; tail -n 40 "$runs/operator.log"; exit 1; }
    trace=$(readlink -f "$runs/operator/latest")
    cat "$trace"/windows/*/load.log | grep -E "^greetings" || true
    for window in create update; do compare "operator-$window" "$trace/windows/$window"; done
    continue
  fi
  dotnet evprof run bench/profiles --aot -f net11.0 -q -o "$runs/$name" -- "$name" "${operations[$name]}" > "$runs/$name.log" 2>&1 \
    || { echo "$name: the run failed"; cat "$runs/$name.log"; exit 1; }
  trace=$(readlink -f "$runs/$name/latest")
  grep -E "^$name:" "$runs/$name.log" || true
  compare "$name" "$trace"
done
exit $failed

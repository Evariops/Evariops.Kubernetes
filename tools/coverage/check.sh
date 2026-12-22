#!/usr/bin/env bash
# Runs the two unit suites under the coverage extension of Microsoft.Testing.Platform, adds up what they cover of the
# sources, and fails when Operators, Informers or Coordination is below 90 % of its lines (PLAN section 6.4).
#
#   tools/coverage/check.sh [framework] [percentage]     (defaults: net11.0, 90)
#
# The suites run as they are built (dotnet build -c Release first). The contract is not counted: a line of the engine must
# be run without an API server.
set -euo pipefail

root=$(cd "$(dirname "$0")/../.." && pwd)
framework=${1:-net11.0}
threshold=${2:-90}
results=$(mktemp -d)
trap 'rm -rf "$results"' EXIT

for suite in Client.Tests Tests; do
  dotnet test --project "$root/tests/Evariops.Kubernetes.$suite" -c Release --no-build -f "$framework" \
    --results-directory "$results" --coverage --coverage-output "$suite.xml" --coverage-output-format cobertura \
    --coverage-settings "$root/tools/coverage/settings.xml" >&2
done

python3 -I "$root/tools/coverage/summary.py" "$threshold" "$results/Client.Tests.xml" "$results/Tests.xml"

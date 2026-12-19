#!/usr/bin/env bash
# Declares every new public symbol of the four packages in their PublicAPI.Unshipped.txt (diagnostic RS0016), generated
# code included: the models and the codecs SimdJson's generator writes are public API too. A removed symbol (RS0017)
# is taken out by hand, on purpose: removing API is a decision, written in the release notes (PLAN D10).
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
for project in Client "" Hosting Testing; do
  name="Evariops.Kubernetes${project:+.$project}"
  dotnet format analyzers "$root/src/$name/$name.csproj" --diagnostics RS0016 --severity info --include-generated -v q
done

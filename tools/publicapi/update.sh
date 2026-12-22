#!/usr/bin/env bash
# Brings the PublicAPI.Unshipped.txt of the four packages in line with the code: every new public symbol (RS0016) is
# declared, generated code included, since the models and the codecs SimdJson's generator writes are public API too; and
# a symbol that is gone (RS0017) is taken out, with its count printed for the release notes. PublicAPI.Shipped.txt is
# never touched: removing from it is a breaking change, a decision made by hand (PLAN D10).
#
# It reads the diagnostics of a build rather than run `dotnet format`, whose fix drops the members records generate.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
export DOTNET_CLI_UI_LANGUAGE=en
for project in Client "" Hosting Testing; do
  name="Evariops.Kubernetes${project:+.$project}"
  file="$root/src/$name/PublicAPI.Unshipped.txt"
  # A symbol's first declaration can hide none, so one pass is enough; the build fails on purpose, its output is what
  # counts.
  output=$(dotnet build "$root/src/$name/$name.csproj" -f net11.0 --no-incremental -v q --nologo -p:MaxDiagnostics=100000 2>&1 || true)
  if others=$(grep -E ': error ' <<<"$output" | grep -vE 'RS0016|RS0017|RS0025' | sort -u) && [[ -n $others ]]; then
    printf '%s does not build:\n%s\n' "$name" "$others" >&2
    exit 1
  fi
  { grep -oP "RS0016: Symbol '\K.*(?=' is not part of the declared public API)" <<<"$output" || true; } | sort -u >"$file.added"
  { grep -oP "RS0017: Symbol '\K.*(?=' is part of the declared API, but is either not public or could not be found)" <<<"$output" || true; } | sort -u >"$file.gone"
  { echo '#nullable enable'; { grep -vxF -f "$file.gone" "$file" || true; cat "$file.added"; } | grep -v '^#nullable enable$' | LC_ALL=C sort -u; } >"$file.new"
  printf '%s: %s added, %s gone\n' "$name" "$(wc -l <"$file.added")" "$(wc -l <"$file.gone")"
  mv "$file.new" "$file"
  rm "$file.added" "$file.gone"
done

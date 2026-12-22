#!/usr/bin/env bash
# Packs and checks the packages (check.sh), then builds and runs tests/Packaging/Consumer against them, outside the
# repository, under SDK 10 (net10.0) and SDK 11 (net11.0): PLAN AOT-11. A private package cache keeps an older pack of
# the same version out.
#
#   tools/packaging/consume.sh
set -euo pipefail
export LC_ALL=C

root=$(cd "$(dirname "$0")/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
"$root/tools/packaging/check.sh" "$work/feed" > /dev/null

for sdk in 10 11; do
  project="$work/sdk$sdk"
  cp -r "$root/tests/Packaging/Consumer" "$project"
  sed -i "s|<TargetFramework>net10.0</TargetFramework>|<TargetFramework>net$sdk.0</TargetFramework>|" "$project/Consumer.csproj"
  cat > "$project/global.json" << JSON
{ "sdk": { "version": "$sdk.0.100", "rollForward": "latestFeature", "allowPrerelease": false } }
JSON
  cat > "$project/nuget.config" << XML
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$work/feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="Evariops.Kubernetes*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
XML
  (
    cd "$project"
    export NUGET_PACKAGES="$work/packages" DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
    echo "SDK $(dotnet --version), net$sdk.0:"
    dotnet run -c Release -p:EvariopsKubernetesVersion=0.1.0-check -v quiet
  )
done

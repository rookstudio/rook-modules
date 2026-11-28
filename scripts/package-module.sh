#!/usr/bin/env bash
# Build the optional account-provider modules. The base launcher is a sibling checkout; these
# modules are never part of the base artifact.
set -euo pipefail
cd "$(dirname "$0")/.."
out="artifacts/modules"
rm -rf "$out"
mkdir -p "$out" "registries/accounts/packages"

for module in accounts.elyby:Re.Module.Accounts.ElyBy \
              accounts.microsoft:Re.Module.Accounts.Microsoft; do
  id=${module%%:*}
  project=${module#*:}
  dotnet publish "modules/$project/$project.csproj" \
    --configuration Release \
    --runtime linux-x64 \
    --self-contained false \
    -p:DebugType=None \
    -p:DebugSymbols=false \
    --output "$out/$id" \
    --nologo
  find "$out/$id" -type f \( -name '*.pdb' -o -name '*.xml' \) -delete
  tar --sort=name --mtime='@0' --owner=0 --group=0 --numeric-owner \
    -C "$out" -czf "$out/$id-1.0.0.tar.gz" "$id"
  cp "$out/$id-1.0.0.tar.gz" "registries/accounts/packages/"
done

printf 'packages: %s\n' "$out"

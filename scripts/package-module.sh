#!/usr/bin/env bash
# Build the optional official account-provider modules. The base launcher is a sibling checkout;
# these modules are never part of the base artifact. Third-party providers can use the same
# package/registry shape from their own repository.
set -euo pipefail
cd "$(dirname "$0")/.."
out="artifacts/modules"
rm -rf "$out"
mkdir -p "$out" "registries/accounts/packages"

pack() {
  local id="$1"
  local project="$2"
  dotnet publish "$project" \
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
  cp "$out/$id-1.0.0.tar.gz" registries/accounts/packages/
}

pack accounts.microsoft modules/Re.Module.Accounts.Microsoft/Re.Module.Accounts.Microsoft.csproj
pack accounts.elyby modules/Re.Module.Accounts.ElyBy/Re.Module.Accounts.ElyBy.csproj

printf 'packages: %s\n' "$out"

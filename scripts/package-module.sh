#!/usr/bin/env bash
# Build the optional official account-provider modules. The base launcher is a sibling checkout;
# these modules are never part of the base artifact. Community providers live in rook-community.
set -euo pipefail
cd "$(dirname "$0")/.."
out="artifacts/modules"
rm -rf "$out"
mkdir -p "$out" "registries/accounts/packages"

dotnet publish modules/Re.Module.Accounts.Microsoft/Re.Module.Accounts.Microsoft.csproj \
  --configuration Release \
  --runtime linux-x64 \
  --self-contained false \
  -p:DebugType=None \
  -p:DebugSymbols=false \
  --output "$out/accounts.microsoft" \
  --nologo
find "$out/accounts.microsoft" -type f \( -name '*.pdb' -o -name '*.xml' \) -delete
tar --sort=name --mtime='@0' --owner=0 --group=0 --numeric-owner \
  -C "$out" -czf "$out/accounts.microsoft-1.0.0.tar.gz" accounts.microsoft
cp "$out/accounts.microsoft-1.0.0.tar.gz" registries/accounts/packages/

printf 'packages: %s\n' "$out"

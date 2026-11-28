#!/usr/bin/env bash
# Build the standalone Ely.by module package. The base launcher is a sibling checkout; the
# provider never ships in the base artifact.
set -euo pipefail
cd "$(dirname "$0")/.."
root=$(pwd)
out="$root/artifacts/modules"
rm -rf "$out"
mkdir -p "$out"
dotnet publish modules/Re.Module.Accounts.ElyBy/Re.Module.Accounts.ElyBy.csproj \
  --configuration Release \
  --runtime linux-x64 \
  --self-contained false \
  -p:DebugType=None \
  -p:DebugSymbols=false \
  --output "$out/accounts.elyby" \
  --nologo
find "$out" -type f \( -name '*.pdb' -o -name '*.xml' \) -delete
tar --sort=name --mtime='@0' --owner=0 --group=0 --numeric-owner \
  -C "$out" -czf "$out/accounts.elyby-1.0.0.tar.gz" accounts.elyby
printf 'package: %s\n' "$out/accounts.elyby-1.0.0.tar.gz"

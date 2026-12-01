#!/usr/bin/env bash
# Build the optional official account-provider modules. The base launcher is a sibling checkout;
# these modules are never part of the base artifact. Third-party providers can use the same
# package/registry shape from their own repository.
set -euo pipefail
cd "$(dirname "$0")/.."
out="artifacts/modules"
stage="$(pwd)/artifacts/modules/publish"
rm -rf "$out"
mkdir -p "$stage/modules" "registries/accounts/packages" "registries/steam/packages"

# The launcher supplies platform assemblies to every module. Publish into a staging tree and let
# the launcher's provenance helper remove those shared copies; the package then contains only the
# module assemblies and its private dependencies.
rook_root=${RookRoot:-../rook}
[ -x "$rook_root/scripts/check-module-provenance.sh" ] || {
  printf 'package-module: provenance helper not found under %s\n' "$rook_root" >&2
  exit 1
}

pack() {
  local id="$1"
  local project="$2"
  dotnet publish "$project" \
    --configuration Release \
    --runtime linux-x64 \
    --self-contained false \
    -p:DebugType=None \
    -p:DebugSymbols=false \
    --output "$stage/modules/$id" \
    --nologo
  find "$stage/modules/$id" -type f \( -name '*.pdb' -o -name '*.xml' \) -delete
}

pack accounts.microsoft modules/Re.Module.Accounts.Microsoft/Re.Module.Accounts.Microsoft.csproj
pack accounts.elyby modules/Re.Module.Accounts.ElyBy/Re.Module.Accounts.ElyBy.csproj
pack steam modules/Re.Module.Steam/Re.Module.Steam.csproj
"$rook_root/scripts/check-module-provenance.sh" --strip "$stage"
if [ -n "${RL_MODULE_SIGNING_KEY:-}" ]; then
  "$rook_root/scripts/sign-module.sh" "$stage/modules/accounts.microsoft" "$RL_MODULE_SIGNING_KEY"
  "$rook_root/scripts/sign-module.sh" "$stage/modules/accounts.elyby" "$RL_MODULE_SIGNING_KEY"
  "$rook_root/scripts/sign-module.sh" "$stage/modules/steam" "$RL_MODULE_SIGNING_KEY"
else
  printf 'package-module: modules are unsigned (set RL_MODULE_SIGNING_KEY to sign)\n' >&2
fi
for id in accounts.microsoft accounts.elyby steam; do
  tar --sort=name --mtime='@0' --owner=0 --group=0 --numeric-owner \
    -C "$stage/modules" -czf "$out/$id-1.0.0.tar.gz" "$id"
done
cp "$out/accounts.microsoft-1.0.0.tar.gz" "registries/accounts/packages/"
cp "$out/accounts.elyby-1.0.0.tar.gz" "registries/accounts/packages/"
cp "$out/steam-1.0.0.tar.gz" "registries/steam/packages/"
rm -rf "$stage"

printf 'packages: %s\n' "$out"

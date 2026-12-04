#!/usr/bin/env bash
# Build the optional official account-provider modules. The base launcher is a sibling checkout;
# these modules are never part of the base artifact. Third-party providers can use the same
# package/registry shape from their own repository.
set -euo pipefail
cd "$(dirname "$0")/.."

rid=${RID:-linux-x64}
portable=false
if [ "${RL_MODULE_PORTABLE:-0}" = 1 ]; then
  portable=true
fi
while [ $# -gt 0 ]; do
  case "$1" in
    --portable)
      portable=true
      shift
      ;;
    --rid)
      [ $# -ge 2 ] || { printf 'package-module: --rid needs a value\n' >&2; exit 2; }
      rid=$2
      shift 2
      ;;
    --rid=*)
      rid=${1#*=}
      shift
      ;;
    --*)
      printf 'package-module: unknown option %s\n' "$1" >&2
      exit 2
      ;;
    *)
      printf 'package-module: unexpected argument %s\n' "$1" >&2
      exit 2
      ;;
  esac
done
[ -n "$rid" ] || { printf 'package-module: RID cannot be empty\n' >&2; exit 2; }

out="artifacts/modules"
stage="$(pwd)/artifacts/modules/publish"
rm -rf "$out"
mkdir -p "$stage/modules" "registries/accounts/packages" "registries/steam/packages" \
  "registries/library/packages"

# The launcher supplies platform assemblies to every module. Publish into a staging tree and let
# the launcher's provenance helper remove those shared copies; the package then contains only the
# module assemblies and its private dependencies.
rook_root=${RookRoot:-../rook}
[ -x "$rook_root/scripts/check-module-provenance.sh" ] || {
  printf 'package-module: provenance helper not found under %s\n' "$rook_root" >&2
  exit 1
}

command -v jq >/dev/null || {
  printf 'package-module: jq is required to read module versions\n' >&2
  exit 1
}
version_of() {
  local version
  version=$(jq -r '.version // empty' "modules/$1/module.json")
  [ -n "$version" ] || {
    printf 'package-module: modules/%s/module.json has no version\n' "$1" >&2
    exit 1
  }
  printf '%s\n' "$version"
}

# The package archive and the registry source entry must describe the same release. Fail before
# building rather than publishing an archive the registry cannot resolve.
assert_registry_entry() {
  local registry=$1 id=$2 version=$3
  local entry="registries/$registry/modules/$id.json"
  [ -f "$entry" ] || {
    printf 'package-module: %s has no registry source entry at %s\n' "$id" "$entry" >&2
    exit 1
  }
  local entry_version entry_url
  entry_version=$(jq -r '.version // empty' "$entry")
  entry_url=$(jq -r '.package.url // empty' "$entry")
  [ "$entry_version" = "$version" ] || {
    printf 'package-module: registry %s declares version %s but module.json is %s\n' \
      "$entry" "$entry_version" "$version" >&2
    exit 1
  }
  case "$entry_url" in
    *"$id-$version.tar.gz") ;;
    *)
      printf 'package-module: registry %s package url %s does not point at %s\n' \
        "$entry" "$entry_url" "$id-$version.tar.gz" >&2
      exit 1
      ;;
  esac
}

microsoft_version=$(version_of Re.Module.Accounts.Microsoft)
elyby_version=$(version_of Re.Module.Accounts.ElyBy)
steam_version=$(version_of Re.Module.Steam)
library_version=$(version_of Re.Module.Library)
assert_registry_entry accounts accounts.microsoft "$microsoft_version"
assert_registry_entry accounts accounts.elyby "$elyby_version"
assert_registry_entry steam steam "$steam_version"
assert_registry_entry library library "$library_version"

pack() {
  local id="$1"
  local project="$2"
  local version="$3"
  local publish_args=(
    --configuration Release
    --self-contained false
    -p:DebugType=None
    -p:DebugSymbols=false
    -p:ModuleVersion="$version"
    --output "$stage/modules/$id"
    --nologo
  )
  if [ "$portable" = false ]; then
    publish_args+=(--runtime "$rid")
  fi
  dotnet publish "$project" "${publish_args[@]}"
  find "$stage/modules/$id" -type f \( -name '*.pdb' -o -name '*.xml' \) -delete
}

pack accounts.microsoft modules/Re.Module.Accounts.Microsoft/Re.Module.Accounts.Microsoft.csproj "$microsoft_version"
pack accounts.elyby modules/Re.Module.Accounts.ElyBy/Re.Module.Accounts.ElyBy.csproj "$elyby_version"
pack steam modules/Re.Module.Steam/Re.Module.Steam.csproj "$steam_version"
pack library modules/Re.Module.Library/Re.Module.Library.csproj "$library_version"

"$rook_root/scripts/check-module-provenance.sh" --strip "$stage"
if [ -n "${RL_MODULE_SIGNING_KEY:-}" ]; then
  "$rook_root/scripts/sign-module.sh" "$stage/modules/accounts.microsoft" "$RL_MODULE_SIGNING_KEY"
  "$rook_root/scripts/sign-module.sh" "$stage/modules/accounts.elyby" "$RL_MODULE_SIGNING_KEY"
  "$rook_root/scripts/sign-module.sh" "$stage/modules/steam" "$RL_MODULE_SIGNING_KEY"
  "$rook_root/scripts/sign-module.sh" "$stage/modules/library" "$RL_MODULE_SIGNING_KEY"
else
  printf 'package-module: modules are unsigned (set RL_MODULE_SIGNING_KEY to sign)\n' >&2
fi
package() {
  local id=$1 version=$2
  local archive="$out/$id-$version.tar.gz"
  tar --sort=name --mtime='@0' --owner=0 --group=0 --numeric-owner \
    -C "$stage/modules" -czf "$archive" "$id"
  [ -s "$archive" ] || {
    printf 'package-module: archive %s is empty\n' "$archive" >&2
    exit 1
  }
}
package accounts.microsoft "$microsoft_version"
package accounts.elyby "$elyby_version"
package steam "$steam_version"
package library "$library_version"
cp "$out/accounts.microsoft-$microsoft_version.tar.gz" "registries/accounts/packages/"
cp "$out/accounts.elyby-$elyby_version.tar.gz" "registries/accounts/packages/"
cp "$out/steam-$steam_version.tar.gz" "registries/steam/packages/"
cp "$out/library-$library_version.tar.gz" "registries/library/packages/"
for copied in \
  "registries/accounts/packages/accounts.microsoft-$microsoft_version.tar.gz" \
  "registries/accounts/packages/accounts.elyby-$elyby_version.tar.gz" \
  "registries/steam/packages/steam-$steam_version.tar.gz" \
  "registries/library/packages/library-$library_version.tar.gz"; do
  [ -s "$copied" ] || {
    printf 'package-module: copy %s is missing\n' "$copied" >&2
    exit 1
  }
done
rm -rf "$stage"

printf 'packages: %s\n' "$out"

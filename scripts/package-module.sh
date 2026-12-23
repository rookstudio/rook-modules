#!/usr/bin/env bash
# Build the official registry modules. The base launcher is a sibling checkout; manifests that
# declare distribution: bundled (library, library.local, proton) ship in the base artifact instead
# and are skipped here. Third-party providers can use the same package/registry shape from their
# own repository.
#
# Usage: scripts/package-module.sh [--portable] [--rid RID] [--list] [module-id ...]
#
# No module ids packages every release module; naming ids packages only those, including a
# developer-only module named explicitly. A module whose registry source is disabled or declares
# the developer channel is skipped by default so the release bundle never re-adds it silently.
# --list prints the resolved module ids without building. The project list, versions and
# registry homes are read from modules/*/module.json and registries/*/modules/*.json, never from a
# hardcoded table, so adding a module here does not require editing this script.
set -euo pipefail
cd "$(dirname "$0")/.."

rid=${RID:-linux-x64}
portable=false
if [ "${RL_MODULE_PORTABLE:-0}" = 1 ]; then
  portable=true
fi
list_only=false
requested=()
while [ $# -gt 0 ]; do
  case "$1" in
    --portable)
      portable=true
      shift
      ;;
    --list)
      list_only=true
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
      requested+=("$1")
      shift
      ;;
  esac
done
[ -n "$rid" ] || { printf 'package-module: RID cannot be empty\n' >&2; exit 2; }

command -v jq >/dev/null || {
  printf 'package-module: jq is required to read module manifests\n' >&2
  exit 1
}

out="artifacts/modules"
stage="$(pwd)/artifacts/modules/publish"

# The launcher supplies platform assemblies to every module. Publish into a staging tree and let
# the launcher's provenance helper remove those shared copies; the package then contains only the
# module assemblies and its private dependencies.
rook_root=${RookRoot:-../rook}

# Parallel indexed arrays rather than an associative map: the module ids are few, and the lookup
# keeps this script readable without relying on hashed-array ordering.
module_ids=()
module_projects=()
module_versions=()
module_registries=()
module_entries=()
module_skip_default=()
module_skip_reason=()

index_of() {
  local wanted=$1 i
  for i in "${!module_ids[@]}"; do
    if [ "${module_ids[$i]}" = "$wanted" ]; then
      printf '%s\n' "$i"
      return 0
    fi
  done
  return 1
}

# One pass over the module projects: read the id from the manifest, then locate the single child
# registry entry that resolves it. A missing or duplicated entry is a packaging error: the archive
# would be produced but no registry could point at it.
for project in modules/*/Re.Module.*.csproj; do
  [ -f "$project" ] || continue
  manifest="$(dirname "$project")/module.json"
  [ -f "$manifest" ] || {
    printf 'package-module: %s has no module.json\n' "$project" >&2
    exit 1
  }
  id=$(jq -r '.id // empty' "$manifest")
  version=$(jq -r '.version // empty' "$manifest")
  [ -n "$id" ] || { printf 'package-module: %s has no id\n' "$manifest" >&2; exit 1; }
  [ -n "$version" ] || {
    printf 'package-module: %s has no version\n' "$manifest" >&2
    exit 1
  }
  if [ "$(jq -r '.distribution // "registry"' "$manifest")" = bundled ]; then
    continue
  fi

  entry=
  for candidate in registries/*/modules/"$id".json; do
    [ -f "$candidate" ] || continue
    [ -z "$entry" ] || {
      printf 'package-module: %s has more than one registry entry (%s, %s)\n' \
        "$id" "$entry" "$candidate" >&2
      exit 1
    }
    entry=$candidate
  done
  [ -n "$entry" ] || {
    printf 'package-module: %s has no registry source entry under registries/*/modules\n' \
      "$id" >&2
    exit 1
  }
  registry=${entry#registries/}
  registry=${registry%%/*}

  skip_default=false
  skip_reason=
  source="registries/$registry/source.json"
  if [ -f "$source" ]; then
    enabled=$(jq -r '.enabled != false' "$source")
    developer_only=$(jq -r '.developerOnly == true' "$source")
    channel=$(jq -r '.channel // empty' "$source")
    if [ "$enabled" != true ]; then
      skip_default=true
      skip_reason="disabled${channel:+ ($channel channel)}"
    elif [ "$developer_only" = true ] || [ "$channel" = developer ]; then
      skip_default=true
      skip_reason="developer-only${channel:+ ($channel channel)}"
    fi
  fi

  module_ids+=("$id")
  module_projects+=("$project")
  module_versions+=("$version")
  module_registries+=("$registry")
  module_entries+=("$entry")
  module_skip_default+=("$skip_default")
  module_skip_reason+=("$skip_reason")
done
[ ${#module_ids[@]} -gt 0 ] || {
  printf 'package-module: no module projects found under modules/\n' >&2
  exit 1
}

ids=()
if [ ${#requested[@]} -eq 0 ]; then
  for i in "${!module_ids[@]}"; do
    if [ "${module_skip_default[$i]}" = true ]; then
      printf 'package-module: skipping %s module %s (registry %s); pass its id explicitly to package it\n' \
        "${module_skip_reason[$i]}" "${module_ids[$i]}" "${module_registries[$i]}" >&2
      continue
    fi
    ids+=("${module_ids[$i]}")
  done
else
  for id in "${requested[@]}"; do
    i=$(index_of "$id") || {
      printf 'package-module: unknown module id %s (known: %s)\n' \
        "$id" "$(printf '%s ' "${module_ids[@]}")" >&2
      exit 1
    }
    ids+=("$id")
    if [ "${module_skip_default[$i]}" = true ]; then
      printf 'package-module: explicitly packaging %s module %s (registry %s)\n' \
        "${module_skip_reason[$i]}" "$id" "${module_registries[$i]}" >&2
    fi
  done
fi

unique=()
for id in "${ids[@]}"; do
  duplicate=false
  for seen in "${unique[@]}"; do
    if [ "$seen" = "$id" ]; then
      duplicate=true
    fi
  done
  [ "$duplicate" = true ] || unique+=("$id")
done
ids=()
if [ ${#unique[@]} -gt 0 ]; then
  while IFS= read -r id; do
    [ -n "$id" ] || continue
    ids+=("$id")
  done < <(printf '%s\n' "${unique[@]}" | sort)
fi
[ ${#ids[@]} -gt 0 ] || {
  printf 'package-module: no modules selected\n' >&2
  exit 1
}
if [ "$list_only" = true ]; then
  printf '%s\n' "${ids[@]}"
  exit 0
fi

[ -x "$rook_root/scripts/check-module-provenance.sh" ] || {
  printf 'package-module: provenance helper not found under %s\n' "$rook_root" >&2
  exit 1
}

# The package archive and the registry source entry must describe the same release. Fail before
# building rather than publishing an archive the registry cannot resolve.
assert_registry_entry() {
  local id=$1 version=$2 i entry entry_version entry_url
  i=$(index_of "$id") || {
    printf 'package-module: unknown module id %s\n' "$id" >&2
    exit 1
  }
  entry=${module_entries[$i]}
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

rm -rf "$out"
mkdir -p "$stage/modules"
for id in "${ids[@]}"; do
  i=$(index_of "$id")
  assert_registry_entry "$id" "${module_versions[$i]}"
  mkdir -p "registries/${module_registries[$i]}/packages"
done

pack() {
  local id="$1" i project version
  i=$(index_of "$id")
  project=${module_projects[$i]}
  version=${module_versions[$i]}
  if [ "$id" = recipes ]; then
    command -v python3 >/dev/null || {
      printf 'package-module: python3 is required to verify the pack index\n' >&2
      exit 1
    }
    python3 scripts/build-pack-index.py --check || {
      printf 'package-module: pack index is stale\n' >&2
      exit 1
    }
  fi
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
  "$rook_root/scripts/package-module-view.sh" "$(dirname "$project")" "$stage/modules/$id" "$version"
  find "$stage/modules/$id" -type f \( -name '*.pdb' -o -name '*.xml' \) -delete
  if [ "$id" = netplay ]; then
    case "$rid" in
      win-*)
        [ -f "$stage/modules/$id/net/rook-net.exe" ] || {
          printf 'package-module: %s has no Windows rook-net.exe sidecar; build the MSVC target\n' \
            "$id" >&2
          exit 1
        }
        ;;
      *)
        [ -f "$stage/modules/$id/net/rook-net" ] || {
          printf 'package-module: %s has no Linux rook-net sidecar; run scripts/build-net.sh first\n' \
            "$id" >&2
          exit 1
        }
        if [ ! -f "$stage/modules/$id/net/rook-net.exe" ] \
            && [ "${RL_NET_ALLOW_LINUX_ONLY:-0}" != 1 ]; then
          printf 'package-module: %s has no Windows rook-net.exe sidecar; build the MSVC target\n' \
            "$id" >&2
          printf '  or set RL_NET_ALLOW_LINUX_ONLY=1 for a deliberately Linux-only development package\n' \
            >&2
          exit 1
        fi
        ;;
    esac
  fi
}

for id in "${ids[@]}"; do
  pack "$id"
done

"$rook_root/scripts/check-module-provenance.sh" --strip "$stage"
if [ "${RL_REQUIRE_SIGNED_MODULES:-0}" = 1 ] && [ -z "${RL_MODULE_SIGNING_KEY:-}" ]; then
  printf 'package-module: RL_REQUIRE_SIGNED_MODULES=1 but RL_MODULE_SIGNING_KEY is not set\n' >&2
  printf 'package-module: refusing to produce an installable release archive unsigned\n' >&2
  exit 1
fi
if [ -n "${RL_MODULE_SIGNING_KEY:-}" ]; then
  [ -x "$rook_root/scripts/sign-module.sh" ] || {
    printf 'package-module: signing helper not found under %s\n' "$rook_root" >&2
    exit 1
  }
  for id in "${ids[@]}"; do
    "$rook_root/scripts/sign-module.sh" "$stage/modules/$id" "$RL_MODULE_SIGNING_KEY"
  done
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

for id in "${ids[@]}"; do
  i=$(index_of "$id")
  version=${module_versions[$i]}
  registry=${module_registries[$i]}
  package "$id" "$version"
  copied="registries/$registry/packages/$id-$version.tar.gz"
  cp "$out/$id-$version.tar.gz" "registries/$registry/packages/"
  [ -s "$copied" ] || {
    printf 'package-module: copy %s is missing\n' "$copied" >&2
    exit 1
  }
done
rm -rf "$stage"

printf 'packages: %s\n' "$out"

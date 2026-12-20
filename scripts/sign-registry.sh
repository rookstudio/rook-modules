#!/usr/bin/env bash
# Sign one or more child registries. The private key never enters this repository.
#
# Usage: scripts/sign-registry.sh [--key /path/to/key.pem] [--list] [registry-id ...]
#
# No registry id signs every enabled release child registry that exists under registries/;
# disabled and developer-only sources are skipped so normal signing never pulls the developer
# channel into the release. Naming ids signs only those, including a developer-only id named
# explicitly. --list prints the resolved registry ids without needing a key or building.
# The key comes from --key or RL_MODULE_SIGNING_KEY. A bare path to a PEM key is still accepted as
# the first argument for callers that predate the id argument.
set -euo pipefail
cd "$(dirname "$0")/.."

usage() {
  printf 'Usage: %s [--key /secure/registry-private.pem] [--list] [registry-id ...]\n' "$0" >&2
  exit 1
}

key=${RL_MODULE_SIGNING_KEY:-}
list_only=false
ids=()
while [ $# -gt 0 ]; do
  case "$1" in
    --key)
      [ $# -ge 2 ] || { printf 'sign-registry: --key needs a value\n' >&2; exit 2; }
      key=$2
      shift 2
      ;;
    --key=*)
      key=${1#*=}
      shift
      ;;
    --list)
      list_only=true
      shift
      ;;
    -*)
      printf 'sign-registry: unknown option %s\n' "$1" >&2
      exit 2
      ;;
    *)
      if [ -f "$1" ] && grep -q 'PRIVATE KEY' "$1"; then
        key=$1
      else
        ids+=("$1")
      fi
      shift
      ;;
  esac
done

command -v jq >/dev/null || {
  printf 'sign-registry: jq is required to read source.json\n' >&2
  exit 1
}

if [ ${#ids[@]} -eq 0 ]; then
  for dir in registries/*/; do
    [ -f "$dir/source.json" ] || continue
    source="$dir/source.json"
    if [ "$(jq -r '.enabled != false' "$source")" != true ] \
        || [ "$(jq -r '.developerOnly == true' "$source")" = true ] \
        || [ "$(jq -r '.channel // empty' "$source")" = developer ]; then
      printf 'sign-registry: skipping disabled or developer-only registry %s\n' \
        "$(basename "$dir")" >&2
      continue
    fi
    ids+=("$(basename "$dir")")
  done
fi
[ ${#ids[@]} -gt 0 ] || {
  printf 'sign-registry: no child registries under registries/\n' >&2
  exit 1
}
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
while IFS= read -r id; do
  [ -n "$id" ] || continue
  ids+=("$id")
done < <(printf '%s\n' "${unique[@]}" | sort)

for id in "${ids[@]}"; do
  if [[ ! "$id" =~ ^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$ ]]; then
    printf 'sign-registry: invalid registry id %s\n' "$id" >&2
    exit 1
  fi
  source="registries/$id/source.json"
  [ -f "$source" ] || {
    printf 'sign-registry: unknown registry id %s (no %s)\n' "$id" "$source" >&2
    exit 1
  }
  jq -e --arg id "$id" '.id == $id' "$source" >/dev/null 2>&1 || {
    printf 'sign-registry: %s does not declare id %s\n' "$source" "$id" >&2
    exit 1
  }
done

if [ "$list_only" = true ]; then
  printf '%s\n' "${ids[@]}"
  exit 0
fi

[ -n "$key" ] && [ -f "$key" ] && grep -q 'PRIVATE KEY' "$key" || {
  printf 'sign-registry: missing or invalid private key\n' >&2
  usage
}

for id in "${ids[@]}"; do
  source="registries/$id/source.json"
  [ -f "$source" ] || {
    printf 'sign-registry: no source for %s at %s\n' "$id" "$source" >&2
    exit 1
  }
  name=$(jq -r '.registryName // .displayName // empty' "$source")
  [ -n "$name" ] || name=$id
  ./scripts/build-registry.py --dir "registries/$id" --name "$name" --key "$key"
done

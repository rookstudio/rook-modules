#!/usr/bin/env bash
# Build a standalone developer-only registry feed for the `dev` module.
#
# The `dev` module uses a separate developer channel: registries/dev/source.json is disabled and
# marked channel: developer / developerOnly: true, so the normal root index, release bundle and
# official add-ons never include it. This script is the explicit developer path. It refuses to
# write inside either source checkout or as an ancestor of the workspace, $HOME or $TMPDIR, and it
# never rebuilds the normal catalog.
#
# Usage: scripts/build-dev-registry.sh --out DIR [--package FILE] [--key PEM] [--rl PATH]
#          [--rid RID] [--portable] [--name NAME] [--issued-at TIME] [--force]
#
# Without --package, the dev module is packed from source with `rl module pack` (located from
# --rl, RL_BINARY, PATH or ../rook/artifacts/rl-publish/rl). The output is a standalone registry:
#   DIR/index.json                              signed/unsigned root index (schema 2)
#   DIR/registries/dev/registry.json            child registry for `dev` (schema 3)
#   DIR/registries/dev/packages/dev-<ver>.tar.gz
#
# This feed is explicit developer input only. Point a launcher at it with --registry DIR/index.json
# or RL_REGISTRY; it is never part of the default index or release bundle.
set -euo pipefail
caller_pwd=$(pwd -P)
modules_root=$(cd "$(dirname "$0")/.." && pwd -P)
cd "$modules_root"

abs_path() {
  case "$1" in
    /*) realpath -m -- "$1" ;;
    *) realpath -m -- "$caller_pwd/$1" ;;
  esac
}

# True when $1 is $2 or lies inside $2.
is_within() {
  local child=$1 parent=$2
  [ "$child" = "$parent" ] && return 0
  [ "$parent" = "/" ] && return 0
  case "$child/" in
    "$parent/"*) return 0 ;;
  esac
  return 1
}

# True when $1 is $2 or an ancestor of $2.
is_ancestor_or_equal() {
  local candidate=$1 protected=$2
  [ "$candidate" = "$protected" ] && return 0
  [ "$candidate" = "/" ] && return 0
  case "$protected/" in
    "$candidate/"*) return 0 ;;
  esac
  return 1
}

# Only a prior feed emitted by this script may be replaced by --force. Refuse arbitrary
# directories so a mistaken --out/--force cannot delete unrelated user or build data.
is_dev_feed() {
  python3 - "$1" <<'PY'
import hashlib
import json
import pathlib
import re
import sys

root = pathlib.Path(sys.argv[1])


def fail():
    sys.exit(1)


try:
    if not root.is_dir() or root.is_symlink():
        fail()
    if {path.name for path in root.iterdir()} != {"index.json", "registries"}:
        fail()
    registries = root / "registries"
    if not registries.is_dir() or registries.is_symlink():
        fail()
    if {path.name for path in registries.iterdir()} != {"dev"}:
        fail()
    dev = registries / "dev"
    if not dev.is_dir() or dev.is_symlink():
        fail()
    if {path.name for path in dev.iterdir()} != {"registry.json", "packages"}:
        fail()
    index_bytes = (root / "index.json").read_bytes()
    child_bytes = (dev / "registry.json").read_bytes()
    index = json.loads(index_bytes)
    child = json.loads(child_bytes)
    if not isinstance(index, dict) or not isinstance(child, dict):
        fail()
    if index.get("kind") != "re.module-registry-index" or index.get("schemaVersion") != 2:
        fail()
    entries = index.get("registries")
    if not isinstance(entries, list) or len(entries) != 1 or not isinstance(entries[0], dict):
        fail()
    entry = entries[0]
    if entry.get("id") != "dev" or entry.get("url") != "registries/dev/registry.json":
        fail()
    if entry.get("sha256") != hashlib.sha256(child_bytes).hexdigest():
        fail()
    if child.get("kind") != "re.module-registry" or child.get("schemaVersion") != 3:
        fail()
    modules = child.get("modules")
    if not isinstance(modules, list) or len(modules) != 1 or not isinstance(modules[0], dict):
        fail()
    module = modules[0]
    version = module.get("version")
    package = module.get("package")
    if module.get("id") != "dev" or not isinstance(version, str) or not version:
        fail()
    archive_name = f"dev-{version}.tar.gz"
    if not re.fullmatch(r"[0-9A-Za-z._+-]+", version):
        fail()
    if not isinstance(package, dict) or package.get("url") != f"packages/{archive_name}":
        fail()
    digest = package.get("sha256")
    if not isinstance(digest, str) or not re.fullmatch(r"[0-9a-f]{64}", digest):
        fail()
    packages = dev / "packages"
    if not packages.is_dir() or packages.is_symlink():
        fail()
    package_entries = list(packages.iterdir())
    if len(package_entries) != 1:
        fail()
    archive = package_entries[0]
    if archive.name != archive_name or archive.is_symlink() or not archive.is_file():
        fail()
    if hashlib.sha256(archive.read_bytes()).hexdigest() != digest:
        fail()
except (OSError, UnicodeDecodeError, ValueError):
    fail()
sys.exit(0)
PY
}

die() { printf 'build-dev-registry: %s\n' "$*" >&2; exit 1; }
usage() {
  cat >&2 <<'USAGE'
Usage: scripts/build-dev-registry.sh --out DIR [--package FILE] [--key PEM] [--rl PATH]
         [--rid RID] [--portable] [--name NAME] [--issued-at TIME] [--force]

  --out DIR           Required standalone output directory outside both source checkouts.
  --package FILE      Existing dev-<version>.tar.gz; otherwise pack modules/Re.Module.Dev with rl.
  --key PEM           Optional ECDSA P-256 key to sign the developer child registry and root index.
  --rl PATH           Launcher used for `rl module pack` (default: RL_BINARY, PATH, workspace).
  --rid RID           Runtime identifier passed to `rl module pack`.
  --portable          Pass --portable to `rl module pack`.
  --name NAME         Root index name.
  --issued-at TIME    Fixed issued-at timestamp passed to the registry builder.
  --force             Replace an existing recognizable prior developer feed.
USAGE
  exit "${1:-2}"
}

out=
package=
key=
rl_path=
rid=
portable=false
force=false
name=
issued_at=
while [ $# -gt 0 ]; do
  case "$1" in
    --out)
      [ $# -ge 2 ] || die "--out needs a directory"
      out=$2
      shift 2
      ;;
    --out=*) out=${1#*=}; shift ;;
    --package)
      [ $# -ge 2 ] || die "--package needs a file"
      package=$2
      shift 2
      ;;
    --package=*) package=${1#*=}; shift ;;
    --key)
      [ $# -ge 2 ] || die "--key needs a file"
      key=$2
      shift 2
      ;;
    --key=*) key=${1#*=}; shift ;;
    --rl)
      [ $# -ge 2 ] || die "--rl needs a file"
      rl_path=$2
      shift 2
      ;;
    --rl=*) rl_path=${1#*=}; shift ;;
    --rid)
      [ $# -ge 2 ] || die "--rid needs a value"
      rid=$2
      shift 2
      ;;
    --rid=*) rid=${1#*=}; shift ;;
    --name)
      [ $# -ge 2 ] || die "--name needs a value"
      name=$2
      shift 2
      ;;
    --name=*) name=${1#*=}; shift ;;
    --issued-at)
      [ $# -ge 2 ] || die "--issued-at needs a value"
      issued_at=$2
      shift 2
      ;;
    --issued-at=*) issued_at=${1#*=}; shift ;;
    --portable) portable=true; shift ;;
    --force) force=true; shift ;;
    -h|--help) usage 0 ;;
    *) printf 'build-dev-registry: unknown option %s\n' "$1" >&2; usage 2 ;;
  esac
done
[ -n "$out" ] || { printf 'build-dev-registry: --out is required\n' >&2; usage 2; }

for tool in python3 jq tar; do
  command -v "$tool" >/dev/null 2>&1 || die "$tool is required"
done

work=$(mktemp -d "${TMPDIR:-/tmp}/rook-dev-registry.XXXXXX")
trap 'rm -rf "$work"' EXIT

[ -f "$modules_root/registries/dev/source.json" ] || die "dev registry source is missing"
[ -f "$modules_root/registries/dev/modules/dev.json" ] || die "dev registry entry is missing"

source_file="$modules_root/registries/dev/source.json"
entry_file="$modules_root/registries/dev/modules/dev.json"
[ "$(jq -r '.channel // empty' "$source_file")" = developer ] \
  || die "dev source is not marked channel: developer"
[ "$(jq -r '.developerOnly == true' "$source_file")" = true ] \
  || die "dev source is not marked developerOnly: true"
[ "$(jq -r '.enabled == false' "$source_file")" = true ] \
  || die "dev source must stay enabled: false so the normal catalog cannot include it"

id=$(jq -r '.id // empty' "$entry_file")
[ "$id" = dev ] || die "registries/dev/modules/dev.json must declare id dev"
version=$(jq -r '.version // empty' "$entry_file")
[ -n "$version" ] || die "dev registry entry has no version"
package_url=$(jq -r '.package.url // empty' "$entry_file")
[ "$package_url" = "packages/dev-$version.tar.gz" ] \
  || die "dev registry package.url must be packages/dev-$version.tar.gz"

registry_root=${ROOK_REGISTRY_ROOT:-$modules_root/../rook-registry}
[ -d "$registry_root" ] || die "rook-registry not found at $registry_root (set ROOK_REGISTRY_ROOT)"
registry_root=$(cd "$registry_root" && pwd -P)
[ -f "$registry_root/scripts/build-registry-set.py" ] \
  || die "$registry_root/scripts/build-registry-set.py is missing"
[ -f "$registry_root/scripts/build-registry.py" ] \
  || die "$registry_root/scripts/build-registry.py is missing"

tmp_root=$(realpath -m -- "${TMPDIR:-/tmp}")
home_root=
if [ -n "${HOME:-}" ]; then
  home_root=$(realpath -m -- "$HOME")
fi

out_abs=$(abs_path "$out") || die "cannot resolve --out $out"
[ "$out_abs" != / ] || die "--out must be a dedicated developer registry directory"
for checkout in "$modules_root" "$registry_root"; do
  if is_within "$out_abs" "$checkout"; then
    die "--out must stay outside the source checkout $checkout"
  fi
done
if is_within "$out_abs" "$work"; then
  die "--out must stay outside the temporary build directory"
fi
protected_paths=("$modules_root" "$registry_root" "$caller_pwd" "$work" "$tmp_root")
[ -z "$home_root" ] || protected_paths+=("$home_root")
for protected_path in "${protected_paths[@]}"; do
  if is_ancestor_or_equal "$out_abs" "$protected_path"; then
    die "--out must not be an ancestor of $protected_path"
  fi
done
if [ -e "$out_abs" ] && [ ! -d "$out_abs" ]; then
  die "--out $out_abs exists and is not a directory"
fi
if [ -d "$out_abs" ] && [ -n "$(find "$out_abs" -mindepth 1 -maxdepth 1 -print -quit 2>/dev/null)" ]; then
  [ "$force" = true ] || die "--out $out_abs is not empty; pass --force only to replace a prior developer feed"
  is_dev_feed "$out_abs" \
    || die "--force refuses $out_abs: it is not a recognizable prior developer feed"
fi

if [ -n "$key" ]; then
  key=$(abs_path "$key")
  [ -f "$key" ] || die "signing key $key is missing"
fi

declared_package=
if [ -n "$package" ]; then
  package=$(abs_path "$package")
  [ -f "$package" ] || die "package $package is missing"
  declared_package=$package
else
  if [ -z "$rl_path" ]; then
    if [ -n "${RL_BINARY:-}" ]; then
      rl_path=$RL_BINARY
    elif command -v rl >/dev/null 2>&1; then
      rl_path=$(command -v rl)
    elif [ -x "$modules_root/../rook/artifacts/rl-publish/rl" ]; then
      rl_path="$modules_root/../rook/artifacts/rl-publish/rl"
    fi
  elif [ -f "$caller_pwd/$rl_path" ]; then
    rl_path=$(realpath -- "$caller_pwd/$rl_path")
  elif command -v "$rl_path" >/dev/null 2>&1; then
    rl_path=$(command -v "$rl_path")
  fi
  [ -n "$rl_path" ] && [ -x "$rl_path" ] || die \
    "no launcher with 'rl module pack' found; pass --package FILE, --rl PATH or set RL_BINARY"
fi

if [ -n "$declared_package" ]; then
  archive=$declared_package
else
  mkdir -p "$work/packed"
  pack_args=("$rl_path" module pack modules/Re.Module.Dev --output "$work/packed")
  if [ -n "$rid" ]; then
    pack_args+=(--rid "$rid")
  fi
  if [ "$portable" = true ]; then
    pack_args+=(--portable)
  fi
  "${pack_args[@]}" || die "rl module pack failed"
  archive="$work/packed/dev-$version.tar.gz"
  [ -f "$archive" ] || die "rl module pack did not produce dev-$version.tar.gz"
fi

archive_manifest=$(tar -xOzf "$archive" "dev/module.json" 2>/dev/null) \
  || die "package $archive does not contain dev/module.json"
archive_id=$(printf '%s' "$archive_manifest" | jq -r '.id // empty')
archive_version=$(printf '%s' "$archive_manifest" | jq -r '.version // empty')
[ "$archive_id" = dev ] || die "package $archive declares id '$archive_id', expected dev"
[ "$archive_version" = "$version" ] \
  || die "package $archive declares version '$archive_version', expected $version"

feed="$work/feed"
mkdir -p "$feed/scripts" "$feed/registries/dev/modules" \
  "$feed/registries/dev/$(dirname "$package_url")"
cp "$registry_root/scripts/build-registry.py" "$feed/scripts/build-registry.py"
cp "$entry_file" "$feed/registries/dev/modules/dev.json"
cp "$archive" "$feed/registries/dev/$package_url"
# Enable only the throwaway copy used to build this standalone developer feed. The tracked source
# stays disabled and developer-only.
jq '. + {enabled: true, channel: "developer", developerOnly: true,
  registryName: "Rook developer tools (developer channel)"}' "$source_file" \
  >"$feed/registries/dev/source.json"

root_name=${name:-"Rook developer registries (developer-only)"}
build_args=(--root "$feed" --out index.json --name "$root_name")
if [ -n "$issued_at" ]; then
  build_args+=(--issued-at "$issued_at")
fi
if [ -n "$key" ]; then
  build_args+=(--key "$key")
fi
python3 "$registry_root/scripts/build-registry-set.py" "${build_args[@]}"

jq -e '.kind == "re.module-registry-index"
  and (.registries | length == 1 and .[0].id == "dev")' \
  "$feed/index.json" >/dev/null || die "builder did not produce a dev-only developer index"
jq -e '.kind == "re.module-registry" and (.modules | length == 1 and .[0].id == "dev")' \
  "$feed/registries/dev/registry.json" >/dev/null \
  || die "builder did not produce a single-offer dev child registry"

if [ -d "$out_abs" ] && [ -n "$(find "$out_abs" -mindepth 1 -maxdepth 1 -print -quit 2>/dev/null)" ]; then
  [ "$force" = true ] || die "--out $out_abs is not empty; pass --force only to replace a prior developer feed"
  is_dev_feed "$out_abs" \
    || die "--force refuses $out_abs: it is not a recognizable prior developer feed"
  rm -rf -- "$out_abs"
fi
mkdir -p "$out_abs/registries/dev/$(dirname "$package_url")"
cp "$feed/index.json" "$out_abs/index.json"
cp "$feed/registries/dev/registry.json" "$out_abs/registries/dev/registry.json"
cp "$feed/registries/dev/$package_url" "$out_abs/registries/dev/$package_url"

printf 'developer registry: %s\n' "$out_abs"
printf 'index: %s/index.json\n' "$out_abs"
printf 'list: rl module registry list --registry %s/index.json\n' "$out_abs"
printf 'install: rl module registry install dev --registry %s/index.json\n' "$out_abs"
if [ -n "$key" ]; then
  printf 'signed with %s; point RL_REGISTRY_TRUST_KEY at the matching public key\n' "$key"
else
  printf 'unsigned developer feed; accepted only under permissive module trust\n'
fi

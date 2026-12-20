#!/usr/bin/env bash
# Prove the developer-only `dev` module stays out of normal release surfaces while the explicit
# developer feed still works.
#
# Checks:
#   * dev source.json is disabled and marked channel: developer / developerOnly: true in both
#     rook-modules and rook-registry;
#   * a normal root index built from the real enabled sources contains no `dev` entry;
#   * build-dev-registry.sh emits a standalone feed whose index and child registry offer `dev`,
#     refuses unsafe output paths/ancestors and only replaces a recognizable prior feed;
#   * normal package-module.sh and sign-registry.sh selections exclude `dev`, explicit ids are
#     validated, and an all-skipped selection fails without emitting a blank id;
#   * verify-packages.sh and check-quality.py enforce the developer-channel pairing with
#     enabled: false, and a dev-only staged archive never triggers the registry gate's native
#     package requirement.
#
# The check is offline and does not run dotnet or rl: the explicit feed is built from a tiny
# synthetic dev archive carrying the real manifest id/version.
set -euo pipefail
cd "$(dirname "$0")/.."

modules_root=$(pwd -P)
registry_root=${ROOK_REGISTRY_ROOT:-$modules_root/../rook-registry}
[ -d "$registry_root/scripts" ] || {
  printf 'test-dev-registry: rook-registry not found at %s; set ROOK_REGISTRY_ROOT\n' \
    "$registry_root" >&2
  exit 1
}
registry_root=$(cd "$registry_root" && pwd -P)

die() { printf 'test-dev-registry: error: %s\n' "$*" >&2; exit 1; }
for tool in python3 jq tar mktemp; do
  command -v "$tool" >/dev/null 2>&1 || die "$tool is required"
done

work=$(mktemp -d "${TMPDIR:-/tmp}/rook-dev-registry-check.XXXXXX")
trap 'rm -rf "$work"' EXIT

# 1. Both tracked sources carry the explicit developer-only status and are disabled.
for root in "$modules_root" "$registry_root"; do
  source="$root/registries/dev/source.json"
  [ -f "$source" ] || die "missing $source"
  jq -e '.id == "dev"
    and .enabled == false
    and .channel == "developer"
    and .developerOnly == true' "$source" >/dev/null \
    || die "$source must keep dev disabled with channel developer and developerOnly true"
  [ -f "$root/registries/dev/modules/dev.json" ] \
    || die "$root/registries/dev/modules/dev.json is missing"
done
[ -f "$modules_root/modules/Re.Module.Dev/module.json" ] \
  || die "dev module source manifest is missing"

# 2. Build a normal root index from a temporary copy of the real registry sources. This ignores
# package build output and proves the disabled developer source never enters the normal index.
build_normal_index() {
  local label=$1 source_root=$2 out=$3
  local copy="$work/normal-$label"
  mkdir -p "$copy/registries" "$copy/scripts"
  cp "$registry_root/scripts/build-registry.py" "$copy/scripts/build-registry.py"
  local dir id
  for dir in "$source_root"/registries/*/; do
    [ -f "$dir/source.json" ] || continue
    id=$(basename "$dir")
    mkdir -p "$copy/registries/$id"
    cp "$dir/source.json" "$copy/registries/$id/source.json"
    if [ -d "$dir/modules" ]; then
      cp -a "$dir/modules" "$copy/registries/$id/modules"
    fi
    if [ "$(jq -r '.enabled != false' "$dir/source.json")" = true ] \
        && [ "$(jq -r '.developerOnly == true or .channel == "developer"' "$dir/source.json")" != true ] \
        && [ "$(jq -r '.external == true' "$dir/source.json")" != true ]; then
      printf '{"schemaVersion":3,"kind":"re.module-registry","name":"fixture","issuedAt":"2026-01-01T00:00:00Z","expiresAt":"2026-04-01T00:00:00Z","modules":[]}\n' \
        > "$copy/registries/$id/registry.json"
    fi
  done
  python3 "$registry_root/scripts/build-registry-set.py" \
    --root "$copy" --out index.json --skip-build \
    --issued-at 2026-12-20T00:00:00Z >/dev/null
  python3 - "$copy" "$source_root" "$out" <<'PY'
import json
import pathlib
import sys

copy = pathlib.Path(sys.argv[1])
source_root = pathlib.Path(sys.argv[2])
out = pathlib.Path(sys.argv[3])
index = json.loads((copy / "index.json").read_text(encoding="utf-8"))
assert index["kind"] == "re.module-registry-index", index["kind"]
assert index["schemaVersion"] == 2, index["schemaVersion"]
actual = [entry["id"] for entry in index["registries"]]
assert actual == sorted(actual), "index entries are not sorted"
expected = []
for source_path in sorted((source_root / "registries").glob("*/source.json")):
    source = json.loads(source_path.read_text(encoding="utf-8"))
    if source.get("enabled", True) is False:
        continue
    if source.get("developerOnly") is True or source.get("channel") == "developer":
        continue
    expected.append(source["id"])
assert "dev" not in actual, "normal root index exposed developer-only dev"
assert actual == sorted(expected), f"index ids {actual} do not match enabled sources {expected}"
assert not (copy / "registries" / "dev" / "registry.json").exists(), \
    "normal index build produced a dev child registry"
print("normal-index", out, len(actual))
PY
}

build_normal_index modules "$modules_root" "$work/normal-modules.idx"
build_normal_index registry "$registry_root" "$work/normal-registry.idx"

# 3. The explicit developer feed contains dev and resolves to the exact package bytes.
version=$(jq -r '.version // empty' "$modules_root/registries/dev/modules/dev.json")
[ -n "$version" ] || die "dev registry entry has no version"
mkdir -p "$work/payload/dev"
jq -n --arg version "$version" \
  '{id:"dev",version:$version,kind:"extension",distribution:"registry"}' \
  > "$work/payload/dev/module.json"
fake_package="$work/dev-$version.tar.gz"
tar --sort=name --mtime='@0' --owner=0 --group=0 --numeric-owner \
  -C "$work/payload" -czf "$fake_package" dev

dev_feed="$work/dev-feed"
"$modules_root/scripts/build-dev-registry.sh" \
  --out "$dev_feed" --package "$fake_package" --issued-at 2026-12-20T00:00:00Z \
  >"$work/build-dev.out"
python3 - "$dev_feed" "$version" "$fake_package" <<'PY'
import hashlib
import json
import pathlib
import sys

feed = pathlib.Path(sys.argv[1])
version = sys.argv[2]
archive = pathlib.Path(sys.argv[3])
assert {path.name for path in feed.iterdir()} == {"index.json", "registries"}, \
    "developer feed has unexpected top-level entries"
assert {path.name for path in (feed / "registries").iterdir()} == {"dev"}
assert {path.name for path in (feed / "registries" / "dev").iterdir()} == \
    {"registry.json", "packages"}, "developer feed child has unexpected entries"
index = json.loads((feed / "index.json").read_text(encoding="utf-8"))
assert index["kind"] == "re.module-registry-index", index["kind"]
assert index["schemaVersion"] == 2, index["schemaVersion"]
assert [entry["id"] for entry in index["registries"]] == ["dev"], index["registries"]
child_path = feed / "registries" / "dev" / "registry.json"
assert child_path.is_file(), "dev child registry is missing"
child = json.loads(child_path.read_text(encoding="utf-8"))
assert child["kind"] == "re.module-registry", child["kind"]
assert child["schemaVersion"] == 3, child["schemaVersion"]
assert len(child["modules"]) == 1, child["modules"]
module = child["modules"][0]
assert module["id"] == "dev", module["id"]
assert module["version"] == version, module["version"]
assert module["package"]["url"] == f"packages/dev-{version}.tar.gz", module["package"]
package_path = feed / "registries" / "dev" / module["package"]["url"]
assert package_path.is_file(), "dev developer package is missing"
assert module["package"]["sha256"] == hashlib.sha256(package_path.read_bytes()).hexdigest()
assert index["registries"][0]["sha256"] == hashlib.sha256(child_path.read_bytes()).hexdigest()
print("explicit-dev-feed", feed)
PY

# The developer feed builder must refuse unsafe output paths: inside either source checkout,
# ancestors of the checkout/temp/home paths, and /tmp or $HOME themselves.
expect_out_rejected() {
  local label=$1 out_path=$2 expected=$3 err
  if err=$("$modules_root/scripts/build-dev-registry.sh" \
      --out "$out_path" --package "$fake_package" 2>&1 >/dev/null); then
    die "build-dev-registry.sh accepted unsafe --out ($label): $out_path"
  fi
  printf '%s\n' "$err" | grep -qF -- "$expected" \
    || die "unsafe --out ($label) failed for the wrong reason: $err"
}

expect_out_rejected "registries subdir" "$modules_root/registries/dev-feed" \
  "outside the source checkout"
expect_out_rejected "module checkout subdir" "$modules_root/modules/Re.Module.Dev/dev-feed" \
  "outside the source checkout"
expect_out_rejected "registry checkout subdir" "$registry_root/docs/dev-feed" \
  "outside the source checkout"
expect_out_rejected "workspace ancestor" "$(dirname "$modules_root")" \
  "must not be an ancestor of"
expect_out_rejected "root" / "dedicated developer registry directory"
expect_out_rejected "tmpdir" "${TMPDIR:-/tmp}" "must not be an ancestor of"
if [ -n "${HOME:-}" ]; then
  expect_out_rejected "home" "$HOME" "must not be an ancestor of"
  home_parent=$(dirname "$HOME")
  if [ "$home_parent" != / ] && [ "$home_parent" != "$HOME" ]; then
    expect_out_rejected "home ancestor" "$home_parent" "must not be an ancestor of"
  fi
fi
[ ! -e "$modules_root/registries/dev-feed" ] \
  || die "build-dev-registry.sh left output inside the normal registries tree"
[ ! -e "$modules_root/modules/Re.Module.Dev/dev-feed" ] \
  || die "build-dev-registry.sh left output inside the module checkout"
[ ! -e "$registry_root/docs/dev-feed" ] \
  || die "build-dev-registry.sh left output inside the registry checkout"

# --force only replaces a recognizable prior developer feed, never an arbitrary non-empty dir.
not_feed="$work/not-a-feed"
mkdir -p "$not_feed"
printf 'keep\n' > "$not_feed/keep.txt"
if "$modules_root/scripts/build-dev-registry.sh" \
    --out "$not_feed" --force --package "$fake_package" >/dev/null 2>&1; then
  die "build-dev-registry.sh --force replaced an unrelated directory"
fi
[ -f "$not_feed/keep.txt" ] || die "build-dev-registry.sh --force deleted unrelated data"
"$modules_root/scripts/build-dev-registry.sh" \
  --out "$dev_feed" --force --package "$fake_package" \
  --issued-at 2026-12-20T00:00:00Z >/dev/null \
  || die "build-dev-registry.sh --force refused to replace a prior developer feed"
jq -e '.kind == "re.module-registry-index"
  and (.registries | length == 1 and .[0].id == "dev")' \
  "$dev_feed/index.json" >/dev/null \
  || die "developer feed was not rebuilt correctly after --force"

# 4. Normal packaging and signing selections exclude dev; naming dev explicitly still selects it.
package_normal=$("$modules_root/scripts/package-module.sh" --list 2>"$work/package-normal.err")
[ -n "$package_normal" ] || die "package-module.sh --list selected no modules"
if printf '%s\n' "$package_normal" | grep -qx dev; then
  die "package-module.sh --list selected developer-only dev by default"
fi
printf '%s\n' "$package_normal" | grep -qx discord \
  || die "package-module.sh --list lost the normal discord module"
package_explicit=$("$modules_root/scripts/package-module.sh" --list dev 2>"$work/package-dev.err")
[ "$package_explicit" = dev ] || die "package-module.sh --list dev did not select dev explicitly"

sign_normal=$("$modules_root/scripts/sign-registry.sh" --list 2>"$work/sign-normal.err")
[ -n "$sign_normal" ] || die "sign-registry.sh --list selected no registries"
if printf '%s\n' "$sign_normal" | grep -qx dev; then
  die "sign-registry.sh --list selected developer-only dev by default"
fi
printf '%s\n' "$sign_normal" | grep -qx discord \
  || die "sign-registry.sh --list lost the normal discord registry"
sign_explicit=$("$modules_root/scripts/sign-registry.sh" --list dev 2>"$work/sign-dev.err")
[ "$sign_explicit" = dev ] || die "sign-registry.sh --list dev did not select dev explicitly"
for bad_id in unknown-registry ../rook-registry "bad/id"; do
  if "$modules_root/scripts/sign-registry.sh" --list "$bad_id" >/dev/null 2>&1; then
    die "sign-registry.sh --list accepted invalid or unknown id '$bad_id'"
  fi
done

# A selection where every module is skipped must fail instead of emitting a blank id.
all_skipped="$work/package-all-skipped"
mkdir -p "$all_skipped/scripts" "$all_skipped/modules/Re.Module.Dev" \
  "$all_skipped/registries/dev/modules"
cp "$modules_root/scripts/package-module.sh" "$all_skipped/scripts/package-module.sh"
printf '{}\n' > "$all_skipped/modules/Re.Module.Dev/Re.Module.Dev.csproj"
printf '{"id":"dev","version":"0.1.0","distribution":"registry"}\n' \
  > "$all_skipped/modules/Re.Module.Dev/module.json"
cp "$modules_root/registries/dev/source.json" "$all_skipped/registries/dev/source.json"
printf '{"id":"dev","version":"0.1.0"}\n' \
  > "$all_skipped/registries/dev/modules/dev.json"
set +e
skipped_out=$(cd "$all_skipped" && ./scripts/package-module.sh --list \
  2>"$work/package-all-skipped.err")
skipped_status=$?
set -e
[ "$skipped_status" -ne 0 ] || die "all-skipped package selection succeeded"
[ -z "$skipped_out" ] || die "all-skipped package selection emitted: $skipped_out"
grep -qF 'no modules selected' "$work/package-all-skipped.err" \
  || die "all-skipped package selection did not report no modules selected"

# 5. verify-packages.sh skips the disabled dev source, including under --require-all, so a normal
# release tree with no dev packages does not fail.
verify_root="$work/verify-packages"
mkdir -p "$verify_root/scripts" "$verify_root/registries/dev" \
  "$verify_root/registries/normal/packages"
cp "$registry_root/scripts/verify-packages.sh" "$verify_root/scripts/verify-packages.sh"
cp "$registry_root/registries/dev/source.json" "$verify_root/registries/dev/source.json"
cat > "$verify_root/registries/normal/source.json" <<'JSON'
{
  "id": "normal",
  "displayName": "Normal",
  "publisher": "Test",
  "tier": "official",
  "enabled": true
}
JSON
printf 'fixture\n' > "$verify_root/registries/normal/packages/normal-1.0.0.tar.gz"
cat > "$verify_root/fake-rl" <<'SH'
#!/usr/bin/env bash
exit 0
SH
chmod +x "$verify_root/fake-rl"
verify_output=$(cd "$verify_root" && ./scripts/verify-packages.sh \
  --rl "$verify_root/fake-rl" --allow-unsigned --require-all 2>&1) \
  || die "verify-packages.sh failed on a disabled developer source: $verify_output"
printf '%s\n' "$verify_output" | grep -qF 'checked 1 registry package set(s)' \
  || die "verify-packages.sh did not skip disabled dev and check only the normal registry: $verify_output"

# verify-packages.sh refuses a developer channel that is not disabled.
jq '.enabled = true' "$verify_root/registries/dev/source.json" \
  > "$work/bad-dev-source.json"
cp "$work/bad-dev-source.json" "$verify_root/registries/dev/source.json"
if verify_bad=$(cd "$verify_root" && ./scripts/verify-packages.sh \
    --rl "$verify_root/fake-rl" --allow-unsigned --require-all 2>&1); then
  die "verify-packages.sh accepted an enabled developer channel: $verify_bad"
fi
printf '%s\n' "$verify_bad" | grep -qF 'invalid developer-only channel pairing' \
  || die "verify-packages.sh did not report invalid developer pairing: $verify_bad"

# The quality audit tolerates the additional metadata and its self-test refuses mismatches.
if [ -f "$registry_root/scripts/check-quality.py" ]; then
  python3 "$registry_root/scripts/check-quality.py" --root "$registry_root" >/dev/null
  python3 "$registry_root/scripts/check-quality.py" --self-test >/dev/null
fi

# A staged dev-only archive must not trigger the registry gate's native package requirement.
gate_copy="$work/registry-gate-copy"
mkdir -p "$gate_copy"
tar -C "$registry_root" --exclude=.git --exclude='registries/*/packages' -cf - . \
  | tar -C "$gate_copy" -xf -
mkdir -p "$gate_copy/registries/dev/packages"
printf 'fixture\n' > "$gate_copy/registries/dev/packages/dev-$version.tar.gz"
if env -u RL_BINARY "$gate_copy/scripts/gate.sh" \
    >"$work/gate-copy.out" 2>"$work/gate-copy.err"; then
  grep -qF 'REGISTRY GATE GREEN' "$work/gate-copy.out" \
    || die "registry gate copy did not report green"
else
  cat "$work/gate-copy.out" "$work/gate-copy.err" >&2
  die "registry gate failed with only a disabled dev package staged"
fi
if grep -qF 'staged packages need RL_BINARY' "$work/gate-copy.err"; then
  die "a staged disabled dev package triggered the native package gate"
fi

# The gate also refuses a developer channel that is not disabled. Stub the slower harness steps
# in the throwaway copy so this negative check stays fast.
printf '#!/usr/bin/env bash\nexit 0\n' > "$gate_copy/scripts/test-release-registry.sh"
printf '#!/usr/bin/env bash\nexit 0\n' > "$gate_copy/scripts/check-release-workflow.sh"
printf 'import sys\nsys.exit(0)\n' > "$gate_copy/scripts/check-quality.py"
jq '.enabled = true' "$gate_copy/registries/dev/source.json" \
  > "$work/gate-copy-bad-source.json"
cp "$work/gate-copy-bad-source.json" "$gate_copy/registries/dev/source.json"
if env -u RL_BINARY "$gate_copy/scripts/gate.sh" \
    >"$work/gate-bad.out" 2>"$work/gate-bad.err"; then
  die "registry gate accepted an enabled developer channel"
fi
grep -qF 'must be paired with enabled false' "$work/gate-bad.err" \
  || die "registry gate did not report invalid developer pairing: $(cat "$work/gate-bad.err")"

printf 'DEV CHANNEL CHECK GREEN\n'

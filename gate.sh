#!/usr/bin/env bash
# The single authority on whether rook-modules is green. CI runs exactly this and nothing of its
# own; packaging and registry signing stay separate steps because they need a release key.
#
# What it holds beyond `dotnet build`/`dotnet test`:
#   * warnings are errors, so a clean build means the analyzers agreed;
#   * every test project must report at least one passed test, and the repository total may not
#     drop below MIN_TESTS — deleting tests to make a red suite green fails here;
#   * every modules/*/module.json must agree with the registry entry the launcher will resolve:
#     id, version, kind, minHostApi and the package filename. A manifest bumped without its
#     registry entry would otherwise publish an archive the registry cannot find.
set -euo pipefail

# Node reuse leaves MSBuild workers resident after every build; in a gate that is unbounded.
export MSBUILDDISABLENODEREUSE=1

cd "$(dirname "$0")"

# Project references share a sibling repository's obj/bin. Serialize against the other gates when
# the conductor is present; a standalone CI checkout runs directly.
if [ -z "${ROOK_BUILD_LOCK_HELD:-}" ] && [ -x ../rook/workspace/with-build-lock.sh ]; then
    exec ../rook/workspace/with-build-lock.sh "$0" "$@"
fi

# 606 tests across 14 projects, including the moved Re.Steam toolkit suite, the generated
# Thunderstore supply, the signed pack-art cache and the real Wine-prefix registry round trip.
# Raise this with new coverage; lower it only when tests were removed deliberately, in a commit
# that says why.
MIN_TESTS=606
SOLUTION=rook-modules.slnx
CONTRACT_SOURCE=${RookRoot:-../rook}/src/Re.Module.Contracts/ModuleContracts.cs

fail() { printf '\n\033[31mGATE FAILED\033[0m — %s\n' "$1" >&2; exit 1; }
step() { printf '\n\033[1m» %s\033[0m\n' "$1"; }

command -v dotnet >/dev/null || fail 'dotnet is not installed'
command -v jq >/dev/null || fail 'jq is required to validate module manifests'
[ -f "$SOLUTION" ] || fail "missing $SOLUTION"

step 'build (Release, warnings are errors)'
dotnet build "$SOLUTION" --configuration Release --nologo -warnaserror || fail 'build'

step 'pack index'
command -v python3 >/dev/null || fail 'python3 is required to verify the pack index'
./scripts/build-pack-index.py --check || fail 'pack index is stale'
feed=$(mktemp -d)
./scripts/publish-pack-feed.py --out "$feed" --unsigned >/dev/null \
    || fail 'external pack feed publisher failed'
[ ! -e "$feed/index.sig" ] || fail 'unsigned feed wrote a signature'
jq -r '.packs[] | "\(.sha256)  \(.file)"' "$feed/index.json" \
    | (cd "$feed" && sha256sum --check --status -) \
    || fail 'external pack feed digests do not match'
rm -rf "$feed"

step 'recipe pack feed producer'
./scripts/test-package-pack-feed.sh || fail 'recipe pack feed producer self-test'

step 'Thunderstore game supply'
dotnet run --project tools/Re.Tool.EcosystemSync --configuration Release --no-build -- check \
    || fail 'the generated game supply is stale; run scripts/ecosystem-refresh.sh'

step 'test'
log=$(mktemp)
trap 'rm -f "$log"' EXIT

# Sum every "Passed: N" summary line in the captured output. awk instead of bc keeps the gate
# dependency-free. A missing summary is fatal: a gate that cannot read the result is not green.
passed_total() {
    awk '{
        while (match($0, /Passed: *[0-9]+/)) {
            value = substr($0, RSTART, RLENGTH)
            sub(/Passed: */, "", value)
            total += value
            $0 = substr($0, RSTART + RLENGTH)
        }
    } END { print total + 0 }'
}

passed_total=0
tested=0
for project in tests/*/*.csproj; do
    [ -f "$project" ] || fail 'no test projects found under tests/'
    printf '  testing %s\n' "$project"
    output=$(dotnet test "$project" --configuration Release --no-build --nologo \
        -v:minimal -m:1 2>&1) || {
        printf '%s\n' "$output" >&2
        fail "tests failed: $project"
    }
    printf '%s\n' "$output" >>"$log"
    summaries=$(printf '%s\n' "$output" | grep -cE 'Passed: *[0-9]+' || true)
    [ "$summaries" -gt 0 ] || fail \
        "no test summary in the output for $project — the runner changed its format, so this
        gate must be fixed rather than trusted"
    passed=$(printf '%s\n' "$output" | passed_total)
    [ "$passed" -gt 0 ] || fail "$project reported zero passed tests"
    passed_total=$((passed_total + passed))
    tested=$((tested + 1))
done
[ "$tested" -gt 0 ] || fail 'no test projects were run'
[ "$passed_total" -ge "$MIN_TESTS" ] || fail \
    "only $passed_total tests passed, floor is $MIN_TESTS. Restore the tests, or lower the floor
    deliberately in a commit that says why."

step 'netplay sidecar tests'
command -v cargo >/dev/null || fail 'cargo is required to test the netplay sidecar'
cargo test --manifest-path net/Cargo.toml --release --locked --quiet || fail 'netplay sidecar tests'

step 'release custody policy'
./scripts/check-release-custody.sh || fail 'release custody policy is missing'

step 'developer-only registry channel'
if [ -f ../rook-registry/scripts/build-registry-set.py ]; then
    ./scripts/test-dev-registry.sh || fail 'developer-only registry channel check failed'
else
    printf '  skipped: ../rook-registry sibling is not checked out\n'
fi

step 'module manifests match their registry entries'
contract_version=$(sed -n 's/.*public const int Version = \([0-9][0-9]*\);.*/\1/p' \
    "$CONTRACT_SOURCE" | head -n 1)
[ -n "$contract_version" ] || fail "could not read ModuleContract.Version from $CONTRACT_SOURCE"
checked=0
for manifest in modules/*/module.json; do
    [ -f "$manifest" ] || fail 'no module manifests found under modules/'
    id=$(jq -er '.id' "$manifest") || fail "$manifest: missing id"
    version=$(jq -er '.version' "$manifest") || fail "$manifest: missing version"
    kind=$(jq -r '.kind // "extension"' "$manifest")
    min_host_api=$(jq -r '.minHostApi // 1' "$manifest")
    distribution=$(jq -r '.distribution // "registry"' "$manifest")
    if [ "$distribution" = "bundled" ]; then
        printf '  %s %s -> bundled (published by the launcher base)\n' "$id" "$version"
        continue
    fi

    matches=()
    for entry in registries/*/modules/*.json; do
        [ -f "$entry" ] || continue
        if [ "$(jq -r '.id // empty' "$entry")" = "$id" ]; then
            matches+=("$entry")
        fi
    done
    [ "${#matches[@]}" -eq 1 ] || fail \
        "$manifest declares id $id, but found ${#matches[@]} registry entries for it (expected one)"
    entry=${matches[0]}
    registry_dir=$(dirname "$(dirname "$entry")")

    entry_id=$(jq -r '.id // empty' "$entry")
    [ "$entry_id" = "$id" ] || fail "$entry: id is $entry_id, manifest says $id"
    entry_version=$(jq -r '.version // empty' "$entry")
    [ "$entry_version" = "$version" ] || fail \
        "$entry: version is $entry_version, manifest says $version"
    entry_kind=$(jq -r '.kind // "extension"' "$entry")
    [ "$entry_kind" = "$kind" ] || fail "$entry: kind is $entry_kind, manifest says $kind"
    entry_min=$(jq -r '.minHostApi // 1' "$entry")
    [ "$entry_min" = "$min_host_api" ] || fail \
        "$entry: minHostApi is $entry_min, manifest says $min_host_api"
    [ "$min_host_api" -le "$contract_version" ] || fail \
        "$manifest: minHostApi $min_host_api is newer than host contract $contract_version"

    package_url=$(jq -r '.package.url // empty' "$entry")
    [ -n "$package_url" ] || fail "$entry: package.url is missing"
    package_name=$(basename "$package_url")
    [ "$package_name" = "$id-$version.tar.gz" ] || fail \
        "$entry: package url names $package_name, expected $id-$version.tar.gz"

    source="$registry_dir/source.json"
    [ -f "$source" ] || fail "$entry: registry $registry_dir has no source.json"
    source_id=$(jq -r '.id // empty' "$source")
    [ "$source_id" = "$(basename "$registry_dir")" ] || fail \
        "$source: id is $source_id, but it lives in $registry_dir"

    printf '  %s %s -> %s\n' "$id" "$version" "$entry"
    checked=$((checked + 1))
done
[ "$checked" -gt 0 ] || fail 'no module manifests were validated'

# One canonicalizer: a publisher copy that drifted from the release registry would sign
# different bytes. The comparison is skipped when the sibling checkout is absent.
if [ -f ../rook-registry/scripts/build-registry.py ] && \
   ! cmp -s scripts/build-registry.py ../rook-registry/scripts/build-registry.py; then
    fail 'scripts/build-registry.py differs from ../rook-registry/scripts/build-registry.py'
fi

printf '\n\033[32mMODULES GATE GREEN\033[0m — %s manifests validated, %s tests passed across %s projects\n' \
    "$checked" "$passed_total" "$tested"

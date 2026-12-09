#!/usr/bin/env bash
# Detect Thunderstore supply drift after an ecosystem refresh.
#
# The scheduled workflow runs `Re.Tool.EcosystemSync sync --refresh-upstream --refresh-loaders`
# and then invokes this script. It is deliberately usable without gh and without the network:
# `--check` inspects the local git working tree, rebuild-checks packs/index.json offline, and
# `--self-test` proves both drift paths against a temporary repository.
set -euo pipefail

SUPPLY_PATH="modules/Re.Module.Recipes"
# Only the generator's output counts as drift; source edits under the module do not.
GENERATED_PATHS=(
    "$SUPPLY_PATH/packs"
    "$SUPPLY_PATH/catalog"
)
INDEX_PATH="$SUPPLY_PATH/packs/index.json"

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
script_path="$script_dir/$(basename -- "${BASH_SOURCE[0]}")"
index_builder="$script_dir/build-pack-index.py"
mode=""
root=""
selftest_tmp=""

usage() {
    cat <<'EOF'
Usage: scripts/check-upstream-drift.sh [--check|--issue-body|--self-test] [--root PATH]

  --check       Exit 3 when the generated Thunderstore supply differs from HEAD, 0 when clean.
  --issue-body  Print the Markdown body for the drift issue (does not call gh).
  --self-test   Copy the supply to a temporary repository, edit one pack, and prove --check
                reports drift. Offline and safe to run locally.
  --root PATH   Git work-tree root to inspect instead of the checkout containing this script.

Exit codes: 0 clean, 2 usage/environment error, 3 drift.
EOF
}

die() {
    printf 'upstream-drift: %s\n' "$*" >&2
    exit 2
}

fail() {
    printf 'upstream-drift self-test: %s\n' "$*" >&2
    exit 1
}

select_mode() {
    if [ -n "$mode" ]; then
        die "select only one of --check, --issue-body and --self-test"
    fi
    mode=$1
}

while [ "$#" -gt 0 ]; do
    case "$1" in
        --check)
            select_mode check
            ;;
        --issue-body)
            select_mode issue-body
            ;;
        --self-test)
            select_mode self-test
            ;;
        --root)
            if [ "$#" -lt 2 ]; then
                die "--root needs a value"
            fi
            root=$2
            shift
            ;;
        --root=*)
            root=${1#--root=}
            ;;
        -h | --help)
            usage
            exit 0
            ;;
        *)
            die "unknown argument '$1'"
            ;;
    esac
    shift
done

mode=${mode:-check}

run_self_test() {
    command -v git >/dev/null 2>&1 || die "the self-test needs git"
    local repo_root candidate pack code body
    repo_root="$(cd -- "$script_dir/.." && pwd -P)"
    selftest_tmp="$(mktemp -d "${TMPDIR:-/tmp}/upstream-drift.XXXXXX")"

    mkdir -p "$selftest_tmp/modules"
    cp -a "$repo_root/$SUPPLY_PATH" "$selftest_tmp/modules/"
    rm -rf "$selftest_tmp/$SUPPLY_PATH/bin" "$selftest_tmp/$SUPPLY_PATH/obj"

    # Keep the fixture independent from the invoking user's git configuration.
    export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_SYSTEM=/dev/null
    git -C "$selftest_tmp" init -q
    git -C "$selftest_tmp" config user.name "Upstream Drift Self-Test"
    git -C "$selftest_tmp" config user.email "upstream-drift@example.invalid"
    git -C "$selftest_tmp" config commit.gpgsign false
    git -C "$selftest_tmp" config core.hooksPath /dev/null
    git -C "$selftest_tmp" add -- "$SUPPLY_PATH"
    git -C "$selftest_tmp" commit -qm "baseline"

    if ! "$script_path" --root "$selftest_tmp" --check >/dev/null; then
        fail "a freshly committed copy should be clean"
    fi

    pack=""
    for candidate in "$selftest_tmp/$SUPPLY_PATH"/packs/*.json; do
        case "$candidate" in
            */index.json) continue ;;
        esac
        pack=$candidate
        break
    done
    if [ -z "$pack" ]; then
        fail "no pack file was found to modify"
    fi
    printf '\n' >>"$pack"

    code=0
    "$script_path" --root "$selftest_tmp" --check >/dev/null || code=$?
    if [ "$code" -ne 3 ]; then
        fail "expected exit 3 after editing ${pack#"$selftest_tmp/"}, got $code"
    fi

    body="$("$script_path" --root "$selftest_tmp" --issue-body)"
    case "$body" in
        *"$SUPPLY_PATH"*) ;;
        *) fail "the issue body does not name the changed supply path" ;;
    esac
    case "$body" in
        *"scripts/ecosystem-refresh.sh"*) ;;
        *) fail "the issue body does not include the refresh command" ;;
    esac

    git -C "$selftest_tmp" checkout -- "$SUPPLY_PATH"
    if ! "$script_path" --root "$selftest_tmp" --check >/dev/null; then
        fail "the restored copy should be clean again"
    fi

    # A stale index committed next to unchanged packs must still be drift.
    printf ' ' >>"$selftest_tmp/$INDEX_PATH"
    git -C "$selftest_tmp" add -- "$INDEX_PATH"
    git -C "$selftest_tmp" commit -qm "stale pack index"
    code=0
    "$script_path" --root "$selftest_tmp" --check >/dev/null || code=$?
    if [ "$code" -ne 3 ]; then
        fail "expected a committed stale index to exit 3, got $code"
    fi
    body="$("$script_path" --root "$selftest_tmp" --issue-body)"
    case "$body" in
        *"$INDEX_PATH"*) ;;
        *) fail "the issue body does not name the pack index" ;;
    esac

    rm -rf -- "$selftest_tmp"
    selftest_tmp=""
    printf 'upstream drift self-test: ok\n'
}

if [ "$mode" = "self-test" ]; then
    trap 'if [ -n "$selftest_tmp" ]; then rm -rf -- "$selftest_tmp"; fi' EXIT
    run_self_test
    exit 0
fi

if [ -z "$root" ]; then
    root="$(git -C "$script_dir/.." rev-parse --show-toplevel 2>/dev/null)" ||
        die "run inside the rook-modules checkout or pass --root"
else
    if [ ! -d "$root" ]; then
        die "root '$root' is not a directory"
    fi
    root="$(cd -- "$root" && pwd -P)"
fi

toplevel="$(git -C "$root" rev-parse --show-toplevel 2>/dev/null)" ||
    die "'$root' is not a git work tree"
if [ "$(cd -- "$toplevel" && pwd -P)" != "$root" ]; then
    die "--root must be the git work-tree root"
fi

status="$(git -C "$root" -c color.ui=false -c core.quotePath=false \
    status --porcelain=v1 --untracked-files=all -- "${GENERATED_PATHS[@]}")" ||
    die "git status failed"
stat="$(git -C "$root" --no-pager -c color.ui=false \
    diff --stat -- "${GENERATED_PATHS[@]}")" ||
    die "git diff failed"

if ! command -v python3 >/dev/null 2>&1; then
    die "python3 is required to validate $INDEX_PATH"
fi
if [ ! -f "$index_builder" ]; then
    die "$index_builder is missing; cannot validate $INDEX_PATH"
fi

index_error=""
if ! index_output="$(cd -- "$root" && python3 "$index_builder" --check \
        --packs "$SUPPLY_PATH/packs" 2>&1)"; then
    index_error=${index_output:-"$INDEX_PATH is stale or invalid"}
fi

count=0
if [ -n "$status" ]; then
    count="$(printf '%s\n' "$status" | wc -l | tr -d '[:space:]')"
fi

drift=0
if [ -n "$status" ] || [ -n "$index_error" ]; then
    drift=1
fi

print_issue_body() {
    if [ "$drift" -eq 0 ]; then
        cat <<EOF
<!-- upstream-drift -->
No upstream drift: the generated supply under \`$SUPPLY_PATH\` matches a fresh Thunderstore
refresh, and \`$INDEX_PATH\` matches the pack bytes.
EOF
        return 0
    fi

    local files_display index_display stat_display
    if [ -n "$status" ]; then
        files_display=$status
    else
        files_display="(no tracked working-tree changes; the committed pack index is stale or missing)"
    fi
    if [ -n "$index_error" ]; then
        index_display=$'does not match the pack bytes\n'"$index_error"
    else
        index_display="matches the pack bytes"
    fi
    if [ -n "$stat" ]; then
        stat_display=$stat
    elif [ -n "$status" ]; then
        stat_display="(no tracked line changes; the changes are new or removed files)"
    else
        stat_display="(no working-tree changes)"
    fi

    cat <<EOF
<!-- upstream-drift -->
The upstream drift check rebuilt the Thunderstore supply with
\`sync --refresh-upstream --refresh-loaders\` and found that the committed generated
supply under \`$SUPPLY_PATH\` (packs and catalog) no longer matches the generated bytes.
Review and refresh the supply before the next release.

Working-tree changes ($count):
\`\`\`text
$files_display
\`\`\`

Pack index (\`$INDEX_PATH\`):
\`\`\`text
$index_display
\`\`\`

Diff stat:
\`\`\`text
$stat_display
\`\`\`

Refresh locally:
\`\`\`bash
scripts/ecosystem-refresh.sh
\`\`\`

Then review the pack/catalog diff and run \`./gate.sh\`. This workflow never commits or
pushes; the issue is the review trigger.
EOF
}

run_check() {
    if [ "$drift" -eq 0 ]; then
        printf 'upstream drift: clean (generated supply under %s matches HEAD; %s matches the pack bytes)\n' \
            "$SUPPLY_PATH" "$INDEX_PATH"
        return 0
    fi

    if [ -n "$status" ]; then
        printf 'upstream drift: %s generated file(s) changed under %s\n' "$count" "$SUPPLY_PATH"
        printf '%s\n' "$status"
    else
        printf 'upstream drift: no working-tree changes, but the pack index is stale or missing\n'
    fi
    if [ -n "$index_error" ]; then
        printf '\nPack index %s does not match the pack bytes:\n%s\n' "$INDEX_PATH" "$index_error"
    else
        printf '\nPack index %s matches the pack bytes.\n' "$INDEX_PATH"
    fi
    if [ -n "$stat" ]; then
        printf '\n%s\n' "$stat"
    fi
    printf '\nReproduce with scripts/ecosystem-refresh.sh.\n'
    return 3
}

if [ "$mode" = "check" ]; then
    run_check
else
    print_issue_body
fi

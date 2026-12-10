#!/usr/bin/env bash
# Static release-custody policy for official modules: the tag-triggered release job declares the
# protected production environment, and no other workflow carries the module signing key or calls
# the signed packaging path. The GitHub environment itself is repository configuration.
set -euo pipefail

cd "$(dirname "$0")/.."
release=.github/workflows/release.yml
[ -f "$release" ] || {
    printf 'check-release-custody: %s is missing\n' "$release" >&2
    exit 1
}

for needle in \
    "tags: ['modules-v*']" \
    'environment: production' \
    'secrets.MODULE_SIGNING_KEY' \
    '6d5a2a4fbd0c2f906949a73f08bf959bc15a1f64de37a50506132a61b389fe38' \
    './scripts/package-module.sh' \
    './scripts/package-pack-feed.sh'; do
    grep -qF -- "$needle" "$release" || {
        printf 'check-release-custody: release.yml does not contain %s\n' "$needle" >&2
        exit 1
    }
done

python3 - "$release" <<'PY'
import sys

path = sys.argv[1]
lines = open(path, encoding="utf-8").read().splitlines()
job = None
environment = None
for index, line in enumerate(lines):
    if line.startswith("  ") and not line.startswith("    ") and line.rstrip().endswith(":"):
        job = line.strip()[:-1]
    if job == "release" and line.strip() == "environment: production":
        environment = index
        break
if environment is None:
    sys.exit("check-release-custody: release job has no production environment")
PY

for workflow in .github/workflows/*.yml; do
    [ "$workflow" = "$release" ] && continue
    if grep -qE 'MODULE_SIGNING_KEY|RL_MODULE_SIGNING_KEY|package-pack-feed\.sh' "$workflow"; then
        printf 'check-release-custody: %s signs modules outside release.yml\n' "$workflow" >&2
        exit 1
    fi
done

printf 'release custody OK\n'

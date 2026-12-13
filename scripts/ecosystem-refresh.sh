#!/usr/bin/env bash
# Refresh the Thunderstore game supply: fetch the pinned ecosystem schema, re-resolve the loader
# packages the supported games use, rebuild the packs/catalog/state, then rebuild the digest index.
# The result is a reviewable diff under modules/Re.Module.Recipes; nothing is signed here.
set -euo pipefail
cd "$(dirname "$0")/.."

dotnet run --project tools/Re.Tool.EcosystemSync --configuration Release -- \
    sync --refresh-upstream --refresh-loaders "$@"

python3 scripts/build-pack-index.py

printf '\nChanged files:\n'
git status --short -- modules/Re.Module.Recipes modules/Re.Module.Thunderstore
git --no-pager diff --stat -- modules/Re.Module.Recipes modules/Re.Module.Thunderstore
printf '\nReview the pack/catalog diff, then run ./gate.sh.\n'

# Production readiness and next work

Status: current · Owner: rook-modules · Read next: [game-packs.md](game-packs.md), [../../rook/docs/key-custody.md](../../rook/docs/key-custody.md)

Internal release-engineering status, not a product-maturity claim. Pack-specific gaps are in
[game-packs.md](game-packs.md#current-gaps-and-status); project stage and version semantics are in
[`rook/STATUS.md`](https://github.com/rookstudio/rook/blob/main/STATUS.md).

## Current state

As of 2026-12-14, replacement official role keys match embedded anchors and signed the central artifacts. Public-key SHA-256:

| Role | SHA-256 |
|---|---|
| Update / release sums | `64f1259f2da2c12e68ea52d6bf5d1b06d99bae6d8e3420ead546b15d2bac8a59` |
| Registry and child registries | `a22393037c961f0c3066d21d07c73ad275f1a38e30c1a3b7bdc5b245454e7f6f` |
| Module manifests | `4d441e2f5f99e67aac00bc0c2cc6d7c5573899c7ac80a1c6434cac9a93ee5dca` |
| Revocations | `1531b7d1a51d3df8b67071f4dfff87ff09b58015958d49f3fec1e940febda11e` |

Private halves stay outside the repository (one ECDSA P-256 key per role; never copy into packages, registries or artifacts). Signed today: every package and child registry in `rook-registry`, root `index.json`, `revocations.json`, bundled `library`/`library.local`/`sharing` and Linux `proton` plus `SHA256SUMS`, and `artifacts/update.json` naming signed CLI/desktop archives. The 17-registry set (including `loaders` 0.6.1-pre, `thunderstore` 0.2.0-pre, `recipes` 0.9.0-pre) is published as `registry-v2026-12-14.13`; child/root/feed/revocations verify against embedded anchors, and a fresh-root public install resolves the three providers with a fresh revocation list. The production gate ran with `RL_REQUIRE_SIGNED_MODULES=1`, official module/update keys; a pinned launcher verified registry/install/update signatures using only embedded anchors.

## Remaining gaps

Severity concerns effectful game packs, not launcher startup.

| ID | Gap | Severity | Owner | Exit criterion |
|---|---|---|---|---|
| PR-2 | Recipe loader/profile/share writes and `AtomicFile` route through `ConfinedFileSet`/`ConfinedFileSystem`; activation/adopt/import/rollback/links use handle-relative confined primitives. Linux/macOS open parents no-follow; Windows opens relative to root with `FILE_OPEN_REPARSE_POINT` and creates/renames/deletes through that handle. Adversarial link and concurrent parent-swap tests run on Linux/macOS/Windows. | High | rook, family library | Pass adversarial symlink/TOCTOU tests on Windows CI, then close. |
| PR-5 | Custody policy, four-role rotation/revocation runbooks, `scripts/check-custody-drill.sh` and protected `environment: production` declarations exist; gate rejects signing without that environment, secrets in other workflows or official keys outside CI. `rook-modules`/`rook-registry`/`rook-games` production environments require Hoxiee + 10-minute wait (self-review allowed; one-member org). Signing keeps `production`; `sdk-release.yml` publishes NuGet via `nuget-production`; `scripts/check-nuget-approval.sh` guards SDK publication. | Medium | ops | Record offline backup and run the two-person release drill for every role; make the public branch the only default client source. |
| PR-7 | Windows/macOS live game flows unverified. Linux CI installs Wine, requires real Wine round trip and uploads evidence; Windows/macOS CI run loader and recipe suites; Wine override is section-scoped and Proton `compatdata/<appId>/pfx` tested. Live install/update/loader/mods/launch, native clients and full path-casing remain open. | High | any | Recorded live smoke on Windows/macOS plus Proton prefix test. |

## Closed since last review

| ID | Closed by |
|---|---|
| PR-1 | Signed `feed-v2026-12-14.6` feed published on `registry` branch, imports via `rl feed install`, admitted only through `IPackAdmission` after detached-index signature and pack revocation; tag path imports same pinned feed. |
| PR-3 | `catalog/ecosystem.json` pins schema revision/digest; `catalog/loaders.json` pins every loader version/SHA-256; `ecosystem-sync check` fails gate on drift; scheduled upstream-drift workflow opens/updates one issue. |
| PR-4 | `MigrationParityTests` migrate old `repo`/`valheim` documents to same ids/paths/enabled set/loader state; composition refuses pack id owned by compiled module. |
| PR-6 | `registry-v2026-12-10.1` published immutable assets, signed index/revocations and pinned feed; default client verified and installed from published URLs. |
| PR-8 | Import ownership refuses unowned paths; share attachments config-only with core deny policy/seals; dynamic command bridge registered for official games. |
| PR-9 | Official update/module keys refused outside GitHub Actions unless `RL_RELEASE_SIGNING=1`; release jobs compare key fingerprint to anchor; gate keeps secrets/scripts inside protected release jobs. |
| PR-10 | Every generated pack carries signed 32×32 RGBA `png32/v1` sprite; `catalog/art/<id>.png` reviewed refresh; generator reads local bytes only; runtime never fetches image URLs. |

## Roadmap

- **P1 (done):** `recipes` is the only official module for BepInEx+Thunderstore (R.E.P.O./Valheim are packs); direct/direct-script/loader/Steam handoff primitives and Northstar launcher; embedded packs bound to `packs/index.json` + module signature; staged/hashed/journaled loader install with missing/tampered/extra reporting; dynamic command roots removed on generation unload; central artifacts signed with official role keys.
- **P2:** Thunderstore supply closed PR-3/PR-10: `Re.Tool.EcosystemSync` generates 314 packs + 412-game catalog, validates 19 curated packs, signs sprites, gate refuses stale/hand edits. Close remaining PR-2 migration. Effect admission must not rely on `RL_RECIPE_EFFECTS`; signed index + revocation are the gate. Acceptance: tampered pack, stale index, revoked module and unlisted loader file refused before any game-tree write; separately shipped pack requires own signed index/revocation; symlink swap between staging/commit refused with tree unchanged; R.E.P.O./Valheim pass status/loader/profile/mods/launch matrix from fixture.
- **P3:** PR-6/PR-9 done; finish PR-5 environments/custody drill. Acceptance: release never reads private key from developer home; default clients verify published index/revocations/package signatures without overrides; expired/revoked artifacts refused with actionable error while previous release remains installable.
- **P4:** PR-10 done; finish PR-7 Windows/macOS/Proton live coverage with recorded artifacts. Share/import stays behind PR-8 allowlists/ownership checks.

## Reproduction

With role keys outside the repository:

```bash
RL_RELEASE_SIGNING=1 RL_MODULE_SIGNING_KEY="$KEYS/module-private.pem" \
  RL_REQUIRE_SIGNED_MODULES=1 rook-modules/scripts/package-module.sh

rook-registry/scripts/build-revocations.sh \
  --key "$KEYS/revocation-private.pem" --out rook-registry/revocations.json
rook-registry/scripts/sign-registry-set.sh "$KEYS/registry-private.pem"

RL_RELEASE_SIGNING=1 RL_MODULE_SIGNING_KEY="$KEYS/module-private.pem" \
  RL_UPDATE_SIGNING_KEY="$KEYS/update-private.pem" RL_REQUIRE_SIGNED_MODULES=1 rook/gate.sh
RL_RELEASE_SIGNING=1 RL_UPDATE_SIGNING_KEY="$KEYS/update-private.pem" \
  rook/scripts/build-update-manifest.sh "$(rook/scripts/release.sh version)" stable \
  "Rook $(rook/scripts/release.sh version)" rl-linux-x64.tar.gz
```

Verify with embedded anchors, not development overrides:

```bash
rl module registry verify --registry rook-registry/index.json
RL_MODULE_TRUST_MODE=pinned rl module verify \
  rook-registry/registries/recipes/packages/recipes-1.1.0.tar.gz
RL_MODULE_TRUST_MODE=pinned rl --help   # bundled library/library.local/sharing (+ Linux proton) = signed
```

Private-key directory, CI secret names and release credentials are operator configuration and deliberately not recorded here.

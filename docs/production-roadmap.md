# Production readiness and next work

This document records the production-signing state and the remaining gaps. The pack-specific
register is in [game-packs.md](game-packs.md#14-gaps-register); this page tracks the cross-repository
work needed to ship the one-runtime, data-pack architecture safely.

This is an internal release-engineering plan, not a product-maturity claim. Project stage, platform
support and version semantics are in
[`rook/STATUS.md`](https://github.com/rookstudio/rook/blob/main/STATUS.md).

## Current state

As of 2026-12-08, the existing official role keys were checked against the embedded anchors and
used to sign the central artifacts. The public fingerprints are:

| Role | Public-key SHA-256 |
|---|---|
| Update / release sums | `15ead9c7e70e0d669199c78d3ef378b49cb7deb44971bfb780d889924e0443a5` |
| Registry and child registries | `f65aea61b6f1f772811a6b1766f0f3ec73e01d98f9007e5d9cd6e03dfb5a074f` |
| Module manifests | `6d5a2a4fbd0c2f906949a73f08bf959bc15a1f64de37a50506132a61b389fe38` |
| Revocations | `510f1198f126f43580e2077a1b09242e563329baaf84c099c941a1961df83407` |

The private halves are held outside the repository. They are ECDSA P-256 keys, one per role; do not
copy them into a package, a registry document or an artifacts directory.

What is signed now:

- Every package and child registry in `rook-registry` is signed by the role key for its kind.
- The root `rook-registry/index.json` is signed by the registry key.
- `rook-registry/revocations.json` is signed by the revocation key.
- A production-key gate signs the bundled `accounts` and `sharing` modules and `SHA256SUMS`.
- `artifacts/update.json` is signed by the update key and names the signed CLI and desktop archives.

The production gate was run with `RL_REQUIRE_SIGNED_MODULES=1`, the official module key and the
official update key. A pinned launcher using only embedded anchors verified the registry, verified
and installed `recipes`, loaded signed base modules, and verified `update.json.sig` and
`SHA256SUMS.sig`.

## Remaining gaps

Severity is about shipping effectful game packs, not about the launcher starting.

| ID | Gap | Severity | Owner | Exit criterion |
|---|---|---|---|---|
| PR-1 | Embedded official packs are bound to `packs/index.json`; both are covered by the module signature. A separately shipped feed now has a detached `index.sig`, a host `IPackAdmission` port and pack-level revocation. The signed `feed-v2026-12-10.1` feed is published on the registry branch and installs through `rl feed install`; a `registry-v*` tag still needs the registry signing secret before it can rebuild that branch. | Medium | rook-modules, rook-registry | A signed pack index anchored outside the module and revocation state are verified before any separately shipped effectful pack is admitted. The published feed is verified end to end; remaining automation and key custody are release operations. |
| PR-2 | Recipe loader/profile/share writes now use `ConfinedFileSet` (trusted configured root, no-follow below it, sealed user-data roots) and adversarial Linux tests pass. Generic `AtomicFile`, archive extraction and non-recipe modules still use path checks and are being migrated. | High | rook, family library | Every effectful write goes through the shared no-follow primitive; adversarial symlink/TOCTOU tests pass on Linux and Windows. |
| PR-3 | The pack downloader has pinned origins and archive identity checks. The generated supply is now pinned: `catalog/ecosystem.json` records the schema revision and document digest, `catalog/loaders.json` pins every loader archive by version and SHA-256, and `ecosystem-sync check` fails the gate when the committed packs/catalog/state do not match those inputs. A live upstream drift job that opens a refresh review before a release is still release-operation work. | Medium | family library, tooling | The pinned snapshot, pins and byte-for-byte gate check are in place; a scheduled upstream diff/notification is wired into release operations. |
| PR-4 | Pack/profile migration parity is complete for the documented old shape: `MigrationParityTests` reads the old `repo`/`valheim` loader/profile documents at the same data key and paths, and composition refuses a pack id a compiled module already owns. | High | recipes, family library | A fixture from the old documents migrates to the same IDs, paths, enabled-mod set and loader state; duplicate game IDs are refused at composition. |
| PR-5 | Key custody is a local filename convention. The role keys are not in an HSM, KMS or offline signing ceremony; CI secrets and rotation ownership are release-process work, not repository code. | High | release operations | Written custody policy, two-person release approval, offline backup and tested rotation/revocation runbook for all four roles. |
| PR-6 | The automated `registry-v*` workflow is now exercised end to end: `registry-v2026-12-10.1` published 19 immutable package assets, the signed index and revocations, and the pinned recipe-pack feed; a default client verifies the registry and installs a module from the published URLs. | Low | rook-registry | The automated tagged release publishes immutable package assets and the signed index/revocations; a default client resolves and installs from the published URLs. |
| PR-7 | Windows and macOS are not proven for the complete flow. The local matrix covers Linux; Proton/Windows loader replacement, path casing and executable selection remain unverified. | High | any | Live install/update/loader/mods/launch smoke on Windows and macOS, plus a Proton prefix test, with recorded artifacts. |
| PR-8 | Profile import ownership is validated (absolute, existing, non-link launch paths; portable archives validate paths/digests/package ownership), share attachments carry a core deny policy for executables/loader cores/control files, and the dynamic command bridge is live. | Medium | rook, recipes | Import refuses unowned paths; share attachments are config-only with seals; the dynamic bridge is either registered for official games or explicitly documented as out of scope. |
| PR-9 | The production gate needs the signing keys to sign base modules and release sums. A normal developer gate stays unsigned by design; the release workflow is the only place the keys exist. | Medium | rook | CI-only signing policy is documented and enforced; a developer-machine gate cannot accidentally produce a release-looking artifact. |
| PR-10 | Curated packs carry a signed 32x32 PNG; generated packs still rely on generic cards and no catalogue asset refresh path exists. | Low | recipes | A signed sprite/catalogue primitive and an asset refresh path; no raw remote image URL is trusted. |

## Roadmap

### P1 — one runtime, signed central artifacts (this slice)

Done:

- `recipes` is the only official module for the BepInEx + Thunderstore family; R.E.P.O. and Valheim
  are data packs, not compiled modules.
- Direct and direct-script launch are closed pack primitives; Steam handoff remains available.
- Embedded official packs are bound to `packs/index.json` and the module signature; the index is
  checked in the gate and packaging refuses a stale index. Effectful commands are enabled for the
  matching signed build, with `RL_RECIPE_EFFECTS=0` as a read-only opt-out.
- Loader installation is staged, hashed, journaled, recoverable and reports missing/tampered/extra
  files.
- Dynamic command sources have a command-root namespace and are removed when their generation
  unloads.
- Central packages, child registries, root index, revocations, base modules, `SHA256SUMS` and
  `update.json` are signed with the official role keys.

### P2 — effectful v1

The Thunderstore supply closed the tooling part of PR-3: `tools/Re.Tool.EcosystemSync` generates
314 packs (BepInEx 5/6 and recursive MelonLoader) plus the 412-game catalog from the pinned schema,
and `gate.sh` refuses a hand-edited or stale supply. Close the remaining PR-2 migration and the release-operations parts of PR-1/PR-3. The pack runtime must not write or launch based only on
`RL_RECIPE_EFFECTS`; the signed pack index and revocation state become the admission gate. The old
`repo`/`valheim` fixture must prove migration parity before this phase is called done.

Acceptance:

- A tampered embedded pack, a stale index, a revoked module and an unlisted loader file are each
  refused before any game-tree write; a separately shipped pack is refused until its own signed
  index/revocation path exists.
- A symlink swap between staging and commit is refused; the game tree is unchanged.
- R.E.P.O. and Valheim pass the same status, loader install/remove, profile create/use, mods
  install/remove and launch matrix from the fixture.

### P3 — release hardening and custody

Close PR-5, PR-6, PR-9. Move role keys into the release environment's custody model, exercise the
tagged registry release, and make the public branch the only source used by default clients. Add
rotation and revocation drills for every role.

Acceptance:

- A release never reads a private key from a developer home directory.
- Default clients verify the published index, revocations and package signatures without an
  environment override.
- An expired or revoked artifact is refused with an actionable error; the previous release remains
  installable.

### P4 — cross-platform and ecosystem

Close PR-7 and PR-10. Add Windows/macOS/Proton live coverage and signed catalogue artwork. Share and
import work lands only with the allowlists and ownership checks described in PR-8.

## Reproduction

With the role keys already present outside the repository:

```bash
# Module packages and base modules
RL_MODULE_SIGNING_KEY="$KEYS/module-private.pem" \
RL_REQUIRE_SIGNED_MODULES=1 \
  rook-modules/scripts/package-module.sh

# Registry, child registries and revocation document
rook-registry/scripts/build-revocations.sh \
  --key "$KEYS/revocation-private.pem" --out rook-registry/revocations.json
rook-registry/scripts/sign-registry-set.sh "$KEYS/registry-private.pem"

# Launcher artifacts and update manifest
RL_MODULE_SIGNING_KEY="$KEYS/module-private.pem" \
RL_UPDATE_SIGNING_KEY="$KEYS/update-private.pem" \
RL_REQUIRE_SIGNED_MODULES=1 rook/gate.sh
RL_UPDATE_SIGNING_KEY="$KEYS/update-private.pem" \
  rook/scripts/build-update-manifest.sh "$(rook/scripts/release.sh version)" stable \
  "Rook $(rook/scripts/release.sh version)" rl-linux-x64.tar.gz
```

Verification must use the embedded anchors, not a development key override:

```bash
rl module registry verify --registry rook-registry/index.json
RL_MODULE_TRUST_MODE=pinned rl module verify \
  rook-registry/registries/recipes/packages/recipes-1.1.0.tar.gz
RL_MODULE_TRUST_MODE=pinned rl --help   # bundled accounts/sharing must be `signed`
```

The private-key directory, CI secret names and release credentials are operator configuration. They
are deliberately not recorded in this repository.

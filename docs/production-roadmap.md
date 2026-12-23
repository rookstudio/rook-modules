# Production readiness and next work

Status: current · Owner: rook-modules · Read next: [game-packs.md](game-packs.md), [../../rook/docs/key-custody.md](../../rook/docs/key-custody.md)

This document records the production-signing state and the remaining gaps. The pack-specific
register is in [game-packs.md](game-packs.md#14-gaps-register); this page tracks the cross-repository
work needed to ship the one-runtime, data-pack architecture safely.

This is an internal release-engineering plan, not a product-maturity claim. Project stage, platform
support and version semantics are in
[`rook/STATUS.md`](https://github.com/rookstudio/rook/blob/main/STATUS.md).

## Current state

As of 2026-12-14, the replacement official role keys were checked against the embedded anchors
and used to sign the central artifacts. The public fingerprints are:

| Role | Public-key SHA-256 |
|---|---|
| Update / release sums | `64f1259f2da2c12e68ea52d6bf5d1b06d99bae6d8e3420ead546b15d2bac8a59` |
| Registry and child registries | `a22393037c961f0c3066d21d07c73ad275f1a38e30c1a3b7bdc5b245454e7f6f` |
| Module manifests | `4d441e2f5f99e67aac00bc0c2cc6d7c5573899c7ac80a1c6434cac9a93ee5dca` |
| Revocations | `1531b7d1a51d3df8b67071f4dfff87ff09b58015958d49f3fec1e940febda11e` |

The private halves are held outside the repository. They are ECDSA P-256 keys, one per role; do not
copy them into a package, a registry document or an artifacts directory.

What is signed now:

- Every package and child registry in `rook-registry` is signed by the role key for its kind.
- The root `rook-registry/index.json` is signed by the registry key.
- `rook-registry/revocations.json` is signed by the revocation key.
- A production-key gate signs the bundled `library`, `library.local`, `sharing` and Linux-only `proton` modules and `SHA256SUMS`.
- `artifacts/update.json` is signed by the update key and names the signed CLI and desktop archives.
- The full 17-registry set, including `loaders` 0.6.1-pre, `thunderstore` 0.2.0-pre and `recipes` 0.9.0-pre, is published as
  `registry-v2026-12-14.13`; the child registries, root index, recipe-pack feed and
  `revocations.json` verify against the embedded anchors, and a fresh-root public install resolves
  the three provider modules with a fresh revocation list.

The production gate was run with `RL_REQUIRE_SIGNED_MODULES=1`, the official module key and the
official update key. A pinned launcher using only embedded anchors verified the registry, verified
and installed `recipes`, loaded signed base modules, and verified `update.json.sig` and
`SHA256SUMS.sig`.

## Remaining gaps

Severity is about shipping effectful game packs, not about the launcher starting.

| ID | Gap | Severity | Owner | Exit criterion |
|---|---|---|---|---|
| PR-2 | Recipe loader/profile/share writes and `AtomicFile` route through `ConfinedFileSet`/`ConfinedFileSystem` on every platform. Recipe profile activation/adopt/import/rollback and link creation use handle-relative confined primitives. Linux and macOS open each parent with no-follow descriptors; Windows opens each parent relative to a root handle with `FILE_OPEN_REPARSE_POINT` and creates, renames and deletes through that handle. The adversarial link and concurrent parent-swap tests are enabled on Linux, macOS and Windows (symbolic link with a junction fallback). | High | rook, family library | Pass the new adversarial symlink/TOCTOU tests on Windows CI, then close this row. |
| PR-5 | The custody policy, four-role rotation/revocation runbooks, `scripts/check-custody-drill.sh` and protected `environment: production` declarations are in the tree for launcher, modules, games and registry; a gate check rejects a signing job without that environment, a signing secret in another workflow, or an official key used outside CI. `rook-modules`, `rook-registry` and `rook-games` production environments require Hoxiee and a 10-minute wait timer (self-review allowed because the organization has one member). The code-side environment split is done: signing jobs keep protected `production`, while `sdk-release.yml` publishes NuGet packages through the dedicated `nuget-production` environment; `scripts/check-nuget-approval.sh` fails if the SDK publish job drops `nuget-production` or reuses `production`, and `scripts/check-release-custody.sh` rejects signing-environment reuse there. Remaining operator work: configure `nuget-production` in repository settings, configure two-person review on every signing environment, record an offline backup restore and run the two-person signed release drill. | High | release operations | Configure `nuget-production` and two-person review on every signing environment, record an offline backup restore and a two-person signed release drill. |
| PR-7 | Windows and macOS live game flows remain unverified. Linux CI now installs Wine, requires the real Wine round trip, and uploads the evidence; Windows CI runs the loader and recipe suites; macOS CI runs the loader and recipe suites. The Wine override is section-scoped and the Proton `compatdata/<appId>/pfx` path is tested. Live install/update/loader/mods/launch, native game clients, and full path-casing coverage remain open. | High | any | Live install/update/loader/mods/launch smoke on Windows and macOS, plus a Proton prefix test, with recorded artifacts. |

## Closed since the last review

| ID | What closed it |
|---|---|
| PR-1 | The signed `feed-v2026-12-14.6` pack feed is published on the registry branch, imports through `rl feed install`, and is admitted only through `IPackAdmission` after detached-index signature and pack-level revocation checks. The registry tag path imports the same pinned feed. |
| PR-3 | `catalog/ecosystem.json` pins the schema revision and digest, `catalog/loaders.json` pins every loader archive by version and SHA-256, and `ecosystem-sync check` fails the gate on generated drift. The scheduled [upstream-drift workflow](../.github/workflows/upstream-drift.yml) refreshes and opens or updates one tracking issue. |
| PR-4 | `MigrationParityTests` migrates the old `repo`/`valheim` documents to the same ids, paths, enabled-mod set and loader state; composition refuses a pack id owned by a compiled module. |
| PR-6 | `registry-v2026-12-10.1` published immutable package assets, signed index/revocations and the pinned recipe-pack feed; a default client verified the registry and installed from the published URLs. |
| PR-8 | Import ownership refuses unowned paths; share attachments are config-only with the core deny policy and seals; the dynamic command bridge is registered for official games. |
| PR-9 | Official update/module keys are refused outside GitHub Actions unless `RL_RELEASE_SIGNING=1` is explicit; the launcher and module release jobs compare the key fingerprint with the embedded anchor; a gate check keeps signing secrets and scripts inside the protected release jobs. |
| PR-10 | Every generated pack carries a signed 32×32 RGBA `png32/v1` sprite; `catalog/art/<id>.png` is the reviewed refresh path. The generator reads local bytes only, and the runtime never fetches an image URL. |

## Roadmap

### P1 — one runtime, signed central artifacts (this slice)

Done:

- `recipes` is the only official module for the BepInEx + Thunderstore family; R.E.P.O. and Valheim
  are data packs, not compiled modules.
- Direct, direct-script and loader launch are closed pack primitives; Steam handoff remains
  available. A loader may declare one reviewed launcher executable, as Northstar does.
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

The Thunderstore supply closed PR-3 and PR-10: `tools/Re.Tool.EcosystemSync` generates 314 packs
(BepInEx 5/6 and recursive MelonLoader) plus the 412-game catalog from the pinned schema, validates
the 19 curated packs, gives every generated pack a signed sprite, and `gate.sh` refuses a
hand-edited or stale supply. Close
the remaining PR-2 migration. The pack runtime must not write or launch based only on
`RL_RECIPE_EFFECTS`; the signed pack index and revocation state are the admission gate. The old
`repo`/`valheim` fixture proves migration parity.

Acceptance:

- A tampered embedded pack, a stale index, a revoked module and an unlisted loader file are each
  refused before any game-tree write; a separately shipped pack is refused until its own signed
  index/revocation path exists.
- A symlink swap between staging and commit is refused; the game tree is unchanged.
- R.E.P.O. and Valheim pass the same status, loader install/remove, profile create/use, mods
  install/remove and launch matrix from the fixture.

### P3 — release hardening and custody

PR-6 and PR-9 are closed. Finish PR-5: configure the protected signing environments and the
dedicated `nuget-production` trusted-publishing environment with required reviewers and a wait
timer, record the offline backup, and run the two-person release drill for every role.
Make the public branch the only source used by default clients.

Acceptance:

- A release never reads a private key from a developer home directory.
- Default clients verify the published index, revocations and package signatures without an
  environment override.
- An expired or revoked artifact is refused with an actionable error; the previous release remains
  installable.

### P4 — cross-platform and ecosystem

PR-10 is closed. Finish PR-7: add Windows/macOS/Proton live coverage with recorded artifacts. Share
and import work stays behind the allowlists and ownership checks described in PR-8.

## Reproduction

With the role keys already present outside the repository:

```bash
# Module packages and base modules
RL_RELEASE_SIGNING=1 \
RL_MODULE_SIGNING_KEY="$KEYS/module-private.pem" \
RL_REQUIRE_SIGNED_MODULES=1 \
  rook-modules/scripts/package-module.sh

# Registry, child registries and revocation document
rook-registry/scripts/build-revocations.sh \
  --key "$KEYS/revocation-private.pem" --out rook-registry/revocations.json
rook-registry/scripts/sign-registry-set.sh "$KEYS/registry-private.pem"

# Launcher artifacts and update manifest
RL_RELEASE_SIGNING=1 \
RL_MODULE_SIGNING_KEY="$KEYS/module-private.pem" \
RL_UPDATE_SIGNING_KEY="$KEYS/update-private.pem" \
RL_REQUIRE_SIGNED_MODULES=1 rook/gate.sh
RL_RELEASE_SIGNING=1 \
RL_UPDATE_SIGNING_KEY="$KEYS/update-private.pem" \
  rook/scripts/build-update-manifest.sh "$(rook/scripts/release.sh version)" stable \
  "Rook $(rook/scripts/release.sh version)" rl-linux-x64.tar.gz
```

Verification must use the embedded anchors, not a development key override:

```bash
rl module registry verify --registry rook-registry/index.json
RL_MODULE_TRUST_MODE=pinned rl module verify \
  rook-registry/registries/recipes/packages/recipes-1.1.0.tar.gz
RL_MODULE_TRUST_MODE=pinned rl --help   # bundled library/library.local/sharing (and Linux proton) must be `signed`
```

The private-key directory, CI secret names and release credentials are operator configuration. They
are deliberately not recorded in this repository.

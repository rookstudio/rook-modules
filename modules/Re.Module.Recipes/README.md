# Game packs

One extension module that loads signed, bundled game packs. A pack selects fixed compiled
primitives; it contains no scripts, paths, hosts or install rules. This module names no game and
no package source: the first-party `loaders` and `thunderstore` modules register
`LoaderFamilyRegistry` and `PackageSourceRegistry`, and this module resolves every pack's
`loader.primitive` and `source.kind` through them.

## Commands

```text
rl recipe packs list
rl recipe packs validate
rl recipe packs generations
rl recipe packs check SOURCE
rl recipe packs update SOURCE --allow-write --yes
rl recipe packs rollback [GENERATION] --allow-write --yes
rl recipe catalog [QUERY] [--support pack|curated|catalog]
rl recipe status [PACK]
rl recipe loader install PACK --allow-network --allow-write [--force]
rl recipe loader remove PACK --allow-write
rl recipe loader verify PACK
rl recipe mods list PACK [--all]
rl recipe mods search PACK QUERY [--limit N] --allow-network
rl recipe mods plan PACK PACKAGE[,PACKAGE...] [--choices "group=value;..."] --allow-network
rl recipe mods install PACK PACKAGE[,PACKAGE...] [--choices "group=value;..."] --allow-network --allow-write
rl recipe mods outdated PACK --allow-network
rl recipe mods update PACK [PACKAGE[,PACKAGE...]] [--all] --allow-network --allow-write [--yes]
rl recipe mods remove PACK PACKAGE[,PACKAGE...] --allow-write [--force]
rl recipe mods enable PACK PACKAGE[,PACKAGE...] [--force] --allow-write [--yes]
rl recipe mods disable PACK PACKAGE[,PACKAGE...] [--force] --allow-write [--yes]
rl recipe mods order PACK [--order "PACKAGE,..."] [--allow-write --yes]
rl recipe profiles list PACK
rl recipe profiles create PACK NAME --yes
rl recipe profiles use PACK NAME --yes [--adopt]
rl recipe profiles delete PACK NAME --yes
rl recipe profiles export PACK NAME FILE --allow-write
rl recipe profiles import PACK FILE [--name NAME] --allow-write --yes [--replace]
rl recipe play PACK --allow-launch [--args "..."]
```

Every installed pack publishes one platform instance, `install`, whose game id is `eco:<pack.Id>`
and whose facts carry the loader, loader version, pack version, active profile, enabled mod count,
store kind and app id, launch modes and loader integrity. The status object is also discovered as
`IDiagnostics` and `IGameVerify`: diagnostics read only the family loader log
(`BepInEx/LogOutput.log` for BepInEx, `MelonLoader/Latest.log` for MelonLoader), redact it and
return bounded findings with a next command. `rl recipe loader verify` checks the store install,
loader integrity, active profile and every recorded package hash; a consented repair re-installs a
missing or tampered loader and rewrites only the affected exact package versions through the
confined profile writer. `IShareGame` exposes one target per profile as `<pack>/<profile>`, plus the
bare pack id for the active profile, with payload kind `recipes/profile-v1`; captured user files
are bounded, hash-verified config attachments under the family config root, never mod or loader
bytes.

The same card is the platform content target: `IContentGame`, `IContentEdit`, `IContentApply`,
`IContentUpdate`, `IBackupGame` and `ICaptureSource` expose the active profile as one `install`
instance with stable `<source>:Namespace/Name` entry ids. `rl content list/search/plan/install/
show/enable/disable` and `rl updates ...` therefore use the same resolver and journaled profile
writer as the `recipe mods` commands; an update installs a newly required dependency in the same
transaction. Profile documents use schema 2: each package records its provider install rule, mod
type and headless install choices, and the profile stores an explicit load order. `recipe mods
order` and the platform content `ReorderAsync`/`SortAsync` surfaces write that order only when the
registered loader family declares `SupportsLoadOrder`; a family that does not consume order refuses
the edit instead of pretending. Backup describes the pack's local launcher layout (profiles, loader
manifest and active marker), never store-owned game files. Captures ask the pack's store
integration for its capture roots when they exist. `ISaveGame` and
`INetplayGame` are not claimed: a data pack has no verified game save root or game endpoint.
The module advertises `recipe:diagnostics`, `recipe:verify`, `recipe:share`, `recipe:mods.update`,
`recipe:content`, `recipe:update`, `recipe:backup`, `recipe:captures` and `recipe:feed` beside packs,
status, loader, profiles, mods and play. Mod search, outdated, update, enable and disable use the same
consent model, preserve the enabled set, never replace an installed version with a downgrade, and
remove only hash-matching files the profile owns.

The default is effectful only when the embedded digest index matches every pack. The index and
the packs are covered by the signed module manifest, so an effectful pack is admitted only from a
verified module build; `RL_RECIPE_EFFECTS=0` is an explicit read-only opt-out. The security
prerequisites and the remaining gaps are in
[docs/game-packs.md](../../docs/game-packs.md); the provider contract and an example install rule
are in [docs/loader-provider.md](../../docs/loader-provider.md).

Bundled packs live in `packs/`; they are embedded in the module assembly and covered by the module
signature. The loader allowlist is part of each pack and is enforced exactly. A curated pack may
carry a 32x32 PNG in its signed `art` block; the runtime caches it by digest and never trusts a
remote image URL.

## Separately shipped packs

A separately shipped feed is signed data, not a module package. Every writer (including
`rl feed install`) stores the active generation in the same immutable generation store and
selects it in `feed.json`; a flat legacy feed is ignored without migration:

```text
<data>/recipe-packs/feed.json                         active/previous generation pointer
<data>/recipe-packs/generations/<index-sha256>/        immutable signed generation
  index.json                                           exact bytes signed by the publisher
  index.sig                                            base64 ECDSA P-256 signature over index.json
  <pack>.json                                          one pack document
```

`index.json` is `{ "schema": 1, "packs": [{ "id", "version", "sha256", "file" }] }`. The host
verifies `index.sig` through the configured module publisher keys, checks every pack digest and
identity, and refuses a pack named by the signed revocation list. If no revocation cache is
available, every external pack is refused; embedded packs keep working because their admission is
the signed module itself. An external pack must use a `storageKey` equal to its id and cannot claim a
storage root another pack already owns.

The lifecycle is:

```text
rl recipe packs generations                  # active, previous and installed index hashes
rl recipe packs check SOURCE [--allow-network]      # signed plan; no write
rl recipe packs update SOURCE [--allow-network] --allow-write --yes
rl recipe packs rollback [GENERATION] --allow-write --yes
```

`SOURCE` is a feed directory, the released `recipe-packs-<tag>.tar.gz`, or an HTTPS URL to
that archive. A URL requires `--allow-network`; the download is size-bounded, then extracted
through the shared archive reader and admitted exactly like a directory. An update or
`rl feed install` copies the candidate into `generations/<index-sha256>/`, validates the copy
again, and only then writes `feed.json`; old generations are retained without automatic pruning.
A downgrade or a removal of an external pack is refused as an update; use a
recorded generation for rollback. Activation is restart-scoped because pack cards and commands are
composed at module load. A malformed state file is reported by the doctor and the runtime uses only
the embedded packs (never a flat feed); a valid state file whose active generation directory is
missing also falls back to the embedded packs only and the doctor warns until the generation is
restored or rolled back.

Publish a feed from the tracked packs with the module publisher key:

```bash
RL_MODULE_SIGNING_KEY=/secure/module-private.pem \
  scripts/package-pack-feed.sh --tag modules-v1.2.3
```

The producer derives the public key, refuses anything but the official module anchor fingerprint
(`4d441e2f5f99e67aac00bc0c2cc6d7c5573899c7ac80a1c6434cac9a93ee5dca`), runs
`publish-pack-feed.py`, verifies `index.sig` and every indexed digest, and writes
`artifacts/recipe-packs-<tag>.tar.gz` plus `.sha256` for the release. The feed directory is the
input to `rl feed install`; the archive is its release transport, and the launcher stores an
immutable generation under `<data>/recipe-packs/generations/`.

The raw publisher writes the exact `index.json` bytes, `index.sig`, and one `<pack>.json` per
entry. It refuses non-`storageKey == id` packs and unrelated files in the output directory; `--force`
only replaces files owned by a previous feed. `--unsigned` exists for local fixtures and produces a
feed the launcher will refuse. On a duplicate id, the launcher replaces an embedded pack only with a
trusted external pack whose semantic version is strictly greater; equal, older or conflicting
entries are diagnostics and the embedded pack stays.

## Generated supply

`packs/*.json` is generated for every Thunderstore game this family can install: a store app, a
BepInEx 5/6 or recursive MelonLoader loader archive, an executable and a data folder.
`../Re.Module.Thunderstore/catalog/games.json` lists every Thunderstore game (412 at the 2026-12-08 schema revision),
including games without a pack and why (`loader`, `install-rules`, `loader-version`,
`loader-layout`, `store`, `facts`, `loader-package`, `unlisted`, `compiled-module`, `instances`). `rl recipe catalog` reads
it. Generated supply: 314 packs (278 BepInEx games and 36 recursive MelonLoader games); 19 curated
packs add classic MelonLoader, UMM, Northstar, GDWeave and Shimloader layouts for 333 total. Classic MelonLoader remains catalog-only because it needs per-community install
rules; the recursive layout maps `UserData/` to `UserData/<Namespace-Name>/` and everything else to
`Mods/<Namespace-Name>/`.

R.E.P.O. and Valheim are curated packs, listed in `catalog/overrides.json`; the generator never
rewrites them. Everything else is generated from the pinned snapshot in
`catalog/ecosystem.json`. Refresh the supply deliberately:

```bash
scripts/ecosystem-refresh.sh   # fetch schema, re-pin loaders, rebuild packs + index
./gate.sh                      # proves the committed supply matches its inputs
```

`gate.sh` runs `ecosystem-sync check`, so a hand-edited pack, a stale `catalog/state.json` or a
missing pack is a gate failure, not a silent drift. Do not edit generated packs by hand; change the
overrides or the generator instead.

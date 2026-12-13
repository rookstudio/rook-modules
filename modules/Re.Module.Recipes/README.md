# Game packs

One extension module that loads signed, bundled game packs. A pack selects fixed compiled
primitives; it contains no scripts, paths, hosts or install rules. This module names no game.

## Commands

```text
rl recipe packs list
rl recipe packs validate
rl recipe catalog [QUERY] [--support pack|curated|catalog]
rl recipe status [PACK]
rl recipe loader install PACK --allow-network --allow-write [--force]
rl recipe loader remove PACK --allow-write
rl recipe loader verify PACK
rl recipe mods list PACK [--all]
rl recipe mods search PACK QUERY [--limit N] --allow-network
rl recipe mods install PACK PACKAGE[,PACKAGE...] --allow-network --allow-write
rl recipe mods outdated PACK --allow-network
rl recipe mods update PACK [PACKAGE[,PACKAGE...]] [--all] --allow-network --allow-write [--yes]
rl recipe mods remove PACK PACKAGE[,PACKAGE...] --allow-write [--force]
rl recipe mods enable PACK PACKAGE[,PACKAGE...] [--force] --allow-write [--yes]
rl recipe mods disable PACK PACKAGE[,PACKAGE...] [--force] --allow-write [--yes]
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
Steam app id, launch modes and loader integrity. The status object is also discovered as
`IDiagnostics` and `IGameVerify`: diagnostics read only the family loader log
(`BepInEx/LogOutput.log` for BepInEx, `MelonLoader/Latest.log` for MelonLoader), redact it and
return bounded findings with a next command. `rl recipe loader verify` checks the Steam install,
loader integrity, active profile and every recorded package hash; a consented repair re-installs a
missing or tampered loader and rewrites only the affected exact package versions through the
confined profile writer. `IShareGame` exposes one target per profile as `<pack>/<profile>`, plus the
bare pack id for the active profile, with payload kind `recipes/profile-v1`; captured user files
are bounded, hash-verified config attachments under the family config root, never mod or loader
bytes.

The same card is the platform content target: `IContentGame`, `IContentEdit`, `IContentApply`,
`IContentUpdate`, `IBackupGame` and `ICaptureSource` expose the active profile as one `install`
instance with stable `thunderstore:Namespace/Name` entry ids. `rl content list/search/plan/install/
show/enable/disable` and `rl updates ...` therefore use the same resolver and journaled profile
writer as the `recipe mods` commands; an update installs a newly required dependency in the same
transaction. Only enabled state is editable — Thunderstore has no active order, so order/sort are
refused. Backup describes the pack's local launcher layout (profiles, loader manifest and active
marker), never Steam-owned game files. Captures index Steam's
`userdata/<account>/760/remote/<appid>/screenshots` folder when it exists. `ISaveGame` and
`INetplayGame` are not claimed: a data pack has no verified game save root or game endpoint.
The module advertises `recipe:diagnostics`, `recipe:verify`, `recipe:share`, `recipe:mods.update`,
`recipe:content`, `recipe:update`, `recipe:backup` and `recipe:captures` beside packs, status,
loader, profiles, mods and play. Mod search, outdated, update, enable and disable use the same
consent model, preserve the enabled set, never replace an installed version with a downgrade, and
remove only hash-matching files the profile owns.

The default is effectful only when the embedded digest index matches every pack. The index and
the packs are covered by the signed module manifest, so an effectful pack is admitted only from a
verified module build; `RL_RECIPE_EFFECTS=0` is an explicit read-only opt-out. The security
prerequisites and the remaining gaps are in
[docs/game-packs.md](../../docs/game-packs.md).

Bundled packs live in `packs/`; they are embedded in the module assembly and covered by the module
signature. The loader allowlist is part of each pack and is enforced exactly. A curated pack may
carry a 32x32 PNG in its signed `art` block; the runtime caches it by digest and never trusts a
remote image URL.

## Separately shipped packs

A separately shipped feed lives in `<data>/recipe-packs/` and is not a module package:

```text
<data>/recipe-packs/index.json      exact bytes signed by the publisher
<data>/recipe-packs/index.sig       base64 ECDSA P-256 signature over index.json
<data>/recipe-packs/<pack>.json     one pack document
```

`index.json` is `{ "schema": 1, "packs": [{ "id", "version", "sha256", "file" }] }`. The host
verifies `index.sig` through the configured module publisher keys, checks every pack digest and
identity, and refuses a pack named by the signed revocation list. If no revocation cache is
available, every external pack is refused; embedded packs keep working because their admission is
the signed module itself. An external pack must use a `storageKey` equal to its id and cannot claim a
storage root another pack already owns. The feed is loaded at startup, so refreshing it is
restart-scoped.

Publish a feed from the tracked packs with the module publisher key:

```bash
RL_MODULE_SIGNING_KEY=/secure/module-private.pem \
  scripts/package-pack-feed.sh --tag modules-v1.2.3
```

The producer derives the public key, refuses anything but the official module anchor fingerprint
(`6d5a2a4fbd0c2f906949a73f08bf959bc15a1f64de37a50506132a61b389fe38`), runs
`publish-pack-feed.py`, verifies `index.sig` and every indexed digest, and writes
`artifacts/recipe-packs-<tag>.tar.gz` plus `.sha256` for the release. The feed directory itself is
the launcher-facing `<data>/recipe-packs/` tree; the archive is only the release transport.

The raw publisher writes the exact `index.json` bytes, `index.sig`, and one `<pack>.json` per
entry. It refuses non-`storageKey == id` packs and unrelated files in the output directory; `--force`
only replaces files owned by a previous feed. `--unsigned` exists for local fixtures and produces a
feed the launcher will refuse. On a duplicate id, the launcher replaces an embedded pack only with a
trusted external pack whose semantic version is strictly greater; equal, older or conflicting
entries are diagnostics and the embedded pack stays.

## Generated Thunderstore supply

`packs/*.json` is generated for every Thunderstore game this family can install: a Steam app, a
BepInEx 5/6 or recursive MelonLoader loader archive, an executable and a data folder.
`catalog/thunderstore.json` lists every Thunderstore game (412 at the 2026-12-08 schema revision),
including games without a pack and why (`loader`, `install-rules`, `loader-version`,
`loader-layout`, `store`, `facts`, `loader-package`, `unlisted`, `compiled-module`, `instances`). `rl recipe catalog` reads
it. Generated supply: 316 packs (314 generated + 2 curated), 278 BepInEx games and 36 recursive
MelonLoader games. Classic MelonLoader remains catalog-only because it needs per-community install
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

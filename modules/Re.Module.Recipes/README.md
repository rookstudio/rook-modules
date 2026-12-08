# Game packs

One extension module that loads signed, bundled game packs. A pack selects fixed compiled
primitives; it contains no scripts, paths, hosts or install rules. This module names no game.

## Commands

```text
rl recipe packs list
rl recipe packs validate
rl recipe catalog [QUERY] [--support pack|curated|catalog]
rl recipe status [PACK]
rl recipe loader install PACK --allow-network --allow-write
rl recipe loader remove PACK --allow-write
rl recipe mods list PACK [--all]
rl recipe mods install PACK PACKAGE[,PACKAGE...] --allow-network --allow-write
rl recipe mods remove PACK PACKAGE[,PACKAGE...] --allow-write
rl recipe profiles list PACK
rl recipe profiles create PACK NAME --yes
rl recipe profiles use PACK NAME --yes
rl recipe profiles delete PACK NAME --yes
rl recipe play PACK --allow-launch [--args "..."]
```

The default is effectful only when the embedded digest index matches every pack. The index and
the packs are covered by the signed module manifest, so an effectful pack is admitted only from a
verified module build; `RL_RECIPE_EFFECTS=0` is an explicit read-only opt-out. The security
prerequisites and the remaining gaps are in
[docs/game-packs.md](../../docs/game-packs.md).

Bundled packs live in `packs/`; they are embedded in the module assembly and covered by the module
signature. The loader allowlist is part of each pack and is enforced exactly.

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

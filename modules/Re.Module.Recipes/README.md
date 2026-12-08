# Game packs

One extension module that loads signed, bundled game packs. A pack selects fixed compiled
primitives; it contains no scripts, paths, hosts or install rules. This module names no game.

## Commands

```text
rl recipe packs list
rl recipe packs validate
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

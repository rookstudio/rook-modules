Status: current · Owner: rook-modules · Read next: [Game packs](../../docs/game-packs.md)

# Game packs

One extension module that loads signed, bundled game packs. Packs select fixed compiled primitives
and contain no scripts, paths, hosts or install rules. This module names no game or package source:
`loaders` and `thunderstore` register `LoaderFamilyRegistry` and `PackageSourceRegistry`, and this
module resolves every pack's `loader.primitive` and `source.kind` through them.

## Commands

```text
rl recipe packs list|validate|generations
rl recipe packs check SOURCE [--allow-network]
rl recipe packs update SOURCE --allow-network --allow-write --yes
rl recipe packs rollback [GENERATION] --allow-write --yes
rl recipe catalog [QUERY] [--support pack|curated|catalog]
rl recipe status [PACK]
rl recipe loader install|remove|verify PACK ... --allow-network/--allow-write
rl recipe mods list|search|plan|install|outdated|update|remove|enable|disable|order PACK ...
rl recipe profiles list|create|use|delete|export|import PACK ...
rl recipe play PACK --allow-launch [--args "..."]
```

In **Game details**, **Mods** opens the selected profile's packages and the pack's catalog.
Use **Profiles → New profile** to create a named set in the same game installation. Picking a
profile only changes what you inspect. Close the game and choose **Activate** to apply that set
to the shared installation. **Play** uses the active set, never a different set you're inspecting.

Each installed pack publishes the platform instance `install` (game id `eco:<pack.Id>`) and a
`<pack>/<profile>` target for each named set. Desktop shows the install until profiles exist.
Status includes the loader and its integrity, pack version, active profile, enabled mod count,
store kind/app id and launch modes. Diagnostics read only
the family loader log (`BepInEx/LogOutput.log` or `MelonLoader/Latest.log`), redact it and return
bounded findings with a next command. `loader verify` checks store install, loader integrity, active
profile and every package hash; consented repair re-installs a missing/tampered loader and rewrites
only affected exact versions through the confined profile writer. `IShareGame` exposes `<pack>/<profile>`
targets plus bare active pack id with payload `recipes/profile-v1`; user files are bounded,
hash-verified config attachments under the family config root, never mod/loader bytes. The adapter
also declares `IShareGameLocalAdditions` (`SupportsLocalAdditions = true`): a received profile can
opt in per profile to keep genuine local extra packages across updates while publisher-managed
packages and configs stay exact. Managed edits/deletions, collisions with incoming packages or
config paths and an unknown target stop with `share.preserve-conflict`; force never bypasses, and
adapters without the declaration refuse the opt-in.

The card exposes profile content under the same `<pack>/<profile>` ids. `install` addresses the
active profile. Entries use `<source>:Namespace/Name` ids. `rl content ...` and `rl updates ...`
share the resolver and
journaled profile writer with `recipe mods`; updates install newly required dependencies in one
transaction. Profile schema 2 records install rule, mod type, headless choices and explicit load
order; order edits work only when the family declares `SupportsLoadOrder`. Backup covers the local
launcher layout (profiles, loader manifest, active marker), never store-owned files; captures use the
store's existing roots. `ISaveGame`/`INetplayGame` are not claimed (no verified save root/endpoint).
Advertised capabilities: `recipe:diagnostics`, `recipe:verify`, `recipe:share`, `recipe:mods.update`,
`recipe:content`, `recipe:update`, `recipe:backup`, `recipe:captures`, `recipe:feed`. Mod search,
outdated, update, enable/disable keep consent, preserve enabled state, refuse downgrades and remove
only hash-matching owned files.

Effectful operations are enabled only when the embedded digest index matches every pack; index and
packs are covered by the signed module manifest, so effects require a verified module build.
`RL_RECIPE_EFFECTS=0` is a read-only opt-out. Security prerequisites/remaining gaps: [docs/game-packs.md](../../docs/game-packs.md);
provider contract: [docs/loader-provider.md](../../docs/loader-provider.md). Bundled packs live in
`packs/`, are embedded in the assembly and covered by the signature. Loader allowlists are enforced
exactly. Curated packs may carry a signed 32×32 PNG `art` block cached by digest; no remote URL.

## Separately shipped packs

A separately shipped feed is signed data, not a module package. Every writer (including `rl feed install`)
stores immutable generations selected by `feed.json`; flat legacy feeds are ignored without migration:

```text
<data>/recipe-packs/feed.json                         active/previous generation pointer
<data>/recipe-packs/generations/<index-sha256>/        immutable signed generation
  index.json                                           exact bytes signed by publisher
  index.sig                                            base64 ECDSA P-256 signature over index.json
  <pack>.json                                          one pack document per entry
```

`index.json` is `{ "schema": 1, "packs": [{ "id", "version", "sha256", "file" }] }`. The host verifies
`index.sig` through configured module publisher keys, every pack digest/identity, and refuses packs
named by signed revocation. Without a revocation cache every external pack is refused; embedded
packs remain admitted by the signed module. External packs need `storageKey == id` and cannot claim
another pack's storage root. `packs check` is a signed read-only plan; `update` copies into
`generations/<index-sha256>/`, re-admits, then writes `feed.json`; `rollback` re-admits a recorded
generation; updates that downgrade or remove an external pack are refused; old generations are not
auto-pruned; activation is restart-scoped. Malformed/missing active state => doctor report and
embedded-only fallback.

Publish with the module key (must match official module anchor `4d441e2f5f99e67aac00bc0c2cc6d7c5573899c7ac80a1c6434cac9a93ee5dca`):

```bash
RL_MODULE_SIGNING_KEY=/secure/module-private.pem scripts/package-pack-feed.sh --tag modules-v1.2.3
```

The producer derives the public key, refuses other fingerprints, runs `publish-pack-feed.py`, verifies
`index.sig` and every digest, and writes `artifacts/recipe-packs-<tag>.tar.gz` + `.sha256`. Raw
publisher writes exact `index.json`, `index.sig` and `<pack>.json`; refuses non-`storageKey == id`
packs and unrelated files (`--force` only prior feed files; `--unsigned` fixtures only). Duplicate id:
trusted external replaces embedded only when semantic version is strictly greater; equal/older/
conflicting entries are diagnostics and embedded stays.

## Generated supply

`packs/*.json` is generated for every Thunderstore game this family can install (store app, loader,
executable, data folder). `../Re.Module.Thunderstore/catalog/games.json` lists all 412 games at the
2026-12-08 schema revision with reasons (`loader`, `install-rules`, `loader-version`, `loader-layout`,
`store`, `facts`, `loader-package`, `unlisted`, `compiled-module`, `instances`); `rl recipe catalog`
reads it. Generated: 314 packs (278 BepInEx, 36 recursive MelonLoader) + 19 curated packs (classic
MelonLoader, UMM, Northstar, GDWeave, Shimloader) = 333. Recursive layout maps `UserData/` to
`UserData/<Namespace-Name>/` and everything else to `Mods/<Namespace-Name>/`. R.E.P.O./Valheim are
curated in `catalog/overrides.json` and never rewritten by the generator; everything else derives from
pinned `catalog/ecosystem.json`. Refresh deliberately with `scripts/ecosystem-refresh.sh`; `gate.sh`
runs `ecosystem-sync check`, so hand-edited packs, stale `state.json` or missing packs fail the gate.

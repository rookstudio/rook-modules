# Game packs: specification and direction

Status: **implemented foundation, embedded effectful packs enabled, active development**.
Owner: rook-modules · Read next: [loader-provider.md](loader-provider.md), [production-roadmap.md](production-roadmap.md)

This document is the design contract for data-driven game support (“game packs”). The shared libraries,
dynamic command bridge and embedded official packs exist; loader/profile/mod/play writes and
profile sharing are enabled per pack only when the signed embedded digest index admitted that
pack's bytes. Each pack with local content publishes one `install` instance with loader
diagnostics, file verification and bounded repair, a mod search/update/enable/disable lifecycle,
platform content/update adapters, launcher-layout backup and Steam screenshot captures. Separately
shipped packs are admitted through the signed feed trust path below. The pack schema and
contracts may change between releases.

Audience: launcher platform, `rook-games`, `rook-modules`, security review, release engineering.

Normative terms: **MUST**, **MUST NOT**, **SHOULD**, **MAY**.

---

## 1. Summary

The launcher will support a closed family of simple games through **game packs**: signed JSON
data that selects fixed, compiled primitives. A pack contains game identity, store bindings,
Thunderstore community, loader package, profile primitive, storage anchor and launch strategy.
It contains no scripts, no arbitrary paths, no arbitrary hosts, no free-form argv/environment and
no loader/install-rule language.

The work is split into three layers:

| Layer | Location | Responsibility |
|---|---|---|
| Neutral contracts | `rook/`, `rook-core/` | `IGameStatus`, `IGameStatusProvider`, `IShareGame`, `INetplayGame`, storage/launch contracts, dynamic command source contract |
| Shared family libraries | `rook-modules/libs/Re.GameFamilies.*` | Loader installers, Thunderstore client/spec/resolver, safe archive/path, profile store/linker, package matchers |
| Recipe runtime | `rook-modules/modules/Re.Module.Recipes` | Load/validate packs, register dynamic cards/adapters, expose generic operations and commands |

Typical Steam + BepInEx/MelonLoader + Thunderstore games live only in the single `recipes`
materializer as data packs; they do not get a `rook-games/games/<id>` module. Nineteen curated
packs are on that path, including R.E.P.O. and Valheim; the other 314 packs are generated from the
pinned ecosystem snapshot (278 BepInEx and 36 recursive MelonLoader), and the catalog names every
game the family cannot yet express. A game gets a compiled module only when it
needs behavior the closed family cannot express (Minecraft Java, Hytale, SS14, a dedicated
protocol, a custom installer, another loader family, or a native path that is not a primitive).

Shipping an effectful runtime is still gated on the security requirements in §12.

### 1.1 Scope

In scope for this specification:

- two effectful families with packs: `bepinex-thunderstore/v1` (BepInEx 5 and 6) and
  `melonloader-thunderstore/v1` (recursive MelonLoader), starting with R.E.P.O. and later Valheim;
- compiled provider families for classic MelonLoader, UnityModManager, Northstar, GDWeave and
  Shimloader: primitives and install rules ship; curated packs cover Backpack Hero, A Dance of
  Fire and Ice, Palworld plus twelve more Shimloader games, WEBFISHING (GDWeave) and Titanfall 2
  (Northstar); Northstar uses merged profile deployment so its built-in mods survive activation;
- shared BepInEx/Thunderstore family libraries;
- a compiled extension runtime that loads signed packs;
- dynamic game cards, generic operations and a `rl recipe ...` command tree;
- pinned Thunderstore ecosystem-schema ingestion;
- packaging, signing, revocation, migration and security requirements;
- a generic dynamic-command bridge in Rook (optional, parallel).

### 1.2 Non-goals

- a universal game DSL, expressions, conditionals or shell steps;
- a compiled module per simple game;
- user-authored effect packs in v1;
- a data-only module/package kind in v1;
- netplay in v1; share is limited to a profile document with config attachments;
- loader installation without an exact file allowlist and digest;
- BepInEx, Thunderstore or game names in `rook/`, `rook-core/` or `Re.Module.Sdk`;
- replacing `LibraryInstallerRecipe` semantics;
- r2modman profile-code compatibility;
- changing Respect.CommandLine.

### 1.3 Current implementation

The first implementation slice is in this repository:

- `libs/Re.GameFamilies.Loaders` — provider contract, descriptors, allowlist/digest, profiles,
  package mapping, compiled install rules, headless install choices, mod types and activation
  writers. A provider adds a loader dialect without editing Recipes.
- `libs/Re.GameFamilies.Content` — neutral package-source contract, catalog, resolver models.
- `libs/Re.GameFamilies.Thunderstore` — Thunderstore client/resolver behind the neutral source
  contract.
- `libs/Re.GameFamilies.Recipes` — public data-only pack contract (`GamePack`, its records,
  `PackVocabulary`, strict JSON options). The runtime and the generator share it; neither reads
  Recipes internals.
- `modules/Re.Module.Loaders` — first-party BepInEx 5/6, recursive and classic MelonLoader,
  UnityModManager, Northstar, GDWeave and Shimloader descriptors. They ship primitives and install
  rules; the curated game pins live in `Re.Module.Recipes`, not in the provider module.
- `modules/Re.Module.Thunderstore` — first-party package-source provider and generated catalog.
- `modules/Re.Module.Recipes` — provider-driven strict embedded packs, live cards, `install`
  instances with diagnostics/verify/share, platform content/update/backup/capture adapters, and
  `rl recipe ...` commands. It names no loader family or package source.
- `rook-core`/`rook` — `IDynamicCommandSource` and the Respect command bridge.
- `tools/Re.Tool.EcosystemSync` — the pinned-snapshot generator that turns the Thunderstore
  ecosystem schema into the pack supply, the game catalog and loader pins. It references
  `Re.GameFamilies.Recipes`, not `Re.Module.Recipes`.
- `modules/Re.Module.Thunderstore/catalog/games.json` — the generated catalog of every Thunderstore game plus
  the committed snapshot, loader pins, generator state and reviewed overrides.
- Packs: 333 embedded packs (314 generated, 19 curated). Generated packs cover 278 BepInEx 5/6
  games and 36 recursive MelonLoader games. The curated set includes classic MelonLoader, UMM,
  Shimloader, GDWeave and Northstar examples with reviewed archives.

Effectful operations (loader install/remove, profile writes, package installs, Steam handoff) are
enabled only when the signed embedded `packs/index.json` matches every pack's id, version and
SHA-256. The index and packs are covered by the module manifest signature. `RL_RECIPE_EFFECTS=0` is
an explicit read-only opt-out; separately shipped or remote packs still need a signed pack index
anchored outside the module and revocation admission.

---

## 2. Decisions

| ID | Decision |
|---|---|
| D1 | Extract BepInEx + Thunderstore mechanics into shared family libraries before building the runtime. |
| D2 | Do not put BepInEx, Thunderstore, Steam-workshop or game names into `rook/`, `rook-core/` or `Re.Module.Sdk`. |
| D3 | Packs select fixed primitives; packs are data, not a DSL. Unknown schema, family, primitive or field is refused. |
| D4 | Use Thunderstore ecosystem schema as a **pinned build-time source** for game facts; never fetch it at runtime for effects. |
| D5 | The runtime is one compiled extension (`kind: extension`) registering `IGameStatusProvider`; not one module per game. |
| D6 | No user-authored effect packs in v1. Official packs are signed and bundled in the runtime module. |
| D7 | No data-only package kind in v1. One registry entry installs the runtime and its packs. |
| D8 | Do not change Respect.CommandLine. Add a host-neutral dynamic-command bridge in Rook; it is a generic feature, independent of packs. |
| D9 | Per-game command roots (`rl <game> ...`) are optional UX parity, not a pack-v1 prerequisite. `rl recipe ...` plus GUI cards is v1. |
| D10 | Netplay is not in v1; share is a profile document with config-only attachments. Typical Steam+BepInEx+Thunderstore games, including R.E.P.O. and Valheim, use the single recipes materializer; compiled modules remain only for games that need behavior outside the family. |
| D11 | Effectful packs require a full trust anchor (`v3` or equivalent signed pack index). `v2` alone is not enough for effects. |
| D12 | One malformed pack must not hide other packs. Use per-pack isolation and diagnostic cards. |
| D13 | A trusted external feed replaces an embedded pack only with a strictly greater semantic version; equal, older, untrusted or storage-root-conflicting entries are diagnosed and the embedded pack stays. |

---

## 3. Terms

- **Game pack** — a signed JSON document with game facts and primitive selections.
- **Family** — a closed schema/interpreter kind, e.g. `bepinex-thunderstore/v1`.
- **Primitive** — compiled launcher behavior selected by a pack, e.g. `bepinex5.loader`.
- **Upstream snapshot** — a pinned, vendored copy of the Thunderstore ecosystem schema.
- **Pack index** — signed list of pack ids, versions, paths and SHA-256 values.
- **Official pack** — signed, bundled with `Re.Module.Recipes`.
- **Local pack** — unsigned pack outside the module package; display/selection only, never effectful
  in v1.
- **Compiled module** — existing `Re.Module.<Game>` package in `rook-games`.

“Recipe” in this document means a game pack. The existing `LibraryInstallerRecipe` is a different
feature and MUST NOT be reused as a game-pack engine.

---

## 4. Architecture

```text
rook/ + rook-core/
  contracts only:
    IGameStatus / IGameStatusProvider
    IShareGame / INetplayGame / IServerBrowser
    ILaunchable / IStorageBoundaryProvider
    IDynamicCommandSource (new, optional)

rook-modules/libs/Re.GameFamilies.Loaders
  loader install/inspect/remove, profile store/linker, package matcher

rook-modules/libs/Re.GameFamilies.Thunderstore
  client, models, package spec, dependency resolver, safe archive policy

rook-modules/modules/Re.Module.Recipes
  pack loader/validator, primitive registry, dynamic status/share/net adapters,
  generic operations, pack commands

rook-games/games/<id>
  compiled ecosystems and tests; remain the reference until parity gates pass

rook-games/packs/<family>/<id>.json  (or bundled under the runtime)
  official pack data, generated/curated from a pinned upstream snapshot
```

### 4.1 Build and dependency rules

- `Re.GameFamilies.*` MUST be game-neutral and MUST NOT contain game names.
- `rook-games/Directory.Build.props` MUST expose a `ModulesRoot` path property; game modules
  reference family libraries through it instead of duplicating code.
- `rook/src/Re.Modules/LauncherModuleLoader.cs` MUST classify `Re.GameFamilies.*` as
  module-owned (not shared host) assemblies.
- `rook/scripts/check-module-provenance.sh` MUST classify family assemblies as
  `shared-game-library`; two copies MUST have identical digests.
- The recipe runtime MUST NOT reference `rook-games` code. It references the family libraries only.
- The family libraries MUST NOT depend on the module runtime or on game packs.

### 4.2 Placement decision

`rook-modules/libs` is chosen because both consumers live in `rook-modules` (runtime) and
`rook-games` (game modules), and the alternative (`rook-games/libs`) would make the runtime depend
on the games repository. This is a deliberate “library, not provider” exception in `rook-modules`.
A future neutral repository is acceptable only if the library outlives the runtime.

### 4.3 Ownership

| Repository | Owns |
|---|---|
| `rook-core` | Frozen neutral contracts, including the optional dynamic command source if it lands there. |
| `rook` | Host composition, module loader, trust/revocation, `Re.Cli` bridge, kernel/seals, generic Steam/GameKit primitives. |
| `rook-modules` | `Re.GameFamilies.*`, `Re.Module.Recipes`, official packs, pack schema/validation, runtime tests. |
| `rook-games` | Compiled game modules and their tests; pack compatibility/differential tests; eventually official pack data if not bundled. |
| `rook-registry` | Signed module/registry release artifacts and index entries. |

No repository may depend on a game module from `rook-games` for runtime logic.

---

## 5. Upstream Thunderstore ecosystem schema

### 5.1 Source

Upstream: `https://thunderstore.io/api/experimental/schema/dev/latest/`.

The schema contains game identity, distributions, loader package registry, install rules,
community metadata, categories and assets. r2modman and Gale prove that a large game list can be
data-driven, but both keep loader installation, placement and launch mechanics compiled.

### 5.2 Vendoring rules

- The runtime MUST NOT fetch the live ecosystem schema.
- A pinned snapshot is vendored in `modules/Re.Module.Recipes/catalog/ecosystem.json`: only the
  fields Rook consumes, the schema version, the HTTP `Last-Modified` revision and the SHA-256 of
  the fetched document.
- `tools/Re.Tool.EcosystemSync` is the only writer of that snapshot, `catalog/loaders.json`,
  `catalog/state.json`, the generated `packs/*.json` and `modules/Re.Module.Thunderstore/catalog/games.json`.
- `scripts/ecosystem-refresh.sh` fetches the live schema, resolves loader packages, rebuilds the
  supply and rebuilds `packs/index.json`. It is a reviewed release step, not a runtime path.
- Every generated pack carries a deterministic signed 32×32 PNG identicon derived from its id and
  display name. A reviewed PNG at `catalog/art/<pack-id>.png` (or `--art-cache <dir>`) replaces
  the identicon. The generator reads only local bytes; the runtime never fetches an image URL.
- `ecosystem-sync check` (part of `gate.sh`) proves the committed supply is byte-for-byte what the
  committed snapshot, loader pins, overrides and curated packs produce. A hand-edited pack or a
  stale state file fails the gate.
- Upstream changes MUST NOT silently alter launch, storage, install or trust behavior; a pack
  change is a reviewed release and every loader archive is pinned by exact version and SHA-256.
- Upstream `installRules` are a **design source** for compiled primitives, not a runtime pack field.
- Upstream `packageIndex` URLs are reduced to a community slug; the source adapter owns URLs.
- Upstream `autolistPackageIds` and `modloaderPackages` seed the loader-package choice; they do
  not grant trust.
- Upstream metadata is untrusted relative to Rook; the signed pack/index is the trust anchor.

### 5.3 Fields consumed

`label`, `meta.displayName`, `distributions[]`, `r2modman[].dataFolderName`,
`r2modman[].exeNames`, `r2modman[].packageLoader`, `r2modman[].gameInstanceType`,
`r2modman[].internalFolderName`, `r2modman[].meta.displayName`,
`communities[].displayName`, `communities[].listed`, `communities[].autolistPackageIds`,
`modloaderPackages[].packageId/rootFolder/loader`, `schemaVersion`.

The schema's `communities` object is not the game list: large communities such as Valheim and
Risk of Rain 2 are absent from it while their `games` entry, package index and live listing exist.
The generator therefore uses every game entry with an r2modman instance, plus every community.

Not consumed at runtime: categories, sections, assets, modpacks, community descriptions, legacy
profiles, arbitrary install rules.

---

## 6. Game pack schema v1

### 6.1 Top-level shape

```json
{
  "schema": 1,
  "kind": "game-pack",
  "family": "bepinex-thunderstore/v1",
  "id": "repo",
  "version": "1.0.0",
  "displayName": "R.E.P.O.",
  "aliases": ["repo"],
  "upstream": {
    "source": "thunderstore-ecosystem",
    "revision": "2026-12-05",
    "label": "repo"
  },
  "requires": {
    "minRuntime": 1,
    "primitives": [
      "steam.discover",
      "bepinex5.loader",
      "thunderstore.source",
      "bepinex.content-profile",
      "steam.handoff",
      "unity.local-low"
    ]
  },
  "game": {
    "stores": [{ "kind": "steam", "appId": 3241660 }],
    "processNames": ["REPO", "REPO.exe"],
    "executables": ["REPO.exe"],
    "userDataFolder": "REPO_Data",
    "storageKey": "repo"
  },
  "source": {
    "kind": "thunderstore",
    "community": "repo"
  },
  "loader": {
    "primitive": "bepinex5.loader",
    "package": {
      "owner": "BepInEx",
      "name": "BepInExPack",
      "version": "5.4.2305",
      "sha256": "<64 hex>"
    },
    "topLevelFiles": [".doorstop_version", "doorstop_config.ini", "winhttp.dll"],
    "allowedPaths": [
      ".doorstop_version",
      "BepInEx/config/BepInEx.cfg",
      "BepInEx/core/0Harmony.dll",
      "BepInEx/core/0Harmony.xml",
      "BepInEx/core/0Harmony20.dll",
      "BepInEx/core/BepInEx.Harmony.dll",
      "BepInEx/core/BepInEx.Harmony.xml",
      "BepInEx/core/BepInEx.Preloader.dll",
      "BepInEx/core/BepInEx.Preloader.xml",
      "BepInEx/core/BepInEx.dll",
      "BepInEx/core/BepInEx.xml",
      "BepInEx/core/HarmonyXInterop.dll",
      "BepInEx/core/Mono.Cecil.Mdb.dll",
      "BepInEx/core/Mono.Cecil.Pdb.dll",
      "BepInEx/core/Mono.Cecil.Rocks.dll",
      "BepInEx/core/Mono.Cecil.dll",
      "BepInEx/core/MonoMod.RuntimeDetour.dll",
      "BepInEx/core/MonoMod.RuntimeDetour.xml",
      "BepInEx/core/MonoMod.Utils.dll",
      "BepInEx/core/MonoMod.Utils.xml",
      "doorstop_config.ini",
      "winhttp.dll"
    ]
  },
  "profile": {
    "primitive": "bepinex.content-profile"
  },
  "storage": {
    "primitive": "unity.local-low",
    "company": "semiwork",
    "product": "Repo"
  },
  "launch": {
    "default": "steam-handoff",
    "modes": ["steam-handoff"]
  },
  "share": null,
  "netplay": null,
  "provenance": "official-signed"
}
```

### 6.2 Field rules

| Field | Rule |
|---|---|
| `schema` | Integer. Exact match required; unknown refused. |
| `kind` | `"game-pack"`. Unknown refused. |
| `family` | A family registered by a loader-family provider; an unregistered family is a diagnostic. |
| `id` | `[a-z0-9][a-z0-9-]{0,63}`; must be unique; must not equal a compiled module id in v1. Game identity is `eco:<id>`. |
| `version` | Semver; identity for update/revocation. |
| `displayName` | Display only; length/control-char validated; UI escapes. |
| `aliases` | Optional display/search aliases; unique; no routing authority. |
| `upstream` | Required for official packs; pinned source/revision/label. |
| `requires` | Runtime refuses unknown primitive or `minRuntime` greater than itself before any effect. |
| `game.stores` | v1 `kind: "steam"` only; `appId` positive integer. |
| `game.processNames` | Basenames only; no separators; used for running guard. |
| `game.executables` | Basenames only; MUST resolve to a regular file under the discovered game root; no symlink; used for status/direct launch primitives. |
| `game.userDataFolder` | Basename/token; used for discovery/evidence, not as a writable path. |
| `game.storageKey` | Rook-owned launcher data subdirectory key; strict token; runtime computes path. It MUST be stable and MUST match the existing compiled module's key during migration (`repo`, `valheim`). Upstream `internalFolderName` is a reference, not this value. |
| `source.community` | Community slug interpreted by the registered package source; the source owns base URLs/hosts. |
| `loader.primitive` | A primitive registered by a loader-family provider. First-party values: `bepinex5.loader`, `bepinex6.loader`, `melonloader.loader`, plus `melonloader.classic`, `umm.loader`, `northstar.loader`, `gdweave.loader` and `shimloader.loader`. Curated packs cover classic, UMM, Shimloader, GDWeave and Northstar. |
| `loader.package` | Owner/name/version/sha256; curated allowlist; exact version; no latest auto-update. The SHA-256 is of the exact Thunderstore archive. |
| `loader.rootFolder` | Optional archive wrapper. Omitted/null means the package name, which curated packs use; the empty string means the archive is unwrapped, with files at the root. Generated packs carry the schema's root folder because community reuploads can wrap BepInEx under a different folder (for example `BepInExPack` inside `BepInEx-BepInExPack_Alto`); unwrapped packs carry `""`. |
| `loader.extraRoots` | Optional sorted list of reviewed loader-owned root directories beyond the primitive's base roots (`mono`, `corlibs`, `mono_fix`, `UnstrippedCorlib`, `unstripped-libs`, `unstripped_corlib`, or a Unity version token). Unknown roots are refused; this is a closed field, not a free-form path list. |
| `loader.topLevelFiles` | Exact root files the loader owns beside the executable. Must be a subset of `allowedPaths`; `.exe` is refused unless it is the path named by `loader.launcher`. May be empty for a loader whose files live entirely under its root, such as Northstar. Classic MelonLoader lists `version.dll`, GDWeave `winmm.dll`, and Shimloader `dwmapi.dll`; their preloaders remain under the loader tree. |
| `loader.launcher` | Optional loader-owned executable relative to the game directory, such as `Northstar/NorthstarLauncher.exe`. It must be in `allowedPaths`, end in `.exe`, and is the only executable a top-level loader file may declare. A `launch.default` of `loader` requires it. |
| `loader.allowedPaths` | Complete file allowlist; every archive file after wrapper stripping and root-document filtering must match exactly. Paths are normalized, ordinal, and confined to top-level files, the registered descriptor's base roots, or reviewed `extraRoots`. |
| `profile.primitive` | The profile primitive named by the registered loader-family descriptor. First-party values: `bepinex.content-profile`, `melonloader.content-profile`, `melonloader.classic-profile`, `umm.content-profile`, `northstar.content-profile`, `gdweave.content-profile` and `shimloader.content-profile`. |
| `profile.variant` | The variant named by the registered descriptor (`recursive` for MelonLoader 0.7+, `classic` for classic MelonLoader). A descriptor-only family still needs a reviewed loader pin and pack; a family with no provider is refused as `install-rules`. |
| `storage` | Optional. `null` means the pack makes no save-data claim; it is the generated default because the ecosystem schema does not publish Unity company/product. When present, `primitive` is `unity.local-low` in v1 and `requires.primitives` MUST list `unity.local-low`. |
| `storage.primitive` | Closed enum; `unity.local-low` in v1. |
| `storage.company` / `product` | Single path tokens (no `/`, `\`, `..`, NUL); runtime composes the absolute path. Only verified values belong here (curated packs and `catalog/overrides.json` storage entries). |
| `launch.default` | MUST be present in `launch.modes`. |
| `launch.modes` | `direct`, `direct-script`, `loader`, generic `store-handoff`, or the legacy `<store-kind>-handoff` matching the pack's declared store kind (for example `steam-handoff`). Only modes supported by the family and runtime are accepted. |
| `share` | `null` in v1. Future: `{ "primitive": "bepinex.profile-document" }`. |
| `netplay` | `null` in v1. Future: `{ "kind": "direct-endpoint", "join": "steam-args", "ports": { "udp": [2456, 2457] } }`; ports alone are display metadata, not the join contract. |
| `provenance` | `official-signed`, `official-bundled`, or `local-unsigned`; v1 only accepts official packs for effects. |
| Unknown fields | Refused. No forward compatibility by ignoring. |

### 6.3 Forbidden fields

Packs MUST NOT contain:

- absolute paths, `~`, `%VAR%`, `$VAR`, `..`, drive/UNC paths, arbitrary writable roots;
- `hosts`, URLs, download endpoints, redirect allowlists;
- free-form `args`, `environment`, `runner`, `executable` paths, `workingDir`, pre/post hooks;
- `stripPrefix`, loader wrapper names other than the closed `loader.rootFolder` token, loader file
  lists outside the exact allowlist, marker paths;
- `profiles.link`, content root lists, install routes, tracking methods, globs/regex;
- `execute`, `wine`, `write_file`, `chmodx`, scripts, shell commands;
- user-defined permissions/capabilities that claim authority;
- user-defined package lists for automatic installation in v1.

### 6.4 Corrected Valheim delta

```json
{
  "id": "valheim",
  "game": {
    "stores": [{ "kind": "steam", "appId": 892970 }],
    "processNames": ["valheim", "valheim.x86_64", "valheim.exe"],
    "executables": ["valheim.x86_64", "valheim.exe"],
    "userDataFolder": "valheim_Data",
    "storageKey": "valheim"
  },
  "source": { "kind": "thunderstore", "community": "valheim" },
  "loader": {
    "primitive": "bepinex5.loader",
    "package": {
      "owner": "denikson",
      "name": "BepInExPack_Valheim",
      "version": "<pinned>",
      "sha256": "<64 hex>"
    }
  },
  "storage": {
    "primitive": "unity.local-low",
    "company": "IronGate",
    "product": "Valheim"
  },
  "launch": {
    "default": "direct",
    "modes": ["direct", "steam-handoff"]
  },
  "netplay": {
    "kind": "direct-endpoint",
    "join": "steam-args",
    "ports": { "udp": [2456, 2457] }
  }
}
```

Valheim is not v1: `direct` launch, macOS and netplay are later primitives. The `netplay` block is
a future shape, not a v1 capability.

### 6.5 Migration compatibility with compiled modules

A pack that migrates an existing compiled game MUST reuse its launcher state:

- `<ProductPaths.Data>/<storageKey>/loader.json` — same loader manifest schema and path; R.E.P.O.
  uses `repo`, Valheim uses `valheim`.
- `<ProductPaths.Data>/<storageKey>/profiles/<name>/profile.json` — same profile document schema
  (`schemaVersion`, `name`, `packages[]` with namespace/name/version/dependencies/enabled/files and
  per-file SHA-256).
- `<ProductPaths.Data>/<storageKey>/active-profile` — same active marker.
- `<ProductPaths.Data>/<storageKey>/profiles/<name>/BepInEx/{plugins,config,patchers,monomod}` — same
  content tree.
- `<ProductPaths.Data>/<storageKey>/backups/` — same adoption backups.

The generic profile/loader documents SHOULD read the compiled documents without conversion. An
imported compiled `profile.json` MUST be validated (paths inside the profile, hashes consistent,
no symlink/`..`) before any removal or adoption. A migration parity test MUST prove that the pack
runtime reads existing R.E.P.O./Valheim state, lists the same packages/profiles and can remove only
the files the compiled module recorded.

Upstream `r2modman[].internalFolderName` is **not** the Rook `storageKey`; it is reference data
(`REPO`, `Valheim`) and does not control the launcher's state path.

### 6.7 Profile document version 2

The loader family still owns the profile shape. The durable profile document adds provider install
metadata and an optional explicit order:

```json
{
  "schemaVersion": 2,
  "name": "default",
  "loadOrder": ["Author/First", "Author/Second"],
  "packages": [
    {
      "namespace": "Author",
      "name": "First",
      "version": "1.0.0",
      "dependencies": [],
      "enabled": true,
      "files": [],
      "installRule": "bepinex.package",
      "modType": "bepinex.plugin",
      "installChoices": []
    }
  ]
}
```

Schema 1 is read and normalized to schema 2. Unknown schemas are refused. `loadOrder` is empty or
complete over the enabled packages; `SetLoadOrder` refuses a missing, extra or duplicate entry.
`installChoices` is a sorted `group=value` list recorded from the exact headless plan, so a profile
export/share/update can replay it. `installRule` and `modType` are provider metadata; they are not
paths and not pack fields. A family that declares `SupportsLoadOrder` receives the complete order
in its `ActivationWrites` and can render its own `Plugins.txt`, `ModsConfig.xml` or equivalent in
the same journaled write as `profile.json`.

### 6.6 Versioning

- `schema` is an integer. A breaking change increments it; the runtime refuses unknown values.
- `family` carries a major version (`bepinex-thunderstore/v1`). A new major is a new family, not a
  field toggle.
- `requires.minRuntime` is the minimum runtime implementation version. The runtime refuses a pack
  that needs a newer runtime before any effect.
- `requires.primitives` lists primitive ids. Each primitive id includes its major
  (`bepinex5.loader`); additive behavior is allowed, a new major is a new id.
- Optional `requires.primitiveVersions` maps a primitive id to a minimum minor version.
- Removing a family/primitive requires a deprecation window and a runtime release note; shipped
  packs are not silently reinterpreted.
- The signed pack index records pack id, version, family and file digests; index schema changes
  follow the same rule.
- Unknown fields are refused; there is no “ignore unknown” forward compatibility.

---

## 7. Family catalog

First-party families are listed here. The runtime allows any family and source kind registered by a provider module; a new family ships a compiled provider and a pack that selects its primitive.

| Family | Status | Games | Primitives |
|---|---|---|---|
| `bepinex-thunderstore/v1` | First | 278 generated games, plus R.E.P.O. and Valheim | Steam, BepInEx 5/6 loader, Thunderstore, BepInEx profile, Steam/direct launch |
| `melonloader-thunderstore/v1` | Second | 36 generated recursive MelonLoader games | Steam, MelonLoader 0.7+ loader, Thunderstore, recursive `Mods`/`UserData` profile, Steam launch |
| `melonloader-classic/v1` | Curated pack | Backpack Hero | `melonloader.classic` loader, `melonloader.classic-profile` with variant `classic`, `Mods`/`UserData` roots |
| `umm/v1` | Curated pack | A Dance of Fire and Ice | `umm.loader`, `umm.content-profile`, `Mods` root and root-DLL install rule |
| `northstar/v1` | Curated pack | Titanfall 2 | `northstar.loader`, `northstar.content-profile`, `mods`/`plugins` install rule, loader launcher, merged profiles |
| `gdweave/v1` | Curated pack | WEBFISHING | `gdweave.loader`, `gdweave.content-profile`, `GDWeave/mods` install rule |
| `shimloader/v1` | Curated pack | Palworld and 12 more Shimloader games | `shimloader.loader`, `shimloader.content-profile`, `Mods` install rule |
| `steam-workshop-enabled/v1` | Later | Terraria (tModLoader + Workshop) | Steam, Workshop download/wait, enabled-list activation, profile set, Steam launch |
| `local-loadorder/v1` | Later | RimWorld | Local discovery, direct launch, local mod scan, load-order profile, share load-order |
| `steam-pak/v1` | Not near-term | DRG | Compiled UE4 pak/hook integrator; not data |
| `server-content/v1` | Not near-term | SS14 | Engine/content protocol, auth, signatures; compiled |
| `minecraft-instance/v1` | Not near-term | Minecraft | ReLib/JVM, loaders, instances, packs, worlds; compiled |
| `direct-instance/v1` | Later, post-install only | Hytale, Sunrise | Discovery of an existing tree, direct launch, local mod scan; installers remain compiled |

The runtime MUST contain no family-specific game names. Family code lives in
`Re.GameFamilies.*`; family schema definitions live with the runtime but are data/validation only.

“Any family registered by a provider” is executable through the provider contract: a family supplies
its preloader, owned roots, profile shape, archive allowlist facts and a compiled install-rule chain.
The provide guide and an example rule are in [loader-provider.md](loader-provider.md). A new family
still needs a provider module and packs; the pack schema does not grow an install-rule language.

---

## 8. Primitive catalog v1

### 8.1 `<store-kind>.discover`

- Derived from the pack's declared `game.stores[].kind`; the installed `IStoreIntegration` for that
  kind owns discovery. Existing Steam packs use `steam.discover`; no game-specific paths live in
  the generic Recipes module.
- Input: provider-owned store app id.
- Output: install root, manifest state, executable candidates, process names, game-data anchor.
- Read-only.

### 8.2 `<store-kind>.handoff`

- Derived from the pack's declared store kind, or used as `store-handoff`; the store integration
  owns the launch command and environment. Existing Steam packs use `steam.handoff` and
  `steam-handoff`; the Steam adapter owns `SteamClient.LaunchSpec` / `LaunchAsync`.
- Input: provider-owned app id, user `--args` (explicit consent), fixed environment.
- Process owner is external; `CanLaunch = true`, `SupervisesProcess = false`, with the store kind
  in `ExternalStores`.
- Pack cannot supply arguments/environment.
- Refuses while the game is running and when the store client/game is absent or no integration is
  registered for the declared store kind.

### 8.3 `bepinex5.loader` and `bepinex6.loader`

- Input: pinned package owner/name/version/sha256; variant selected by the family/runtime
  (`windows-proxy` for R.E.P.O., `native-script` for Valheim when that primitive exists).
- Owns wrapper stripping (or an unwrapped archive), required marker (`BepInEx/core/BepInEx.Preloader.dll`
  for 5, `BepInEx/core/BepInEx.Preloader.Core.dll` for 6), top-level files, exact file allowlist,
  hash ledger, idempotence, removal by matched hashes.
- BepInEx 6 additionally owns `dotnet/`; reviewed extra roots (`mono`, corlibs, Unity-version
  folders) are a closed set declared by `loader.extraRoots` and validated against the same
  reviewed list by both the generator and the runtime.
- MUST NOT write any file outside the loader allowlist; MUST NOT overwrite game executables or
  start scripts; MUST stage and commit atomically.
- MUST verify archive digest and every written file hash.
- Loader core/doorstop stays in the game directory; content directories are profile-linked.

### 8.3a `melonloader.loader`

- Input: pinned `LavaGang-MelonLoader` archive (0.7+), unwrapped layout `MelonLoader/` plus
  top-level `version.dll`.
- Required marker: `MelonLoader/net6/MelonLoader.dll`; exact file allowlist and hash ledger as
  above.
- Loader files stay beside the game executable; `Mods/` and `UserData/` are profile content.

### 8.3b `melonloader.content-profile`

- Owns `Mods/` and `UserData/` profile roots, active pointer, adoption, links and ownership hashes.
- Recursive mapping mirrors r2modman: `UserData/...` becomes
  `UserData/<Namespace-Name>/...`; everything else becomes `Mods/<Namespace-Name>/...`.
- Classic MelonLoader now has its own descriptor and install rule; it is not approximated by the
  recursive mapper, and no pack or loader pin ships for it yet.

### 8.3c Descriptor-only loader families

These descriptors are compiled in `Re.Module.Loaders` and discovered through the same
`LoaderFamilyRegistry`. They are not a claim that a game is supported: no reviewed loader archive
pin, hash, URL or game pack is attached, and the generated catalog keeps their games behind the
existing support reasons.

| Primitive | Profile primitive | Roots and install rule |
|---|---|---|
| `melonloader.classic` | `melonloader.classic-profile`, variant `classic` | `MelonLoader`, `Mods`, `UserData`; preserves an explicit `Mods/`/`UserData/` tree and refuses any other variant. |
| `umm.loader` | `umm.content-profile` | `UnityModManager`, `Mods`; preserves `Mods/` and places root `.dll` files in `Mods/<Namespace-Name>/`. |
| `northstar.loader` | `northstar.content-profile` | `Northstar`; preserves `mods/` and `plugins/` under the content root. The marker is `Northstar/R2Northstar/Northstar.dll`; `Northstar/NorthstarLauncher.exe` is the declared loader launcher, not the preloader. |
| `gdweave.loader` | `gdweave.content-profile` | `GDWeave`; preserves `mods/` under the content root. |
| `shimloader.loader` | `shimloader.content-profile` | `UE4SS`; preserves `mods/` under the content root. |

The rules reject path escapes and destinations that differ only by case. They do not invent a
loader version, archive hash, download URL or game pack; a future pack must supply those reviewed
facts before an effectful install is possible.

### 8.4 `thunderstore.source`

- Input: community slug.
- Owns API endpoints, exact origins, HTTPS, redirect policy, body caps, package identity checks.
- Search/latest/exact/download; exact dependency closure.
- Does not trust `download_url` from metadata; re-checks host/identity/size/digest when available.
- Pack cannot add hosts or URLs.

### 8.5 `bepinex.content-profile`

- Owns content roots (`plugins`, `config`, `patchers`, `monomod`), default profile, active pointer,
  adoption of loader-owned directories, symlink/junction creation through handle-relative
  `ConfinedFileSystem` primitives, per-file ownership hashes,
  removal only when hashes match, running-game refusal.
- Pack cannot choose arbitrary link targets or content roots.
- Extra first-party routes (e.g. Valheim `SlimVML`) are a closed, compiled primitive extension,
  not a pack field.

### 8.6 `unity.local-low`

- Input: `company`, `product` tokens.
- Resolves native user data per OS:
  - Windows `%USERPROFILE%/AppData/LocalLow/<company>/<product>`;
  - Linux `$XDG_CONFIG_HOME/unity3d/<company>/<product>`;
  - macOS `~/Library/Application Support/unity.<company>.<product>`;
  - Proton: `<steam-library>/steamapps/compatdata/<appId>/pfx/drive_c/users/steamuser/AppData/LocalLow/<company>/<product>`.
- The runtime computes the path; the pack supplies only tokens.
- Seals saves/worlds/characters/settings as fixed per family; pack may add seals, never remove.

### 8.7 `share.profile-document`

- Input: primitive id; fixed payload kind `recipes/profile-v1`.
- One `IShareGame` per pack; the adapter returns targets only for packs with local content.
  Targets are `<pack>/<profile>` and the bare pack id for the active profile.
- Reuses the shared profile store; attachments are config files under the family config root,
  bounded to 1 MiB per file and 8 MiB total, hash-verified; no DLL/core/profile; per-file consent;
  sealed paths; no arbitrary profile-relative writes.
- No per-game compiled module is retained just to provide one.

### 8.8 `netplay.*` (later)

- Not v1.
- Typed strategies: `none`, `steam-lobby`, `direct-endpoint`, `relay`.
- `direct-endpoint` includes a fixed join primitive and bounded ports; ports alone are metadata.
- Valheim join is `+connect host:port`; R.E.P.O. is Photon/Steam lobby and has no fixed ports.
- `IServerBrowser` is out of scope until a typed query primitive exists.

#### 8.8.1 Network facts (verified)

| Game | Verified |
|---|---|
| Valheim | Direct play uses `2456` game + `2457` query. The shipped `start_server_bepinex.sh` recommends `2456–2458`. Crossplay uses a relay and needs no inbound ports. |
| R.E.P.O. | Photon Cloud; no dedicated server and no fixed UDP ports. The pack has no netplay block. |
| Contract | `INetplayGame` requires `DiscoverHostAsync` + `LaunchJoinAsync`, not a port list. Ports are display metadata for a typed join primitive. |

### 8.9 `launch.direct` / `launch.direct-script` / `launch.loader`

- Shipped for packs whose `launch.default` is `direct`, `direct-script` or `loader`; other packs
  use the store handoff mode supplied by their registered store integration.
- Owns executable discovery, working directory, environment, script or loader launcher and argv.
- Pack cannot supply any of them except the reviewed `launch.script` and `loader.launcher` paths.
- Valheim behavior is the reference for `direct-script`: direct BepInEx script when the loader is
  installed, otherwise the vanilla executable; Steam handoff is a separate mode;
  `SteamAppId`/`SteamGameId` fixed.
- Northstar behavior is the reference for `loader`: when the loader is installed, the declared
  `Northstar/NorthstarLauncher.exe` is the program and extra arguments pass through unchanged;
  without the loader the plan falls back to the game executable when the platform has one.
- `CanLaunch = true` and `SupervisesProcess = true` for direct, direct-script and loader;
  `SupervisesProcess = false` for a Steam handoff.

---

## 9. Runtime module `Re.Module.Recipes`

### 9.1 Identity and distribution

- Module id: `recipes`.
- Manifest `kind: extension`, `distribution: registry`, `minHostApi: 4`.
- One module package carries the runtime, family libraries, official packs and a signed pack index.
- The module MUST NOT declare `kind: game`; it registers an `IGameStatusProvider`.
- Registry entry: one extension entry, not one per game in v1.

### 9.2 Registration sequence

1. Read `packs/index.json`; verify index signature/digest and every pack file digest.
2. Parse each pack with strict JSON; refuse unknown fields/family/primitives/schema.
3. Validate pack ids and versions; refuse duplicates and conflicts with compiled modules.
4. Resolve required primitives; refuse the pack if the runtime is older.
5. Build one `IGameStatusProvider` per pack (or one provider with per-pack catch) and register it
   with `IGameStatusRegistry` from `builder.Services`.
6. Register one `IShareGame` per pack; it claims only packs with local content.
7. Register `INetplayGame` per pack when a typed netplay primitive exists (later).
8. Register generic product operations and a dynamic command source (optional).
9. Register the `recipes.packs` doctor probe that validates the catalog, index, effects and pack
   count without scanning per-pack disk state.

### 9.3 Failure isolation

- A malformed pack MUST become a diagnostic card or `packs validate` error, not disappear silently.
- One pack MUST NOT throw out of the family provider; catch per pack and return the healthy set.
- A pack id/version conflict with a compiled module MUST refuse the pack with a clear diagnostic.
- No pack may shadow a compiled module or another pack.

### 9.4 Live reload

- v1: restart required for pack install/update/removal; status cards may be re-read per call if
  the pack source is a file, but effective operations use the loaded generation.
- Later: reload command/app rebuild; share/net registries are add-only and require restart or a
  provider seam.

### 9.5 Status

- Each pack with local content contributes one `LauncherInstanceView` with instance id `install`
  (the `ContentInstanceIds.Single` convention), game id `eco:<pack.Id>` and the pack display name.
  A pack with no local content has no card; `rl recipe catalog` still lists it.
- The instance is always the selected one and its `Installed` flag reflects the Steam install; the
  card is ready only when Steam, the game and the loader are present. It sets
  `SelectedInstanceId = install` and `Capabilities.ContributesInstances = true`.
- Fields/facts: pack id, family, version, display name; Steam app id/install state/evidence;
  loader state/version; active profile, enabled/total packages; running state; capabilities
  (`HasMods`, `ManagesInstall`, `CanLaunch`, `SupervisesProcess`, `ExternalStores`, etc.); next
  command; pack validation diagnostics; `source=recipe`, `kind=recipe`, `launchModes`,
  `loaderIntegrity`.
- `SelectedSubject` is `GameSubjectRef("recipe:profile", <active profile>, <active profile>)`.
- `SupervisesProcess` is true only for a direct `launch.direct`/`launch.direct-script` pack; false
  for Steam handoff, where `ExternalStores` contains `steam` and `OwningStore` is `steam` when the
  Steam copy is the installed one.
- No network in status.
- The same object implements `IDiagnostics` and `IGameVerify`; a separate `IShareGame` carries
  profile sharing. Consumers discover all three through the game-status registry.

### 9.6 Presentation

- Generic fetch page with pack display name, game/loader/profile facts and one next command.
- Logo: v1 official packs include a signed 32×32 RGBA PNG as base64 inside the pack, so the
  digest is covered by the module signature. The runtime caches the decoded bytes under
  `pack-art/<id>-<sha256>.png`; a surface that cannot draw skips it. There is no pack-supplied path
  and no remote image URL. Generated packs default to a deterministic identicon; curated packs
  carry the reviewed sprite.
- Doc: game pack authoring guide + upstream sync guide + security checklist.

### 9.7 Diagnostics

- `rl recipe packs validate` validates every pack, index, primitive and conflict without side
  effects.
- `rl recipe packs list` shows id, family, version, provenance, validation status and a next step.
- The `recipes.packs` doctor probe (`DoctorArea.Ecosystem`) reports catalog errors, an untrusted
  index, zero packs and disabled effects; it never scans per-pack disk state.
- Per-instance diagnostics come from the family loader log only: BepInEx `BepInEx/LogOutput.log`;
  MelonLoader `MelonLoader/Latest.log`. That current-session log is the one listed source; an
  unknown instance has none. `DiagnoseAsync`
  reads that file bounded by `TailLines`, redacts it and returns `recipe.loader-log-error`,
  `recipe.loader-log-warning`, `recipe.loader-log-missing` and `recipe.loader-log-unreadable`. A
  missing loader returns `recipe.loader-not-installed` with the exact next
  `rl recipe loader install` command. No network, no writes.
- `rl recipe loader verify <id>` is read-only and checks the Steam install, loader
  `Missing`/`Tampered`/`Extra` state, the active profile and every `InstalledPackage.Files` hash;
  it reports `ChecksKind=files`, counts, findings and a summary. A repair re-installs a
  missing/tampered loader and rewrites only the affected exact package versions through the
  confined profile writer, then returns the post-repair verification. Repair writes only after
  confirmation and explicit download consent; verification is read-only except the loader
  installer's pre-existing interrupted-transaction recovery.
- Stable codes (non-exhaustive): `PACK_INDEX_INVALID`, `PACK_SIGNATURE_INVALID`,
  `PACK_REVOKED`, `PACK_UNKNOWN_SCHEMA`, `PACK_UNKNOWN_FAMILY`, `PACK_UNKNOWN_PRIMITIVE`,
  `PACK_RUNTIME_TOO_OLD`, `PACK_INVALID_FIELD`, `PACK_ID_CONFLICT`, `PACK_DUPLICATE`,
  `PACK_LOADER_DIGEST`, `PACK_PACKAGE_IDENTITY`, `PACK_PATH_ESCAPE`, `PACK_ISOLATED_FAILURE`.
  Runtime operations add stable operation codes (`RECIPE_LOADER_REQUIREMENT` and the resolver
  codes); every failure names the pack id, a code and one next command.
- Diagnostics include the pack id/path, a stable code, and one next command. A bad pack is a
  visible card/error, never a silent omission.

---

## 10. Commands

### 10.1 v1 command tree

`rl recipe ...` is one dynamic command source registered by `Re.Module.Recipes`; the user-facing
route is stable even though adding a pack adds no command class. The implemented v1 surface is:

```text
rl recipe packs list
rl recipe packs validate
rl recipe catalog [<query>] [--support pack|curated|catalog]
rl recipe status [<id>]
rl recipe loader install <id> --allow-network --allow-write [--force]
rl recipe loader remove <id> --allow-write
rl recipe loader verify <id>
rl recipe mods list <id> [--all]
rl recipe mods search <id> <query> [--limit <n>] --allow-network
rl recipe mods plan <id> <packages> [--choices "group=value;..."] --allow-network
rl recipe mods install <id> <packages> [--choices "group=value;..."] --allow-network --allow-write
rl recipe mods outdated <id> --allow-network
rl recipe mods update <id> [<packages>] [--all] --allow-network --allow-write [--yes]
rl recipe mods remove <id> <packages> --allow-write [--force]
rl recipe mods enable <id> <packages> [--force] --allow-write [--yes]
rl recipe mods disable <id> <packages> [--force] --allow-write [--yes]
rl recipe mods order <id> [--order "PACKAGE,..."] [--allow-write --yes]
rl recipe profiles list <id>
rl recipe profiles create <id> <name> --yes
rl recipe profiles use <id> <name> --yes [--adopt]
rl recipe profiles delete <id> <name> --yes
rl recipe profiles export <id> <name> <file> --allow-write
rl recipe profiles import <id> <file> [--name <name>] --allow-write --yes [--replace]
rl recipe play <id> [--allow-launch] [--args ...]
```

`rl recipe catalog` lists every Thunderstore game the generated catalog knows (412 at the pinned
2026-12-08 revision), including games without a pack and the reason: another loader family,
a classic MelonLoader pack/pin that is not shipped, a custom loader layout, no Steam distribution,
missing executable or data-folder facts, no loader package, an unlisted community, or an existing
compiled module. The
filter is a substring over the id and display name; `--support` narrows to one support tier.

Every mutating command keeps fixed effects and shows the resolved package identity, loader
version/digest, target paths and pack provenance. `mods update` preserves enabled/disabled state,
refuses a `latest` downgrade and deletes only hash-matching stale files it owns; `mods enable` and
`mods disable` use the profile toggle, with `--force` as the explicit override. `profiles export`
and `profiles import` are shipped; import validates paths, ownership hashes and links before
writing. The profile commands require the effects gate and a pack whose `IsEffectfulSupported` is
true. Valheim and R.E.P.O. share the same recipe runtime; Valheim's `launch.script` selects the
BepInEx direct-script path, while R.E.P.O. uses Steam handoff.

### 10.2 Dynamic per-game roots (optional, parallel)

`rl <id> ...` requires a generic Rook bridge to Respect's data-defined commands. It is not a v1
prerequisite. The bridge is specified in §11.

### 10.3 Consent

- Commands retain fixed effects: `--allow-network`, `--allow-write`, `--allow-launch`, `--yes`.
- Packs cannot add/remove consent flags or default them on.
- Every effect command shows the resolved package identity, loader version/digest, target paths,
  and whether the pack is official/signed.

---

## 11. Dynamic command bridge (Rook, not Respect)

### 11.1 Facts

Respect.CommandLine already supports:

- `ICommandProvider` (`GetCommandsAsync`)
- `ICommandHandlerResolver` (`TryResolve`)
- `CommandRegistry.RegisterSource`
- `CommandHandlerRegistry.AddResolver`
- `CommandContribution.ParentPath`
- serializable `CommandDescriptor`, JSON schema, help, completion, conflict policies
- `InvocationTarget` for isolated execution

Rook currently exposes only `IPluginBuilder.AddCommand<TCommand,TIn,TOut>()` (attribute/type-bound)
and `ReCliApplication.Surface/Create` reads static `PluginHost.Declarations`. No Respect change is
required.

### 11.2 Contract

Add host-neutral types to `Re.Contracts.Commands` (no Respect dependency):

```csharp
public interface IDynamicCommandSource
{
    string Id { get; }
    IReadOnlyList<DynamicCommand> GetCommands();
}

public sealed record DynamicCommand(
    CommandDeclaration Declaration,
    Func<DynamicCommandInput, CancellationToken, ValueTask<DynamicCommandResult>> Execute)
{
    public IReadOnlyDictionary<string, ICompletionSource>? Completion { get; init; }
    public IReadOnlyList<string>? Aliases { get; init; }
    public IReadOnlyDictionary<string, string>? Defaults { get; init; }
}

public sealed record DynamicCommandInput(
    IReadOnlyDictionary<string, object?> Values,
    IReadOnlyList<string> UnparsedTokens,
    IReadOnlySet<string> Specified);

public sealed record DynamicCommandResult(
    JsonNode? Data = null,
    string? HumanText = null,
    int ExitCode = 0,
    IReadOnlyList<DynamicCommandDiagnostic>? Diagnostics = null);

public sealed record DynamicCommandDiagnostic(
    string Code,
    string Message,
    bool IsError = true,
    string? Target = null);
```

### 11.3 Registration

- Preferred: optional service via `ModuleServices` (`IDynamicCommandSource`), discovered by the
  composition root and passed to `ReCliApplication`/`CommandCatalogPlugin`. This avoids an
  `IModuleBuilder` entry-surface change and a module-contract bump.
- Alternative: `IModuleBuilder.AddCommandSource` only if the module contract is deliberately
  bumped (v3); do not smuggle it into a v2 pack feature.
- `LauncherModuleSet` must clear sources on unload; a collectible ALC must not retain delegates.

### 11.4 Admission rules

- Dynamic command route MUST start with the source root (`source.Id`).
- Dynamic commands MUST NOT mount under a compiled module root or shadow a compiled command.
- Dynamic commands MUST NOT set `Replace`; priority remains 0.
- Duplicate ids are first-wins with a diagnostic; invalid descriptors are dropped per command.
- Completion provider names are namespaced and deduped.
- Dynamic handlers are registered via `ICommandHandlerResolver`, not `AddCommand` types.
- `rl commands --json` / GUI catalog must include dynamic commands.
- One-shot CLI may build the surface once; live reload needs an app rebuild or retained tokens.
- `execution: isolated` uses the existing `IsolatedCommandInvoker` target; it is not a sandbox.

### 11.5 Tests

- `re.recipe/repo.status` routes to `rl repo status`.
- `--json`, help, completion, aliases/defaults, payload metadata.
- Source throws → diagnostic, other commands live.
- Root hijack/compiled-root collision refused.
- Dynamic command cannot shadow a compiled command.
- Isolated source registers no local handler.
- `rl commands --json` includes dynamic entries.
- One malformed source does not break compiled commands.

---

## 12. Packaging, signing, trust

### 12.1 Official packs

- Runtime module package contains `packs/index.json`, `packs/<id>.json` and
  `modules/Re.Module.Thunderstore/catalog/games.json`.
- The pack index lists `id`, `version`, `sha256` for every pack; `scripts/build-pack-index.py` is
  its only writer and the gate refuses a stale index. The index accepts up to 1024 packs.
- Generated packs are produced by `tools/Re.Tool.EcosystemSync`; curated packs are listed in
  `catalog/overrides.json` and never rewritten by the generator.
- The module signature covers the index, every pack file and the catalog.
- **v2 is sufficient only for read-only/status packs.** Effectful packs require v3 (full manifest
  coverage) or an equivalent signed pack index anchored outside the module directory. The
  recommended path is v3 before effectful shipping.
- The registry entry pins the module archive SHA-256.
- The installer verifies archive digest, signature, revocation, dependencies, then transactionally
  installs.
- A separately shipped external feed is published with
  `scripts/package-pack-feed.sh --tag <release-tag>`; it derives the public key from
  `RL_MODULE_SIGNING_KEY`, refuses any key whose normalized fingerprint is not the module anchor
  `4d441e2f5f99e67aac00bc0c2cc6d7c5573899c7ac80a1c6434cac9a93ee5dca`, runs `publish-pack-feed.py`,
  verifies `index.sig` and every indexed digest, and writes `artifacts/recipe-packs-<tag>.tar.gz`
  plus `.sha256` for the release. The raw publisher still writes `index.json`, a detached
  `index.sig`, and one `<pack>.json` per entry; the feed is signed pack data, not a new package
  kind, and the publisher refuses external packs whose `storageKey` differs from their id.
- Feed trust and update semantics: the launcher admits external packs only through the configured
  module publisher keys and an exact signature over `index.json`. On a duplicate id, a trusted
  external pack replaces the embedded pack only when its semantic version is strictly greater.
  Equal or older bytes, an untrusted feed entry and a storage-root conflict are diagnostics, and the
  embedded pack stays. A feed therefore cannot silently downgrade or shadow bundled bytes, while a
  deliberately published newer pack can supersede the embedded data without a module release.
- Update/rollback retain the previous signed generation; rollback re-verifies signature and
  revocation. Every writer, including `rl feed install`, uses the same immutable generation store
  under `<data>/recipe-packs/generations/<index-sha256>/` selected by `feed.json`. `rl recipe packs
  check SOURCE [--allow-network]` is a signed plan; `update SOURCE [--allow-network]
  --allow-write --yes` copies and re-admits the candidate before writing the pointer. `SOURCE` may
  be a directory, the released archive or an HTTPS URL; a URL is size-bounded and needs network
  consent. `rollback [GENERATION]` re-admits a recorded
  generation. An update that would downgrade or remove an external pack is refused. Activation is
  restart-scoped because cards and commands are composed at module load. A flat legacy feed is
  ignored without migration; old generations are not pruned automatically. A malformed state file
  or missing active generation is reported by the doctor and the runtime uses only embedded packs
  (never a flat feed).

### 12.2 Loader packages

- Exact owner/name/version/sha256 in the pack.
- Curated loader allowlist derived from upstream `modloaderPackages`/`autolistPackageIds`, reviewed
  by Rook.
- No `latest` auto-update for effectful packs; a loader update is a new pack/module release.
- Thunderstore API has no publisher checksum; the Rook signed pack supplies the expected digest.
- `LoaderState` reports `Missing`, `Tampered` and `Extra`; `rl recipe loader verify` reads those
  states without writing, and a consented repair re-installs only a missing or tampered loader.

### 12.3 Mod packages

- v1 packs do not auto-install a package list.
- User-requested mods are explicit code installs: show identity, version, source, dependency
  closure, and require network/write consent.
- Curated bundles (later) MUST pin archive SHA-256 per package.
- Download verifies HTTPS, exact host/redirect policy, size cap, returned identity; digest when
  available.
- The shipped lifecycle is `mods list/search/plan/install/outdated/update/remove/enable/disable`.
  Update resolves the latest version for the named or all packages, preserves the enabled/disabled
  set, writes the profile atomically and removes only stale files whose hash it owns; it refuses to
  replace an installed version with a lower `latest`. Enable/disable call the profile's
  `SetEnabled`; `--force` is the explicit override for disabling an enabled dependent. Resolver
  refusals such as `RECIPE_LOADER_REQUIREMENT` are stable codes on the action result, not generic
  exceptions.
- `mods search`, `mods plan` and `mods outdated` are read-only apart from their declared network
  consent. `mods plan` returns the install rows, files, rule/type/installer metadata and unresolved
  choice groups without creating or changing a profile.
- The card implements `IContentGame`, `IContentEdit`, `IContentApply` and `IContentUpdate` over the
  active profile. `rl content ...` and `rl updates ...` use the same shared Thunderstore resolver
  and journaled profile writer as `rl recipe mods ...`; an update installs a newly required
  dependency in the same transaction, and exact dependency versions and loader requirements are
  checked before any write. Enabled state is always editable; order/sort is exposed only when the
  loader family declares `SupportsLoadOrder`. A family without a consumed order refuses with
  `content.edit-unsupported` instead of writing a meaningless list. The platform sees one `install`
  content instance per pack, so a multi-pack command must name `--game`.
- `IBackupGame` describes the pack's local launcher layout (profiles, loader manifest and active
  marker) as bundled local content; the Steam-owned game install is never claimed. `ICaptureSource`
  declares Steam's `userdata/<account>/760/remote/<appid>/screenshots` roots when they exist.
  `ISaveGame` and `INetplayGame` are deliberately absent: a data pack has no verified game save
  root or game endpoint, and inventing either is forbidden.

### 12.4 Revocation

- Signed revocation snapshot checked before loading effectful packs and before install/update/
  rollback.
- Entries for module, pack id/version, loader package and curated package digests.
- Pinned/effectful mode fails closed if the snapshot is missing/stale; offline grace documented.
- Revocation does not undo executed code; it limits future exposure.

### 12.5 User/local packs

- Not v1.
- Later: display/selection presets over signed packs, or separately signed packs with revisions,
  rollback, revocation and no effect fields.
- Local unsigned packs MUST NOT install loaders/mods, launch processes or write outside a
  display-only cache.

### 12.6 Profile sharing

- One `IShareGame` per pack; it returns targets only for packs with local content.
  `ListTargetsAsync` reads the profiles and returns one target per profile: id
  `<pack>/<profile>`, content count and enabled count. The bare `<pack>` id resolves to the
  active profile.
- `CaptureAsync` writes payload kind `recipes/profile-v1` with pack id, profile name and package
  identity/version/enabled; manifest entries use provider `thunderstore`, project id
  `<namespace>/<name>`, file id/version and kind `Mod`. Sources are `thunderstore.io`, `ccdn` and
  `gcdn`; no mod bytes are captured.
- With `IncludeUserFiles`, config files under the family config root become base64
  `ShareAttachment`s, bounded to 1 MiB per file and 8 MiB total and hash-verified. No executable,
  loader core or launcher control document is a candidate.
- `PreviewAsync` decodes and validates the payload, resolves the target profile, compares versions
  (Add/Update/Keep), reports conflicts, steps and download bytes, and writes nothing. `ApplyAsync`
  requires the write/network/user-data consents, creates or selects the target profile, applies
  exact pins through the package service, writes only selected config attachments under the config
  root, activates the profile and returns the local target id. `FingerprintAsync` hashes the
  canonical profile document and returns null when it is absent.
- All refusals are `ShareException`s with the existing `ShareCodes`; no arbitrary paths and no
  writes outside the profile roots.

---

## 13. Security model

### 13.1 Asset and trust boundaries

Assets: game install/executables, launcher profiles/manifests, user saves/worlds/configs, network
and process authority, trust metadata/keys/revocation, user attention.

Trust boundaries: pack → runtime; runtime → kernel; kernel → OS; publisher → signature; registry/
Thunderstore → download; shared profile → adapter; user → consent.

### 13.2 Required controls

- Pack schema strict; unknown fields/family/primitives refused before effects.
- All paths computed by the runtime from closed primitives; no pack paths.
- All downloads use the source primitive with exact origins, HTTPS, redirect policy, size caps,
  identity checks and digests where available.
- All archives use `Re.GameKit` safe extraction with limits, no symlinks/hardlinks/devices,
  no system `tar`, case-collision checks, staging + transactional commit.
- Loader install uses an exact file allowlist/digest; never overwrites game executables/scripts.
- Profile/mod writes go through `PathSafety`/kernel seals; sealed user data enforced on every path.
- Share attachments (later) config-only, no DLL/core/profile, per-file consent, seals.
- Launch is synthesized by primitives and the store integration; no pack argv/env/executable/runner;
  tokenized argv, no shell, fixed env allowlist plus provider-owned launch variables (for example
  the Steam adapter's `SteamAppId`/`SteamGameId`); deny `LD_PRELOAD`,
  `DYLD_INSERT_LIBRARIES`, `PATH`, `BASH_ENV`, `PYTHONPATH`, etc.
- Effect commands require explicit consent flags; no hidden effects.
- `execution: isolated` is not a sandbox; never treat it as one.
- Do not reuse `LibraryInstaller` `execute`/`wine`/runner/env semantics.

### 13.3 Threat summary

| Threat | Control |
|---|---|
| Malicious pack selects loader/mod code | Signed packs only; loader allowlist/digest; curated package digests; consent |
| Loader zip overwrites game exe/script | Exact loader file allowlist; digest; reject unknown entries |
| Thunderstore redirect/metadata substitution | Exact origins, HTTPS, manual redirects, size, identity, digest |
| Path traversal/symlink escape | Runtime-computed paths, `PathSafety`/`LocalRealm`, staging, no-follow |
| Sealed saves modified | Kernel seals on every write; no direct writes |
| Share attachment writes DLL | Config-only allowlist; no executable/core/control document |
| Manifest/recipe tamper | v3/full trust anchor; signed pack index; case-sensitive file set |
| Revoked pack loads | Revocation at load, fail closed |
| One bad pack hides family | Per-pack isolation + diagnostic card |
| Duplicate id shadowing | Composition-level conflict refusal |

---

## 14. Gaps register

| ID | Gap | Severity | Blocks effectful v1? | Owner | Resolution |
|---|---|---|---|---|---|
| G1 | `LoaderInstaller` writes every zip entry; can overwrite game exe/scripts | High | Yes | `rook-games` / family library | Exact loader allowlist + digest + transaction |
| G2 | `ThunderstoreClient` trusts `download_url`; no host/redirect/size/digest | High | Yes | family library | Source primitive with exact origins, caps, identity, digest |
| G3 | Share attachments can write arbitrary profile paths (DLL/core/profile) | High | No | runtime/family | Closed: config-only under the family config root, 1 MiB/file and 8 MiB total, hash-verified, no executable/core/control document |
| G4 | v2 signature does not cover `module.json`; case-insensitive file set | High | Yes | `rook` | v3 or signed pack index anchored outside module; ordinal file set |
| G5 | Revocation feed not checked at load | Medium/High | Yes | `rook` | Signed local snapshot checked before load/install/rollback |
| G6 | Lexical path containment + symlink/TOCTOU; direct writes bypass seals | Medium/High | Yes | `rook` / family library | Kernel/`LocalRealm` no-follow; staging; seals on every write |
| G7 | Thunderstore install rules as raw data would be a placement DSL | High design | Yes (schema) | family library | Compiled provider install rules; the pack schema still carries no rule language |
| G8 | One provider for all packs loses family on one exception | Medium | No | runtime | Per-pack provider/catch + diagnostic |
| G9 | Duplicate game id static module vs pack silently shadows | Medium | Yes | `rook` composition | Composition-level conflict refusal |
| G10 | No dynamic command bridge (`rl <game>`) | Feature | No | `rook` | Optional service bridge in parallel |
| G11 | No pack logo asset pipeline (FetchArt is pixels only) | Low | No | runtime | Closed: signed `art` block carries a 32×32 PNG; the runtime caches it by digest |
| G12 | No upstream sync/vendor tooling | Medium | No (closed) | family/tooling | Closed: `tools/Re.Tool.EcosystemSync` + committed snapshot/pins/state + `ecosystem-sync check` in the gate + `scripts/ecosystem-refresh.sh` |
| G13 | No data-only package kind | Feature | No | `rook` | Closed by decision: one signed runtime; a separately shipped feed is signed data, not a package kind |
| G14 | Share/netplay registries are add-only; live add needs restart | Low | No | `rook` | Closed at registry level (`Remove`); a new module generation still needs the daemon swap/restart |
| G15 | Loader removal trusts hash ledger; tampered record can list game files | High | Yes | family library | Allowlist-restricted removal + protected record |
| G16 | Profile import file ownership not validated | Medium | No (import is local) | runtime/family | Validate paths/hashes/links/seals |
| G17 | Pack runtime uses a different launcher data key/profile/loader document than the compiled module | High | Yes for migration/parity | runtime/family | Reuse `repo`/`valheim` keys and the same documents; add migration parity test |
| G18 | A pack had no `IContentUpdate`/`IContentGame` object; platform content UI could not see or apply it | Closed | No | runtime | Closed: the card now maps the active profile onto `IContentGame`, `IContentEdit`, `IContentApply` and `IContentUpdate` with the shared resolver and profile writer |
| G19 | Data packs cannot express classic MelonLoader install rules or other loader families | High design | No | family library | **Partially closed:** compiled install rules and first-party descriptors ship for classic MelonLoader, UnityModManager, Northstar, GDWeave and Shimloader. Curated packs cover Backpack Hero, A Dance of Fire and Ice, Palworld and twelve more Shimloader games, WEBFISHING (GDWeave) and Titanfall 2 (Northstar) with real loader pins. |
| G20 | No netplay typed primitive or server browser for packs | Feature | No | runtime/family | Add `INetplayGame` per pack only with a typed primitive and 3-game evidence |
| G21 | Packs have no verified game save root; captures cover Steam screenshots only | Medium (saves) / closed (captures) | No | runtime | Captures read Steam's documented `userdata/.../screenshots`; add a save root only with a family-verified source |
| G22 | Pack update/rollback had no lifecycle; a feed refresh was restart-scoped | Closed | No | runtime | Closed: immutable signed generations with a `feed.json` pointer, `check/update/rollback`, re-admission before activation and monotonic updates; restart still applies by design |

“Blocks effectful v1” means the pack runtime MUST NOT install/launch/write until the gap is closed.

### 14.1 Status in this slice

- Closed at the library/runtime level: **G1** (exact loader allowlist, digest and staged commit),
  **G2** (manual redirects, pinned origins, caps, response/archive identity, SHA-256), **G3**
  (the share adapter refuses executables, loader cores and launcher control documents and writes
  only bounded, hash-verified config attachments under the family config root), **G4**
  (signature version 3 and later bind the manifest declarations the loader acts
  on, version 4 adds the dependency graph, version 5 adds declared platforms, and the file set is
  compared ordinally), **G5** (module revocation is loaded from the verified
  cache before module admission; a separately shipped pack is checked against pack-level revocation
  through the host admission port), **G6** (family writes use `ConfinedFileSet` and recipe profile
  activation/adopt/import/rollback and link creation use handle-relative `ConfinedFileSystem`;
  the configured root is trusted, every segment below it is opened no-follow on Linux/macOS/Windows,
  and declared user-data roots are sealed; the Windows CI adversarial run remains pending per
  `production-roadmap.md` PR-2),
  **G7** (the install mapping is compiled per family; install rules are never a pack field), **G8**
  (one failed pack produces a diagnostic card and the other packs keep their cards), **G9**
  (static/provider collisions are recorded and a pack effect is refused when a compiled module owns
  the same id), **G10** (dynamic command bridge), **G11** (a signed 32x32 PNG carried in the pack
  and cached by digest), **G12** (the generator, pinned snapshot, loader pins and byte-for-byte
  `check` in `gate.sh`), **G15** (allowlist-restricted removal), **G16** (portable recipe profile
  archives validate paths, digests and package ownership before writing; the local library import
  refuses relative, traversing, missing or link launch paths), and **G17** (the migration fixture
  reads the old `repo`/`valheim` loader/profile documents at the same data key and profile paths).
  **G18** is closed by the platform content/update adapters, **G21** captures are closed by the
  Steam screenshot roots, and **G22** is closed by signed feed generations with check/update/
  rollback.
- Partially closed: **G19**. The provider contract carries compiled install rules, explicit
  headless choices, mod type and activation files. Classic MelonLoader, UnityModManager, Northstar,
  GDWeave and Shimloader now have compiled descriptors and install rules discovered through
  `LoaderFamilyRegistry`, so Recipes needs no edit to resolve them. Curated packs now cover
  Backpack Hero (classic MelonLoader 0.6.6), A Dance of Fire and Ice (UMM 1.1.0), Palworld and
  twelve more Shimloader games (Shimloader 1.1.7), WEBFISHING (GDWeave 2.0.14) and Titanfall 2
  (Northstar 1.31.16) with reviewed pins. Northstar uses `MergeProfileContent`: profile files are copied over the game
  content directories and loader built-ins remain untouched. Deferred: **G20**
  (netplay) and **G21** game save roots (there is no verified save path, so no save adapter is
  invented). Each needs a new typed primitive or platform seam; none is a pack field.
- Closed by decision, not by a new code path: **G13** (data-only package kind). The runtime stays one
  signed `recipes` extension. A separately shipped feed is signed pack data under
  `<data>/recipe-packs/` with a detached `index.sig`; it is not a new module/package kind and cannot
  execute code. **G14** (live registries): share, netplay, party and server-browser registries now
  support removal, but loading a new module generation still requires the daemon's generation swap;
  a pack refresh is restart-scoped.
- Still release-operations work, not a code gap: launcher-side distribution of the signed feed and
  its revocation snapshot, and the scheduled upstream drift review (PR-3). The release producer and
  its release asset are in place (`scripts/package-pack-feed.sh`, `release.yml`). Embedded official
  packs are bound to the signed module index and are usable without an external feed.

Family boundaries the generated catalog states explicitly instead of guessing: classic MelonLoader
games without a reviewed pack and pin (`install-rules`), Northstar/Shimloader/other loader families
without a reviewed pack and pin (`loader`), custom loader layouts outside the closed roots
(`loader-layout`), non-Steam games (`store`), missing exe/data facts (`facts`), unresolvable loader
packages (`loader-package`), unlisted communities (`unlisted`) and games owned by a compiled module
(`compiled-module`). Those five families now have descriptors, but a descriptor without its own
pack and pin is still not game support; each remaining boundary becomes data or a new provider,
never a pack field.
- `RL_RECIPE_EFFECTS=0` is an explicit read-only opt-out; it is no longer required to enable
  effectful operations for the embedded official packs.
- Production signing, custody and the cross-repository release gaps are tracked in
  [production-roadmap.md](production-roadmap.md). The central packages, registries and revocation
  document are signed; the separately shipped pack provenance/revocation gate is still open.

---

## 15. Roadmap

### Phase 0 — Specify and cut over

- Remove per-game modules for the first family; keep only the shared recipes materializer and data packs.
- Land this spec; add ADRs for D1–D12.
- Freeze the first family and primitive list.

### Phase 1 — Shared library and security foundations

- Extract `Re.GameFamilies.Loaders` and `Re.GameFamilies.Thunderstore`.
- Add `ModulesRoot`, provenance classification, module-owned assembly classification.
- Fix G1, G2, G15 at the library level; add G6/G4/G5 plan.
- Differential tests: Valheim/REPO behavior unchanged; duplicate code reduced by ≥50%.

### Phase 2 — Dynamic command bridge (parallel)

- Add optional `IDynamicCommandSource` service, Re.Cli admission, handlers, completion, groups,
  catalog, isolation, unload, tests.
- No Respect changes; no module contract bump if optional service.
- `rl recipe ...` remains the v1 command surface; `rl <id>` starts working when the bridge lands.

### Phase 3 — Read-only pack spike

- `Re.Module.Recipes` extension, pack schema validator, R.E.P.O. pack, dynamic card, `rl recipe
  status`.
- No loader install/mods/launch yet. Differential status against the recorded R.E.P.O. fixture.
- One malformed pack isolated; duplicate id refused.

### Phase 4 — Effectful spike (test-only)

- Add loader install/remove, mods, profiles, Steam handoff behind the security gate.
- Live and fixture tests against the recorded compiled behavior.
- R.E.P.O. is the first effectful pack; no compiled R.E.P.O. module remains after the cutover.
- Success: parity for v1 operations; security tests pass.

### Phase 5 — Valheim acid test

- Add direct launch primitive, native-script loader variant, macOS storage, netplay later.
- Stop if >2 new primitives, any conditional/expression, or differential <90%.
- Valheim is a pack in the same runtime; a behavior that cannot be expressed by a closed primitive is a family decision, not a new per-game module.

### Phase 6 — Third game

- Add Lethal Company or Risk of Rain 2 as a pack with no runtime code changes.
- Measure time-to-add; require security review and failure isolation.
- If it requires a new primitive/quirk, that is a family primitive decision, not a pack field.

### Phase 7 — Ship official packs

- Publish `recipes` extension in the registry with signed packs and pack index.
- `rl recipe ...` is the official surface for the family; no per-game compiled fallback for `repo`/`valheim`.
- Shared-profile parity with the compiled modules remains a later comparison.
- No user effect packs, no data package kind, no netplay yet; profile sharing and the platform
  content/update/backup/capture surface are shipped.

### Phase 8 — Later

- Netplay typed primitive + server browser (only with 3-game evidence).
- Per-pack content rollback (a content apply already gets a platform checkpoint).
- A verified save root for a family that publishes one; no save adapter is invented without it.
- Data-only signed pack kind; feed generations are signed data, not a package kind.
- User packs as display/selection presets, or signed community packs under a separate trust policy.
- v4/v5 signature with full manifest coverage (dependency graph and declared platforms).

---

## 16. Testing and acceptance

### 16.1 Unit/schema

- Unknown schema/family/primitive/field refused.
- Id/version/token grammar; duplicate ids; aliases.
- Storage company/product tokens; executable basenames; process names.
- Launch modes closed; share payload `recipes/profile-v1` valid, netplay absent.
- Required primitives/runtime version.
- Pack index digest; tampered pack; unlisted pack; case-variant file.
- Loader install rules by priority; a choice-required plan followed by an answered plan; unsafe or
  duplicate plan paths refused; legacy mapper fallback.
- Profile schema 1 normalization; schema 2 load order complete over enabled packages; stale order
  reconciliation on direct apply and package toggles; activation file rewritten atomically.

### 16.2 Security

- Loader zip with game exe/script/unknown file refused; digest mismatch; no partial install.
- Thunderstore redirect/foreign host/HTTP/file URI; size cap; identity mismatch; digest mismatch.
- Path traversal/absolute/UNC/`~`/env/NUL/reserved names/case collision/symlink/case-variant.
- Sealed saves/worlds/characters/config writes refused.
- Share attachments (when enabled) config-only; DLL/core/profile/`..` refused.
- Launch cannot be influenced by pack argv/env/runner; dangerous env rejected.
- Revoked pack/loader refused at load/install/update/rollback; stale fails closed.
- One malformed pack does not hide others; duplicate id refused.

### 16.3 Differential

- R.E.P.O. pack against recorded compiled behavior: status, loader install/remove, mods,
  profiles, Steam handoff.
- File trees, JSON payloads, diagnostics and next commands compared from the migration fixture.
- Share captured/applied with a profile fixture: payload/version compare, config attachments and
  consent refusals; no mod bytes.
- Valheim pack against recorded compiled behavior: status, loader, mods, profiles, direct/Steam
  launch; netplay excluded until a typed primitive.

### 16.4 Integration

- Module host composition, command tree, `--json`/help/completion, GUI catalog.
- Pack validation doctor probe.
- Offline start with bundled packs; signed index; no network in status.
- One bad pack diagnostic card.
- A custom non-BepInEx provider through the real package service: choices, persisted rule/mod type,
  install files and the activation order file.
- Windows/macOS path/case/link tests where applicable.

### 16.5 Acceptance criteria

- Shared library removes ≥50% of duplicated ecosystem code with no behavior change.
- R.E.P.O. and Valheim packs reach documented parity in the shared recipes module.
- A third BepInEx+Thunderstore game is added with data only, no runtime code changes.
- Security gate passes; no path/host/execute escape; one bad pack isolated.
- No game name appears in `rook/`, `rook-core/`, `Re.Module.Sdk`, or the runtime source.
- Official packs are signed; registry/package update/rollback/revocation documented.
- `rl recipe ...` UX is complete; `rl <id>` optional.

---

## 17. Open decisions

1. Ship the dynamic command bridge before, with, or after the read-only pack spike? Recommended:
   parallel, optional service.
2. Is v3 mandatory for effectful v1, or is a signed pack index anchored outside the module enough?
   Security review must sign off; v2 alone is not enough.
3. Profile share is implemented as a profile document with config attachments; parity with the
   compiled modules' share remains the later comparison.
4. Valheim's direct launch is shipped in the pack; R.E.P.O. stays Steam-handoff only.
5. Where do official packs live: inside `Re.Module.Recipes` or as separately signed data? Recommended:
   inside v1; separate later.
6. Is a data-only package kind ever needed for community authors, or are signed packs inside a
   module sufficient? Deferred.
7. How is the pack logo supplied: signed 32×32 PNG bytes inside the pack. Closed: `art` is a
   `png32/v1` base64 payload bound by the pack digest; generated packs get a deterministic
   identicon and reviewed art arrives through the local `catalog/art` cache.
8. Should pack ids be able to equal compiled module ids during migration? Recommended: no; refuse
   coexistence, use a temporary `recipe-<id>` prefix if needed.
9. What is the exact upstream sync cadence and owner? Recommended: release-time only, pinned revision.
10. What is the offline/stale revocation policy for effectful packs? Recommended: fail closed for
    pinned packs after a documented grace window.

---

## 18. Appendix: upstream mapping

| Ecosystem field | Pack field | Notes |
|---|---|---|
| `label` | `upstream.label` | Community/game slug |
| `meta.displayName` | `displayName` | Display only |
| `distributions[]` | `game.stores` | v1 Steam only |
| `r2modman[].steamFolderName` | install discovery | Runtime uses Steam install; folder name as evidence |
| `r2modman[].dataFolderName` | `game.userDataFolder` | Evidence only |
| `r2modman[].exeNames` | `game.executables` | Basenames; runtime validates under root |
| `r2modman[].packageLoader` | `family` + `loader.primitive` | `bepinex` → `bepinex-thunderstore/v1` |
| `r2modman[].packageIndex` | `source.community` | Store slug, not URL |
| `r2modman[].internalFolderName` | `upstream.internalFolderName` | Reference only; Rook `storageKey` is chosen for migration compatibility |
| `r2modman[].settingsIdentifier` | internal | Not user data |
| `autolistPackageIds` | loader package candidate | Curated allowlist |
| `modloaderPackages` | loader package registry | Curated allowlist + digest |
| `installRules` | compiled primitive | Design source, not pack data |
| categories/sections/assets | not consumed | Presentation/release metadata |

## 19. Appendix: R.E.P.O. command examples

```text
rl recipe packs list
rl recipe status repo
rl recipe loader install repo --allow-network --allow-write
rl recipe loader verify repo
rl recipe mods search repo REPO --allow-network
rl recipe mods install repo REPOLib --allow-network --allow-write
rl recipe mods outdated repo --allow-network
rl recipe mods update repo --all --allow-network --allow-write --yes
rl recipe mods list repo
rl recipe profiles create repo testing --yes
rl recipe profiles use repo testing --yes
rl recipe play repo --allow-launch
```

Steam handoff only; loader diagnostics/verify, profile sharing and the mod lifecycle are shipped.
Netplay is not.

## 20. Appendix: Valheim examples

```text
rl recipe status valheim
rl recipe play valheim --allow-launch
rl recipe play valheim --allow-launch --args "-console"
```

Direct launch is the default when the loader is installed; Steam handoff is a separate mode.
Netplay is not v1.


## 21. References

Primary sources used for this specification:

- Thunderstore ecosystem schema: <https://github.com/thunderstore-io/ecosystem-schema>
  - live endpoint: <https://thunderstore.io/api/experimental/schema/dev/latest/>
  - R.E.P.O.: `games/data/generated/repo.yml`
  - Valheim: `games/data/generated/valheim.yml`
  - modloader packages: `games/misc/modloader-packages.yml`
- r2modmanPlus: <https://github.com/ebkr/r2modmanPlus>
  - `src/r2mm/ecosystem/EcosystemSchema.ts` (fetch/validate/merge/cache)
  - `src/model/game/Game.ts`, `src/model/game/GameManager.ts`
  - `src/r2mm/installing/InstallationRules.ts`
  - `docs/Adding a game.md`
- Gale: <https://github.com/Kesomannen/Gale>
  - `src-tauri/games.json`
  - `src-tauri/src/game/mod_loader.rs`
  - `src-tauri/src/profile/install/installers/bepinex.rs`
- Respect.CommandLine: <https://github.com/Hoxiee/Respect.CommandLine>
  - `docs/plugins.md`, `docs/architecture.md`
  - `ICommandProvider`, `ICommandHandlerResolver`, `CommandContribution`, `CommandRegistry.RegisterSource`, `CommandHandlerRegistry.AddResolver`
- Rook code anchors:
  - `rook/src/Re.Module.Contracts/Product/GameStatus.cs` — `IGameStatusProvider`
  - `rook/src/Re.Module.Contracts/ModuleContracts.cs` — module builder surface
  - `rook/src/Re.Modules/ModuleManifest.cs`, `LauncherModuleLoader.cs`
  - `rook/src/Re.Host/PluginBuilder.cs`, `CommandDispatcher.cs`
  - `rook/src/Re.Cli/ReCliApplication.cs`, `RespectAdapter.cs`
  - `rook/src/Re.Module.Contracts/NetplayContracts.cs`, `Product/SharingContracts.cs`
  - `rook-modules/modules/Re.Module.Library/LibraryInstallerRecipe.cs` — cautionary existing recipe engine
  - recorded compiled-behavior fixtures, not a live per-game module

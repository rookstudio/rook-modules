# Game packs: specification and contract

Status: **implemented foundation, embedded effectful packs enabled, active development**.
Owner: rook-modules · Read next: [loader-provider.md](loader-provider.md), [production-roadmap.md](production-roadmap.md)

Game packs are signed JSON data that select fixed, compiled primitives. They contain no scripts,
arbitrary paths, hosts, free-form argv/env or install-rule language. Typical Steam + BepInEx/MelonLoader
+ Thunderstore games ship as data packs in one `recipes` module; compiled modules exist only for
behaviour the closed family cannot express. The shared libraries, dynamic command bridge and embedded
official packs exist. Effectful loader/profile/mod/play writes and profile sharing are enabled per
pack only when its bytes are admitted by the signed embedded digest index. Separately shipped packs
are admitted through the signed feed path. Normative terms: MUST, MUST NOT, SHOULD, MAY.

## Layers and ownership

| Layer | Location | Responsibility |
|---|---|---|
| Neutral contracts | `rook/`, `rook-core/` | `IGameStatus`, `IShareGame`, `INetplayGame`, storage/launch and dynamic-command contracts |
| Family libraries | `rook-modules/libs/Re.GameFamilies.*` | Loader install/inspect/remove, profiles, Thunderstore client/resolver, safe archive/path, package matchers |
| Recipe runtime | `rook-modules/modules/Re.Module.Recipes` | Load/validate packs, register cards/adapters, expose generic operations and `rl recipe ...` |
| Provider modules | `Re.Module.Loaders`, `Re.Module.Thunderstore` | Loader-family descriptors/rules and package-source provider |
| Generator | `tools/Re.Tool.EcosystemSync` | Pinned-snapshot generator for packs, catalog, loader pins |

- `Re.GameFamilies.*` MUST be game-neutral and MUST NOT contain game names; `Re.Module.Recipes` names no loader family or package source and MUST NOT reference `rook-games` code.
- `rook-games/Directory.Build.props` exposes `ModulesRoot`; family assemblies are module-owned (`shared-game-library` provenance) and two copies MUST have identical digests.
- No repository may depend on a `rook-games` game module for runtime logic. Payload/contract/schema facts live with the runtime as validation only; no family-specific game names appear in runtime or shared kernels.
- Scope: BepInEx 5/6 + Thunderstore and recursive MelonLoader + Thunderstore packs; curated compiled families for classic MelonLoader, UMM, Northstar, GDWeave and Shimloader; generated 314 packs (278 BepInEx + 36 recursive MelonLoader) plus 19 curated packs = 333 embedded; catalog covers all 412 Thunderstore games at the pinned 2026-12-08 revision and states each support reason (`loader`, `install-rules`, `loader-version`, `loader-layout`, `store`, `facts`, `loader-package`, `unlisted`, `compiled-module`, `instances`).
- Non-goals: universal game DSL/expressions/conditionals/shell; compiled module per simple game; user-authored effect packs or data-only package kind in v1; netplay in v1; share beyond config-attached profile document; loader install without exact file allowlist/digest; replacing `LibraryInstallerRecipe`; r2modman profile-code compatibility; changing Respect.CommandLine.

## Current implementation and decisions

- `libs/Re.GameFamilies.Loaders`: provider contract, descriptors, allowlist/digest, profiles, package mapping, compiled install rules/headless choices, mod types, activation writers. `Content`: neutral package-source contract/catalog/resolver models. `Thunderstore`: client/resolver. `Recipes`: public `GamePack` records/`PackVocabulary`/strict JSON. `Loaders` module supplies first-party provider descriptors; curated pins live in `Re.Module.Recipes`.
- `Re.Module.Recipes` ships strict embedded packs, live cards, `install` instances with diagnostics/verify/share, content/update/backup/capture adapters and `rl recipe ...`. `rook-core`/`rook` carry `IDynamicCommandSource` and the Respect bridge.
- Packs select fixed primitives; unknown schema, family, primitive or field is refused. Thunderstore ecosystem schema is a pinned build-time source, never a runtime effects source. Runtime is one `kind: extension`; no user effect packs or data-only package kind in v1. Respect.CommandLine is unchanged; dynamic `rl <game>` roots are optional.

| ID | Decision |
|---|---|
| D3 | Packs are data; unknown schema/family/primitive/field refused. |
| D4 | Upstream schema pinned at build time; never fetched for runtime effects. |
| D5/D6/D7 | One compiled extension, signed bundled packs; no user effect packs or data-only package kind in v1. |
| D11 | Effectful packs need a full trust anchor (v3+ or equivalent signed pack index); v2 alone is insufficient. |
| D12 | Per-pack isolation: one malformed pack becomes a diagnostic card, never hides others. |
| D13 | A trusted external feed replaces an embedded pack only with a strictly greater semantic version; equal/older/untrusted/storage-conflict entries are diagnosed and embedded stays. |
| D10/D9/D8 | Netplay later; share is config-attached profile document; `rl recipe ...` is v1, `rl <id>` optional bridge. |

## Upstream snapshot

Upstream `https://thunderstore.io/api/experimental/schema/dev/latest/` provides game identity, distributions, loader packages, install rules, communities, categories and assets. r2modman/Gale prove data-driven game lists while keeping loader/placement/launch compiled.

- Runtime MUST NOT fetch live schema. Vendored `modules/Re.Module.Recipes/catalog/ecosystem.json` carries only consumed fields, schema version, HTTP `Last-Modified` revision and source SHA-256. Only `tools/Re.Tool.EcosystemSync` writes that snapshot, `catalog/loaders.json`, `catalog/state.json`, generated packs and `Re.Module.Thunderstore/catalog/games.json`.
- `scripts/ecosystem-refresh.sh` fetches/resolves/rebuilds supply+index as a reviewed release step. `ecosystem-sync check` (in `gate.sh`) proves committed supply byte-for-byte matches inputs; hand-edited packs or stale state fail the gate.
- Generators read only local bytes; every generated pack gets a deterministic signed 32×32 PNG identicon; reviewed `catalog/art/<pack-id>.png` replaces it. No runtime image fetch.
- Upstream install rules are a design source for compiled primitives, not a runtime field. Package index URLs reduce to a community slug; source adapter owns URLs. `autolistPackageIds`/`modloaderPackages` seed curated loader choice, not trust. Upstream metadata is untrusted relative to the signed pack/index.
- Consumed fields: `label`, `meta.displayName`, `distributions[]`, `r2modman[].dataFolderName/exeNames/packageLoader/gameInstanceType/internalFolderName/meta.displayName`, `communities[].displayName/listed/autolistPackageIds`, `modloaderPackages[].packageId/rootFolder/loader`, `schemaVersion`. The generator uses every game entry with an r2modman instance plus every community (large communities are absent from `communities`).

## Pack schema v1

Top-level shape (abbreviated; `allowedPaths` is the complete exact file allowlist):

```json
{
  "schema": 1,
  "kind": "game-pack",
  "family": "bepinex-thunderstore/v1",
  "id": "repo",
  "version": "1.0.0",
  "displayName": "R.E.P.O.",
  "aliases": ["repo"],
  "upstream": { "source": "thunderstore-ecosystem", "revision": "2026-12-05", "label": "repo" },
  "requires": { "minRuntime": 1, "primitives": ["steam.discover", "bepinex5.loader", "thunderstore.source", "bepinex.content-profile", "steam.handoff", "unity.local-low"] },
  "game": { "stores": [{ "kind": "steam", "appId": 3241660 }], "processNames": ["REPO", "REPO.exe"], "executables": ["REPO.exe"], "userDataFolder": "REPO_Data", "storageKey": "repo" },
  "source": { "kind": "thunderstore", "community": "repo" },
  "loader": { "primitive": "bepinex5.loader", "package": { "owner": "BepInEx", "name": "BepInExPack", "version": "5.4.2305", "sha256": "<64 hex>" }, "topLevelFiles": [".doorstop_version", "doorstop_config.ini", "winhttp.dll"], "allowedPaths": ["...complete sorted allowlist..."] },
  "profile": { "primitive": "bepinex.content-profile" },
  "storage": { "primitive": "unity.local-low", "company": "semiwork", "product": "Repo" },
  "launch": { "default": "steam-handoff", "modes": ["steam-handoff"] },
  "share": null,
  "netplay": null,
  "provenance": "official-signed"
}
```

| Field | Rule |
|---|---|
| `schema` / `kind` | Exact integer `1` / `"game-pack"`; unknown refused. |
| `family` | Registered by a loader-family provider; unregistered is a diagnostic. First-party: `bepinex-thunderstore/v1`, `melonloader-thunderstore/v1`, `melonloader-classic/v1`, `umm/v1`, `northstar/v1`, `gdweave/v1`, `shimloader/v1`. |
| `id` | `[a-z0-9][a-z0-9-]{0,63}`, unique; must not equal a compiled module id in v1. Game identity `eco:<id>`. |
| `version` | Semver; identity for update/revocation. |
| `displayName` / `aliases` | Validated display text (UI escapes) / unique display-search aliases, no routing authority. |
| `upstream` | Required official; pinned source/revision/label. |
| `requires` | `minRuntime` and primitive ids checked before any effect; optional `primitiveVersions` minimum minor map. |
| `game.stores` | v1 `kind: "steam"` only, positive `appId`. |
| `game.processNames` / `executables` | Basenames only; running guard / must resolve to a regular file under game root (no symlink), used for status/direct launch. |
| `game.userDataFolder` / `storageKey` | Evidence token / strict stable Rook data key (`repo`, `valheim`), runtime-computed path; not upstream `internalFolderName`. |
| `source.community` | Slug interpreted by the registered package source; source owns hosts/URLs. |
| `loader.primitive` | Registered primitive: `bepinex5.loader`, `bepinex6.loader`, `melonloader.loader`, `melonloader.classic`, `umm.loader`, `northstar.loader`, `gdweave.loader`, `shimloader.loader`. |
| `loader.package` | Exact owner/name/version/sha256 allowlist; no latest auto-update. SHA-256 is of the exact archive. |
| `loader.rootFolder` | Optional wrapper; omitted/null = package name; `""` = unwrapped root. Generated packs use schema folder; community reuploads may wrap differently. |
| `loader.extraRoots` | Optional sorted reviewed root dirs beyond base (`mono`, `corlibs`, `mono_fix`, `UnstrippedCorlib`, `unstripped-libs`, `unstripped_corlib`, Unity version token); closed list. |
| `loader.topLevelFiles` | Exact root files owned beside executable; subset of `allowedPaths`; `.exe` only if named by `loader.launcher`; may be empty (Northstar). Classic MelonLoader `version.dll`, GDWeave `winmm.dll`, Shimloader `dwmapi.dll`. |
| `loader.launcher` | Optional loader-owned `.exe` relative to game dir, in `allowedPaths`; only executable a top-level file may declare; required by `launch.default: loader`. |
| `loader.allowedPaths` | Complete allowlist; normalized/ordinal/confined to top-level files, descriptor base roots or reviewed `extraRoots`; every archive file after wrapper stripping/root-doc filtering must match. |
| `profile.primitive` / `.variant` | Registered descriptor's profile primitive (`bepinex.content-profile`, `melonloader.content-profile`, `melonloader.classic-profile`, `umm.content-profile`, `northstar.content-profile`, `gdweave.content-profile`, `shimloader.content-profile`) and named variant (`recursive`/`classic`). |
| `storage` | Optional; `null` = no save claim (generated default). Present: `primitive: unity.local-low`, must be in `requires.primitives`; `company`/`product` single path tokens (no `/`, `\`, `..`, NUL), verified only. |
| `launch.default` / `modes` | Default must be in modes; modes: `direct`, `direct-script`, `loader`, `store-handoff`, or legacy `<store-kind>-handoff`. |
| `share` / `netplay` | `null` in v1. Future share `{primitive: "bepinex.profile-document"}`; netplay `{kind, join, ports}` where ports are display metadata only. |
| `provenance` | `official-signed`, `official-bundled`, `local-unsigned`; v1 effects accept official packs only. |
| Unknown fields | Refused; no ignore-unknown forward compatibility. |

Forbidden in packs: absolute/`~`/`%VAR%`/`$VAR`/`..`/drive/UNC paths or arbitrary writable roots; hosts/URLs/download endpoints/redirect allowlists; free-form `args`/`environment`/`runner`/`executable` paths/`workingDir`/hooks; `stripPrefix`, wrapper names beyond closed `loader.rootFolder`, marker paths or file lists outside the allowlist; `profiles.link`, content-root lists, install routes, tracking methods, globs/regex; `execute`/`wine`/`write_file`/`chmodx`/scripts/shell; user-defined permissions/capabilities; user-defined auto-install package lists in v1.

Versioning: breaking schema change increments `schema`; new family major is a new family id; primitives include their major and additive behavior is allowed; removing a family/primitive needs a deprecation window and release note; signed index changes follow the same rule.

### Migration compatibility

A pack migrating a compiled game MUST reuse its launcher state: `<ProductPaths.Data>/<storageKey>/loader.json`, `profiles/<name>/profile.json` (same schema, package/file hashes), `active-profile`, `profiles/<name>/BepInEx/{plugins,config,patchers,monomod}`, and `backups/`. Generic documents SHOULD read compiled documents without conversion; imported profiles MUST be validated (paths inside profile, hashes, no symlink/`..`) before adoption/removal; migration parity test MUST prove same packages/profiles and removal of only recorded files. `r2modman[].internalFolderName` is not `storageKey`.

### Profile schema 2

The loader family owns profile shape; durable schema 2 adds provider metadata and explicit order:

```json
{
  "schemaVersion": 2,
  "name": "default",
  "loadOrder": ["Author/First", "Author/Second"],
  "packages": [{
    "namespace": "Author", "name": "First", "version": "1.0.0",
    "dependencies": [], "enabled": true, "files": [],
    "installRule": "bepinex.package", "modType": "bepinex.plugin", "installChoices": []
  }]
}
```

Schema 1 is read/normalized to 2; unknown schemas refused. `loadOrder` is empty or complete over enabled packages; `SetLoadOrder` refuses missing/extra/duplicate entries. `installChoices` is a sorted `group=value` list from the exact headless plan (replayed by export/share/update). `installRule`/`modType` are provider metadata, not paths/pack fields. A family declaring `SupportsLoadOrder` receives the complete order in `ActivationWrites` and may render `Plugins.txt`/`ModsConfig.xml` in the same journaled write as `profile.json`.

## Family and primitive catalog

| Family | Status | Games / behaviour |
|---|---|---|
| `bepinex-thunderstore/v1` | First | 278 generated + R.E.P.O./Valheim; Steam, BepInEx 5/6, Thunderstore, BepInEx profile, Steam/direct launch |
| `melonloader-thunderstore/v1` | Second | 36 generated recursive MelonLoader games; `Mods`/`UserData` profile, Steam launch |
| `melonloader-classic/v1` | Curated | Backpack Hero; `melonloader.classic-profile` variant `classic`, `Mods`/`UserData` |
| `umm/v1` | Curated | A Dance of Fire and Ice; `Mods` root + root-DLL rule |
| `northstar/v1` | Curated | Titanfall 2; `mods`/`plugins`, loader launcher, merged profile deployment |
| `gdweave/v1` | Curated | WEBFISHING; `GDWeave/mods` |
| `shimloader/v1` | Curated | Palworld + 12 more; `UE4SS`/`Mods` |
| Steam Workshop / local load-order / pak / server-content / Minecraft / direct-instance | Later or compiled | Terraria, RimWorld, DRG, SS14, Minecraft, Hytale/Sunrise; not data packs |

`LoaderFamilyRegistry` permits any provider-registered family; a new family ships a compiled provider and packs (see [loader-provider.md](loader-provider.md)).

- **`<store-kind>.discover`**: read-only discovery owned by the installed store integration; inputs provider app id; outputs install root, manifest state, executable candidates, process names, data anchor.
- **`<store-kind>.handoff`**: store-owned launch/environment; pack supplies no args/env; refuses while running or when client/game/integration is absent; `CanLaunch=true`, `SupervisesProcess=false`.
- **`bepinex5.loader` / `bepinex6.loader`**: pinned archive, wrapper/root handling, required preloader marker (`BepInEx/core/BepInEx.Preloader.dll` or `...Preloader.Core.dll`), exact allowlist, hash ledger, idempotence, hash-matched removal; 6 also owns `dotnet/`; closed reviewed extra roots. MUST NOT write outside allowlist, overwrite game executables/scripts or skip atomic staged commit; verifies archive digest and every written hash. Core/doorstop stay in game dir; content dirs are profile-linked.
- **`melonloader.loader`**: pinned `LavaGang-MelonLoader` 0.7+ unwrapped, marker `MelonLoader/net6/MelonLoader.dll`, top-level `version.dll`; `Mods/`/`UserData/` are profile content.
- **`melonloader.content-profile`**: owns `Mods`/`UserData`, active pointer, adoption, links, ownership hashes; recursive mapping mirrors r2modman (`UserData/...` -> `UserData/<Namespace-Name>/...`, others -> `Mods/<Namespace-Name>/...`).
- **Descriptor-only families**: classic MelonLoader, UMM, Northstar, GDWeave and Shimloader descriptors ship compiled install rules and roots (`MelonLoader`/`Mods`/`UserData`; `UnityModManager`/`Mods`; `Northstar` with marker `Northstar/R2Northstar/Northstar.dll` and launcher `Northstar/NorthstarLauncher.exe`; `GDWeave`; `UE4SS`). Rules reject path escapes and case-only destination collisions; no provider invents loader version/hash/URL/pack without reviewed facts.
- **`thunderstore.source`**: community slug input; owns exact origins/HTTPS/redirects/caps/identity; search/latest/exact/download and exact dependency closure; never trusts metadata `download_url`; pack cannot add hosts.
- **`bepinex.content-profile`**: roots `plugins`/`config`/`patchers`/`monomod`, default profile, active pointer, adoption, handle-relative confined links, ownership hashes, hash-matched removal, running-game refusal; extra routes (e.g. Valheim `SlimVML`) are compiled extensions only.
- **`unity.local-low`**: company/product tokens; resolves Windows `%USERPROFILE%/AppData/LocalLow/<company>/<product>`, Linux `$XDG_CONFIG_HOME/unity3d/...`, macOS `~/Library/Application Support/unity.<company>.<product>`, Proton `compatdata/<appId>/pfx/drive_c/users/steamuser/AppData/LocalLow/...`; pack supplies only tokens; fixed per-family seals, pack may add seals only.
- **`share.profile-document`**: one `IShareGame` per local-content pack; targets `<pack>/<profile>` and bare `<pack>` (active); payload `recipes/profile-v1`; config attachments under family config root only, 1 MiB/file, 8 MiB total, hash-verified, per-file consent, sealed paths; no DLL/core/profile/arbitrary writes.
- **`netplay.*` (later)**: typed `none`/`steam-lobby`/`direct-endpoint`/`relay`; ports alone are metadata; `INetplayGame` needs `DiscoverHostAsync` + `LaunchJoinAsync`. Verified: Valheim direct `2456` game + `2457` query (script suggests 2456–2458; crossplay relay needs no inbound); R.E.P.O. is Photon Cloud with no fixed ports. `IServerBrowser` waits for a typed query primitive.
- **`launch.direct` / `direct-script` / `loader`**: runtime owns executable discovery, cwd, env, script/launcher and argv; pack supplies only reviewed `launch.script`/`loader.launcher`. Valheim direct-script uses BepInEx script when loader installed else vanilla; Northstar `loader` runs declared launcher with arguments unchanged, falling back to platform game exe without loader. Direct modes `SupervisesProcess=true`; handoff `false`.

## Runtime module `recipes`

Identity: module id `recipes`, manifest `kind: extension`, `distribution: registry`, `minHostApi: 5`; one package carries runtime, family libraries, official packs and signed pack index; never `kind: game`; one extension registry entry.

Registration sequence: verify `packs/index.json` signature/digest and every pack digest; strict-parse each pack (unknown fields/family/primitives/schema refused); validate unique ids/versions and compiled-module conflicts; resolve primitives/minRuntime; build per-pack status (or one provider with per-pack catch) and register `IGameStatusProvider`; register `IShareGame` for local-content packs; later `INetplayGame`; generic operations/dynamic command source; `recipes.packs` doctor probe validates catalog/index/effects/count without scanning disk.

- Failure isolation: malformed pack => diagnostic card/`packs validate` error; one pack MUST NOT throw out of the provider; id/version conflicts with compiled modules refused; no pack shadows another or a compiled module. v1 reload requires restart.
- Status: each local-content pack contributes one `LauncherInstanceView` with id `install` (`ContentInstanceIds.Single`), game id `eco:<id>`, pack display name; no card without local content (`rl recipe catalog` still lists). Installed reflects Steam install; ready requires Steam+game+loader. Facts include pack/family/version, Steam app/install/evidence, loader state/version, active profile, enabled/total packages, running state, capabilities, next command, validation diagnostics, `source=recipe`, `kind=recipe`, `launchModes`, `loaderIntegrity`. `SelectedSubject` = `GameSubjectRef("recipe:profile", active, active)`. `SupervisesProcess` true only for direct/direct-script; Steam handoff sets `ExternalStores=steam` and `OwningStore=steam`. No network in status. Same object implements `IDiagnostics` and `IGameVerify`.
- Presentation: generic fetch page, display name/facts/one next command; signed 32×32 RGBA logo base64 inside pack (digest covered), cached under `pack-art/<id>-<sha256>.png`; no pack path or remote URL.
- Diagnostics: `rl recipe packs validate` (side-effect-free), `rl recipe packs list`, `recipes.packs` doctor probe (catalog errors, untrusted index, zero packs, disabled effects; no per-pack disk scan). Per-instance diagnostics read one family loader log (`BepInEx/LogOutput.log` or `MelonLoader/Latest.log`), bounded tail, redacted, codes `recipe.loader-log-error/warning/missing/unreadable`; absent loader => `recipe.loader-not-installed` plus exact install command. `rl recipe loader verify` is read-only (Steam install, loader Missing/Tampered/Extra, active profile and all package file hashes, `ChecksKind=files`); consented repair re-installs missing/tampered loader and rewrites only affected exact package versions through confined writer, then re-verifies. Stable codes include `PACK_INDEX_INVALID`, `PACK_SIGNATURE_INVALID`, `PACK_REVOKED`, `PACK_UNKNOWN_SCHEMA/FAMILY/PRIMITIVE`, `PACK_RUNTIME_TOO_OLD`, `PACK_INVALID_FIELD`, `PACK_ID_CONFLICT`, `PACK_DUPLICATE`, `PACK_LOADER_DIGEST`, `PACK_PACKAGE_IDENTITY`, `PACK_PATH_ESCAPE`, `PACK_ISOLATED_FAILURE`, plus `RECIPE_LOADER_REQUIREMENT` and resolver codes; every failure names pack id, code and one next command.

## Commands and consent

Implemented `rl recipe ...` surface (one dynamic command source; adding a pack adds no command class):

```text
rl recipe packs list|validate|generations
rl recipe packs check SOURCE [--allow-network]
rl recipe packs update SOURCE [--allow-network] --allow-write --yes
rl recipe packs rollback [GENERATION] --allow-write --yes
rl recipe catalog [QUERY] [--support pack|curated|catalog]
rl recipe status [PACK]
rl recipe loader install|remove|verify PACK ...
rl recipe mods list|search|plan|install|outdated|update|remove|enable|disable|order PACK ...
rl recipe profiles list|create|use|delete|export|import PACK ...
rl recipe play PACK [--allow-launch] [--args ...]
```

`rl recipe catalog` lists every known Thunderstore game (412 at pinned revision) including unsupported reason; filter is substring over id/name; `--support` narrows tier. Every mutation keeps fixed effects, shows resolved package identity, loader version/digest, target paths and provenance, and preserves enabled state on update (refusing downgrades; deleting only hash-owned stale files). `mods enable/disable` use profile toggle with explicit `--force`; profile export/import validate paths/ownership/links; profile commands need effects gate and `IsEffectfulSupported`. `RL_RECIPE_EFFECTS=0` is a read-only opt-out. Packs cannot add/default consent flags. Effects flags: `--allow-network`, `--allow-write`, `--allow-launch`, `--yes`.

Optional dynamic bridge (Rook, not Respect): host-neutral `IDynamicCommandSource` in `Re.Contracts.Commands` returning `DynamicCommand` declarations/executors/completions; registered as an optional service through `ModuleServices` (preferred; no module-contract bump), cleared on generation unload. Admission: route starts with `source.Id`; never mounts under/shadow a compiled root or sets `Replace`; duplicate ids first-wins with diagnostic; invalid descriptors dropped per command; namespaced completion names; handlers via `ICommandHandlerResolver`; `rl commands --json` includes dynamic commands; isolated execution uses existing target (not a sandbox).

## Packaging, signing, trust

- Embedded official package carries `packs/index.json`, `packs/<id>.json` and `modules/Re.Module.Thunderstore/catalog/games.json`. Index lists `id`/`version`/`sha256` per pack (max 1024), written only by `scripts/build-pack-index.py`; gate refuses stale index. Generator produces generated packs; `catalog/overrides.json` lists curated packs and is never rewritten. Module signature covers index, packs and catalog. v2 suffices only for read-only/status; effectful needs v3+ full manifest coverage or equivalent index anchored outside module (v4 adds dependency graph, v5 platforms; ordinal file set). Registry pins archive SHA-256; installer verifies digest/signature/revocation/dependencies then transactionally installs.
- External feed: `scripts/package-pack-feed.sh --tag <tag>` derives public key from `RL_MODULE_SIGNING_KEY`, refuses any key whose normalized fingerprint differs from module anchor `4d441e2f5f99e67aac00bc0c2cc6d7c5573899c7ac80a1c6434cac9a93ee5dca`, runs `publish-pack-feed.py`, verifies `index.sig` and every indexed digest, writes `artifacts/recipe-packs-<tag>.tar.gz` + `.sha256`. Publisher writes exact `index.json`, detached `index.sig` and one `<pack>.json` per entry; refuses `storageKey != id` and unrelated files in output (`--force` only prior feed files; `--unsigned` local fixtures only). Launcher admits external packs only through configured module keys and exact `index.sig`; duplicate id replaced only by trusted strictly greater semver; equal/older/untrusted/storage-conflict diagnosed and embedded stays. Immutable generation store `<data>/recipe-packs/generations/<index-sha256>/` selected by `feed.json`; update/rollback/reinstall re-verify signature/revocation; update that downgrades or removes an external pack is refused; activation restart-scoped; flat legacy feed ignored; old generations not auto-pruned; malformed/missing active state => doctor report and embedded-only fallback.
- Loader packages: exact owner/name/version/sha256; curated allowlist derived from upstream `modloaderPackages`/`autolistPackageIds` and reviewed; no `latest` auto-update; Thunderstore has no publisher checksum so signed pack supplies digest; `LoaderState` Missing/Tampered/Extra; consented repair handles missing/tampered only.
- Mod packages: no auto-install list in v1; explicit installs show identity/version/source/dependency closure and require network/write consent; curated bundles later must pin archive SHA-256; downloads enforce HTTPS/origin/redirect/size/identity/digest; lifecycle `mods list/search/plan/install/outdated/update/remove/enable/disable`; `mods update` preserves enabled set, atomic profile write, removes only owned stale hashes, refuses lower `latest`; `mods search/plan/outdated` read-only apart from network consent; `mods plan` returns rows/files/rule/type/installer metadata/unresolved choice groups without writing. Card implements `IContentGame`, `IContentEdit`, `IContentApply`, `IContentUpdate` over active profile; `rl content ...`/`rl updates ...` share resolver/journaled writer, install newly required deps in same transaction, check exact versions/loader requirements before writing; edit order only when family declares `SupportsLoadOrder` else `content.edit-unsupported`; one `install` instance per pack so multi-pack commands need `--game`. `IBackupGame` covers local launcher layout only (never Steam-owned files); `ICaptureSource` declares existing Steam `userdata/<account>/760/remote/<appid>/screenshots`; `ISaveGame`/`INetplayGame` deliberately absent without verified save root/endpoint.
- Revocation: signed snapshot checked before loading effectful packs and before install/update/rollback; entries for module, pack id/version, loader package and curated digests; pinned/effectful fails closed if missing/stale; revocation limits future exposure, never undoes executed code.
- Local/user packs not v1; future display/selection presets or separately signed packs with no effect fields; unsigned local packs never install/launch/write outside display cache.
- Profile sharing: one `IShareGame` per pack; targets `<pack>/<profile>` and bare active; payload `recipes/profile-v1` with pack/profile/package identity/version/enabled; manifests use provider `thunderstore`, project `<namespace>/<name>`, file id/version, kind `Mod`; sources `thunderstore.io`/`ccdn`/`gcdn`; no mod bytes. `IncludeUserFiles` captures bounded hash-verified config attachments (1 MiB/file, 8 MiB total); no executable/loader core/control doc. `PreviewAsync` validates/resolves/compares versions (Add/Update/Keep)/reports conflicts+steps+bytes without writing; `ApplyAsync` requires consents, creates/selects target profile, applies exact pins and selected config under config root, activates profile; `FingerprintAsync` hashes canonical profile doc or null; refusals are `ShareException`/`ShareCodes`, no arbitrary paths.

## Security model

Assets: game install/executables, profiles/manifests, saves/worlds/configs, network/process authority, trust keys/revocation, attention. Boundaries: pack->runtime; runtime->kernel; kernel->OS; publisher->signature; registry/Thunderstore->download; profile->adapter; user->consent.

Required controls: strict pack schema before effects; runtime-computed paths from closed primitives; all downloads via source primitive exact origins/HTTPS/redirect policy/caps/identity/digests; all archives via `Re.GameKit` safe extraction with limits, no symlinks/hardlinks/devices, no system `tar`, case-collision checks, staging+transaction; loader exact allowlist/digest never overwrites game exe/script; profile/mod writes through `PathSafety`/kernel seals; share attachments config-only with consent/seals; launch synthesized by primitives/store with tokenized argv, no shell, fixed env allowlist + provider launch vars, denying `LD_PRELOAD`, `DYLD_INSERT_LIBRARIES`, `PATH`, `BASH_ENV`, `PYTHONPATH`, etc.; explicit consent flags; `execution: isolated` is not a sandbox; never reuse `LibraryInstaller` execute/wine/runner/env semantics.

| Threat | Control |
|---|---|
| Malicious pack selects code | Signed packs; loader allowlist/digest; curated digests; consent |
| Loader zip overwrites game exe/script | Exact allowlist/digest; reject unknown entries |
| Thunderstore redirect/metadata substitution | Exact origins/HTTPS/manual redirects/size/identity/digest |
| Path traversal/symlink escape | Runtime paths, `PathSafety`/`LocalRealm`, staging, no-follow |
| Sealed saves modified | Kernel seals on every write |
| Share writes DLL | Config-only allowlist; no executable/core/control doc |
| Manifest/recipe tamper | v3+/signed pack index; ordinal file set |
| Revoked pack loads | Revocation at load, fail closed |
| One bad pack hides family / duplicate shadowing | Per-pack isolation+diagnostic card / composition conflict refusal |

## Current gaps and status

- Closed: exact loader allowlist/digest/staged commit; Thunderstore manual redirects/origins/caps/identity/hash; config-only share; signature v3+ ordinal file set (v4 dependency graph, v5 platforms); revocation checked before module/pack admission; confined file/profile writes with handle-relative no-follow primitives on Linux/macOS/Windows (Windows adversarial CI remains open per PR-2); compiled install mapping; per-pack isolation; compiled-module collision refusal; dynamic command bridge; signed pack art; generator/snapshot/pins/check; allowlist removal; import validation; migration fixture preserving `repo`/`valheim`; platform content/update/adapters; Steam capture roots; signed feed generations/check/update/rollback.
- Partially closed: additional loader families (classic MelonLoader, UMM, Northstar, GDWeave, Shimloader descriptors/rules and curated pins shipped; Northstar uses `MergeProfileContent`, copying owned files over game content and preserving loader built-ins).
- Deferred: typed netplay primitive/server browser (needs 3-game evidence); verified save root (no invented adapter); data-only signed pack kind (feed generations are signed data, not a package kind); live registry generation reload still needs daemon swap/restart; launcher-side feed/revocation distribution and scheduled drift review are release operations (PR-3); production signing/custody gaps live in [production-roadmap.md](production-roadmap.md).
- Family boundaries the catalog reports instead of guessing: missing reviewed pack/pin (`loader`, `install-rules`, `loader-version`), custom layout (`loader-layout`), non-Steam (`store`), missing exe/data facts (`facts`), unresolvable loader package (`loader-package`), unlisted community (`unlisted`), compiled-module ownership (`compiled-module`), instance model (`instances`).

## Testing and acceptance

- Unit/schema: unknown schema/family/primitive/field refused; id/version/token grammar, duplicates, aliases; storage tokens, executable basenames/process names; closed launch modes; share payload/netplay null; required primitives/minRuntime; index digest/tamper/unlisted/case-variant; install rule priority, choice-required then answered plans, unsafe/duplicate paths refused, legacy fallback; profile schema 1 normalization, complete load order, stale order reconciliation, atomic activation file.
- Security: loader zip with game exe/script/unknown file, digest mismatch, no partial install; Thunderstore redirect/foreign host/HTTP/file URI/size/identity/digest; path traversal/absolute/UNC/`~`/env/NUL/reserved names/case collision/symlink; sealed writes refused; share config-only; launch cannot be influenced by pack argv/env/runner and dangerous env rejected; revoked pack/loader refused at every gate with stale fail-closed; malformed pack isolation and duplicate refusal.
- Differential: R.E.P.O. and Valheim against recorded compiled behaviour (status, loader, mods, profiles, launch; share fixture; no netplay); file trees/JSON/diagnostics/next commands compared from migration fixture.
- Integration: host composition, command tree, `--json`/help/completion/GUI catalog, pack doctor probe, offline bundled start, signed index, no network in status, bad pack diagnostic card, custom non-BepInEx provider through real package service, platform path/case/link tests.
- Acceptance: no game name in `rook/`, `rook-core/`, `Re.Module.Sdk` or runtime source; R.E.P.O./Valheim parity; third BepInEx+Thunderstore game added with data only; security gate passes with no path/host/execute escape; official packs signed and feed update/rollback/revocation documented; `rl recipe ...` complete and `rl <id>` optional.

## Upstream mapping and references

| Ecosystem field | Pack field | Note |
|---|---|---|
| `label` / `meta.displayName` | `upstream.label` / `displayName` | slug / display only |
| `distributions[]` | `game.stores` | v1 Steam only |
| `r2modman[].steamFolderName` | install discovery | Steam install; folder name as evidence |
| `r2modman[].dataFolderName` / `exeNames` | `game.userDataFolder` / `game.executables` | evidence / basenames validated under root |
| `r2modman[].packageLoader` | `family` + `loader.primitive` | `bepinex` -> `bepinex-thunderstore/v1` |
| `r2modman[].packageIndex` | `source.community` | slug, not URL |
| `r2modman[].internalFolderName` | `upstream.internalFolderName` | reference only; `storageKey` chosen for migration |
| `r2modman[].settingsIdentifier` | internal | not user data |
| `autolistPackageIds` / `modloaderPackages` | loader candidate/registry | curated allowlist + digest |
| `installRules` | compiled primitive | design source, not pack data |
| categories/sections/assets | not consumed | presentation/release metadata |

Primary sources: Thunderstore ecosystem schema (<https://github.com/thunderstore-io/ecosystem-schema>, live `https://thunderstore.io/api/experimental/schema/dev/latest/`); r2modmanPlus (<https://github.com/ebkr/r2modmanPlus>); Gale (<https://github.com/Kesomannen/Gale>); Respect.CommandLine (<https://github.com/Hoxiee/Respect.CommandLine>). Rook code anchors: `rook/src/Re.Module.Contracts/{Product/GameStatus.cs,ModuleContracts.cs,NetplayContracts.cs,Product/SharingContracts.cs}`, `rook/src/Re.Modules/{ModuleManifest.cs,LauncherModuleLoader.cs}`, `rook/src/Re.Host/{PluginBuilder.cs,CommandDispatcher.cs}`, `rook/src/Re.Cli/{ReCliApplication.cs,RespectAdapter.cs}`, and recorded compiled-behaviour fixtures (not live per-game modules).

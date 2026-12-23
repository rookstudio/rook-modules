# Rook Modules

Status: active development · Owner: rook-modules · Read next: [Module surfaces](https://github.com/rookstudio/rook/blob/main/docs/module-surfaces.md)

Official non-game modules for Rook: shared account providers, Steam surface, library, netplay, Discord Rich Presence, loader/provider backends and game packs.

> **Project status: active development.** Early-stage; the module host contract is stabilizing and external module development is experimental. Read [`rook/STATUS.md`](https://github.com/rookstudio/rook/blob/main/STATUS.md) and the [support matrix](https://github.com/rookstudio/rook/blob/main/docs/support-matrix.md) before relying on compatibility claims.

## Modules

| Module | Distribution | Purpose |
|---|---|---|
| `accounts.microsoft`, `accounts.elyby` | optional registry | Microsoft/Xbox and Ely.by device-code sign-in. |
| `steam` | optional registry (`Steam games` child) | List, inspect, install and launch installed Steam apps through Steam; Workshop list/verify/download; reads `appmanifest_*.acf` transfer counters, `InstalledDepots`/`SharedDepots` as local facts only. |
| `proton` | bundled on Linux | Compatibility manager: pinned GE-Proton, Proton-CachyOS (stable/preview), DW-Proton, Proton-Wineland, Proton-EM, Proton-RTSP, Luxtorpeda catalog; managed Wine-GE/Proton-GE runners; DXVK/VKD3D components; prefixes; Steam `CompatToolMapping`/`LaunchOptions` editing with Steam closed, backup and read-back. |
| `netplay` | optional registry | Host/join TCP/UDP ports through iroh: foreground/background sidecar, admission, reconnect, custom/signed relay directory and revocations, `RLPARTY1` invite, live stats. |
| `discord` | optional registry | Publish the platform play session to Discord Rich Presence via local IPC; no OAuth, friend graph or Social SDK. |
| `loaders` | optional registry | First-party loader-family providers (BepInEx 5/6, recursive/classic MelonLoader, UMM, Northstar, GDWeave, Shimloader) supplying compiled install rules, profile shapes, mod types and activation writers. |
| `thunderstore` | optional registry | Thunderstore package source: catalog, search, exact resolution, verified archives behind `PackageSourceRegistry`. |
| `recipes` | optional registry | Data-driven game packs (333 embedded: 314 generated + 19 curated; 412-game catalog); see [docs/game-packs.md](docs/game-packs.md). |
| `dev` | developer-only | Static inspect/diff/compat/verify/audit/test/bench, scenario, watch, fixture, registry authoring; see [README](modules/Re.Module.Dev/README.md). Never in normal catalog, root index, release bundle or official-addons allowlist. |
| `library` | bundled | Unified game library read model, favorites/hidden/categories/tags/notes/artwork overlay, launch routing. |
| `library.local` | bundled | Local launch recipes, native scan (`desktop`, `start-menu`, `applications`, `executables`), profiles, platform launch/ledger. |
| `library.import` | optional registry | Read-only import from Steam, GOG, Epic everywhere; Lutris, Heroic, Bottles, RetroArch on Linux. Rook export imports everywhere. |
| `library.install` | optional registry | Typed checksum-verified installer recipes (JSON/small YAML), journal, verify, repair, uninstall. |
| `library.metadata` | optional registry | Artwork cache and online metadata providers (Steam, IGDB, SteamGridDB). |

`accounts.hytale` and `accounts.ss14` are host-trusted components inside the `hytale` and `ss14` game packages in `rook-games`, not modules here. The library behavior seams are typed broker points: `library.local` owns `library/compatibility@1`; `library.metadata` owns `library/metadata@1`; `library.import` owns `library/import@1`. All library modules share runtime `src/Re.Module.Library.Runtime` (runner expansion, argv/path parsing, status views, YAML subset, archive helpers, overlay repository and merge policy); each package carries its own copy for standalone resolution and the loader shares one module-owned copy per generation.

`library`, `library.local` and Linux-only `proton` ship with the base launcher and are not registry packages (their old entries are retired). All other modules above install from the signed central index:

```bash
rl module registry install accounts.microsoft
rl module registry install steam
rl module registry install library.import       # depends on library.local via after[]
rl module registry install discord
rl module registry install recipes
rl module registry install netplay
```

Installing an optional library provider without bundled `library.local` is refused by the loader. `library.local` works without optional providers: system Wine/Proton or explicit `--runner` remains the fallback.

## Design docs

- [Game packs](docs/game-packs.md) — pack schema, primitives, runtime, commands, trust and gaps.
- [Loader providers](docs/loader-provider.md) — compiled provider contract, install rules, profile schema 2.
- [Production readiness](docs/production-roadmap.md) — signing state, remaining gaps and release work.
- [Dev tools](modules/Re.Module.Dev/README.md) and [Recipes module](modules/Re.Module.Recipes/README.md).

## Recipes / game packs

`recipes` is a single extension selecting fixed compiled primitives from `loaders` and `thunderstore`; packs carry no scripts, paths, hosts or install rules. Effectful loader/profile/mod/play writes are enabled only when the signed embedded `packs/index.json` matches every pack's id, version and SHA-256 (covered by the module signature); `RL_RECIPE_EFFECTS=0` is a read-only opt-out. Separately shipped packs require a signed feed index, revocation admission and `storageKey == id`. A curated pack may carry signed 32×32 PNG art; reviewed sprites under `catalog/art/<pack-id>.png` replace the deterministic identicon. A scheduled upstream-drift workflow refreshes the generator and opens an issue on drift. See [Recipes README](modules/Re.Module.Recipes/README.md) and [game-packs.md](docs/game-packs.md).

## Discord

`discord` publishes the active play session (or a neutral launcher activity) through Discord's local IPC pipe; the daemon is the publisher and disabling clears the activity. `rl discord join --enable` publishes a live netplay `RLPARTY1` invite as a join secret; incoming joins are stored until explicit `rl discord join --yes` and never auto-join. Deployment overrides: `RL_DISCORD_CLIENT_ID`, `RL_DISCORD_ENABLED`, `RL_DISCORD_JOIN`. Commands: `rl discord enable|disable|status|join [--enable] [--yes]`.

## Netplay

`rl party host|join|status|approve|deny|kick|leave` wraps the signed `net/rook-net` / `net/rook-net.exe` sidecars. Direct commands accept `--game`, `--admission`, `--background`, `--relay`, `--udp-port`, `--launch`, `--no-reconnect`, `--control-token`, `--yes`. `--background` starts a durable sidecar and returns once ready; `leave` stops it by process-session id and removes the record. `--admission` requires a control token from `--control-token` or `ROOK_NET_CONTROL_TOKEN` and holds new peers as `pending`; approve/deny/kick decide them.

Reconnect retries the same endpoint with exponential backoff (1,2,4,8,16,30 s), auto-admits an already-approved endpoint and stops on `NO`, ten minutes or TTL; `--no-reconnect` disables it. UDP is carried as framed flows beside TCP.

Relay selection order: explicit `--relay` (comma list), `ROOK_NET_RELAY`, signed community directory (local file before registry URL), invite hints, then iroh public relays. `ROOK_NET_RELAY_TOKEN` authenticates private relays.

Community directory: `ROOK_NET_RELAY_DIRECTORY=<file>` and `ROOK_NET_RELAY_DIRECTORY_KEY=<pem|inline>` (default embedded official registry key); URL form uses `ROOK_NET_RELAY_DIRECTORY_URL` (absolute credential-free http(s), 10 s timeout, 64 KiB cap, safe redirects, verified bytes only). Cache `ROOK_NET_RELAY_DIRECTORY_CACHE` or `<cache>/rook/netplay/relays.json`; failures refuse with `netplay.relay-directory` and never fall back to invite hints. JSON kind `rook-relay-directory`, schema 1, `issuedAt`/`expiresAt` in UTC `O` format, ≤16 relays, ES256 over canonical lines `rook-relay-directory`, `schemaVersion=1`, `issuedAt=`, `expiresAt=`, then `relay=`, `region=`, `contact=` per relay. Unsigned files refused unless `ROOK_NET_ALLOW_UNSIGNED_RELAY_DIRECTORY=1` (local dev).

Revocations: `ROOK_NET_RELAY_REVOCATIONS` (local wins), `ROOK_NET_RELAY_REVOCATIONS_URL` (or sibling `relay-revocations.json` derived from the directory URL), `ROOK_NET_RELAY_REVOCATIONS_KEY` (never reuses directory key), cache `ROOK_NET_RELAY_REVOCATIONS_CACHE` or `<cache>/rook/netplay/relay-revocations.json` for 15 minutes. JSON kind `rook-relay-revocations`, schema 1, `revoked` array (≤64 absolute credential-free http(s) URLs ≤512 chars, unique), UTC `O` timestamps with seven fractional digits; canonical lines `rook-relay-revocations`, `schemaVersion=1`, `issuedAt=`, `expiresAt=`, then `revoked=` per URL. Unsigned always refused. Exact URL match drops a relay before measurement; unusable revocation source refuses with `netplay.relay-revocations` (never silently keeps revoked relays); if all entries are revoked, resolution falls through to invite hints.

Before sidecar start the launcher probes relay hosts (HTTPS 443, HTTP 80 or explicit port, 400 ms TCP connect), orders reachable by latency then unreachable in file order, and deduplicates; this is a hint, not live proof. `party status` exposes sampled `path`, `rttMs`, bytes, `lostPackets`, `connections`, `relay`, `telemetryAt`, `connectionState`, `reconnects` and `peers` (`id`, `state`, `connected`), durably sampled every five seconds. Build sidecars with `scripts/build-net.sh` and `cargo xwin build --release --locked --manifest-path net/Cargo.toml --target x86_64-pc-windows-msvc`; packaging rejects a missing sidecar unless `RL_NET_ALLOW_LINUX_ONLY=1`.

## Library and Proton

`library.local` stores launch recipes/metadata (no downloads): `rl library add|scan|prefix|profile|list|status|play|set|remove|running|sessions|stop|show|organize|export|import`. Scans preview without writes; `--yes` commits. Sources: `desktop` (freedesktop Game entries, strips `%f`/`%u`), `start-menu` (Windows `.lnk`, no shell), `applications` (macOS `/Applications`, `.app` launches via `open -W -a`), `executables --root`; recursive depth default 2/max 8, never follows reparse points or walks disks. Each game supports year/developer/publisher/platform/genres/description/categories/tags/notes/favorite/hidden and artwork paths; profiles add args/env/runners; `--runner-kind native|wine|proton|emulator|custom` with Proton Linux-only, Wine Linux/macOS. `--background` launches detached; `stop` refuses a terminal-supervised process. The unified list overlays a durable snapshot with seven-day stale grace; `play` refuses stale rows.

`proton` (Linux) owns managed runners and components: `rl proton list|catalog|catalog refresh|install|update|remove|games|use|default|reset|options`; `rl library runner|component|prefix` commands. Pinned catalogs are checksum-verified; custom installs require `--url` + `--sha512`/`--sha256`; no unsigned live provider fetch. Managed roots: `RL_RUNNERS_ROOT`/`RL_RUNNERS_CACHE`/`RL_RUNNERS_CATALOG`, `RL_COMPONENTS_ROOT`/`RL_COMPONENTS_CACHE`/`RL_COMPONENTS_CATALOG`. Components (`dxvk`: d3d8/9/10core/11 + dxgi; `vkd3d`: d3d12 + d3d12core) apply only to initialized prefixes, back up under `<prefix>/.rook/`, set `n,b` overrides and revert only Rook-set values. `rl library prefix init|winetricks|winecfg|regedit`; prefixes must be initialized; `RL_WINETRICKS` overrides the tool; verbs/registry files are process args, never a shell. `cat/refresh` requires matching SHA-512 pin; `catalog reset` restores embedded supply; `cache clean` deletes archives only. Steam mappings edit `config.vdf`/`localconfig.vdf` only while Steam is closed, keep `config.vdf.rook-backup`, verify after atomic replace; `--options` replaces raw string and `--set`/`--unset` preserve unrelated tokens.

Optional library providers: `import` reads Lutris (`pga.db`/YAML), Steam shortcuts, Steam apps, Heroic, GOG, Epic, Bottles, RetroArch; override roots `RL_HEROIC_CONFIG`, `RL_GOG_ROOT`, `RL_EPIC_MANIFESTS`, `RL_BOTTLES_ROOT`, `RL_RETROARCH_CONFIG`; Rook export/import is additive. `install` runs JSON/small-YAML typed recipes (`download`, `extract`, `copy`, `move`, `chmodx`, `execute`, `write_file`, `write_json`, `wine`) with journals, ownership manifests, verify/repair/uninstall; env `RL_LIBRARY_ROOT`, `RL_INSTALLER_CACHE`. `metadata` caches artwork under `$XDG_DATA_HOME/rook/library/artwork` (`RL_LIBRARY_ARTWORK`) and resolves `steam`/`igdb`/`steamgriddb` in order (`auto` prefers Steam, then IGDB via `RL_IGDB_CLIENT_ID`/`RL_IGDB_CLIENT_SECRET`, then SteamGridDB via `RL_STEAMGRIDDB_API_KEY`); fetched/manual values always beat chain values; `--yes` required for writes/network fetches.

## Steam

`rl steam list [--all]|status <app>|workshop <app> [--verify]|workshop download <app> <ids> --allow-launch [--verify]|play <app> --allow-launch|install <app> --allow-launch|doctor`. Cards use stable id `steam:<appid>`, read only local Steam manifests/artwork (no fetching), show depots/DLC and transfer counters as local evidence, and never claim entitlements. `play`/`install` preview until `--allow-launch`; `install` opens `steam://install/<appid>`; argument-free `play` uses `steam://run/<appid>`, explicit args use Steam's launch front end. Workshop list reads `appworkshop_<appid>.acf`; `--verify` is a size check only; downloads use Steam's undocumented `+workshop_download_item` (`--force` re-requests), not a subscription or auto-update.

## Build and release

Expects sibling `../rook`, `../rook-core` and `../libs/ReLib`; override `RookRoot`, `CoreRoot`, `ReLibAuthMicrosoftRoot`, `ReLibAuthElyByRoot`.

```bash
./gate.sh
./scripts/build-net.sh --locked
cargo xwin build --release --locked --manifest-path net/Cargo.toml --target x86_64-pc-windows-msvc
./scripts/package-module.sh
RL_RELEASE_SIGNING=1 RL_MODULE_SIGNING_KEY=/path/to/module-key.pem \
  ./scripts/package-pack-feed.sh --tag modules-v1.2.3
./scripts/build-registry.py --dir registries/accounts --name 'Rook account providers'
./scripts/build-registry.py --dir registries/steam --name 'Rook Steam games'
./scripts/build-registry.py --dir registries/library --name 'Rook local game library'
./scripts/build-registry.py --dir registries/netplay --name 'Rook netplay'
```

Archives land in `artifacts/modules/`; registries in `registries/<name>/registry.json` (publish with `packages/`). `package-module.sh` and `sign-registry.sh` skip disabled developer sources; `scripts/build-dev-registry.sh --out /tmp/rook-dev-registry` emits an explicit standalone feed and never writes into `registries/`. Setting `RL_MODULE_SIGNING_KEY` signs manifests/registries (unsigned accepted only under permissive trust; pinned refuses). Official module keys are refused outside CI unless `RL_RELEASE_SIGNING=1`; release jobs use protected `production`.

Every module builds against host contract 5 (`ModuleContract.Version = 5`, `"minHostApi": 5`; package `0.1.0-pre`, assembly `5.0.0.0`). Older-contract PE references are refused at admission. Verify local artifacts with `rl module verify artifacts/modules/<id>-<version>.tar.gz` and `rl module registry verify --registry registries/<name>/registry.json`. `Modules` CI builds/tests/packages on push; `modules-v*` tags run signed release with `MODULE_SIGNING_KEY` in `production`. The central index is published separately from `rook-registry`. Dev feed lifecycle is in [Dev README](modules/Re.Module.Dev/README.md).

## License

[MPL-2.0](LICENSE) for modules and libraries, CC-BY-4.0 for documentation. See [LICENSING.md](LICENSING.md).

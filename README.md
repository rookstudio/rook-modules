# Rook Modules

Official non-game modules for Rook, published independently from the base launcher.

> **Project status: active development.** Rook is early-stage and the module host contract is
> stabilizing. External module development is experimental and not a supported workflow at this
> stage. Read [`rook/STATUS.md`](https://github.com/rookstudio/rook/blob/main/STATUS.md) and the
> [support matrix](https://github.com/rookstudio/rook/blob/main/docs/support-matrix.md) before
> relying on a compatibility or support claim.

This repository currently owns the account providers, the generic Steam surface, the local game
library, netplay and optional Discord Rich Presence:

- `accounts.microsoft` — Microsoft/Xbox device-code sign-in.
- `accounts.elyby` — Ely.by device-code sign-in for the launcher account broker.
- `steam` — list, inspect, install and launch any installed Steam app through Steam's own client.
- `netplay` — host or join declared TCP/UDP game ports through an iroh tunnel, with foreground or
  daemon-owned sessions, custom relays, a signed community relay directory from a local file
  or a registry URL with signed revocations, a `RLPARTY1`
  invite, optional per-guest admission, guest reconnect and live connection stats.
- `discord` — publish the current platform play session to Discord Rich Presence through the
  local IPC pipe; optional, game-neutral and independent of Discord login or the Social SDK.
- `recipes` — data-driven game packs for closed families of similar games (BepInEx +
  Thunderstore first). One extension loads signed packs and contributes live cards and
  `rl recipe ...` commands. The generated supply covers every Thunderstore game the family can
  install (314 generated packs plus curated R.E.P.O. and Valheim, 316 total) and lists all 412
  games with their support reason; `scripts/ecosystem-refresh.sh` refreshes it from the pinned
  schema and `gate.sh` rejects a hand-edited or stale supply. Effectful operations are enabled only
  for a signed module whose embedded pack digest index matches every pack; `RL_RECIPE_EFFECTS=0`
  is a read-only opt-out. The design and gap register are in
  [docs/game-packs.md](docs/game-packs.md).
- `library` — a local game library with catalogue metadata, categories, multiple launch profiles,
  recipes for native games, Wine/Proton prefixes, emulator frontends and wrapper commands, plus
  read-only imports from Lutris, Steam, Heroic, GOG, Bottles and RetroArch and a managed artwork
  cache. One home-screen card is added per entry.

All are `optional` registry entries; the base launcher does not bundle them. Ely.by is an
independent identity provider, not a game or a piracy shortcut, so it lives beside Microsoft in
the official account-provider set. The Steam and local-library modules are generic: they take an
app id or a local recipe and never name a game in the launcher. The module architecture is public,
but external module development is experimental at this stage; third-party providers may ship from
their own repositories without a compatibility or official-registry guarantee.

## Design notes

- [Game packs](docs/game-packs.md) — data-driven support for closed families of similar games
  (BepInEx + Thunderstore first), with the shared-library, runtime, trust and migration plan.
- [Production readiness](docs/production-roadmap.md) — current signing state, gaps and the
  effectful-v1/release roadmap.

The central registry index is published from the `registry` branch of
[rook-registry](https://github.com/rookstudio/rook-registry) and signed with the embedded official
key. The account providers can be installed from the default source:

```bash
rl module registry install accounts.microsoft
rl module registry install accounts.elyby
```

The Steam module is published in the central index under the `Steam games` child registry:

```bash
rl module registry install steam
```

The local library is published under the `Local game library` child registry:

```bash
rl module registry install library
```

The game-pack runtime is published as the signed `recipes` registry entry:

```bash
rl module registry install recipes
rl recipe packs list
rl recipe catalog valheim
rl recipe status repo
```

A local build can be installed from `artifacts/modules/recipes-1.1.0.tar.gz` after signing it.
`RL_REQUIRE_SIGNED_MODULES=1 scripts/package-module.sh recipes` refuses to produce a release archive
without `RL_MODULE_SIGNING_KEY`. Effectful loader/profile/mod/play commands are enabled for the
embedded official packs only when the signed digest index matches every pack; `RL_RECIPE_EFFECTS=0`
is an explicit read-only opt-out. Separately shipped packs still need a signed index and revocation
admission. Valheim and R.E.P.O. share the same recipe runtime; either can launch directly or through
Steam handoff when its pack declares the mode.

The `discord` module publishes the active game from the platform play ledger. It ships with Rook's
public Discord application id and needs the launcher daemon; pass an id only to use another Discord
application. The signed central index publishes the entry:

```bash
rl module registry install discord
rl discord enable                       # built-in Rook application id
rl discord join --enable                # publish a live netplay invite
rl discord status
rl discord join                         # show a pending invite
rl discord join --yes                   # join after explicit consent
rl discord disable
```

A development build can install the staged archive directly; it is unsigned until the release key
runs:

```bash
rl module install ./rook-modules/registries/discord/packages/discord-1.0.0.tar.gz --replace
```

The module speaks Discord's local IPC directly. It sets `details`/`state`/`start` from the current
session and publishes a neutral launcher activity when no game is running; disabling the module
clears the activity. With `rl discord join --enable`, a live netplay host's `RLPARTY1` invite is
published as the activity's join secret. Discord can deliver a join event, but Rook stores it and
waits for `rl discord join --yes`; it never auto-joins. The module requests no OAuth scopes, uses no
friend graph and does not use the Social SDK. The daemon is the publisher, so a one-shot CLI does
not need to stay alive. `RL_DISCORD_CLIENT_ID`, `RL_DISCORD_ENABLED` and `RL_DISCORD_JOIN` are
deployment overrides; explicit `rl discord enable`/`rl discord join --enable` opt-ins are stored in
the product store.

The netplay provider's source entry and package are staged in `rook-registry` and included in the
signed official index. The Windows sidecar is cross-built and exercised by native Windows CI; a
native Windows game-client run remains open. Install it with:

```bash
rl party host --game minecraft --yes                         # discovers the LAN world
rl party host --game minecraft --admission --yes             # approve each guest
rl party host 7777 --udp-port 7777 --yes --background        # daemon owns the session
rl party host --game minecraft --relay https://relay.example --yes
rl party join RLPARTY1:... --launch --yes                    # starts the selected instance
rl party join RLPARTY1:... --udp-local-port 0 --yes --background
rl party join RLPARTY1:... --no-reconnect --yes              # one attempt only
rl party join RLPARTY1:... --relay https://relay.example --yes
rl party status                                              # records + daemon status
rl party approve SESSION GUEST                               # pending/denied endpoint
rl party deny SESSION GUEST                                  # block and close
rl party kick SESSION GUEST                                  # drop and keep blocked
rl party leave SESSION                                       # cancel and remove the record
```

Without `--background`, `rl party host` prints the code and stays in the foreground; `join
--launch` starts the selected instance at the local proxy address. `--background` submits an
ordinary daemon command session, and the session record names the durable `rook-net` process
session and pid: the CLI, the desktop and a daemon restart no longer bound the tunnel. It stays
alive until its TTL or `rl party leave`, which stops it by that session id; `rl party status`
reports a live sidecar as running even when the daemon operation is gone. The foreground command
keeps its parent-death watcher, so Ctrl+C still stops the sidecar. Host discovery
reads Minecraft's LAN beacon and, when multicast cannot loop back, status-pings local TCP listeners
for the integrated server. Without `--launch`, `join` prints the address to enter manually. UDP is
carried as framed flows beside TCP; a game that uses both can pass both ports.

`--admission` asks the local operator to approve each new endpoint instead of admitting any holder
of the code. The sidecar holds the guest as `pending`; `party status` lists it in the session's
`peers`, and the host decides with `rl party approve|deny|kick SESSION GUEST` (a full endpoint id or
a unique prefix). `deny` and `kick` add the endpoint to the session's denied set and close its live
connection; the endpoint is refused on reconnect until `approve` clears the denial or the session
ends. Admission needs a control token from `--control-token` or `ROOK_NET_CONTROL_TOKEN` (the
launcher always sets the environment for a host); `--admission` without a token is an error.
The host binds a loopback control socket and its ready event carries `controlPort` and `admission`.
The token is never put in the invite, stdout events or `party status`.

A guest reconnects after a dropped connection by default. It retries the same endpoint with
exponential backoff (1, 2, 4, 8, 16, then 30 seconds), auto-admits an endpoint the host already
approved, and emits `reconnecting` with the attempt and delay plus `reconnected` on success. A `NO`
answer means the session is over: the sidecar emits `reconnect-denied` and stops. It gives up after
ten minutes or the session TTL, whichever is sooner, with `reconnect-failed`; `--no-reconnect`
restores the single-attempt behavior.

Relays are configurable per session: `--relay <url>` accepts a comma-separated list in one flag
and `ROOK_NET_RELAY` is the environment fallback; `ROOK_NET_RELAY_TOKEN` authenticates a private
relay. Host and join use the first configured source: explicit `--relay`, then `ROOK_NET_RELAY`,
then a signed community directory (a local file before a registry URL), then the invite's relay
hints; with none set, iroh's public relays apply. The host carries the effective measured relays
(at most four) in the invite code.

A community directory is enabled with `ROOK_NET_RELAY_DIRECTORY=<file>` and trusted with
`ROOK_NET_RELAY_DIRECTORY_KEY=<pem-file-or-inline-public-key>`. When the key is unset, the embedded
official registry public key is used, matching the registry release default. A registry-published
directory is fetched from `ROOK_NET_RELAY_DIRECTORY_URL=<http-or-https-url>` with the same key and
document format. The file is JSON:

```json
{
  "kind": "rook-relay-directory",
  "schemaVersion": 1,
  "issuedAt": "2026-12-01T00:00:00Z",
  "expiresAt": "2027-01-01T00:00:00Z",
  "relays": [
    { "url": "https://relay.example/", "region": "eu-west", "contact": "ops@example" }
  ],
  "signatureAlgorithm": "ES256",
  "signature": "base64url-or-base64"
}
```

The signature is an ECDSA P-256/SHA-256 signature over UTF-8 canonical bytes:
`rook-relay-directory\n`, `schemaVersion=1\n`, `issuedAt=<UTC O format>\n`,
`expiresAt=<UTC O format>\n`, then `relay=<url>\n`, `region=<region>\n`,
`contact=<contact>\n` for each relay in file order; an absent region or contact is empty. Relay
order and every field are bound. A directory carries at most 16 relays. When a directory is
configured, a missing file, malformed document, expired window, excess entries, invalid URL, an
unsigned file (unless `ROOK_NET_ALLOW_UNSIGNED_RELAY_DIRECTORY=1` for local development), or a
signature that does not verify against the trusted key refuses host/join with
`netplay.relay-directory` before the sidecar starts; it never falls back to invite hints.

A configured `ROOK_NET_RELAY_DIRECTORY_URL` must be an absolute `http` or `https` URL with a host
and no credentials. Host and join fetch it with a 10-second bound and a 64 KiB response cap, refuse
non-2xx statuses and redirects to anything but an absolute credential-free http(s) URL, and verify
the response with `ROOK_NET_RELAY_DIRECTORY_KEY` (or the embedded official registry key) before
use. Only verified bytes are cached. The
cache path is `ROOK_NET_RELAY_DIRECTORY_CACHE=<file>` when set, otherwise
`<platform cache root>/rook/netplay/relays.json` (`LocalApplicationData` on Windows,
`XDG_CACHE_HOME` or `~/.cache` on Linux). When a fetch fails, a cached document no older than
15 minutes supplies the relays; a tampered or older cache, a tampered response, a non-2xx response,
an oversized response, or a failed signature refuses host/join with `netplay.relay-directory`
instead of falling through to invite hints.

A signed relay-revocation document filters the directory before measurement. Configure a local
file with `ROOK_NET_RELAY_REVOCATIONS=<file>` or a registry URL with
`ROOK_NET_RELAY_REVOCATIONS_URL=<http-or-https-url>`; when the revocation URL is unset and
`ROOK_NET_RELAY_DIRECTORY_URL` is set, the sibling `relay-revocations.json` URL is derived from
the directory URL. A local file wins over the revocation URL and is verified before either
directory source is fetched. Revocations are trusted with the embedded official registry key
unless `ROOK_NET_RELAY_REVOCATIONS_KEY=<pem-file-or-inline-public-key>` overrides it; the
directory key override is never reused. The document is JSON:

```json
{
  "kind": "rook-relay-revocations",
  "schemaVersion": 1,
  "issuedAt": "2026-12-01T00:00:00.0000000Z",
  "expiresAt": "2027-01-01T00:00:00.0000000Z",
  "revoked": [ "https://relay.example/" ],
  "signatureAlgorithm": "ES256",
  "signature": "base64url-or-base64"
}
```

The signature is an ECDSA P-256/SHA-256 signature over UTF-8 canonical bytes:
`rook-relay-revocations\n`, `schemaVersion=1\n`, `issuedAt=<UTC O format>\n`,
`expiresAt=<UTC O format>\n`, then `revoked=<url>\n` for each URL in file order. Timestamps must
be UTC `.NET` `O` format with seven fractional digits and a trailing `Z`. An empty `revoked` array
is valid but must still carry a valid signature. A document carries at most 64 URLs; every URL
must be an absolute credential-free http(s) URL of at most 512 characters, and duplicates are
refused. An unsigned document is always refused, even with
`ROOK_NET_ALLOW_UNSIGNED_RELAY_DIRECTORY=1`, because revocations are a security control.

Directory entries whose URL exactly matches a `revoked` entry are dropped before measurement; a
trailing slash or any other textual difference is not a match. The URL is fetched with the same
10-second bound, 64 KiB cap, redirect and verification rules as the directory, and verified bytes
are cached with `ROOK_NET_RELAY_REVOCATIONS_CACHE=<file>` when set, otherwise
`<platform cache root>/rook/netplay/relay-revocations.json` for 15 minutes. A configured or
derived revocation source that is missing, malformed, expired, unsigned, signed by the wrong key,
unreachable without a fresh cache, or whose fresh cache no longer verifies refuses host/join with
`netplay.relay-revocations`; it never silently keeps a revoked relay, and it does not fall back to
invite hints when the revocation source itself is unusable. When the source is valid but every
directory entry is revoked, resolution falls through to invite hints. With no
revocation file, URL, or derivable sibling, directory behavior is unchanged. A revocation list is
release metadata, not live relay proof: its tests and the registry path use generated keys and
local listeners rather than a live relay.

Before handing the directory list to the sidecar, the launcher probes each relay host and port
(`https` 443, `http` 80, or an explicit port) with a bounded 400 ms TCP connect. Reachable relays
are ordered by measured latency, unreachable ones follow in file order, and duplicates are
removed. This is a local hint for iroh's relay map, not a guarantee that iroh selects the first
relay. A directory, local or remote, is a bootstrap hint only: it does not prove that a relay is
live or that iroh will use it, and the registry URL path is covered by generated keys and local
listeners rather than a live relay.
A `--background` session runs in the daemon, so export `ROOK_NET_RELAY_TOKEN`,
`ROOK_NET_RELAY_DIRECTORY`, `ROOK_NET_RELAY_DIRECTORY_URL`, `ROOK_NET_RELAY_DIRECTORY_KEY`,
`ROOK_NET_RELAY_DIRECTORY_CACHE`, `ROOK_NET_RELAY_REVOCATIONS`, `ROOK_NET_RELAY_REVOCATIONS_URL`,
`ROOK_NET_RELAY_REVOCATIONS_KEY` and `ROOK_NET_RELAY_REVOCATIONS_CACHE` before starting the
daemon; a foreground session reads them from the CLI environment.
`party status` rows include the sampled `path`, `rttMs`, `sentBytes`, `receivedBytes`,
`lostPackets`, `connections`, `relay` and `telemetryAt`, plus `connectionState`
(`connected`/`reconnecting`), `reconnects` and a `peers` array of `id`, `state`
(`pending`/`approved`/`denied`) and `connected`; the sidecar samples live connections every five
seconds into the durable session log, so the desktop can show a compact telemetry line and peer
list per session. The desktop host card has an "Ask me to approve guests" switch and the join card
a "Reconnect after a drop" switch; the peer list offers `Approve`/`Deny` for pending endpoints and
`Kick` for approved or connected ones.

The package carries both `net/rook-net` and `net/rook-net.exe` under `net/`. Build the native Linux
binary with `scripts/build-net.sh` and the Windows x64 binary with
`cargo xwin build --release --locked --manifest-path net/Cargo.toml --target x86_64-pc-windows-msvc`
before packaging. `scripts/package-module.sh` rejects a netplay archive without both unless
`RL_NET_ALLOW_LINUX_ONLY=1` is set for a deliberate development build.

The Steam module adds a command root and one home-screen card per installed game, so `rl status`
and `rl overview` list Steam titles like any other game:

```bash
rl steam list
rl steam list --all
rl steam status 105600
rl steam play 105600 --allow-launch
rl steam install 620 --allow-launch
rl steam doctor
```

By default `list` shows apps Steam has content for and hides Proton, Steam Linux Runtime, SteamVR and
Steamworks tools. `--all` includes tools and manifests Steam marks uninstalled. `doctor` names the
discovered root, every library, the client state and unreadable manifests. `play` accepts quoted
extra arguments (`--args '"-windowed" --foo "two words"'`); an update-pending app is launchable,
while an actively installing or queued app is refused.

Each card has the stable id `steam:<appid>`. It reports Steam as the external store: the launcher
does not install, update or supervise the game process. `status` accepts an app id or an installed
name. It draws the game's locally cached Steam library art (the nested `logo.png`, then capsule,
header, hero and finally icon) and falls back to generated block letters when Steam has no cache.
The same local image is attached to the card payload as `image`, so `rl overview` and a GUI can draw
it without a second scan.
Artwork is read from disk only; the module never fetches it. `install` and `play` are previews until
`--allow-launch` gives explicit consent; Steam owns the download, compatibility tool, launch options
and game process.

### Local library

`library` is a store-neutral library surface. It stores a launch recipe and catalogue metadata; it
does not download or install the game:

```bash
rl library add factorio --name Factorio --executable ~/Games/factorio/bin/x64/factorio \
  --year 2020 --developer Wube --genre simulation,automation --category sim --favorite
rl library add skyrim --name Skyrim --runner wine --runner-kind wine \
  --prefix ~/.wine/skyrim --wine-arch win64 --dll-override 'd3d11=n' \
  --wrapper gamemoderun --executable ~/Games/skyrim/TESV.exe
rl library prefix init skyrim --yes
rl library runner list
rl library profile add factorio modded --name Modded --executable ~/Games/factorio/bin/x64/factorio \
  --args '-m mods'
rl library profile use factorio modded
rl library list --query factorio --category sim --sort last-played
rl library status factorio --profile modded
rl library play factorio --profile modded --allow-launch
rl library set factorio --name 'Factorio 2' --cover ~/Pictures/factorio-cover.png
rl library set factorio --clear args,env
rl library remove factorio --yes
```

Each game can carry year, developer, publisher, platform, genres, description, categories, tags,
notes, favorite/hidden flags and local logo/cover/banner/hero/icon paths. `--runner` accepts any
executable: Wine, a Proton script, RetroArch, a wrapper script, or a launcher. `--runner-kind`
selects `native`, `wine`, `proton`, `emulator` or `custom`; when omitted it is inferred from
`--runner`. `--runner-args` is inserted before the game executable; `--args` follows it.

A wine profile adds `WINEPREFIX`, `WINEARCH` and `WINEDLLOVERRIDES` to the launch. Proton defaults
to `run` and receives `STEAM_COMPAT_DATA_PATH` when a prefix is set. `--wrapper` applies command
wrappers in order, such as `gamemoderun,mangohud`. `rl library prefix init` runs `wineboot -u` and
waits for it; only wine profiles are supported, because Proton owns its own prefix lifecycle.

`rl library runner list` is read-only discovery: it reports system Wine, Steam Proton, Lutris Wine
and common emulators/wrappers found on `PATH` or in those install roots. It never starts a runner.

The module ships a pinned Wine-GE/Proton-GE catalog. Installing by catalog id needs no URL or
checksum; a custom archive still requires an explicit SHA-256 or SHA-512 and refuses to write
without `--yes`. Archives are extracted into a staging directory and the record is written only
after the executable is found. ZIP and tar (including `.tar.xz` through the system tar) are
supported:

```bash
rl library runner catalog
rl library runner install wine-ge-8-26 --yes
rl library runner list
rl library profile set factorio default --runner-id wine-ge-8-26
rl library runner update --all --check
rl library runner update --all --yes
rl library runner remove wine-ge-8-26 --yes
```

A custom runner remains possible:

```bash
rl library runner install custom-wine --kind wine \
  --url https://example.invalid/wine.tar.xz --sha256 <64 hex> --yes
```

Managed runners live under `$XDG_DATA_HOME/rook/runners` (override with `RL_RUNNERS_ROOT`); archives
are cached under `$XDG_CACHE_HOME/rook/runners` (`RL_RUNNERS_CACHE`). A local catalog override can be
pointed at with `RL_RUNNERS_CATALOG`; the default catalog is embedded in the module. A profile that
references a managed runner is refused on removal unless `--force` is passed. Update compares the
installed version and checksum with the catalog; `--check` never writes.

DXVK and VKD3D-Proton are managed separately from runners. The pinned catalog is downloaded on
demand, verified and extracted under the component root; applying it to an initialized Wine/Proton
prefix copies the matching architecture DLLs, backs up files it replaces and sets native DLL
overrides on the selected profile:

```bash
rl library component list
rl library component install dxvk --yes
rl library component apply skyrim dxvk --yes
rl library component status skyrim
rl library component revert skyrim dxvk --yes
rl library component install vkd3d --yes
rl library component apply skyrim vkd3d --yes
```

`dxvk` installs `d3d8`, `d3d9`, `d3d10core`, `d3d11` and `dxgi`; `vkd3d` installs `d3d12` and
`d3d12core`. A win64 prefix receives x64 DLLs in `system32` and x86 DLLs in `syswow64`; a win32
prefix receives x86 DLLs in `system32`. The prefix must already be initialized (`system.reg` must
exist); apply does not run `wineboot`. Overrides are written as `n,b`, and revert restores the
previous value only if the profile still holds the value Rook set. Backups and the component
manifest live under `<prefix>/.rook/`; the managed archives live under
`$XDG_DATA_HOME/rook/components` (`RL_COMPONENTS_ROOT`) with a cache under
`$XDG_CACHE_HOME/rook/components` (`RL_COMPONENTS_CACHE`). `RL_COMPONENTS_CATALOG` overrides the
embedded catalog for tests or mirrors. VKD3D-Proton's `.tar.zst` archive needs a system `tar` with
zstd support. Applying is explicit; launch never downloads or mutates a prefix.

Prefix configuration tools use the same runner and prefix as the profile. `winetricks` waits for
the process and reports its exit code; only Wine profiles are supported, because winetricks expects
a plain Wine command. Install it with the distribution package or point `RL_WINETRICKS` at an
executable. `winecfg` and `regedit` start asynchronously and return the process id; both work for
Wine and Proton profiles. A prefix must already be initialized:

```bash
rl library prefix winetricks skyrim corefonts --yes
rl library prefix winetricks skyrim 'dotnet48 vcrun2019' --yes
rl library prefix winecfg skyrim --yes
rl library prefix regedit skyrim --yes
rl library prefix regedit skyrim --file ~/settings.reg --yes
```

Verbs and the registry file are passed as process arguments, never through a shell. Without
`--yes` each command only previews. `rl doctor` now checks each default Wine/Proton profile for a
missing or uninitialized prefix, an architecture mismatch, unreadable component manifests and
missing component DLLs/overrides, and reports missing `winetricks` as an informational finding.

A game owns one or more named launch profiles. The first profile is the default; `profile add`,
`profile set`, `profile remove` and `profile use` manage the rest. `list` hides hidden games unless
`--hidden` (only hidden) or `--include-hidden` is passed; filters are case-insensitive and
`--sort` accepts `name`, `added`, `last-played`, `playtime` or `year`. A listing inspects only the
default profile for readiness, so a large library does not probing every named profile; `--limit`
bounds the returned rows while `total` keeps the match count.

A normal `rl library play` submits a supervised launch to the background daemon. The daemon
starts the game as a durable process session and returns once the process is running; the session
record carries that process-session id and pid, and the play tracker is detached. Exit code,
playtime and the per-game launch lock are settled when `rl library running` or `rl library
sessions` reconciles the record, including after a daemon restart. `--background` returns after
the submit. `rl library stop` stops the recorded process by its session id even when the original
daemon operation no longer exists. `--untracked` is the explicit one-shot fallback: it starts
outside the daemon and therefore cannot report exit or playtime.

```bash
rl daemon start
rl library play skyrim --allow-launch
rl library play skyrim --allow-launch --background
rl library play skyrim --allow-launch --untracked
rl library running
rl library sessions --game skyrim
rl library stop skyrim --yes
```

A game has one launch lock; a second supervised launch for the same game is refused while one is
running. Entries are stored in the shared product database and appear as `library:<id>` cards in
`rl status` and `rl overview`. The 1.3 schema nests metadata and profiles; entries written by 1.2
are not migrated.

A local installer recipe describes typed effects rather than a shell script. The engine supports
JSON and a small YAML subset, verifies every download, refuses paths outside the install root, and
journals each step so a failed run can be repaired:

```bash
rl library install plan ~/Recipes/example.yaml
rl library install run ~/Recipes/example.yaml --install-dir ~/Games/Example --yes
rl library install status example
rl library install repair example --yes
```

Supported steps are `download` (URL plus SHA-256/SHA-512), `extract` (ZIP/tar), `copy`, `move`,
`chmodx`, `execute` (an executable inside the root, argv without a shell), `write_file`,
`write_json` and `wine` (a Wine command against the recipe prefix). A recipe can declare a `game`
block; a successful run adds that launch profile to the library if the id is still free. The
install root must be empty or carry the recipe's `.rook/install.json` journal. Downloads cached
under `RL_INSTALLER_CACHE`; `RL_LIBRARY_ROOT` selects the default root. Planning never creates
files or downloads. YAML support is deliberately limited to indentation maps/lists, scalars, inline
JSON and literal/folded blocks; anchors, aliases, tags and multi-document streams are refused.

The whole library can be exported to one JSON document and imported on another machine. The file
contains recipes and metadata, not game files or prefixes; import is additive and never overwrites:

```bash
rl library export --output ~/rook-library.json
rl library import --from rook --file ~/rook-library.json --yes
```

Local recipes can also be imported without modifying the source launcher:

```bash
rl library import --from lutris --yes
rl library import --from steam --yes
rl library import --from steam-apps --yes
rl library import --from heroic --yes
rl library import --from gog --yes
rl library import --from bottles --yes
rl library import --from retroarch --yes
```

Lutris import reads `pga.db` and per-game YAML, including `launch_configs`, categories, playtime,
last-played time, Wine architecture/overrides/version, environment, icon, cover and banner. Steam
import reads non-Steam shortcuts from `shortcuts.vdf`; `steam-apps` separately imports installed
Steam manifests and keeps Steam itself as the launcher, so the `steam:<id>` cards remain the
canonical Steam surface. Heroic import reads its cached Epic/GOG/Amazon/Ubisoft/sideload libraries.
GOG import scans `goggame-*.info` manifests under `~/GOG Games`, `$XDG_DATA_HOME/GOG` or
`RL_GOG_ROOT`. Bottles import reads `bottle.yml` external programs and keeps the bottle prefix.
RetroArch import reads `.lpl` playlists under `$XDG_CONFIG_HOME/retroarch` or
`RL_RETROARCH_CONFIG`. Source roots can be overridden with `RL_HEROIC_CONFIG`, `RL_GOG_ROOT`,
`RL_BOTTLES_ROOT` and `RL_RETROARCH_CONFIG`.

Artwork paths can be moved into a Rook-owned cache so a source launcher's files are not needed at
draw time:

```bash
rl library artwork cache --id factorio
rl library artwork cache --yes
```

The cache lives under `$XDG_DATA_HOME/rook/library/artwork` (`RL_LIBRARY_ARTWORK`); without
`--yes` the command prints the source and destination paths only. Online metadata uses an ordered
provider chain and fills only fields the local record does not already have:

```bash
rl library metadata fetch steam-42 --provider auto --yes
rl library metadata fetch demo --provider igdb,steamgriddb --yes
```

`--provider` accepts `auto` or a comma-separated order of `steam`, `igdb` and `steamgriddb`.
`auto` selects `steam` for `steam-apps` entries, then IGDB when `RL_IGDB_CLIENT_ID` and
`RL_IGDB_CLIENT_SECRET` are set, then SteamGridDB when `RL_STEAMGRIDDB_API_KEY` is set. The first
provider that supplies a field wins; manual `rl library set` values always win over the whole chain.
Without `--yes` the command lists the resolved chain and previews. Fetched artwork is downloaded
into the same artwork cache.

A package archive installed directly, or a local child registry passed with `--registry`, still
works.

The desktop collection is exercised against the real daemon, gRPC edge and module with:

```bash
ROOK_MODULES_ROOT=../rook-modules ../rook/scripts/check-library-desktop.sh
```

That script publishes the module into an isolated module root, starts the real daemons and runs
the transport and library payload/supervised-launch contracts. It is not part of the base gate
because it needs the sibling `rook-modules` checkout and Flutter.

## Build

The workspace expects sibling checkouts:

```text
../rook
../rook-core
../libs/ReLib
```

Both auth providers now build from the `libs/ReLib` monorepo. Override `RookRoot`, `CoreRoot`,
`ReLibAuthMicrosoftRoot` and `ReLibAuthElyByRoot` for another layout; the two ReLib roots default to
the same checkout.

```bash
./gate.sh
# A release package also needs both netplay sidecars:
./scripts/build-net.sh --locked
cargo xwin build --release --locked --manifest-path net/Cargo.toml \
  --target x86_64-pc-windows-msvc
./scripts/package-module.sh
./scripts/publish-pack-feed.py --out artifacts/recipe-packs --key "$PACK_SIGNING_KEY"
./scripts/build-registry.py --dir registries/accounts --name 'Rook account providers'
./scripts/build-registry.py --dir registries/steam --name 'Rook Steam games'
./scripts/build-registry.py --dir registries/library --name 'Rook local game library'
./scripts/build-registry.py --dir registries/netplay --name 'Rook netplay'
```

Packages are written to `artifacts/modules/`; generated registries live at
`registries/accounts/registry.json`, `registries/steam/registry.json`,
`registries/library/registry.json` and `registries/netplay/registry.json`. Publish each registry and its `packages/` directory together.
Set `RL_MODULE_SIGNING_KEY=/path/to/key.pem` while packaging to sign the manifest and registry;
unsigned packages are accepted under permissive trust, the default, while pinned trust refuses
them.

Every module here builds against host contract 2 (`ModuleContract.Version` 2; packages version
1.0.0, assembly 2.0.0.0) and declares `"minHostApi": 2`. A contract-1 binary is refused at
admission (its PE reference is checked before load), so a release on this line requires rebuilding
the module against contract 2.

The `Modules` workflow builds and tests every provider, runs the four sidecar unit tests, builds both
netplay sidecars and packages every archive on push. A `modules-v*` tag runs the `Modules Release`
workflow, which packages signed archives and attaches them to a GitHub release; it requires the
`MODULE_SIGNING_KEY` repository secret. The central registry is still published
separately so a package release cannot move the public index as a side effect.

Verify a local package before publishing:

```bash
rl module verify artifacts/modules/accounts.microsoft-1.0.0.tar.gz
rl module verify artifacts/modules/steam-1.0.0.tar.gz
rl module registry verify --registry registries/accounts/registry.json
rl module registry verify --registry registries/steam/registry.json
```

`package-module.sh` removes its `artifacts/modules/publish/` staging tree after archiving, so
verify the archives it leaves in `artifacts/modules/` (named `<module-id>-<version>.tar.gz`) and
the copies under `registries/<registry>/packages/`, not the staging directories.

A user installs the provider explicitly:

```bash
rl module install /path/to/accounts.microsoft-1.0.0.tar.gz
# or, with a local/community registry:
rl module registry install accounts.microsoft --registry <registry-url>
# the default source serves the official entry:
rl module registry install accounts.microsoft
```

# Rook developer tools

> **Developer-only channel.** `dev` is never part of the normal catalog, root index, release
> bundle or official-addons allowlist. Its registry source is `enabled: false` with
> `channel: "developer"` and `developerOnly: true`, so `rl module registry install dev` against the
> default index does not offer it. Install it only through an isolated profile and an explicit
> local package or standalone developer feed.

The optional `dev` extension works against the active isolated launcher profile. It does not
install into the base launcher, edit the user module root, implement a second host, or launch a
game by itself.

```bash
rl module pack modules/Re.Module.Dev --output /tmp/rook-dev
rl --profile /tmp/rook-dev-profile module install /tmp/rook-dev/dev-0.19.0-pre.tar.gz
```

## Explicit developer registry feed

`scripts/build-dev-registry.sh` is the explicit developer-only registry path. It refuses to write
inside either source checkout or as an ancestor of the workspace, `$HOME` or `$TMPDIR`, and emits
a standalone feed containing only `dev`:

```bash
./scripts/build-dev-registry.sh --out /tmp/rook-dev-registry
rl --profile /tmp/rook-dev-profile module registry list \
  --registry /tmp/rook-dev-registry/index.json
rl --profile /tmp/rook-dev-profile module registry install dev \
  --registry /tmp/rook-dev-registry/index.json
```

Pass `--package FILE` to reuse an existing `dev-<version>.tar.gz` instead of packing from source,
and `--key PEM` to sign the feed's root index and child registry (an unsigned feed is accepted
only under permissive trust). `--force` replaces an existing output only when it is a recognizable
prior developer feed. `RL_REGISTRY=/tmp/rook-dev-registry/index.json` is equivalent to
`--registry`; never point the default index at it. Normal `package-module.sh`,
`sign-registry.sh`, `build-registry-set.py` and `verify-packages.sh` skip disabled developer
sources. `scripts/test-dev-registry.sh` proves the normal root index has no `dev` entry, the
explicit feed contains it, and normal packaging/signing selections skip it.

Every typed `--json` payload carries `payloadSchemaVersion` (`1`); additive fields keep that
version, incompatible shape changes bump it.

## Inspect

```bash
rl --profile /tmp/rook-dev-profile dev profile
rl --profile /tmp/rook-dev-profile dev environment
rl --profile /tmp/rook-dev-profile dev doctor
```

| Command | Result |
|---|---|
| `dev profile` | launcher, bundle, product data, active root, daemon socket |
| `dev environment` | `ROOK_RL`, `RL_PROFILE`, `ROOKD_PORT`, `ROOKD_TOKEN_FILE`, daemon socket |
| `dev doctor` | isolation, launcher/bundle/modules, port wiring, dotnet/tar/git and signing key presence |
| `dev logs` | daemon tail and process session logs from the profile runtime root |

`dev doctor` runs bounded `dotnet --version`, `tar --version` and `git --version` checks. It reports
the signing key as only `set` or `not set`; the value is never printed.
| `dev inspect` | manifest, package digest, size, file count and source/package shape |
| `dev compat` | contract, schema, host API, execution and platform against this host |
| `dev diff` | manifest fields and relative file hashes between two snapshots |

`dev inspect` is static. It accepts a module directory or `.tar.gz`, reads `module.json` and never
loads an assembly, builds source, or executes module code. A package is hashed; a source tree is
not. Missing or invalid manifest fields appear as `Issue` rows instead of hiding the other facts.

`dev diff` compares two source trees or packages without loading or building either. It reports
changed manifest fields and added, removed or modified relative files. Differences exit zero by
default; `--fail-on-change` turns them into a failure for CI or a release review.

```bash
rl dev diff ./old ./new
rl dev diff ./old.tar.gz ./new.tar.gz --fail-on-change
```

## Compatibility

```bash
rl dev compat ~/src/Acme.Game
rl dev compat ./artifacts/modules/acme-game-1.0.0.tar.gz
```

`dev compat` is static: it reads the manifest and compares it with the running host. It reports the
module id/version, host API, module minimum API, schema, declared contract, current platform and a
status of `compatible`, `warning` or `incompatible`, plus one check per fact. `--json` returns the
same checks under `payload.checks`.

Only a hard incompatibility exits nonzero: `minHostApi` above the host API, a manifest schema above
4, an unknown execution mode, or a platform list that excludes the current platform. A declared
`contractVersion` mismatch is a warning because the assembly reference is authoritative.

## Logs

```bash
rl --profile /tmp/rook-dev-profile dev logs
rl --profile /tmp/rook-dev-profile dev logs --tail 200
rl --profile /tmp/rook-dev-profile dev logs --sessions
rl --profile /tmp/rook-dev-profile dev logs --daemon --sessions
```

`dev logs` reads the active profile runtime root (the directory holding the daemon socket). The
default shows the last 100 lines of `daemon.log`; `--tail` bounds that to 1..2000. `--sessions` lists
each `processes/*.log` with its id, byte size and last write; `--daemon` selects the daemon log
explicitly, and the flags may be combined. Missing logs are a successful `no log at <path>` result,
not an error. Paths that resolve outside the runtime root, symlinks included, are never read, and
there is no follow mode.

## Run

```bash
rl --profile /tmp/rook-dev-profile dev run ~/src/Acme.Game -- --json commands
rl --profile /tmp/rook-dev-profile dev run ~/src/Acme.Game -- --json acme --help
rl --profile /tmp/rook-dev-profile dev run ~/src/Acme.Game --install -- --json acme status
```

`dev run` packs the source tree with `rl module pack`, extracts the exact archive into a temporary
root, copies the launcher's bundled modules beside it, includes the installed `dev.fixture` module,
and runs the real launcher with `RL_MODULES` pointing at that root. The active user profile is
required and is reused for product data; `--ephemeral` uses a temporary profile instead. Other
user-installed modules are not copied. `--install` uses a temporary profile and installs the packed package through the native module
installer instead of staging it with `RL_MODULES`, proving the install/trust path without touching
the active profile. `--tests`
runs the module test project first; `--no-fixtures` excludes the fixture; `--keep` prints the
temporary root instead of deleting it.

## Scenario

```json
[
  {
    "name": "status",
    "args": ["--json", "status"],
    "exit": 0,
    "contains": ["fixture:fake-game"]
  },
  {
    "name": "commands",
    "args": ["--json", "commands"],
    "notContains": ["failed to load"]
  }
]
```

A step may be a plain argument array for exit-0 checks, or an object with `args`, optional
`name`, `exit`, `contains` and `notContains`.

```bash
rl dev scenario ~/src/Acme.Game ./scenario.json
rl dev scenario ~/src/Acme.Game ./scenario.json --install --continue
```

`dev scenario` packs or accepts one module, stages it with bundled modules and the installed
fixture, then runs every argument array in the JSON script as a nested launcher command against the
same temporary profile. It always uses a temporary profile. `--install` proves the native install
path; `--continue` keeps running after a failed command. Assertions fail a step on the wrong exit
code, missing `contains` text, forbidden `notContains` text or a module-load failure.

## Verify

```bash
rl dev verify ./artifacts/modules/acme-game-1.0.0.tar.gz
rl dev verify ./acme.tar.gz --trust-key publisher-public.pem
rl dev verify ./acme --load
```

`dev verify` delegates to the native `rl module verify` in a temporary profile. It checks the
manifest, assembly digest, signature against the selected trust policy and declared dependencies.
`--load` additionally stages the package and runs the production loader, so it executes module code.

## Test

```bash
rl dev test ~/src/Acme.Game
rl dev test ~/src/Acme.Game --no-load
rl dev test ~/src/Acme.Game --install
```

`dev test` runs `rl module check --tests --load`, packs the exact archive, stages it with bundled
modules and the installed fixture, and runs the nested launcher's command registry. It proves
conformance, host-journey tests, entry/registration and command composition. It always uses a
temporary profile and never writes the active product data; `--install` installs the exact package
through the native installer before the command smoke, proving the install/trust path. `--keep`
preserves the temporary root when a stage fails.

## Audit

```bash
rl dev audit ~/src/Acme.Game
rl dev audit ~/src/Acme.Game --tier preview
rl dev audit ~/src/Acme.Game --tier publish --sign publisher.pem --trust-key publisher-public.pem
rl --json dev audit ~/src/Acme.Game --tier preview
rl dev audit ~/src/Acme.Game --tier preview --report /tmp/acme-audit.json
```

The audit runs the static source policy, `rl module check` (tests by default), `rl module pack`,
`rl module verify` and a one-entry `rl module registry check`. Tiers:

| Tier | Requires |
|---|---|
| `draft` | policy, source check, tests, package shape |
| `preview` | draft plus native load, verify and registry shape; zero hard findings |
| `publish` | preview plus signed package, trust key, schema 3 or newer, license, host journey and zero warnings |

`--load` executes the packed module in the native host. `--publish` remains a compatibility alias
for `--tier publish`. The source policy is static: it reads files, never executes module code.
`--json` returns the typed scorecard under `payload.checks`, with `policy`, `source`, `package`,
`verify`, `signature`, `registry` and `tier` entries. `--report FILE` writes the same scorecard as a
standalone indented JSON document; the file is written for passing and failing audits.

## Watch

```bash
rl --profile /tmp/rook-dev-profile dev watch ~/src/Acme.Game
rl --profile /tmp/rook-dev-profile dev watch ~/src/Acme.Game --command check --interval 1
rl --profile /tmp/rook-dev-profile dev watch ~/src/Acme.Game --once
rl --profile /tmp/rook-dev-profile dev watch ~/src/Acme.Game --max-runs 10
```

`dev watch` runs one gate immediately, then polls the module source tree every `--interval`
seconds (default 2, range 1..60) and reruns only when a path, byte length or last-write time
changes. It delegates each run to the current launcher against the active isolated profile, so
there is never a second host:

| `--command` | Child command |
|---|---|
| `test` (default) | `dev test <project>` |
| `check` | `module check <project> --tests` |
| `audit` | `dev audit <project> --tier draft` |

Runs are sequential and never overlap. A failed run keeps the watch alive and the next change
retries it. `--once` runs exactly once and exits with that run's status; `--max-runs N` stops after
N runs (`0` is unlimited); Ctrl-C stops an interactive watch with a clean exit. Each run prints a
compact banner with its number, `new`/`change`, exit code and duration. `--json` carries the same
history under `payload.history`. `bin`, `obj`, `.git`, `artifacts` and `node_modules` are ignored.

## Bench

```bash
rl dev bench ~/src/Acme.Game
rl dev bench ~/src/Acme.Game --runs 5
rl --json dev bench ~/src/Acme.Game --runs 1
```

`dev bench` measures `rl module check` (a plain source build without tests) and `rl module pack`
with a fresh temporary profile and package directory per run. It reports the sample count,
min/median/max milliseconds and package bytes for each stage as a table or under `payload.stages`
in `--json`. No module code executes and the active user tree is never written; `--runs` bounds the
sample to 1..10. A failed stage exits nonzero and prints the child output tail.

## GUI

```bash
rl --profile /tmp/rook-dev-profile dev gui
rl --profile /tmp/rook-dev-profile dev gui --port 47655
rl --profile /tmp/rook-dev-profile dev gui --dry-run
```

`dev gui` starts the installed desktop `run.sh` or a source checkout's `scripts/desktop.sh` with
`RL_PROFILE`, `ROOKD_PORT` and `ROOK_RL`. The script owns `rookd` and the desktop process; the dev
module does not duplicate that orchestration. Pass `--launcher` or set `ROOK_DESKTOP_LAUNCHER` when
the bundle is outside the launcher's directory.

## Fixtures

```bash
rl --profile /tmp/rook-dev-profile dev fixture list
rl --profile /tmp/rook-dev-profile dev fixture install fake-game
rl --profile /tmp/rook-dev-profile status
rl --profile /tmp/rook-dev-profile dev fixture remove
```

`dev fixture install fake-game` writes a separate `dev.fixture` module beside the dev package and
installs it under the active profile's `user-modules`. It has its own manifest, entry point and
`Re.Module.Dev.Fixtures.dll` assembly, so the production loader discovers it exactly like an
installed module and it cannot collide with the dev tool assembly. The fixture contributes one
deterministic game card, a read-only content search/resolution, a fake account provider, a
version list, an always-current update check and a read-only verify/repair surface. It touches no
game files and downloads nothing. It is copied outside `rl module install`;
permissive trust therefore reports the missing trust-history entry as a warning. Remove it before
returning the profile to a normal development state.

## Registry authoring

```bash
rl dev registry add ./registry ./artifacts/modules/acme-game-1.0.0.tar.gz
rl dev registry add ./registry ./acme-1.1.0.tar.gz --replace --group games
rl dev registry remove ./registry acme.game
rl dev registry remove ./registry acme.game --keep-package
```

`dev registry add` copies the packed archive into `<registry>/packages` and writes
`<registry>/modules/<id>.json` with the digest, manifest requirements and their ranges, host API and
optional display metadata. Required `requires` ranges are written as declared; legacy `after` ids
become `*`, and optional ordering hints stay out of the registry dependency list. `--replace` is
required to overwrite an existing entry or a package with a different
digest. `dev registry remove` deletes the entry and its package, unless another entry references the
package or `--keep-package` is passed. The commands do not sign the registry.

## Registry check

```bash
rl dev registry check ./registry --allow-unsigned
rl dev registry check ./registry --trust-key publisher-public.pem
```

This is a thin profile-isolated call to `rl module registry check`: package containment, archive
digests, manifests, dependencies, ABI, provenance and signatures. Unsigned draft registries need
`--allow-unsigned`; a trust key narrows admission to that publisher.

`rl module pack` produces an unsigned local package by default. The release workflow signs it with
`RL_MODULE_SIGNING_KEY`; no private key belongs in this checkout, a log, or an argument.

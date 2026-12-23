# Rook developer tools

> **Developer-only channel.** `dev` is never in the normal catalog, root index, release bundle or official-addons allowlist. Its registry source is `enabled: false`, `channel: "developer"`, `developerOnly: true`, so `rl module registry install dev` against the default index does not offer it. Install only via an isolated profile and explicit local package/standalone feed.

The optional `dev` extension works against an isolated launcher profile. It never installs into the base launcher, edits the user module root, implements a second host or launches a game by itself.

```bash
rl module pack modules/Re.Module.Dev --output /tmp/rook-dev
rl --profile /tmp/rook-dev-profile module install /tmp/rook-dev/dev-0.19.0-pre.tar.gz

./scripts/build-dev-registry.sh --out /tmp/rook-dev-registry   # standalone feed; refuses checkouts/ancestors/$HOME/$TMPDIR
rl --profile /tmp/rook-dev-profile module registry install dev \
  --registry /tmp/rook-dev-registry/index.json
```

`build-dev-registry.sh` accepts `--package FILE`, `--key PEM` (unsigned accepted only under permissive trust), and `--force` (replaces only recognizable prior developer feeds). `RL_REGISTRY` is equivalent to `--registry`; never point the default index at it. Normal `package-module.sh`, `sign-registry.sh`, `build-registry-set.py` and `verify-packages.sh` skip disabled sources; `test-dev-registry.sh` proves it. Every typed `--json` payload carries `payloadSchemaVersion: 1` (additive fields keep it; incompatible shape changes bump).

## Commands

| Command | Behaviour |
|---|---|
| `dev profile` / `environment` / `doctor` / `logs` | Launcher/bundle/data/root/daemon socket; `ROOK_RL`/`RL_PROFILE`/`ROOKD_PORT`/`ROOKD_TOKEN_FILE`/socket; isolation, wiring, tool and signing-key (`set`/`not set` only) checks; bounded daemon (`--tail 1..2000`, default 100) and session logs (`--sessions`, `--daemon`), read only inside runtime root, no symlink escape or follow; missing log is success. |
| `dev inspect PATH` | Static manifest/package digest/size/file count; never loads, builds or executes code; source trees are not hashed; invalid fields become `Issue` rows. |
| `dev diff A B [--fail-on-change]` | Manifest field and relative-file hash differences between trees/packages; zero exit by default. |
| `dev compat PATH` | Static manifest vs running host (id/version, host API/min API, schema, contract, platform, status `compatible`/`warning`/`incompatible`, checks under `payload.checks`). Nonzero only for hard incompatibility: `minHostApi` > host, schema >4, unknown execution mode, or platform mismatch. |
| `dev run PROJECT [--install] [--ephemeral] [--tests] [--no-fixtures] [--keep] -- ARGS` | Packs source, stages exact archive with bundled modules + `dev.fixture`, runs real launcher with `RL_MODULES`; active profile reused for data (or temp with `--ephemeral`); `--install` proves native installer path in a temp profile; `--keep` prints temp root. |
| `dev scenario PROJECT FILE [--install] [--continue]` | Runs JSON script steps against one temp profile; steps are arg arrays (exit 0) or objects with `args`, `name`, `exit`, `contains`, `notContains`; `--install` exercises native install; `--continue` keeps going after failures. |
| `dev verify PATH [--trust-key PEM] [--load]` | Native `rl module verify` in temp profile: manifest/assembly digest/signature/dependencies; `--load` executes code. |
| `dev test PROJECT [--no-load] [--install] [--keep]` | Runs `rl module check --tests --load`, packs exact archive, stages with bundled+fixture and runs nested command registry in a temp profile; `--install` proves install/trust path; `--keep` preserves failed staging root. |
| `dev audit PROJECT [--tier draft|preview|publish] [--sign PEM] [--trust-key PEM] [--report FILE]` | Static policy, `rl module check` (tests by default), pack, verify, one-entry registry check; returns scorecard (`policy`, `source`, `package`, `verify`, `signature`, `registry`, `tier`); `--report` writes indented JSON for pass/fail. Tiers: draft = policy/check/tests/package shape; preview = draft + load/verify/registry shape + zero hard findings; publish = preview + signed package/trust key/schema 3+/license/host journey/zero warnings. `--publish` alias for publish tier; `--load` executes module. |
| `dev watch PROJECT [--command test|check|audit] [--interval 1..60] [--once] [--max-runs N] [--json]` | Immediate gate then poll source (path/size/mtime; ignores `bin`, `obj`, `.git`, `artifacts`, `node_modules`), sequential runs, failures keep watching; delegates to `test` (default), `module check --tests`, or `audit --tier draft`; `--once` returns run status; Ctrl-C clean. |
| `dev bench PROJECT [--runs 1..10] [--json]` | Fresh temp profile/package dir per run; measures `module check` and pack min/median/max ms + package bytes; no module code, no active-tree writes; nonzero on failed stage with child output tail. |
| `dev gui [--port N] [--dry-run] [--launcher PATH]` | Starts installed `run.sh` or checkout `scripts/desktop.sh` with profile/daemon env; `ROOK_DESKTOP_LAUNCHER` override; script owns daemon/desktop orchestration. |
| `dev fixture list|install NAME|remove` | Installs separate `dev.fixture` module under profile `user-modules` with own manifest/entry/assembly (cannot collide with dev tool). `fake-game` contributes deterministic card, read-only content search/resolution, fake account provider, version list, update check and read-only verify/repair; touches no files/network; copied outside native installer so permissive trust warns missing trust history. |
| `dev registry add DIR ARCHIVE [--replace] [--group G]` / `remove DIR ID [--keep-package]` | Copies archive to `<registry>/packages`, writes `<registry>/modules/<id>.json` (digest, requirements/ranges, host API, metadata); `after` ids become `*`, optional ordering hints stay out of dependencies; `--replace` needed for existing entry or different digest; remove deletes package unless referenced or `--keep-package`; does not sign. |
| `dev registry check DIR [--allow-unsigned] [--trust-key PEM]` | Thin profile-isolated `rl module registry check`: containment, digests, manifests, dependencies, ABI, provenance, signatures. |

`rl module pack` produces an unsigned local package by default; release signs with `RL_MODULE_SIGNING_KEY`. No private key belongs in a checkout, log or argument.

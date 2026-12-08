# Contributing to Rook Modules

Official non-game modules are built through `scripts/package-module.sh`, which strips host
assemblies and records provenance. Set `RL_MODULE_SIGNING_KEY` for a signed release; unsigned
packages are accepted only under permissive trust.

Rook is in active development and the module host contract is stabilizing. These modules are
first-party; external module development is experimental and not a supported workflow yet. Read
[`rook/STATUS.md`](https://github.com/rookstudio/rook/blob/main/STATUS.md) before relying on a
package version as a compatibility guarantee.

## Contributions at this stage

| Kind of contribution | Current policy |
|---|---|
| Reproducible bug reports | Welcome. |
| Compatibility testing | Welcome; name the platform, game and result. |
| Documentation fixes | Welcome. |
| Fixes to an existing module | Welcome; open an issue first if the change crosses a shared contract. |
| A new official module | Discuss before implementing; most game-family support belongs in a data pack. |
| Shared contract or SDK changes | Discuss first; they need a recorded decision and an ADR. |
| Large architectural pull requests | Discuss first. |

```bash
dotnet build modules/Re.Module.Accounts.Microsoft
dotnet build modules/Re.Module.Accounts.ElyBy
dotnet build modules/Re.Module.Steam
dotnet build modules/Re.Module.Library
dotnet test tests/Re.Module.Steam.Tests
dotnet test tests/Re.Module.Library.Tests
./scripts/package-module.sh
./scripts/build-registry.py --dir registries/accounts --name 'Rook account providers'
./scripts/build-registry.py --dir registries/steam --name 'Rook Steam games'
./scripts/build-registry.py --dir registries/library --name 'Rook local game library'
```

The central registry index is published from the `registry` branch of `rook-registry` and signed
with the official key. Verify a local package or registry before publishing, and keep generated
`artifacts/`, `registry.json` and `packages/` output out of commits.

Modules are trusted in-process code; signatures are admission control, not a sandbox. Report
security issues privately via GitHub private vulnerability reporting, not a public issue.

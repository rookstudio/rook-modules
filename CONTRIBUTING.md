# Contributing to Rook Modules

Official non-game modules are built through `scripts/package-module.sh`, which strips host
assemblies and records provenance. Set `RL_MODULE_SIGNING_KEY` for a signed release; unsigned
packages are accepted only under permissive trust.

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

# Rook Modules

Official non-game modules for Rook, published independently from the base launcher. This repository
currently owns the account providers:

- `accounts.microsoft` — Microsoft/Xbox device-code sign-in.
- `accounts.elyby` — Ely.by device-code sign-in for the launcher account broker.

Both are `optional` registry entries; the base launcher does not bundle either. Ely.by is an
independent identity provider, not a game or a piracy shortcut, so it lives beside Microsoft in
the official account-provider set. Third-party providers can ship from their own repositories.

## Build

The workspace expects sibling checkouts:

```text
../launcher
../launcher-core
../ReProject.Repos/ReLib.Auth.Microsoft
../ReProject.Repos/ReLib.Auth.ElyBy
```

Override `RookRoot`, `CoreRoot`, `ReLibAuthMicrosoftRoot` and `ReLibAuthElyByRoot` for another
layout.

```bash
./scripts/package-module.sh
./scripts/build-registry.py --dir registries/accounts --name 'Rook account providers'
```

Packages are written to `artifacts/modules/`; the generated registry lives at
`registries/accounts/registry.json`. Publish the registry and its `packages/` directory together.
Sign it for production with the same key configured for the launcher's registry trust.

A user installs the provider explicitly:

```bash
rl module registry install accounts.microsoft --registry <registry-url>
```

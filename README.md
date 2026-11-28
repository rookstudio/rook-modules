# Rook Modules

Official non-game modules for Rook, published independently from the base launcher. This repository
currently owns the Microsoft/Xbox account provider:

- `accounts.microsoft` — Microsoft/Xbox device-code sign-in.

It is an `optional` registry entry; the base launcher does not bundle it. Community modules,
including the Ely.by provider, live in the separate `rook-community` repository and are not part of
the official index.

## Build

The workspace expects sibling checkouts:

```text
../launcher
../launcher-core
../ReProject.Repos/ReLib.Auth.Microsoft
```

Override `RookRoot`, `CoreRoot` and `ReLibAuthMicrosoftRoot` for another layout.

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

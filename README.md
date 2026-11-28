# Rook Modules

Optional non-game modules for Rook, published independently from the base launcher. The
repository currently owns the account providers:

- `accounts.microsoft` — Microsoft/Xbox device-code sign-in;
- `accounts.elyby` — optional Ely.by provider.

Neither is bundled into the launcher. Both are `optional` registry entries, so a user installs only
the provider they choose. The base launcher stays free of provider code and never recommends
Ely.by implicitly.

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

A user installs one provider explicitly:

```bash
rl module registry install accounts.microsoft --registry <registry-url>
rl module registry install accounts.elyby --registry <registry-url>
```

The root `rook-registry` index may list this repository's registry as an optional source; no game
module is required for either provider.

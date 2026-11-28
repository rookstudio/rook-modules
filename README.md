# Rook Ely.by provider

Optional Ely.by account provider for Rook, published and versioned independently from the base
launcher. The launcher does not ship, recommend or bundle this provider.

## Build

The workspace expects sibling checkouts:

```text
../launcher
../launcher-core
../ReProject.Repos/ReLib.Auth.ElyBy
```

Override `RookRoot`, `CoreRoot` and `ReLibAuthElyByRoot` for a different layout.

```bash
dotnet build
./scripts/package-module.sh
```

The package is written to `artifacts/modules/accounts.elyby-1.0.0.tar.gz`. A user installs it with:

```bash
rl module install artifacts/modules/accounts.elyby-1.0.0.tar.gz
```

This repository is intentionally outside the official Rook registry index. A user who wants Ely.by
adds its registry source explicitly or installs the package locally.

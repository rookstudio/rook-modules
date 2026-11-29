# Rook Modules

Official non-game modules for Rook, published independently from the base launcher. This repository
currently owns the account providers:

- `accounts.microsoft` — Microsoft/Xbox device-code sign-in.
- `accounts.elyby` — Ely.by device-code sign-in for the launcher account broker.

Both are `optional` registry entries; the base launcher does not bundle either. Ely.by is an
independent identity provider, not a game or a piracy shortcut, so it lives beside Microsoft in
the official account-provider set. Third-party providers can ship from their own repositories.

The central registry index is published from the `registry` branch of
[rook-registry](https://github.com/rookstudio/rook-registry) and signed with the embedded official
key. Both providers can be installed from the default source:

```bash
rl module registry install accounts.microsoft
rl module registry install accounts.elyby
```

A provider archive installed directly, or a local child registry passed with `--registry`, still
works.

## Build

The workspace expects sibling checkouts:

```text
../rook
../rook-core
../libs/ReLib.Auth.Microsoft
../libs/ReLib.Auth.ElyBy
```

Override `RookRoot`, `CoreRoot`, `ReLibAuthMicrosoftRoot` and `ReLibAuthElyByRoot` for another
layout.

```bash
dotnet build modules/Re.Module.Accounts.Microsoft
dotnet build modules/Re.Module.Accounts.ElyBy
./scripts/package-module.sh
./scripts/build-registry.py --dir registries/accounts --name 'Rook account providers'
```

Packages are written to `artifacts/modules/`; the generated registry lives at
`registries/accounts/registry.json`. Publish the registry and its `packages/` directory together.
Set `RL_MODULE_SIGNING_KEY=/path/to/key.pem` while packaging to sign the manifest and registry;
unsigned packages are accepted only under permissive trust.

Verify a local package before publishing:

```bash
rl module verify artifacts/modules/publish/modules/accounts.microsoft
rl module registry verify --registry registries/accounts/registry.json
```

A user installs the provider explicitly:

```bash
rl module install /path/to/accounts.microsoft-1.0.0.tar.gz
# or, with a local/community registry:
rl module registry install accounts.microsoft --registry <registry-url>
# the default source serves the official entry:
rl module registry install accounts.microsoft
```

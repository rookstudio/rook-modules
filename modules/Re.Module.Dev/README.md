# Rook developer tools

The optional `dev` extension exposes read-only facts about the active launcher profile. It is not
bundled with the launcher and does not install, launch, or modify a game.

```bash
rl module pack modules/Re.Module.Dev --output /tmp/rook-dev
rl --profile /tmp/rook-dev-profile module install /tmp/rook-dev/dev-0.1.0-pre.tar.gz
rl --profile /tmp/rook-dev-profile dev doctor
rl --profile /tmp/rook-dev-profile dev environment
```

Commands:

| Command | Result |
|---|---|
| `dev profile` | launcher, bundle, product data, active root, daemon socket |
| `dev environment` | `ROOK_RL`, `RL_PROFILE`, `ROOKD_PORT`, `ROOKD_TOKEN_FILE`, daemon socket |
| `dev doctor` | isolation, launcher/bundle presence and port wiring |

`rl module pack` produces an unsigned local package by default. The release workflow signs it with
`RL_MODULE_SIGNING_KEY`; no private key belongs in this checkout, a log, or an argument.

#!/usr/bin/env bash
# Build the rook-net iroh sidecar. The module's MSBuild target copies target/release/rook-net
# (or rook-net.exe) into net/ beside the module assembly on build and publish.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
exec cargo build --manifest-path "$root/net/Cargo.toml" --release "$@"

# rook-net

The netplay sidecar. It owns the iroh endpoint and the TCP tunnel; the launcher module owns
sessions, tickets and the game adapters.

## Protocol

One iroh connection per session. The guest opens the first bidirectional stream as a control
stream:

```text
ROOKNET1 <token>\n
```

The host answers `OK\n` and then accepts one bidirectional stream per forwarded TCP connection.
Each stream is a raw byte pipe to the host's game port.

## Usage

```bash
ROOK_NET_TOKEN=<secret> rook-net host --port 25565 [--ttl 7200]
# stdout: {"event":"hosting","ticket":"endpoint...","endpointId":"..."}

ROOK_NET_TOKEN=<secret> rook-net join --ticket <endpoint-ticket> [--local-port 0] [--ttl 7200]
# stdout: {"event":"joined","localPort":54321}
```

The ticket is an iroh `EndpointTicket`. The token is a per-session capability; the launcher puts
both in the `RLPARTY1` invite code. The launcher passes the token through `ROOK_NET_TOKEN` rather
than argv so it does not appear in a process listing; `--token` remains for a manual run. stdout
carries one JSON event per line; logs and errors go to stderr.

## Build

```bash
cd rook-modules/net

# Native Linux/macOS binary.
../scripts/build-net.sh --locked

# Windows x64 binary, cross-built from Linux; the module packages it as net/rook-net.exe.
# .cargo/config.toml selects the static CRT, so the executable needs no VCRUNTIME140.dll.
cargo xwin build --release --locked --target x86_64-pc-windows-msvc
```

The module's MSBuild target copies both `net/target/release/rook-net` and
`net/target/x86_64-pc-windows-msvc/release/rook-net.exe` into `net/` on build and publish. The
official package therefore carries both binaries; `scripts/package-module.sh` refuses a netplay
archive without the Windows binary unless `RL_NET_ALLOW_LINUX_ONLY=1` is set for a deliberate
development build.

The C# module looks for the binary in `<module>/net/`, beside the module assembly, in the
launcher's `net/` or base directory, or at `ROOK_NET`. Development can still use
`ROOK_NET=/path/to/rook/net/target/release/rook-net`.

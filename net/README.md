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
cargo build --release
```

On Windows build the MSVC target and place `rook-net.exe` at `net/target/release/rook-net.exe`
where the module target expects it:

```powershell
cargo build --release --target x86_64-pc-windows-msvc
copy target\x86_64-pc-windows-msvc\release\rook-net.exe target\release\
```

The C# module looks for the binary in `<module>/net/`, beside the module assembly, in the
launcher's `net/` or base directory, or at `ROOK_NET`. `scripts/build-net.sh` builds the release
binary; the module's MSBuild target copies it into `net/` on build and publish. Development can
still use `ROOK_NET=/path/to/rook/net/target/release/rook-net`.

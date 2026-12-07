# rook-net

The netplay sidecar. It owns the iroh endpoint and the TCP/UDP tunnel; the launcher module owns
sessions, tickets, daemon submission and the game adapters.

## Protocol

One iroh connection per session. The guest opens the first bidirectional stream as a control
stream:

```text
ROOKNET1 <token>\n     raw TCP flows only
ROOKNET2 <token>\n     typed TCP and UDP flows, as well as UDP
```

The host answers `OK\n` for v1 or `OK2\n` for v2. A v1 connection accepts raw byte streams, one per
forwarded TCP connection. A v2 connection prefixes each flow stream with one type byte:

- `T` followed by a raw TCP byte pipe to the host game's TCP port;
- `U` followed by UDP datagrams framed as a big-endian `u16` length and that many bytes. The host
  forwards each datagram from a dedicated loopback UDP socket, so game replies return on the same
  stream. The guest maps local UDP source addresses to streams and sends replies back to that
  source.

TCP-only sessions use `ROOKNET1` and remain compatible with an older sidecar. UDP requires a v2
host. The control token and the session TTL are the same for both versions.

## Usage

```bash
ROOK_NET_TOKEN=<secret> rook-net host --port 25565 [--udp-port 25565] [--ttl 7200] \
  [--relay <url>]... [--relay-token <token>] [--stats-interval 5]
# stdout: {"event":"hosting","ticket":"endpoint...","endpointId":"...","tcpPort":25565,
#          "udpPort":25565,"relayMode":"default","relays":[]}

ROOK_NET_TOKEN=<secret> rook-net join --ticket <endpoint-ticket> \
  [--local-port 0] [--udp-local-port 0] [--ttl 7200] \
  [--relay <url>]... [--relay-token <token>] [--stats-interval 5]
# stdout: {"event":"joined","localPort":54321,"udpLocalPort":54322,
#          "relayMode":"default","relays":[]}
```

At least one of `--port`/`--udp-port` is required on host. `--udp-local-port` is optional on join;
when present, the sidecar binds UDP and uses v2. A requested local UDP port of `0` first tries the
chosen TCP proxy port and falls back to another ephemeral port, so a game that uses both protocols
can usually share one address.

### Relays

By default the sidecar uses iroh's public relay map (`RelayMode::Default`), and `relays` is `[]`.
Pass `--relay <url>` one or more times to use custom relays instead; each URL must be valid and
unique (after normalization), otherwise the sidecar exits with an error. `--relay-token` (or the
`ROOK_NET_RELAY_TOKEN` environment variable) adds an auth token to the custom relay map and is only
valid together with at least one `--relay`. When custom relays are configured, `relayMode` is
`"custom"` and `relays` lists the configured URLs.

### Stats events

While a session is live the sidecar prints one `stats` line every `--stats-interval` seconds
(default `5`; `0` disables stats) on stdout:

```json
{"event":"stats","role":"host","connections":2,"path":"mixed","rttMs":42,
 "relay":"https://relay.example/","sentBytes":1234,"receivedBytes":5678,
 "lostPackets":0,"updatedAt":1765000000000}
```

- `role` is `"host"` or `"join"`.
- `path` is `direct` when every live connection's selected path is an IP path, `relay` when every
  one is a relay path, `mixed` otherwise, and `none` when there are no live connections.
- `rttMs` is the maximum RTT of the selected paths in milliseconds (`0` without connections).
- `relay` is the first selected relay path's URL, or `null`.
- `sentBytes`/`receivedBytes`/`lostPackets` are summed over the live connections.
- `updatedAt` is the emission time in Unix epoch milliseconds.

The ticket is an iroh `EndpointTicket`. The session token is a per-session capability; the launcher
puts both in the `RLPARTY1` invite code. The launcher passes the token through `ROOK_NET_TOKEN`
rather than argv so it does not appear in a process listing; `--token` remains for a manual run.
stdout carries one JSON event per line; logs and errors go to stderr. The sidecar exits when its
parent process dies, the TTL expires, Ctrl+C is pressed, or the host connection closes.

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

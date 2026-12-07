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

The host answers `OK\n` for v1 or `OK2\n` for v2. A host with admission `prompt` writes
`PENDING\n` first and keeps the stream open until it decides, then writes the final `OK`/`OK2` or
`NO` answer and finishes. A v1 connection accepts raw byte streams, one per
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
  [--relay <url>]... [--relay-token <token>] [--stats-interval 5] \
  [--admission] [--control-token <token>]
# stdout: {"event":"hosting","ticket":"endpoint...","endpointId":"...","tcpPort":25565,
#          "udpPort":25565,"relayMode":"default","relays":[],
#          "controlPort":54321,"admission":"open"}

ROOK_NET_TOKEN=<secret> rook-net join --ticket <endpoint-ticket> \
  [--local-port 0] [--udp-local-port 0] [--ttl 7200] \
  [--relay <url>]... [--relay-token <token>] [--stats-interval 5] [--no-reconnect]
# stdout: {"event":"joined","localPort":54321,"udpLocalPort":54322,
#          "relayMode":"default","relays":[]}
```

At least one of `--port`/`--udp-port` is required on host. `--udp-local-port` is optional on join;
when present, the sidecar binds UDP and uses v2. A requested local UDP port of `0` first tries the
chosen TCP proxy port and falls back to another ephemeral port, so a game that uses both protocols
can usually share one address.

### Admission and control

The control token comes from `--control-token` or `ROOK_NET_CONTROL_TOKEN`. Whenever a control
token is present the host starts a loopback-only control listener and reports its port as
`controlPort` in the `hosting` event; without a token `controlPort` is `null` and no control
commands exist. The `admission` field is `"open"` by default and `"prompt"` with `--admission`.

`--admission` requires a control token (otherwise nobody could answer the prompt) and is an error
without one. With admission `open`, a guest is admitted immediately after a valid token. With
`prompt`, the host holds the guest's control stream, writes `PENDING\n`, and emits:

```json
{"event":"admission-request","id":"<endpoint id>","guest":"<first 12 id chars>"}
```

The guest waits up to 120 seconds for `approve`/`deny`. A decision writes `OK\n`/`OK2\n` or
`NO\n` and finishes the control stream; a timeout writes `NO\n`. Approve remembers the endpoint, so
later reconnects are admitted automatically. Deny and kick remember the endpoint as refused; a
refused endpoint receives `NO` on every reconnect until a later `approve`. The control `list`
command drops prompts whose guest connection has already gone away.

The control protocol is one loopback TCP connection per command. All lines are UTF-8 with `\n`
terminators, capped at 4 KiB, with short read/write timeouts:

```text
ROOKCTL1 <control token>\n
{"command":"list"}\n
{"ok":true,...}\n
```

Commands and responses:

```text
{"command":"list"}
  -> {"ok":true,"admission":"prompt"|"open","peers":[
       {"id":"<full endpoint id>","guest":"<first 12>",
        "state":"pending"|"approved"|"denied","connected":true|false}]}

{"command":"approve","guest":"<full id or unique prefix>"}
{"command":"deny","guest":"<full id or unique prefix>"}
{"command":"kick","guest":"<full id or unique prefix>"}
{"command":"drop","guest":"<full id or unique prefix>"}
  -> {"ok":true,"id":"<full endpoint id>"} | {"ok":false,"error":"..."}
```

`deny` and `kick` are the same state change: the endpoint is refused and its live connection is
closed, so a live forwarding session stops immediately. `drop` is a diagnostic for exercising the
reconnect path: it closes an approved peer's live connection without adding it to the denied set,
so the guest reconnects and is admitted again. `approve` clears a refusal, resolves a pending
prompt, and auto-admits future reconnects. A prefix must match exactly one peer; unknown or
ambiguous prefixes return an error. The control token is never printed to stdout or included in any
event, and the listener binds only `127.0.0.1`; the launcher passes the token via
`ROOK_NET_CONTROL_TOKEN` so it stays out of process listings.

### Reconnection

The guest reconnects automatically (disable with `--no-reconnect`). When the host connection
closes it emits:

```json
{"event":"reconnecting","attempt":1,"delayMs":1000}
```

and retries with exponential backoff of 1, 2, 4, 8, 16, then 30 seconds. Every attempt re-runs the
same control handshake and control token; an endpoint the host approved before is admitted
without another prompt. A denial writes `NO` and the host waits briefly for the guest to receive it
before dropping the connection, so `NO` is distinguishable from a transient network failure. On
success it emits:

```json
{"event":"reconnected","attempt":1}
```

A `NO` answer means the session was denied or ended: the guest emits
`{"event":"reconnect-denied"}` and stops with an error instead of retrying. The guest also gives up
after 10 minutes (or the session TTL, whichever comes first) with
`{"event":"reconnect-failed","error":"..."}`. While no connection is current, local TCP accepts are
dropped so the game can retry, and UDP flows bound to the old connection die; the next datagram
from a source opens a fresh flow on the current connection. `--no-reconnect` restores the older
behavior: the sidecar exits when the host connection closes.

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
 "lostPackets":0,"state":"connected","reconnects":0,"updatedAt":1765000000000}
```

- `role` is `"host"` or `"join"`.
- `path` is `direct` when every live connection's selected path is an IP path, `relay` when every
  one is a relay path, `mixed` otherwise, and `none` when there are no live connections.
- `rttMs` is the maximum RTT of the selected paths in milliseconds (`0` without connections).
- `relay` is the first selected relay path's URL, or `null`.
- `sentBytes`/`receivedBytes`/`lostPackets` are summed over the live connections.
- `state` is `"connected"` or `"reconnecting"`; the host always reports `connected`.
- `reconnects` counts successful guest reconnections and stays `0` on the host.
- `updatedAt` is the emission time in Unix epoch milliseconds.

The ticket is an iroh `EndpointTicket`. The session token is a per-session capability; the launcher
puts both in the `RLPARTY1` invite code. The launcher passes the token through `ROOK_NET_TOKEN`
rather than argv so it does not appear in a process listing; `--token` remains for a manual run.
stdout carries one JSON event per line; logs and errors go to stderr. The sidecar exits when its
parent process dies, the TTL expires, Ctrl+C is pressed, or the host connection ends and cannot be
re-established (with `--no-reconnect`, a closed host connection ends the guest immediately).

## Live smoke

The hermetic tests cover the state machines and parsers; these scripts exercise real iroh sockets
through the public relays and are therefore not part of the gate:

```bash
# Linux/macOS: admission, approve, echo, drop/reconnect, echo again, kick, denial.
python3 rook-modules/scripts/test-net-live.py
ROOK_NET=/path/to/rook-net python3 rook-modules/scripts/test-net-live.py
```

`rook-modules/scripts/test-net-windows.ps1` runs the same admission, drop/reconnect, kick and
denial flow in the native Windows CI job, alongside the existing TCP/UDP echo checks.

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

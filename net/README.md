# rook-net

Netplay sidecar for Rook: hosts/joins declared TCP/UDP ports through an iroh tunnel with optional
admission, reconnect, relay selection and signed relay directories/revocations. Packaged by the
netplay module as `net/rook-net` and `net/rook-net.exe`.

## Protocol and usage

The CLI exchanges newline-delimited JSON events on stdout; errors and diagnostics go to stderr.
Host emits `{ "event":"hosting", "ticket":"endpoint...", "endpointId":"...", "tcpPort":25565,
"udpPort":25565, "relayMode":"default", "relays":[], "controlPort":54321, "admission":"open" }`.
Join emits `{ "event":"joined", "localPort":54321, "udpLocalPort":54322, "relayMode":"default",
"relays":[] }`. Invites use the `RLPARTY1` code; `--game minecraft` discovers the LAN beacon port.

## Admission and control

`--admission` requires a control token (`--control-token` or `ROOK_NET_CONTROL_TOKEN`, never placed
in invites/stdout/status) and holds new peers as `pending`. The host binds a loopback control socket;
`approve`/`deny`/`kick` accept full endpoint id or unique prefix. `deny`/`kick` add the endpoint to
the session denied set and close its live connection; reconnect stays refused until approved or the
session ends.

## Reconnection

Default reconnect retries the same endpoint with exponential backoff (1, 2, 4, 8, 16, then 30 s),
auto-admits endpoints the host already approved, emits `reconnecting` (attempt, delay) and
`reconnected`, emits `reconnect-denied` on a `NO` answer, and gives up after ten minutes or session
TTL with `reconnect-failed`. `--no-reconnect` restores single-attempt behavior.

## Relays

Selection order: explicit `--relay` (comma-separated), `ROOK_NET_RELAY`, signed community directory
(local file before registry URL), invite hints, then iroh public relays. `ROOK_NET_RELAY_TOKEN`
authenticates a private relay. Host carries effective measured relays (at most four) in the invite.
Directory/revocation formats, canonical signature bytes, cache/grace/redirect bounds and env vars are
documented in [`../README.md`](../README.md); the launcher verifies directories/revocations before
starting the sidecar and orders relays by bounded TCP connect latency (reachable first, deduped).
A directory is a bootstrap hint, not live relay proof.

## Stats and events

`stats` events report `path`, `rttMs`, `sentBytes`, `receivedBytes`, `lostPackets`, `connections`,
`relay`, `telemetryAt`, `connectionState` (`connected`/`reconnecting`), `reconnects` and `peers`
(`id`, `state`, `connected`). The sidecar samples every five seconds so a background session's
telemetry stays visible to `party status` after the CLI exits.

## Live smoke and build

```bash
# Linux/macOS: admission, approve, echo, drop/reconnect, echo again, kick, denial.
python3 rook-modules/scripts/test-net-live.py
ROOK_NET=/path/to/rook-net python3 rook-modules/scripts/test-net-live.py
cd rook-modules/net && ../scripts/build-net.sh --locked
cargo xwin build --release --locked --manifest-path net/Cargo.toml --target x86_64-pc-windows-msvc
```

Hermetic tests cover state machines/parsers; live scripts exercise real iroh sockets through public
relays and are outside the gate (`test-net-windows.ps1` runs in native Windows CI). The MSBuild
publish target copies both binaries into `net/`; packaging requires the Windows exe unless
`RL_NET_ALLOW_LINUX_ONLY=1`. `.cargo/config.toml` selects the static CRT so the exe needs no
`VCRUNTIME140.dll`. The C# module finds the binary beside the assembly, launcher net/base dirs or
`ROOK_NET`. The sidecar exits on parent death, TTL, Ctrl+C or unrecoverable host loss; `--token` is
read from environment/file rather than argv where possible.

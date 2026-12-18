use std::collections::HashMap;
use std::future::Future;
use std::io::Write;
use std::net::SocketAddr;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use anyhow::{anyhow, bail, Context, Result};
use iroh::{
    endpoint::{presets, Connection, WeakConnectionHandle},
    Endpoint, EndpointAddr, EndpointId, RelayMap, RelayMode, RelayUrl, TransportAddr,
};
use iroh_tickets::{endpoint::EndpointTicket, Ticket};
use serde_json::{json, Value};
use tokio::io::{
    AsyncBufRead, AsyncBufReadExt, AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt, BufReader,
};
use tokio::net::{TcpListener, TcpStream, UdpSocket};
use tokio::sync::{mpsc, oneshot, Mutex, RwLock, Semaphore};
use tokio::time::timeout;

const ALPN: &[u8] = b"rook/net/1";
const CONTROL_V1: &str = "ROOKNET1";
const CONTROL_V2: &str = "ROOKNET2";
const CONTROL_PREFIX: &str = "ROOKCTL1";
const HANDSHAKE_TIMEOUT: Duration = Duration::from_secs(15);
// The host may hold the control stream open while an admission prompt waits for a decision.
const CONTROL_ANSWER_TIMEOUT: Duration = Duration::from_secs(135);
const ADMISSION_TIMEOUT: Duration = Duration::from_secs(120);
const CONTROL_TIMEOUT: Duration = Duration::from_secs(5);
const MAX_CONTROL_LINE: usize = 4096;
const MAX_CONTROL_ANSWER: usize = 64;
const MAX_TOKEN_BYTES: usize = 1024;
const RECONNECT_MAX_DELAY: Duration = Duration::from_secs(30);
const RECONNECT_DEADLINE: Duration = Duration::from_secs(600);
const MAX_CONNECTIONS: usize = 64;
const MAX_FLOWS: usize = 128;
const MAX_DATAGRAM: usize = 65_535;
const DEFAULT_STATS_INTERVAL: u64 = 5;
const STATS_FILE_ENV: &str = "ROOK_NET_STATS_FILE";

type StatsRegistry = Arc<Mutex<HashMap<usize, WeakConnectionHandle>>>;

// A background sidecar outlives the CLI process that started it, so its standard
// streams can close while the tunnel is still live. Diagnostics must never panic the
// session task when the parent's pipe is gone.
macro_rules! log_stderr {
    ($($arg:tt)*) => {{
        let _ = writeln!(std::io::stderr(), $($arg)*);
    }};
}

#[tokio::main]
async fn main() -> Result<()> {
    let args: Vec<String> = std::env::args().skip(1).collect();
    if args.iter().any(|arg| arg == "--help" || arg == "-h") {
        usage();
        return Ok(());
    }
    match args.first().map(String::as_str) {
        Some("host") => host(Options::parse(&args[1..])?).await,
        Some("join") => join(Options::parse(&args[1..])?).await,
        Some("--help" | "-h") | None => {
            usage();
            Ok(())
        }
        Some(other) => bail!("unknown command '{other}' (expected host or join)"),
    }
}

const USAGE: &str = "rook-net host [--port <tcp-port>] [--udp-port <udp-port>] [--ttl <seconds>]\n\
\x20            [--relay <http(s)-url>]... [--relay-token <token>] [--stats-interval <seconds>]\n\
\x20            [--admission] [--control-token <token>]\n\
rook-net join --ticket <endpoint-ticket> [--local-port <tcp-port>] \
[--udp-local-port <udp-port>] [--ttl <seconds>]\n\
\x20            [--relay <http(s)-url>]... [--relay-token <token>] [--stats-interval <seconds>]\n\
\x20            [--no-reconnect]\n\
The session token is read from ROOK_NET_TOKEN (or --token for a manual run).\n\
--relay accepts http(s) URLs and may be repeated to use custom iroh relays; --relay-token\n\
(or ROOK_NET_RELAY_TOKEN) requires at least one --relay. A stats event is printed every\n\
--stats-interval seconds (default 5); 0 disables stats events.\n\
The host control token is read from ROOK_NET_CONTROL_TOKEN (or --control-token);\n\
--admission requires it and makes new guests wait for approve/deny. The join side\n\
reconnects automatically unless --no-reconnect is given.";

fn usage() {
    log_stderr!("{USAGE}");
}

fn validate_token(name: &str, token: &str) -> Result<()> {
    if token.trim().is_empty() {
        bail!("the {name} must not be empty or whitespace");
    }
    if token.len() > MAX_TOKEN_BYTES {
        bail!("the {name} must be at most {MAX_TOKEN_BYTES} bytes");
    }
    Ok(())
}

#[derive(Debug)]
struct Options {
    port: Option<u16>,
    udp_port: Option<u16>,
    token: Option<String>,
    ticket: Option<String>,
    local_port: u16,
    udp_local_port: Option<u16>,
    ttl: Option<Duration>,
    relays: Vec<String>,
    relay_token: Option<String>,
    stats_interval: Option<Duration>,
    admission: bool,
    control_token: Option<String>,
    reconnect: bool,
}

impl Default for Options {
    fn default() -> Self {
        Self {
            port: None,
            udp_port: None,
            token: None,
            ticket: None,
            local_port: 0,
            udp_local_port: None,
            ttl: None,
            relays: Vec::new(),
            relay_token: None,
            stats_interval: Some(Duration::from_secs(DEFAULT_STATS_INTERVAL)),
            admission: false,
            control_token: None,
            reconnect: true,
        }
    }
}

impl Options {
    fn parse(args: &[String]) -> Result<Self> {
        let mut options = Options::default();
        let mut index = 0;
        while index < args.len() {
            let flag = args[index].as_str();
            if flag == "--admission" {
                options.admission = true;
                index += 1;
                continue;
            }
            if flag == "--no-reconnect" {
                options.reconnect = false;
                index += 1;
                continue;
            }
            let value = args
                .get(index + 1)
                .ok_or_else(|| anyhow!("{flag} needs a value"))?;
            match flag {
                "--port" => options.port = Some(value.parse()?),
                "--udp-port" => options.udp_port = Some(value.parse()?),
                "--token" => options.token = Some(value.clone()),
                "--ticket" => options.ticket = Some(value.clone()),
                "--local-port" => options.local_port = value.parse()?,
                "--udp-local-port" => options.udp_local_port = Some(value.parse()?),
                "--control-token" => options.control_token = Some(value.clone()),
                "--relay" => options.relays.push(value.clone()),
                "--relay-token" => options.relay_token = Some(value.clone()),
                "--stats-interval" => {
                    let seconds: u64 = value.parse()?;
                    options.stats_interval = (seconds > 0).then(|| Duration::from_secs(seconds));
                }
                "--ttl" => {
                    let seconds: u64 = value.parse()?;
                    options.ttl = (seconds > 0).then(|| Duration::from_secs(seconds));
                }
                other => bail!("unknown option '{other}'"),
            }
            index += 2;
        }
        Ok(options)
    }

    fn token(&self) -> Result<String> {
        let token = self
            .token
            .clone()
            .or_else(|| std::env::var("ROOK_NET_TOKEN").ok())
            .ok_or_else(|| anyhow!("ROOK_NET_TOKEN (or --token) is required"))?;
        validate_token("session token", &token)?;
        Ok(token)
    }

    fn control_token(&self) -> Option<String> {
        self.control_token
            .clone()
            .or_else(|| std::env::var("ROOK_NET_CONTROL_TOKEN").ok())
    }

    /// Resolves the control token and rejects `--admission` without one, because the prompt
    /// could never be answered. Returns the token when the control listener should run.
    fn admission_setup(&self) -> Result<Option<String>> {
        self.admission_setup_with(self.control_token())
    }

    fn admission_setup_with(&self, token: Option<String>) -> Result<Option<String>> {
        if let Some(token) = &token {
            validate_token("control token", token)?;
        }
        match (self.admission, token) {
            (true, None) => bail!("--admission requires --control-token or ROOK_NET_CONTROL_TOKEN"),
            (_, token) => Ok(token),
        }
    }

    fn relay_token(&self) -> Option<String> {
        self.relay_token
            .clone()
            .or_else(|| std::env::var("ROOK_NET_RELAY_TOKEN").ok())
            .filter(|token| !token.is_empty())
    }

    /// Resolves the iroh relay mode from the repeated `--relay` flags and the optional token.
    /// Returns the mode together with the configured custom relay URLs (empty for the default
    /// relay map). The token is only meaningful with at least one custom relay.
    fn relay_setup(&self) -> Result<(RelayMode, Vec<String>)> {
        self.relay_setup_with(self.relay_token())
    }

    fn relay_setup_with(&self, token: Option<String>) -> Result<(RelayMode, Vec<String>)> {
        if self.relays.is_empty() {
            if token.is_some() {
                bail!("--relay-token (or ROOK_NET_RELAY_TOKEN) requires at least one --relay");
            }
            return Ok((RelayMode::Default, Vec::new()));
        }
        let mut urls: Vec<RelayUrl> = Vec::with_capacity(self.relays.len());
        for raw in &self.relays {
            let url: RelayUrl = raw
                .parse()
                .with_context(|| format!("invalid relay URL '{raw}'"))?;
            if urls.iter().any(|existing| existing == &url) {
                bail!("duplicate relay URL '{raw}'");
            }
            urls.push(url);
        }
        let urls: Vec<String> = urls.iter().map(ToString::to_string).collect();
        let mut map = RelayMap::try_from_iter(urls.iter().map(String::as_str))
            .map_err(|error| anyhow!("invalid relay list: {error}"))?;
        if let Some(token) = token {
            map = map.with_auth_token(token);
        }
        Ok((RelayMode::Custom(map), urls))
    }
}

async fn host(options: Options) -> Result<()> {
    let tcp_port = options.port.filter(|port| *port != 0);
    let udp_port = options.udp_port.filter(|port| *port != 0);
    if tcp_port.is_none() && udp_port.is_none() {
        bail!("--port and/or --udp-port must be between 1 and 65535");
    }
    let token = options.token()?;
    let control_token = options.admission_setup()?;
    let admission = if options.admission {
        AdmissionMode::Prompt
    } else {
        AdmissionMode::Open
    };
    let (relay_mode, relays) = options.relay_setup()?;

    let endpoint = Endpoint::builder(presets::N0)
        .relay_mode(relay_mode)
        .alpns(vec![ALPN.to_vec()])
        .bind()
        .await
        .context("bind iroh endpoint")?;
    endpoint.online().await;

    // Bind and start the control listener before announcing the session so the launcher can
    // always connect to the advertised port.
    let control = if let Some(control_token) = control_token {
        let listener = TcpListener::bind(("127.0.0.1", 0))
            .await
            .context("bind control listener")?;
        let port = listener.local_addr()?.port();
        let table = Arc::new(Mutex::new(AdmissionTable::new(admission)));
        let task = tokio::spawn(control_loop(listener, control_token, table.clone()));
        Some(ControlHost { port, table, task })
    } else {
        None
    };

    let ticket = EndpointTicket::new(endpoint.addr()).encode_string();
    print_event(json!({
        "event": "hosting",
        "ticket": ticket,
        "endpointId": endpoint.id().to_string(),
        "tcpPort": tcp_port,
        "udpPort": udp_port,
        "relayMode": if relays.is_empty() { "default" } else { "custom" },
        "relays": relays,
        "controlPort": control.as_ref().map(|control| control.port),
        "admission": admission.as_str(),
    }))?;

    let (stats, stats_task) = if let Some(interval) = options.stats_interval {
        let registry = new_stats_registry();
        let status = Arc::new(Mutex::new(LinkStatus::default()));
        let stats_file = stats_file_from_env();
        let task = tokio::spawn(stats_loop(
            "host",
            registry.clone(),
            status,
            interval,
            stats_file,
        ));
        (Some(registry), Some(task))
    } else {
        (None, None)
    };

    let admission_table = control.as_ref().map(|control| control.table.clone());
    let connections = Arc::new(Semaphore::new(MAX_CONNECTIONS));
    let accept = async {
        while let Some(incoming) = endpoint.accept().await {
            let token = token.clone();
            let stats = stats.clone();
            let admission = admission_table.clone();
            let Ok(permit) = connections.clone().acquire_owned().await else {
                break;
            };
            tokio::spawn(async move {
                let _permit = permit;
                match incoming.await {
                    Ok(connection) => {
                        if let Err(error) =
                            serve(connection, tcp_port, udp_port, token, stats, admission).await
                        {
                            log_stderr!("rook-net: guest closed: {error:#}");
                        }
                    }
                    Err(error) => log_stderr!("rook-net: accept failed: {error:#}"),
                }
            });
        }
        Ok(())
    };

    let result = wait_or_ttl(accept, options.ttl).await;
    if let Some(task) = stats_task {
        task.abort();
    }
    if let Some(control) = control {
        control.task.abort();
    }
    endpoint.close().await;
    print_event(json!({"event": "stopped"}))?;
    result
}

async fn join(options: Options) -> Result<()> {
    let token = options.token()?;
    let ticket = options
        .ticket
        .as_deref()
        .ok_or_else(|| anyhow!("--ticket is required"))?;
    let ticket: EndpointTicket = ticket.parse().context("parse endpoint ticket")?;
    let addr = ticket.endpoint_addr().clone();
    let wants_udp = options.udp_local_port.is_some();
    let reconnect = options.reconnect;
    let (relay_mode, relays) = options.relay_setup()?;

    let endpoint = Endpoint::builder(presets::N0)
        .relay_mode(relay_mode)
        .bind()
        .await
        .context("bind iroh endpoint")?;
    let connection = match connect_and_handshake(&endpoint, addr.clone(), &token, wants_udp).await {
        Ok(connection) => connection,
        Err(ConnectFailure::Denied) => {
            bail!("host denied the session (wrong token or admission denied)")
        }
        Err(ConnectFailure::Failed(error) | ConnectFailure::Fatal(error)) => return Err(error),
    };
    let current = Arc::new(RwLock::new(Some(connection.clone())));
    let link = Arc::new(Mutex::new(LinkStatus::default()));

    let (stats, stats_task) = if let Some(interval) = options.stats_interval {
        let registry = new_stats_registry();
        register_connection(&registry, &connection).await;
        let stats_file = stats_file_from_env();
        let task = tokio::spawn(stats_loop(
            "join",
            registry.clone(),
            link.clone(),
            interval,
            stats_file,
        ));
        (Some(registry), Some(task))
    } else {
        (None, None)
    };

    let listener = TcpListener::bind(("127.0.0.1", options.local_port))
        .await
        .context("bind local proxy")?;
    let local_port = listener.local_addr()?.port();

    let udp = if let Some(requested) = options.udp_local_port {
        // Prefer the same numeric port for TCP and UDP so a game that uses both can be launched
        // with one address. A fixed request is honored or reported; zero falls back to ephemeral.
        let preferred = if requested == 0 {
            local_port
        } else {
            requested
        };
        let socket = match UdpSocket::bind(("127.0.0.1", preferred)).await {
            Ok(socket) => socket,
            Err(error) if requested == 0 => {
                UdpSocket::bind(("127.0.0.1", 0)).await.with_context(|| {
                    format!("bind local UDP proxy (preferred {preferred}: {error})")
                })?
            }
            Err(error) => return Err(error).context("bind local UDP proxy"),
        };
        Some(Arc::new(socket))
    } else {
        None
    };
    let udp_local_port = udp
        .as_ref()
        .map(|socket| socket.local_addr().map(|a| a.port()))
        .transpose()?;
    print_event(json!({
        "event": "joined",
        "localPort": local_port,
        "udpLocalPort": udp_local_port,
        "relayMode": if relays.is_empty() { "default" } else { "custom" },
        "relays": relays,
    }))?;

    let tcp_accept = async {
        loop {
            match listener.accept().await {
                Ok((tcp, _)) => {
                    // While a reconnect is in flight there is no host to forward to. Drop the
                    // accepted socket so the game retries instead of crashing the sidecar.
                    if current.read().await.is_none() {
                        drop(tcp);
                        continue;
                    }
                    let current = current.clone();
                    tokio::spawn(async move {
                        let result = if wants_udp {
                            forward_v2(tcp, current).await
                        } else {
                            forward_v1(tcp, current).await
                        };
                        if let Err(error) = result {
                            log_stderr!("rook-net: proxy failed: {error:#}");
                        }
                    });
                }
                Err(error) => {
                    return Err(anyhow!("local accept failed: {error}"));
                }
            }
        }
    };
    let udp_loop = maybe_udp_local_loop(udp.map(|socket| (socket, current.clone())));

    let session = async {
        if reconnect {
            tokio::select! {
                result = tcp_accept => result,
                result = udp_loop => result,
                result = supervise_reconnect(
                    endpoint.clone(),
                    current.clone(),
                    addr,
                    token,
                    wants_udp,
                    stats.clone(),
                    link.clone(),
                ) => result,
            }
        } else {
            tokio::select! {
                result = tcp_accept => result,
                result = udp_loop => result,
                _ = connection.closed() => {
                    log_stderr!("rook-net: host closed the tunnel");
                    Ok(())
                }
            }
        }
    };

    let result = wait_or_ttl(session, options.ttl).await;
    if let Some(task) = stats_task {
        task.abort();
    }
    if let Some(connection) = current.read().await.clone() {
        connection.close(0u32.into(), b"rook-net done");
    }
    endpoint.close().await;
    print_event(json!({"event": "stopped"}))?;
    result
}

async fn maybe_udp_local_loop(
    udp: Option<(Arc<UdpSocket>, Arc<RwLock<Option<Connection>>>)>,
) -> Result<()> {
    match udp {
        Some((socket, current)) => udp_local_loop(current, socket).await,
        None => std::future::pending().await,
    }
}

/// Why a control handshake failed. A `NO` answer is fatal for reconnection: the host ended the
/// session or denied admission, so retrying would only repeat it. Protocol errors are fatal too.
enum ConnectFailure {
    Denied,
    Fatal(anyhow::Error),
    Failed(anyhow::Error),
}

async fn connect_and_handshake(
    endpoint: &Endpoint,
    addr: EndpointAddr,
    token: &str,
    wants_udp: bool,
) -> std::result::Result<Connection, ConnectFailure> {
    let connection = timeout(HANDSHAKE_TIMEOUT, endpoint.connect(addr, ALPN))
        .await
        .map_err(|_| ConnectFailure::Failed(anyhow!("connect to host timed out")))?
        .map_err(|error| ConnectFailure::Failed(anyhow!(error).context("connect to host")))?;
    let (mut send, mut recv) = timeout(HANDSHAKE_TIMEOUT, connection.open_bi())
        .await
        .map_err(|_| ConnectFailure::Failed(anyhow!("open control stream timed out")))?
        .map_err(|error| ConnectFailure::Failed(anyhow!(error).context("open control stream")))?;
    let control = if wants_udp { CONTROL_V2 } else { CONTROL_V1 };
    send.write_all(format!("{control} {token}\n").as_bytes())
        .await
        .map_err(|error| ConnectFailure::Failed(anyhow!(error).context("write control line")))?;
    send.finish()
        .map_err(|error| ConnectFailure::Failed(anyhow!(error).context("finish control stream")))?;
    let answer = timeout(CONTROL_ANSWER_TIMEOUT, recv.read_to_end(MAX_CONTROL_ANSWER))
        .await
        .map_err(|_| ConnectFailure::Failed(anyhow!("control handshake timed out")))?
        .map_err(|error| ConnectFailure::Failed(anyhow!(error).context("read control answer")))?;
    match parse_control_answer(&answer) {
        ControlAnswer::Denied => Err(ConnectFailure::Denied),
        ControlAnswer::Ok2 => Ok(connection),
        ControlAnswer::Ok if !wants_udp => Ok(connection),
        ControlAnswer::Ok => Err(ConnectFailure::Fatal(anyhow!(
            "host does not support UDP forwarding"
        ))),
        ControlAnswer::Invalid => Err(ConnectFailure::Fatal(anyhow!(
            "host sent an invalid control answer"
        ))),
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum ControlAnswer {
    Ok,
    Ok2,
    Denied,
    Invalid,
}

/// Parses the host's control answer. An admission prompt prefixes the eventual answer with one
/// or more `PENDING\n` lines while the host waits for a decision.
fn parse_control_answer(answer: &[u8]) -> ControlAnswer {
    let Ok(mut text) = std::str::from_utf8(answer) else {
        return ControlAnswer::Invalid;
    };
    while let Some(rest) = text.strip_prefix("PENDING\n") {
        text = rest;
    }
    match text {
        "OK\n" => ControlAnswer::Ok,
        "OK2\n" => ControlAnswer::Ok2,
        "NO\n" => ControlAnswer::Denied,
        _ => ControlAnswer::Invalid,
    }
}

/// Exponential reconnect backoff: 1, 2, 4, 8, 16, then 30 seconds capped.
fn reconnect_delay(attempt: u32) -> Duration {
    let exponent = attempt.saturating_sub(1).min(5);
    Duration::from_secs(1u64 << exponent).min(RECONNECT_MAX_DELAY)
}

fn reconnect_deadline_exceeded(started: Instant, now: Instant) -> bool {
    now.duration_since(started) >= RECONNECT_DEADLINE
}

async fn supervise_reconnect(
    endpoint: Endpoint,
    current: Arc<RwLock<Option<Connection>>>,
    addr: EndpointAddr,
    token: String,
    wants_udp: bool,
    stats: Option<StatsRegistry>,
    link: Arc<Mutex<LinkStatus>>,
) -> Result<()> {
    loop {
        let Some(connection) = current.read().await.clone() else {
            bail!("no current host connection");
        };
        connection.closed().await;
        *current.write().await = None;
        log_stderr!("rook-net: host closed the tunnel; reconnecting");
        let previous = connection.stable_id();
        if let Some(stats) = &stats {
            stats.lock().await.remove(&previous);
        }
        link.lock().await.reconnecting = true;

        let started = Instant::now();
        let mut attempt = 0u32;
        loop {
            attempt = attempt.saturating_add(1);
            let delay = reconnect_delay(attempt);
            if reconnect_deadline_exceeded(started, Instant::now()) {
                link.lock().await.reconnecting = false;
                let error = format!(
                    "could not reconnect within {} seconds",
                    RECONNECT_DEADLINE.as_secs()
                );
                print_event(json!({"event": "reconnect-failed", "error": error}))?;
                bail!("{error}");
            }
            print_event(json!({
                "event": "reconnecting",
                "attempt": attempt,
                "delayMs": delay.as_millis() as u64,
            }))?;
            tokio::time::sleep(delay).await;
            match connect_and_handshake(&endpoint, addr.clone(), &token, wants_udp).await {
                Ok(connection) => {
                    if let Some(stats) = &stats {
                        replace_connection(stats, previous, &connection).await;
                    }
                    *current.write().await = Some(connection);
                    let mut link = link.lock().await;
                    link.reconnecting = false;
                    link.reconnects = link.reconnects.saturating_add(1);
                    drop(link);
                    print_event(json!({"event": "reconnected", "attempt": attempt}))?;
                    break;
                }
                Err(ConnectFailure::Denied) => {
                    link.lock().await.reconnecting = false;
                    print_event(json!({"event": "reconnect-denied"}))?;
                    bail!("host denied the reconnection");
                }
                Err(ConnectFailure::Fatal(error)) => {
                    link.lock().await.reconnecting = false;
                    print_event(json!({
                        "event": "reconnect-failed",
                        "error": format!("{error:#}"),
                    }))?;
                    return Err(error);
                }
                Err(ConnectFailure::Failed(error)) => {
                    log_stderr!("rook-net: reconnect attempt {attempt} failed: {error:#}");
                }
            }
        }
    }
}

async fn current_connection(current: &Arc<RwLock<Option<Connection>>>) -> Result<Connection> {
    current
        .read()
        .await
        .clone()
        .ok_or_else(|| anyhow!("no current host connection"))
}

/// Swaps the sampled connection after a reconnect. Removing the closed one first keeps stats
/// showing a single guest connection even while the old handle is still upgradeable.
async fn replace_connection(registry: &StatsRegistry, previous: usize, connection: &Connection) {
    let mut registry = registry.lock().await;
    registry.remove(&previous);
    registry.insert(connection.stable_id(), connection.weak_handle());
}

async fn wait_or_ttl<F>(work: F, ttl: Option<Duration>) -> Result<()>
where
    F: Future<Output = Result<()>>,
{
    tokio::select! {
        result = work => result,
        _ = tokio::signal::ctrl_c() => Ok(()),
        _ = async {
            if let Some(ttl) = ttl {
                tokio::time::sleep(ttl).await;
            } else {
                std::future::pending::<()>().await;
            }
        } => Ok(()),
        _ = wait_for_parent_exit() => {
            log_stderr!("rook-net: launcher process exited");
            Ok(())
        }
    }
}

async fn wait_for_parent_exit() {
    let Some(pid) = std::env::var("ROOK_NET_PARENT_PID")
        .ok()
        .and_then(|value| value.parse::<u32>().ok())
    else {
        std::future::pending::<()>().await;
        return;
    };
    loop {
        tokio::time::sleep(Duration::from_secs(1)).await;
        if !parent_alive(pid) {
            return;
        }
    }
}

#[cfg(unix)]
fn parent_alive(pid: u32) -> bool {
    unsafe { libc::kill(pid as libc::pid_t, 0) == 0 }
}

#[cfg(windows)]
fn parent_alive(pid: u32) -> bool {
    use windows_sys::Win32::Foundation::{CloseHandle, STILL_ACTIVE};
    use windows_sys::Win32::System::Threading::{
        GetExitCodeProcess, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION,
    };

    unsafe {
        let handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if handle.is_null() {
            return false;
        }
        let mut exit_code = 0u32;
        let ok = GetExitCodeProcess(handle, &mut exit_code);
        CloseHandle(handle);
        ok != 0 && exit_code == STILL_ACTIVE as u32
    }
}

/// Writes `NO` and waits briefly for the peer to receive it before the connection handle drops
/// and sends CONNECTION_CLOSE. Without the wait the close can win and a guest cannot tell a denial
/// from a transient failure.
async fn deny_control(
    send: &mut iroh::endpoint::SendStream,
    connection: &Connection,
) -> Result<()> {
    send.write_all(b"NO\n").await?;
    send.finish()?;
    let _ = timeout(Duration::from_secs(1), connection.closed()).await;
    Ok(())
}

async fn serve(
    connection: Connection,
    tcp_port: Option<u16>,
    udp_port: Option<u16>,
    token: String,
    stats: Option<StatsRegistry>,
    admission: Option<Arc<Mutex<AdmissionTable>>>,
) -> Result<()> {
    // Release the peer entry on every exit path, including a refused admission or a failed
    // post-admission write. Otherwise a denied peer stays marked connected in the control list.
    let result = serve_inner(
        connection.clone(),
        tcp_port,
        udp_port,
        token,
        stats,
        admission.clone(),
    )
    .await;
    release_connection(&admission, &connection).await;
    result
}

async fn serve_inner(
    connection: Connection,
    tcp_port: Option<u16>,
    udp_port: Option<u16>,
    token: String,
    stats: Option<StatsRegistry>,
    admission: Option<Arc<Mutex<AdmissionTable>>>,
) -> Result<()> {
    let (mut send, mut recv) = timeout(HANDSHAKE_TIMEOUT, connection.accept_bi())
        .await
        .context("control stream timed out")??;
    let control = timeout(HANDSHAKE_TIMEOUT, recv.read_to_end(512))
        .await
        .context("control token timed out")??;
    let line = String::from_utf8_lossy(&control);
    let Some((version, offered)) = parse_control_offer(&line) else {
        deny_control(&mut send, &connection).await?;
        bail!("missing control prefix");
    };
    if !constant_time_eq(offered.as_bytes(), token.as_bytes()) {
        deny_control(&mut send, &connection).await?;
        bail!("token mismatch");
    }
    if let Some(error) = control_version_error(version, tcp_port, udp_port) {
        // Refuse unsupported control versions before an admission prompt can be shown.
        deny_control(&mut send, &connection).await?;
        bail!("{error}");
    }
    if let Some(admission) = &admission {
        if request_admission(admission, &connection, &mut send).await? == AdmissionDecision::Denied
        {
            deny_control(&mut send, &connection).await?;
            bail!("admission denied");
        }
    }
    send.write_all(if version == 2 { b"OK2\n" } else { b"OK\n" })
        .await?;
    send.finish()?;

    let connection_id = connection.stable_id();
    if let Some(stats) = &stats {
        stats
            .lock()
            .await
            .insert(connection_id, connection.weak_handle());
    }

    let flows = Arc::new(Semaphore::new(MAX_FLOWS));
    loop {
        let (send, mut recv) = match connection.accept_bi().await {
            Ok(stream) => stream,
            Err(_) => break,
        };
        let Ok(permit) = flows.clone().acquire_owned().await else {
            break;
        };
        tokio::spawn(async move {
            let _permit = permit;
            let result: Result<()> = if version == 1 {
                let Some(port) = tcp_port else {
                    bail!("version 1 requires a TCP port");
                };
                pipe_to_game(send, recv, port).await
            } else {
                match read_flow_kind(&mut recv).await {
                    Ok(Some(FlowKind::Tcp)) => {
                        let Some(port) = tcp_port else {
                            bail!("TCP flow requested without a TCP port");
                        };
                        pipe_to_game(send, recv, port).await
                    }
                    Ok(Some(FlowKind::Udp)) => {
                        let Some(port) = udp_port else {
                            bail!("UDP flow requested without a UDP port");
                        };
                        pipe_udp_to_game(send, recv, port).await
                    }
                    Ok(None) => Ok::<(), anyhow::Error>(()),
                    Err(error) => Err(error),
                }
            };
            if let Err(error) = result {
                log_stderr!("rook-net: stream closed: {error:#}");
            }
            Ok::<(), anyhow::Error>(())
        });
    }
    if let Some(stats) = &stats {
        stats.lock().await.remove(&connection_id);
    }
    Ok(())
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum AdmissionMode {
    Open,
    Prompt,
}

impl AdmissionMode {
    fn as_str(self) -> &'static str {
        match self {
            AdmissionMode::Open => "open",
            AdmissionMode::Prompt => "prompt",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum PeerState {
    Pending,
    Approved,
    Denied,
}

impl PeerState {
    fn as_str(self) -> &'static str {
        match self {
            PeerState::Pending => "pending",
            PeerState::Approved => "approved",
            PeerState::Denied => "denied",
        }
    }
}

struct Peer {
    state: PeerState,
    pending: Option<oneshot::Sender<bool>>,
    pending_seq: u64,
    connection: Option<Connection>,
}

struct AdmissionTable {
    mode: AdmissionMode,
    peers: HashMap<EndpointId, Peer>,
    next_seq: u64,
}

impl AdmissionTable {
    fn new(mode: AdmissionMode) -> Self {
        Self {
            mode,
            peers: HashMap::new(),
            next_seq: 0,
        }
    }

    fn peer_entry(&mut self, id: EndpointId) -> &mut Peer {
        self.peers.entry(id).or_insert_with(|| Peer {
            state: PeerState::Pending,
            pending: None,
            pending_seq: 0,
            connection: None,
        })
    }

    /// Drops pending peers whose waiter is gone, then renders the current peer list.
    fn peer_views(&mut self) -> Vec<Value> {
        self.peers.retain(|_, peer| {
            !(peer.state == PeerState::Pending
                && peer
                    .pending
                    .as_ref()
                    .map_or(false, oneshot::Sender::is_closed))
        });
        let mut views: Vec<(String, Value)> = self
            .peers
            .iter()
            .map(|(id, peer)| {
                let id = id.to_string();
                let view = json!({
                    "id": id,
                    "guest": short_id(&id),
                    "state": peer.state.as_str(),
                    "connected": peer.connection.is_some(),
                });
                (id, view)
            })
            .collect();
        views.sort_by(|left, right| left.0.cmp(&right.0));
        views.into_iter().map(|(_, view)| view).collect()
    }

    /// Applies approve/deny/kick to the single peer matching `target` (a full id or unique
    /// prefix). Deny and kick share the state transition; both close the live connection.
    fn decide(&mut self, command: &str, target: &str) -> std::result::Result<EndpointId, String> {
        let mut ids: Vec<String> = self.peers.keys().map(ToString::to_string).collect();
        ids.sort();
        let matched = unique_match(ids.iter().map(String::as_str), target)?;
        let id: EndpointId = matched
            .parse()
            .map_err(|_| format!("invalid peer id '{matched}'"))?;
        let peer = self.peers.get_mut(&id).expect("matched peer exists");
        match command {
            "approve" => {
                peer.state = PeerState::Approved;
                if let Some(sender) = peer.pending.take() {
                    let _ = sender.send(true);
                }
            }
            "drop" => {
                // Operator diagnostic: close the live path without changing approval, so the
                // guest's reconnect loop exercises a real disconnect instead of a denial.
                if peer.state != PeerState::Approved {
                    return Err("only an approved peer can be dropped".to_owned());
                }
                if let Some(connection) = peer.connection.take() {
                    connection.close(2u32.into(), b"rook-net reconnect");
                }
            }
            "deny" | "kick" => {
                let was_pending = peer.state == PeerState::Pending;
                peer.state = PeerState::Denied;
                if let Some(sender) = peer.pending.take() {
                    let _ = sender.send(false);
                }
                // A pending guest is waiting on its control stream: let `serve` write `NO\n`
                // first. A live approved connection is closed immediately. Taking the handle in
                // both cases makes the control list report a denied peer as disconnected.
                let connection = peer.connection.take();
                if !was_pending {
                    if let Some(connection) = connection {
                        connection.close(1u32.into(), b"rook-net denied");
                    }
                }
            }
            other => return Err(format!("unknown command '{other}'")),
        }
        Ok(id)
    }

    fn expire_pending(&mut self, id: &EndpointId, seq: u64) {
        let expired = self.peers.get(id).map_or(false, |peer| {
            peer.state == PeerState::Pending && peer.pending_seq == seq
        });
        if expired {
            self.peers.remove(id);
        }
    }
}

fn parse_control_offer(text: &str) -> Option<(u8, &str)> {
    let trimmed = text.trim_end();
    if let Some(rest) = trimmed.strip_prefix(CONTROL_V1) {
        Some((1, rest.strip_prefix(' ').unwrap_or("")))
    } else if let Some(rest) = trimmed.strip_prefix(CONTROL_V2) {
        Some((2, rest.strip_prefix(' ').unwrap_or("")))
    } else {
        None
    }
}

fn control_version_error(
    version: u8,
    tcp_port: Option<u16>,
    udp_port: Option<u16>,
) -> Option<&'static str> {
    match version {
        1 if tcp_port.is_none() => Some("version 1 requires a TCP port"),
        2 if tcp_port.is_none() && udp_port.is_none() => {
            Some("version 2 requires a forwarded port")
        }
        _ => None,
    }
}

fn constant_time_eq(left: &[u8], right: &[u8]) -> bool {
    if left.len() != right.len() {
        return false;
    }
    let mut difference = 0u8;
    for (a, b) in left.iter().zip(right.iter()) {
        difference |= a ^ b;
    }
    difference == 0
}

fn short_id(id: &str) -> String {
    id.chars().take(12).collect()
}

fn unique_match<'a>(
    candidates: impl IntoIterator<Item = &'a str>,
    target: &str,
) -> std::result::Result<&'a str, String> {
    if target.trim().is_empty() {
        return Err("guest prefix must not be empty".to_owned());
    }
    let matches: Vec<&str> = candidates
        .into_iter()
        .filter(|candidate| candidate.starts_with(target))
        .collect();
    match matches.len() {
        0 => Err(format!("no peer matches '{target}'")),
        1 => Ok(matches[0]),
        _ => Err(format!("ambiguous peer prefix '{target}'")),
    }
}

struct ControlHost {
    port: u16,
    table: Arc<Mutex<AdmissionTable>>,
    task: tokio::task::JoinHandle<()>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum AdmissionDecision {
    Approved,
    Denied,
}

enum AdmissionStart {
    Approved,
    Denied,
    Pending {
        receiver: oneshot::Receiver<bool>,
        seq: u64,
    },
}

async fn begin_admission(
    table: &Arc<Mutex<AdmissionTable>>,
    connection: &Connection,
) -> AdmissionStart {
    let id = connection.remote_id();
    let mut table = table.lock().await;
    match table.peers.get(&id).map(|peer| peer.state) {
        Some(PeerState::Denied) => return AdmissionStart::Denied,
        Some(PeerState::Approved) if table.mode == AdmissionMode::Prompt => {
            table
                .peers
                .get_mut(&id)
                .expect("approved peer exists")
                .connection = Some(connection.clone());
            return AdmissionStart::Approved;
        }
        _ => {}
    }
    if table.mode == AdmissionMode::Open {
        let peer = table.peer_entry(id);
        peer.state = PeerState::Approved;
        peer.pending = None;
        peer.connection = Some(connection.clone());
        return AdmissionStart::Approved;
    }
    let seq = table.next_seq;
    table.next_seq += 1;
    let (sender, receiver) = oneshot::channel();
    let peer = table.peer_entry(id);
    // A second connection from an endpoint still waiting supersedes the earlier prompt.
    peer.state = PeerState::Pending;
    peer.pending = Some(sender);
    peer.pending_seq = seq;
    peer.connection = Some(connection.clone());
    AdmissionStart::Pending { receiver, seq }
}

async fn request_admission(
    table: &Arc<Mutex<AdmissionTable>>,
    connection: &Connection,
    send: &mut iroh::endpoint::SendStream,
) -> Result<AdmissionDecision> {
    let id = connection.remote_id();
    match begin_admission(table, connection).await {
        AdmissionStart::Approved => Ok(AdmissionDecision::Approved),
        AdmissionStart::Denied => Ok(AdmissionDecision::Denied),
        AdmissionStart::Pending { mut receiver, seq } => {
            // Hold the stream open while the prompt waits for a control decision.
            send.write_all(b"PENDING\n").await?;
            let id_text = id.to_string();
            print_event(json!({
                "event": "admission-request",
                "id": id_text,
                "guest": short_id(&id_text),
            }))?;
            let approved = tokio::select! {
                decision = &mut receiver => matches!(decision, Ok(true)),
                _ = connection.closed() => false,
                _ = tokio::time::sleep(ADMISSION_TIMEOUT) => false,
            };
            if approved {
                Ok(AdmissionDecision::Approved)
            } else {
                table.lock().await.expire_pending(&id, seq);
                Ok(AdmissionDecision::Denied)
            }
        }
    }
}

async fn release_connection(table: &Option<Arc<Mutex<AdmissionTable>>>, connection: &Connection) {
    let Some(table) = table else {
        return;
    };
    let id = connection.remote_id();
    let mut table = table.lock().await;
    if let Some(peer) = table.peers.get_mut(&id) {
        let is_current = peer
            .connection
            .as_ref()
            .map_or(false, |live| live.stable_id() == connection.stable_id());
        if is_current {
            peer.connection = None;
        }
    }
}

async fn control_loop(listener: TcpListener, token: String, table: Arc<Mutex<AdmissionTable>>) {
    loop {
        let (stream, _) = match listener.accept().await {
            Ok(stream) => stream,
            Err(error) => {
                log_stderr!("rook-net: control accept failed: {error:#}");
                break;
            }
        };
        let token = token.clone();
        let table = table.clone();
        tokio::spawn(async move {
            if let Err(error) = handle_control(stream, &token, &table).await {
                log_stderr!("rook-net: control connection failed: {error:#}");
            }
        });
    }
}

async fn handle_control(
    stream: TcpStream,
    token: &str,
    table: &Arc<Mutex<AdmissionTable>>,
) -> Result<()> {
    let (read_half, mut write_half) = stream.into_split();
    let mut reader = BufReader::new(read_half);
    let auth = timeout(
        CONTROL_TIMEOUT,
        read_control_line(&mut reader, MAX_CONTROL_LINE),
    )
    .await
    .context("control authorization timed out")??;
    if !control_authorized(&auth, token) {
        write_control_response(&mut write_half, error_response("unauthorized")).await?;
        return Ok(());
    }
    let request = timeout(
        CONTROL_TIMEOUT,
        read_control_line(&mut reader, MAX_CONTROL_LINE),
    )
    .await
    .context("control request timed out")??;
    let response = process_control_line(table, &request).await;
    write_control_response(&mut write_half, response).await
}

/// Reads one newline-terminated line without ever buffering more than `max` bytes.
async fn read_control_line<R: AsyncBufRead + Unpin>(reader: &mut R, max: usize) -> Result<String> {
    let mut line = Vec::new();
    loop {
        let available = reader.fill_buf().await?;
        if available.is_empty() {
            break;
        }
        let (take, complete) = match available.iter().position(|byte| *byte == b'\n') {
            Some(position) => (position + 1, true),
            None => (available.len(), false),
        };
        if line.len() + take > max {
            bail!("control line exceeds {max} bytes");
        }
        line.extend_from_slice(&available[..take]);
        reader.consume(take);
        if complete {
            break;
        }
    }
    Ok(String::from_utf8_lossy(&line).into_owned())
}

fn control_authorized(line: &str, token: &str) -> bool {
    let line = line.trim_end_matches(['\r', '\n']);
    match line
        .strip_prefix(CONTROL_PREFIX)
        .and_then(|rest| rest.strip_prefix(' '))
    {
        Some(offered) => constant_time_eq(offered.as_bytes(), token.as_bytes()),
        None => false,
    }
}

async fn process_control_line(table: &Arc<Mutex<AdmissionTable>>, line: &str) -> Value {
    let line = line.trim_end_matches(['\r', '\n']);
    let request: Value = match serde_json::from_str(line) {
        Ok(request) => request,
        Err(_) => return error_response("invalid control request"),
    };
    let Some(command) = request.get("command").and_then(Value::as_str) else {
        return error_response("missing command");
    };
    let mut table = table.lock().await;
    match command {
        "list" => json!({
            "ok": true,
            "admission": table.mode.as_str(),
            "peers": table.peer_views(),
        }),
        "approve" | "deny" | "kick" | "drop" => {
            let Some(target) = request.get("guest").and_then(Value::as_str) else {
                return error_response("missing guest");
            };
            match table.decide(command, target) {
                Ok(id) => json!({"ok": true, "id": id.to_string()}),
                Err(error) => error_response(&error),
            }
        }
        other => error_response(&format!("unknown command '{other}'")),
    }
}

fn error_response(message: &str) -> Value {
    json!({"ok": false, "error": message})
}

async fn write_control_response<W: AsyncWrite + Unpin>(
    writer: &mut W,
    response: Value,
) -> Result<()> {
    writer
        .write_all(serde_json::to_string(&response)?.as_bytes())
        .await?;
    writer.write_all(b"\n").await?;
    writer.shutdown().await?;
    Ok(())
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum FlowKind {
    Tcp,
    Udp,
}

async fn read_flow_kind(recv: &mut iroh::endpoint::RecvStream) -> Result<Option<FlowKind>> {
    let mut kind = [0u8; 1];
    let read = AsyncReadExt::read(recv, &mut kind).await?;
    if read == 0 {
        return Ok(None);
    }
    match kind[0] {
        b'T' => Ok(Some(FlowKind::Tcp)),
        b'U' => Ok(Some(FlowKind::Udp)),
        other => bail!("unknown flow kind 0x{other:02x}"),
    }
}

async fn join_copy(
    mut up: tokio::task::JoinHandle<std::io::Result<u64>>,
    mut down: tokio::task::JoinHandle<std::io::Result<u64>>,
) -> Result<()> {
    let (first_is_up, first) = tokio::select! {
        result = &mut up => (true, result),
        result = &mut down => (false, result),
    };
    let other = if first_is_up { &mut down } else { &mut up };
    match copy_outcome(first) {
        Ok(_) => {
            // A clean EOF on one side is a normal half-close; keep the other direction alive
            // until it also finishes.
            copy_outcome(other.await)?;
            Ok(())
        }
        Err(error) => {
            // A failed direction can never deliver the peer's EOF, so waiting for the other
            // direction would hang until the connection times out.
            other.abort();
            let _ = other.await;
            Err(error)
        }
    }
}

fn copy_outcome(
    result: std::result::Result<std::io::Result<u64>, tokio::task::JoinError>,
) -> Result<u64> {
    match result {
        Ok(Ok(bytes)) => Ok(bytes),
        Ok(Err(error)) => Err(error.into()),
        Err(error) => Err(anyhow!("copy task failed: {error}")),
    }
}

async fn pipe_to_game(
    mut send: iroh::endpoint::SendStream,
    mut recv: iroh::endpoint::RecvStream,
    port: u16,
) -> Result<()> {
    let tcp = TcpStream::connect(("127.0.0.1", port))
        .await
        .with_context(|| format!("connect to 127.0.0.1:{port}"))?;
    let (mut tcp_read, mut tcp_write) = tcp.into_split();
    let up = tokio::spawn(async move {
        let result = tokio::io::copy(&mut tcp_read, &mut send).await;
        let _ = send.finish();
        result
    });
    let down = tokio::spawn(async move {
        let result = tokio::io::copy(&mut recv, &mut tcp_write).await;
        let _ = tcp_write.shutdown().await;
        result
    });
    join_copy(up, down).await
}

async fn pipe_udp_to_game(
    mut send: iroh::endpoint::SendStream,
    mut recv: iroh::endpoint::RecvStream,
    port: u16,
) -> Result<()> {
    let socket = UdpSocket::bind(("127.0.0.1", 0))
        .await
        .context("bind host UDP proxy")?;
    socket
        .connect(("127.0.0.1", port))
        .await
        .with_context(|| format!("connect host UDP proxy to 127.0.0.1:{port}"))?;
    let (inbound_tx, mut inbound_rx) = mpsc::channel::<Vec<u8>>(64);
    let mut reader = tokio::spawn(async move {
        let mut buffer = vec![0u8; MAX_DATAGRAM];
        loop {
            match read_frame(&mut recv, &mut buffer).await {
                Ok(Some(length)) => {
                    if inbound_tx.send(buffer[..length].to_vec()).await.is_err() {
                        break;
                    }
                }
                Ok(None) => break,
                Err(error) => {
                    log_stderr!("rook-net: host UDP frame: {error:#}");
                    break;
                }
            }
        }
    });
    let mut outbound = vec![0u8; MAX_DATAGRAM];
    let result = loop {
        tokio::select! {
            datagram = inbound_rx.recv() => {
                let Some(datagram) = datagram else {
                    break Ok(());
                };
                if let Err(error) = socket.send(&datagram).await {
                    break Err(error).context("send UDP datagram to game");
                }
            }
            datagram = socket.recv(&mut outbound) => {
                let length = match datagram {
                    Ok(length) => length,
                    Err(error) => break Err(error).context("receive UDP datagram from game"),
                };
                if let Err(error) = write_frame(&mut send, &outbound[..length]).await {
                    break Err(error);
                }
            }
            _ = &mut reader => {
                break Ok(());
            }
        }
    };
    reader.abort();
    let _ = send.finish();
    result
}

async fn forward_v1(tcp: TcpStream, current: Arc<RwLock<Option<Connection>>>) -> Result<()> {
    let connection = current_connection(&current).await?;
    let (mut send, mut recv) = connection.open_bi().await?;
    let (mut tcp_read, mut tcp_write) = tcp.into_split();
    let up = tokio::spawn(async move {
        let result = tokio::io::copy(&mut tcp_read, &mut send).await;
        let _ = send.finish();
        result
    });
    let down = tokio::spawn(async move {
        let result = tokio::io::copy(&mut recv, &mut tcp_write).await;
        let _ = tcp_write.shutdown().await;
        result
    });
    join_copy(up, down).await
}

async fn forward_v2(tcp: TcpStream, current: Arc<RwLock<Option<Connection>>>) -> Result<()> {
    let connection = current_connection(&current).await?;
    let (mut send, mut recv) = connection.open_bi().await?;
    send.write_all(&[b'T']).await?;
    let (mut tcp_read, mut tcp_write) = tcp.into_split();
    let up = tokio::spawn(async move {
        let result = tokio::io::copy(&mut tcp_read, &mut send).await;
        let _ = send.finish();
        result
    });
    let down = tokio::spawn(async move {
        let result = tokio::io::copy(&mut recv, &mut tcp_write).await;
        let _ = tcp_write.shutdown().await;
        result
    });
    join_copy(up, down).await
}

struct UdpFlow {
    sender: mpsc::Sender<Vec<u8>>,
    connection: usize,
}

async fn udp_local_loop(
    current: Arc<RwLock<Option<Connection>>>,
    socket: Arc<UdpSocket>,
) -> Result<()> {
    let flows: Arc<Mutex<HashMap<SocketAddr, UdpFlow>>> = Arc::new(Mutex::new(HashMap::new()));
    let mut buffer = vec![0u8; MAX_DATAGRAM];
    loop {
        let (length, source) = socket
            .recv_from(&mut buffer)
            .await
            .context("receive local UDP datagram")?;
        // No host connection means a reconnect is in flight; the game retries the datagram.
        let Some(connection) = current.read().await.clone() else {
            continue;
        };
        let connection_id = connection.stable_id();
        let sender = {
            let mut map = flows.lock().await;
            if let Some(flow) = map
                .get(&source)
                .filter(|flow| !flow.sender.is_closed() && flow.connection == connection_id)
            {
                flow.sender.clone()
            } else {
                let (sender, receiver) = mpsc::channel(64);
                map.insert(
                    source,
                    UdpFlow {
                        sender: sender.clone(),
                        connection: connection_id,
                    },
                );
                tokio::spawn(udp_flow_to_host(
                    connection,
                    socket.clone(),
                    source,
                    sender.clone(),
                    receiver,
                    flows.clone(),
                ));
                sender
            }
        };
        if sender.try_send(buffer[..length].to_vec()).is_err() {
            log_stderr!("rook-net: local UDP flow is backpressured; dropping datagram");
        }
    }
}

async fn udp_flow_to_host(
    connection: Connection,
    socket: Arc<UdpSocket>,
    source: SocketAddr,
    sender: mpsc::Sender<Vec<u8>>,
    mut receiver: mpsc::Receiver<Vec<u8>>,
    flows: Arc<Mutex<HashMap<SocketAddr, UdpFlow>>>,
) {
    let result = async {
        let (mut send, mut recv) = connection.open_bi().await?;
        send.write_all(&[b'U']).await?;
        let (inbound_tx, mut inbound_rx) = mpsc::channel::<Vec<u8>>(64);
        let mut reader = tokio::spawn(async move {
            let mut buffer = vec![0u8; MAX_DATAGRAM];
            loop {
                match read_frame(&mut recv, &mut buffer).await {
                    Ok(Some(length)) => {
                        if inbound_tx.send(buffer[..length].to_vec()).await.is_err() {
                            break;
                        }
                    }
                    Ok(None) => break,
                    Err(error) => {
                        log_stderr!("rook-net: guest UDP frame: {error:#}");
                        break;
                    }
                }
            }
        });
        let result = loop {
            tokio::select! {
                datagram = receiver.recv() => {
                    let Some(datagram) = datagram else {
                        break Ok(());
                    };
                    if let Err(error) = write_frame(&mut send, &datagram).await {
                        break Err(error);
                    }
                }
                datagram = inbound_rx.recv() => {
                    let Some(datagram) = datagram else {
                        break Ok(());
                    };
                    if let Err(error) = socket.send_to(&datagram, source).await {
                        break Err(error).context("send UDP datagram to local game");
                    }
                }
                _ = &mut reader => {
                    break Ok(());
                }
            }
        };
        reader.abort();
        let _ = send.finish();
        result
    }
    .await;
    {
        let mut map = flows.lock().await;
        let is_current = map
            .get(&source)
            .map_or(false, |flow| flow.sender.same_channel(&sender));
        if is_current {
            map.remove(&source);
        }
    }
    if let Err(error) = result {
        log_stderr!("rook-net: UDP flow closed: {error:#}");
    }
}

async fn write_frame<W: AsyncWrite + Unpin>(writer: &mut W, data: &[u8]) -> Result<()> {
    if data.len() > u16::MAX as usize {
        bail!("UDP datagram is too large");
    }
    writer.write_all(&(data.len() as u16).to_be_bytes()).await?;
    writer.write_all(data).await?;
    Ok(())
}

async fn read_frame<R: AsyncRead + Unpin>(
    reader: &mut R,
    buffer: &mut [u8],
) -> Result<Option<usize>> {
    let mut header = [0u8; 2];
    match reader.read_exact(&mut header).await {
        Ok(_) => {}
        Err(error) if error.kind() == std::io::ErrorKind::UnexpectedEof => return Ok(None),
        Err(error) => return Err(error.into()),
    }
    let length = u16::from_be_bytes(header) as usize;
    if length > buffer.len() {
        bail!("UDP datagram length {length} exceeds the buffer");
    }
    reader.read_exact(&mut buffer[..length]).await?;
    Ok(Some(length))
}

fn new_stats_registry() -> StatsRegistry {
    Arc::new(Mutex::new(HashMap::new()))
}

async fn register_connection(registry: &StatsRegistry, connection: &Connection) {
    registry
        .lock()
        .await
        .insert(connection.stable_id(), connection.weak_handle());
}

/// One sampled live connection. Owned so aggregation is a pure function and unit-testable
/// without an endpoint or network.
#[derive(Debug, Clone)]
struct ConnectionSample {
    selected: Option<SelectedPath>,
    sent_bytes: u64,
    received_bytes: u64,
    lost_packets: u64,
}

#[derive(Debug, Clone)]
struct SelectedPath {
    kind: PathKind,
    rtt_ms: u64,
    relay: Option<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum PathKind {
    Direct,
    Relay,
    Other,
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct StatsSummary {
    connections: usize,
    path: &'static str,
    rtt_ms: u64,
    relay: Option<String>,
    sent_bytes: u64,
    received_bytes: u64,
    lost_packets: u64,
}

fn aggregate_samples(samples: &[ConnectionSample]) -> StatsSummary {
    if samples.is_empty() {
        return StatsSummary {
            connections: 0,
            path: "none",
            rtt_ms: 0,
            relay: None,
            sent_bytes: 0,
            received_bytes: 0,
            lost_packets: 0,
        };
    }
    let mut direct = 0usize;
    let mut relay = 0usize;
    let mut rtt_ms = 0u64;
    let mut relay_url: Option<String> = None;
    let mut sent_bytes = 0u64;
    let mut received_bytes = 0u64;
    let mut lost_packets = 0u64;
    for sample in samples {
        sent_bytes += sample.sent_bytes;
        received_bytes += sample.received_bytes;
        lost_packets += sample.lost_packets;
        let Some(selected) = &sample.selected else {
            continue;
        };
        match selected.kind {
            PathKind::Direct => direct += 1,
            PathKind::Relay => relay += 1,
            PathKind::Other => {}
        }
        rtt_ms = rtt_ms.max(selected.rtt_ms);
        if selected.kind == PathKind::Relay && relay_url.is_none() {
            relay_url = selected.relay.clone();
        }
    }
    let path = if direct == samples.len() {
        "direct"
    } else if relay == samples.len() {
        "relay"
    } else {
        "mixed"
    };
    StatsSummary {
        connections: samples.len(),
        path,
        rtt_ms,
        relay: relay_url,
        sent_bytes,
        received_bytes,
        lost_packets,
    }
}

fn connection_sample(connection: &Connection) -> ConnectionSample {
    let stats = connection.stats();
    let selected = connection
        .paths()
        .iter()
        .find(|path| path.is_selected())
        .map(|path| SelectedPath {
            kind: if path.is_ip() {
                PathKind::Direct
            } else if path.is_relay() {
                PathKind::Relay
            } else {
                PathKind::Other
            },
            rtt_ms: path.rtt().as_millis() as u64,
            relay: match path.remote_addr() {
                TransportAddr::Relay(url) => Some(url.to_string()),
                _ => None,
            },
        });
    ConnectionSample {
        selected,
        sent_bytes: stats.udp_tx.bytes,
        received_bytes: stats.udp_rx.bytes,
        lost_packets: stats.lost_packets,
    }
}

async fn collect_samples(registry: &StatsRegistry) -> Vec<ConnectionSample> {
    let mut registry = registry.lock().await;
    // Drop handles whose connection is gone so the registry does not grow unbounded.
    registry.retain(|_, handle| handle.upgrade().is_some());
    registry
        .values()
        .filter_map(WeakConnectionHandle::upgrade)
        .map(|connection| connection_sample(&connection))
        .collect()
}

async fn stats_loop(
    role: &'static str,
    registry: StatsRegistry,
    link: Arc<Mutex<LinkStatus>>,
    interval: Duration,
    stats_file: Option<PathBuf>,
) {
    let mut ticker = tokio::time::interval(interval);
    ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
    // The first tick of an interval completes immediately; consume it so the first sample
    // lands after one full interval.
    ticker.tick().await;
    loop {
        ticker.tick().await;
        let samples = collect_samples(&registry).await;
        let summary = aggregate_samples(&samples);
        let link = *link.lock().await;
        let event = stats_event(role, &summary, link);
        if let Err(error) = print_event(event.clone()) {
            log_stderr!("rook-net: stats event failed: {error:#}");
        }
        // A background sidecar outlives the one-shot CLI's stdout pump. Persist the same stats
        // snapshot so `party status` still observes live telemetry after the parent exits.
        if let Some(path) = stats_file.as_deref() {
            if !write_stats_file(path, &event) {
                log_stderr!("rook-net: stats file update failed");
            }
        }
    }
}

fn stats_file_from_env() -> Option<PathBuf> {
    let path = std::env::var(STATS_FILE_ENV).ok()?;
    if path.trim().is_empty() {
        None
    } else {
        Some(PathBuf::from(path))
    }
}

const STATS_REPLACE_ATTEMPTS: u32 = 4;
const STATS_REPLACE_RETRY_DELAY: Duration = Duration::from_millis(5);

fn write_stats_file(path: &Path, value: &Value) -> bool {
    let Ok(bytes) = serde_json::to_vec(value) else {
        return false;
    };
    write_stats_bytes(path, &bytes, replace_stats_file)
}

fn write_stats_bytes(
    path: &Path,
    bytes: &[u8],
    replace: impl Fn(&Path, &Path) -> bool,
) -> bool {
    let temp = stats_temp_path(path);
    if std::fs::write(&temp, bytes).is_err() {
        let _ = std::fs::remove_file(&temp);
        return false;
    }
    if replace(&temp, path) {
        return true;
    }
    let _ = std::fs::remove_file(&temp);
    false
}

/// Publishes the staged file over the live stats file without truncating or writing the
/// destination directly. Unix `rename(2)` and Windows `MoveFileExW(..., MOVEFILE_REPLACE_EXISTING)`
/// (which `std::fs::rename` uses) replace the directory entry atomically; a concurrent reader can
/// briefly hold a Windows handle that refuses replacement, so retry boundedly and otherwise leave
/// the previous complete snapshot untouched.
fn replace_stats_file(temp: &Path, path: &Path) -> bool {
    for attempt in 0..STATS_REPLACE_ATTEMPTS {
        if std::fs::rename(temp, path).is_ok() {
            return true;
        }
        if attempt + 1 < STATS_REPLACE_ATTEMPTS {
            std::thread::sleep(STATS_REPLACE_RETRY_DELAY);
        }
    }
    false
}

fn stats_temp_path(path: &Path) -> PathBuf {
    let name = path
        .file_name()
        .and_then(|name| name.to_str())
        .unwrap_or("stats");
    path.with_file_name(format!("{name}.tmp-{}", std::process::id()))
}

/// Connection state carried into stats events. The host is always connected; the guest flips to
/// reconnecting while it retries and counts successful reconnections.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct LinkStatus {
    reconnecting: bool,
    reconnects: u32,
}

impl Default for LinkStatus {
    fn default() -> Self {
        Self {
            reconnecting: false,
            reconnects: 0,
        }
    }
}

impl LinkStatus {
    fn state(self) -> &'static str {
        if self.reconnecting {
            "reconnecting"
        } else {
            "connected"
        }
    }
}

fn stats_event(role: &str, summary: &StatsSummary, link: LinkStatus) -> serde_json::Value {
    json!({
        "event": "stats",
        "role": role,
        "connections": summary.connections,
        "path": summary.path,
        "rttMs": summary.rtt_ms,
        "relay": summary.relay,
        "sentBytes": summary.sent_bytes,
        "receivedBytes": summary.received_bytes,
        "lostPackets": summary.lost_packets,
        "state": link.state(),
        "reconnects": link.reconnects,
        "updatedAt": now_millis(),
    })
}

fn now_millis() -> u128 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|elapsed| elapsed.as_millis())
        .unwrap_or(0)
}

fn print_event(value: serde_json::Value) -> Result<()> {
    let mut stdout = std::io::stdout().lock();
    if let Err(error) = writeln!(stdout, "{value}").and_then(|()| stdout.flush()) {
        if error.kind() != std::io::ErrorKind::BrokenPipe {
            return Err(error.into());
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicBool, Ordering};

    fn parse(args: &[&str]) -> Result<Options> {
        Options::parse(&args.iter().map(|arg| (*arg).to_owned()).collect::<Vec<_>>())
    }

    #[test]
    fn parses_a_host_session() {
        let options = parse(&["--port", "25565", "--ttl", "3600"]).unwrap();
        assert_eq!(options.port, Some(25565));
        assert_eq!(options.ttl, Some(Duration::from_secs(3600)));
        assert_eq!(options.local_port, 0);
    }

    #[test]
    fn parses_udp_ports() {
        let options = parse(&["--port", "25565", "--udp-port", "25566"]).unwrap();
        assert_eq!(options.port, Some(25565));
        assert_eq!(options.udp_port, Some(25566));
        let join = parse(&["--ticket", "endpoint", "--udp-local-port", "0"]).unwrap();
        assert_eq!(join.udp_local_port, Some(0));
    }

    #[tokio::test]
    async fn udp_frames_round_trip() {
        let (mut writer, mut reader) = tokio::io::duplex(128);
        write_frame(&mut writer, b"hello").await.unwrap();
        write_frame(&mut writer, b"").await.unwrap();
        drop(writer);
        let mut buffer = [0u8; 64];
        assert_eq!(read_frame(&mut reader, &mut buffer).await.unwrap(), Some(5));
        assert_eq!(&buffer[..5], b"hello");
        assert_eq!(read_frame(&mut reader, &mut buffer).await.unwrap(), Some(0));
        assert_eq!(read_frame(&mut reader, &mut buffer).await.unwrap(), None);
    }

    #[tokio::test]
    async fn udp_frames_reject_an_oversize_declaration() {
        let (mut writer, mut reader) = tokio::io::duplex(8);
        writer.write_all(&[0, 4]).await.unwrap();
        writer.write_all(b"abcd").await.unwrap();
        let mut tiny = [0u8; 2];
        assert!(read_frame(&mut reader, &mut tiny).await.is_err());
    }

    #[test]
    fn zero_ttl_means_no_sidecar_deadline() {
        assert_eq!(parse(&["--ttl", "0"]).unwrap().ttl, None);
    }

    #[test]
    fn missing_flag_value_is_an_error() {
        assert!(parse(&["--port"]).is_err());
    }

    #[test]
    fn unknown_flag_is_an_error() {
        assert!(parse(&["--bogus", "1"]).is_err());
    }

    fn sample(
        kind: Option<PathKind>,
        rtt_ms: u64,
        relay: Option<&str>,
        sent_bytes: u64,
        received_bytes: u64,
        lost_packets: u64,
    ) -> ConnectionSample {
        ConnectionSample {
            selected: kind.map(|kind| SelectedPath {
                kind,
                rtt_ms,
                relay: relay.map(str::to_owned),
            }),
            sent_bytes,
            received_bytes,
            lost_packets,
        }
    }

    #[test]
    fn relays_are_repeatable_and_produce_a_custom_mode() {
        let options = parse(&[
            "--port",
            "25565",
            "--relay",
            "https://relay-a.example",
            "--relay",
            "https://relay-b.example",
        ])
        .unwrap();
        assert_eq!(options.relays.len(), 2);
        let (mode, urls) = options.relay_setup_with(None).unwrap();
        assert!(matches!(mode, RelayMode::Custom(_)));
        assert_eq!(
            urls,
            vec!["https://relay-a.example/", "https://relay-b.example/"]
        );
    }

    #[test]
    fn relay_token_without_a_relay_is_rejected() {
        let options = parse(&["--port", "25565", "--relay-token", "secret"]).unwrap();
        assert!(options.relay_setup_with(Some("secret".to_owned())).is_err());
    }

    #[test]
    fn relay_list_rejects_duplicates_and_invalid_urls() {
        let duplicate = parse(&[
            "--relay",
            "https://relay.example",
            "--relay",
            "https://relay.example/",
        ])
        .unwrap();
        assert!(duplicate
            .relay_setup_with(None)
            .unwrap_err()
            .to_string()
            .contains("duplicate"));
        let invalid = parse(&["--relay", "not a url"]).unwrap();
        assert!(invalid.relay_setup_with(None).is_err());
    }

    #[test]
    fn no_relays_use_the_default_mode() {
        let (mode, urls) = Options::default().relay_setup_with(None).unwrap();
        assert!(matches!(mode, RelayMode::Default));
        assert!(urls.is_empty());
    }

    #[test]
    fn stats_interval_defaults_to_five_and_zero_disables() {
        assert_eq!(
            Options::default().stats_interval,
            Some(Duration::from_secs(5))
        );
        assert_eq!(
            parse(&["--stats-interval", "0"]).unwrap().stats_interval,
            None
        );
        assert_eq!(
            parse(&["--stats-interval", "9"]).unwrap().stats_interval,
            Some(Duration::from_secs(9))
        );
    }

    #[test]
    fn aggregates_direct_paths_with_byte_and_loss_sums() {
        let summary = aggregate_samples(&[
            sample(Some(PathKind::Direct), 12, None, 100, 200, 3),
            sample(Some(PathKind::Direct), 30, None, 1, 2, 4),
        ]);
        assert_eq!(summary.path, "direct");
        assert_eq!(summary.connections, 2);
        assert_eq!(summary.rtt_ms, 30);
        assert_eq!(summary.relay, None);
        assert_eq!(summary.sent_bytes, 101);
        assert_eq!(summary.received_bytes, 202);
        assert_eq!(summary.lost_packets, 7);
    }

    #[test]
    fn aggregates_relay_paths_and_reports_the_relay_url() {
        let summary = aggregate_samples(&[sample(
            Some(PathKind::Relay),
            40,
            Some("https://relay.example/"),
            10,
            20,
            1,
        )]);
        assert_eq!(summary.path, "relay");
        assert_eq!(summary.rtt_ms, 40);
        assert_eq!(summary.relay.as_deref(), Some("https://relay.example/"));
    }

    #[test]
    fn aggregates_mixed_paths() {
        let summary = aggregate_samples(&[
            sample(Some(PathKind::Direct), 5, None, 0, 0, 0),
            sample(
                Some(PathKind::Relay),
                7,
                Some("https://relay.example/"),
                0,
                0,
                0,
            ),
        ]);
        assert_eq!(summary.path, "mixed");
        assert_eq!(summary.rtt_ms, 7);
        assert_eq!(summary.relay.as_deref(), Some("https://relay.example/"));
    }

    #[test]
    fn aggregates_no_connections_to_none() {
        let summary = aggregate_samples(&[]);
        assert_eq!(summary.connections, 0);
        assert_eq!(summary.path, "none");
        assert_eq!(summary.rtt_ms, 0);
        assert_eq!(summary.sent_bytes, 0);
        assert_eq!(summary.received_bytes, 0);
        assert_eq!(summary.lost_packets, 0);
    }

    #[test]
    fn stats_event_uses_the_documented_field_names() {
        let summary = aggregate_samples(&[sample(Some(PathKind::Direct), 3, None, 1, 2, 0)]);
        let event = stats_event("host", &summary, LinkStatus::default());
        let object = event.as_object().unwrap();
        for key in [
            "event",
            "role",
            "connections",
            "path",
            "rttMs",
            "relay",
            "sentBytes",
            "receivedBytes",
            "lostPackets",
            "state",
            "reconnects",
            "updatedAt",
        ] {
            assert!(object.contains_key(key), "missing field {key}");
        }
        assert_eq!(event["event"], "stats");
        assert_eq!(event["role"], "host");
        assert_eq!(event["path"], "direct");
        assert_eq!(event["state"], "connected");
        assert_eq!(event["reconnects"], 0);
        assert!(event["updatedAt"].as_u64().unwrap() > 1_600_000_000_000);
    }

    #[test]
    fn stats_event_tracks_reconnecting_and_reconnect_count() {
        let summary = aggregate_samples(&[sample(Some(PathKind::Direct), 3, None, 1, 2, 0)]);
        let event = stats_event(
            "join",
            &summary,
            LinkStatus {
                reconnecting: true,
                reconnects: 4,
            },
        );
        assert_eq!(event["state"], "reconnecting");
        assert_eq!(event["reconnects"], 4);
        assert_eq!(event["role"], "join");
    }

    #[test]
    fn parses_admission_and_reconnect_flags() {
        let host = parse(&["--port", "25565", "--admission"]).unwrap();
        assert!(host.admission);
        assert!(host.reconnect);
        let join = parse(&["--ticket", "endpoint", "--no-reconnect"]).unwrap();
        assert!(!join.reconnect);
        assert!(!join.admission);
    }

    #[test]
    fn admission_requires_a_control_token() {
        let options = parse(&["--port", "25565", "--admission"]).unwrap();
        assert!(options.admission_setup_with(None).is_err());
        assert_eq!(
            options
                .admission_setup_with(Some("ctl".to_owned()))
                .unwrap()
                .as_deref(),
            Some("ctl")
        );
        let open = parse(&["--port", "25565"]).unwrap();
        assert!(open.admission_setup_with(None).unwrap().is_none());
    }

    #[test]
    fn control_auth_requires_the_prefix_and_exact_token() {
        assert!(control_authorized("ROOKCTL1 secret\n", "secret"));
        assert!(control_authorized("ROOKCTL1 secret\r\n", "secret"));
        assert!(!control_authorized("ROOKCTL1 wrong\n", "secret"));
        assert!(!control_authorized("ROOKCTL1secret\n", "secret"));
        assert!(!control_authorized("ROOKNET1 secret\n", "secret"));
        assert!(!control_authorized("ROOKCTL1 \n", "secret"));
    }

    #[test]
    fn constant_time_comparison_checks_length_and_bytes() {
        assert!(constant_time_eq(b"secret", b"secret"));
        assert!(!constant_time_eq(b"secret", b"secreT"));
        assert!(!constant_time_eq(b"secret", b"secret2"));
        assert!(!constant_time_eq(b"", b"x"));
        assert!(constant_time_eq(b"", b""));
    }

    #[test]
    fn control_offer_parser_extracts_version_and_token() {
        assert_eq!(parse_control_offer("ROOKNET1 abc"), Some((1, "abc")));
        assert_eq!(parse_control_offer("ROOKNET2 abc\n"), Some((2, "abc")));
        assert_eq!(parse_control_offer("ROOKNET1"), Some((1, "")));
        assert_eq!(parse_control_offer("bad"), None);
    }

    #[test]
    fn version_one_is_refused_on_a_udp_only_host() {
        assert!(control_version_error(1, None, Some(24454)).is_some());
        assert!(control_version_error(1, Some(25565), Some(24454)).is_none());
        assert!(control_version_error(2, None, Some(24454)).is_none());
        assert!(control_version_error(2, None, None).is_some());
    }

    #[test]
    fn tokens_must_be_non_blank_and_bounded() {
        let whitespace = parse(&["--port", "25565", "--token", "   "]).unwrap();
        assert!(whitespace.token().is_err());
        let empty = parse(&["--port", "25565", "--token", ""]).unwrap();
        assert!(empty.token().is_err());
        let long = parse(&["--port", "25565", "--token", &"a".repeat(1025)]).unwrap();
        assert!(long.token().is_err());
        let bounded = parse(&["--port", "25565", "--token", &"a".repeat(1024)]).unwrap();
        assert_eq!(bounded.token().unwrap().len(), 1024);

        let host = parse(&["--port", "25565"]).unwrap();
        assert!(host.admission_setup_with(Some("  ".to_owned())).is_err());
        assert!(host.admission_setup_with(Some(String::new())).is_err());
        assert!(host
            .admission_setup_with(Some("a".repeat(1025)))
            .is_err());
        assert!(host
            .admission_setup_with(Some("a".repeat(1024)))
            .is_ok());
    }

    #[test]
    fn usage_documents_http_relays() {
        assert!(USAGE.contains("--relay <http(s)-url>"));
        assert!(USAGE.contains("http(s) URLs"));
    }

    #[tokio::test]
    async fn join_copy_aborts_the_other_direction_on_error() {
        let up = tokio::spawn(async {
            Err::<u64, std::io::Error>(std::io::Error::new(
                std::io::ErrorKind::BrokenPipe,
                "up failed",
            ))
        });
        let down = tokio::spawn(async {
            tokio::time::sleep(Duration::from_secs(30)).await;
            Ok::<u64, std::io::Error>(0)
        });

        let result = timeout(Duration::from_secs(2), join_copy(up, down))
            .await
            .expect("an errored direction must not wait for the other one");
        assert!(result.is_err());
    }

    #[tokio::test]
    async fn join_copy_keeps_the_other_direction_after_a_clean_half_close() {
        let up = tokio::spawn(async { Ok::<u64, std::io::Error>(3) });
        let down = tokio::spawn(async {
            tokio::time::sleep(Duration::from_millis(50)).await;
            Ok::<u64, std::io::Error>(5)
        });

        timeout(Duration::from_secs(2), join_copy(up, down))
            .await
            .expect("clean half-close must finish in time")
            .unwrap();
    }

    #[tokio::test]
    async fn control_lines_are_capped() {
        let (mut writer, reader) = tokio::io::duplex(8192);
        let mut reader = BufReader::new(reader);
        writer.write_all(b"ROOKCTL1 short\n").await.unwrap();
        assert_eq!(
            read_control_line(&mut reader, 32).await.unwrap(),
            "ROOKCTL1 short\n"
        );

        writer.write_all(&vec![b'a'; 4096]).await.unwrap();
        writer.write_all(b"\n").await.unwrap();
        assert!(read_control_line(&mut reader, MAX_CONTROL_LINE)
            .await
            .is_err());
    }

    #[test]
    fn parses_control_answers_including_pending() {
        assert_eq!(parse_control_answer(b"OK\n"), ControlAnswer::Ok);
        assert_eq!(parse_control_answer(b"OK2\n"), ControlAnswer::Ok2);
        assert_eq!(parse_control_answer(b"PENDING\nOK\n"), ControlAnswer::Ok);
        assert_eq!(parse_control_answer(b"PENDING\nOK2\n"), ControlAnswer::Ok2);
        assert_eq!(
            parse_control_answer(b"PENDING\nNO\n"),
            ControlAnswer::Denied
        );
        assert_eq!(parse_control_answer(b"NO\n"), ControlAnswer::Denied);
        assert_eq!(parse_control_answer(b"PENDING\n"), ControlAnswer::Invalid);
        assert_eq!(parse_control_answer(b"wat"), ControlAnswer::Invalid);
    }

    #[test]
    fn reconnect_backoff_is_exponential_and_capped() {
        let delays: Vec<u64> = (1..=7)
            .map(|attempt| reconnect_delay(attempt).as_secs())
            .collect();
        assert_eq!(delays, vec![1, 2, 4, 8, 16, 30, 30]);
    }

    #[test]
    fn reconnect_deadline_is_ten_minutes() {
        let started = Instant::now();
        assert!(!reconnect_deadline_exceeded(
            started,
            started + Duration::from_secs(599)
        ));
        assert!(reconnect_deadline_exceeded(
            started,
            started + RECONNECT_DEADLINE
        ));
    }

    fn endpoint_ids(count: usize) -> Vec<EndpointId> {
        (0..count)
            .map(|_| iroh::SecretKey::generate().public())
            .collect()
    }

    fn admission_table(mode: AdmissionMode, ids: &[EndpointId]) -> AdmissionTable {
        let mut table = AdmissionTable::new(mode);
        for id in ids {
            table.peers.insert(
                *id,
                Peer {
                    state: PeerState::Pending,
                    pending: None,
                    pending_seq: 0,
                    connection: None,
                },
            );
        }
        table
    }

    fn unique_prefix(ids: &[EndpointId]) -> String {
        let full = ids[0].to_string();
        for length in 1..=full.len() {
            let prefix = &full[..length];
            let matches = ids
                .iter()
                .filter(|id| id.to_string().starts_with(prefix))
                .count();
            if matches == 1 {
                return prefix.to_owned();
            }
        }
        unreachable!("an endpoint id always matches itself");
    }

    #[test]
    fn approve_resolves_a_pending_peer() {
        let ids = endpoint_ids(1);
        let mut table = admission_table(AdmissionMode::Prompt, &ids);
        let (sender, mut receiver) = oneshot::channel();
        table.peers.get_mut(&ids[0]).unwrap().pending = Some(sender);
        table.peers.get_mut(&ids[0]).unwrap().pending_seq = 3;

        let id = table.decide("approve", &ids[0].to_string()).unwrap();
        assert_eq!(id, ids[0]);
        assert!(matches!(receiver.try_recv(), Ok(true)));
        assert_eq!(table.peers[&ids[0]].state, PeerState::Approved);
        assert!(table.peers[&ids[0]].pending.is_none());
    }

    #[test]
    fn deny_kick_and_reapprove_transition_peer_state() {
        let ids = endpoint_ids(1);
        let mut table = admission_table(AdmissionMode::Prompt, &ids);
        let (sender, mut receiver) = oneshot::channel();
        table.peers.get_mut(&ids[0]).unwrap().pending = Some(sender);

        table.decide("deny", &ids[0].to_string()).unwrap();
        assert!(matches!(receiver.try_recv(), Ok(false)));
        assert_eq!(table.peers[&ids[0]].state, PeerState::Denied);

        // A denied endpoint stays refused until an explicit approve clears the denial.
        table.decide("approve", &ids[0].to_string()).unwrap();
        assert_eq!(table.peers[&ids[0]].state, PeerState::Approved);

        // kick is the same denial transition for a live peer.
        table.decide("kick", &ids[0].to_string()).unwrap();
        assert_eq!(table.peers[&ids[0]].state, PeerState::Denied);
    }

    #[test]
    fn drop_keeps_the_peer_approved_for_reconnect() {
        let ids = endpoint_ids(1);
        let mut table = admission_table(AdmissionMode::Prompt, &ids);
        table.decide("approve", &ids[0].to_string()).unwrap();
        table.decide("drop", &ids[0].to_string()).unwrap();
        assert_eq!(table.peers[&ids[0]].state, PeerState::Approved);
        assert!(table.peers[&ids[0]].connection.is_none());

        // A pending peer has no live path to drop.
        let pending = endpoint_ids(2);
        let mut table = admission_table(AdmissionMode::Prompt, &pending);
        assert!(table.decide("drop", &pending[1].to_string()).is_err());
    }

    #[test]
    fn unique_prefixes_resolve_and_ambiguous_prefixes_are_rejected() {
        assert_eq!(unique_match(["abc123", "xyz789"], "abc").unwrap(), "abc123");
        assert_eq!(
            unique_match(["abc123", "xyz789"], "abc123").unwrap(),
            "abc123"
        );
        let ambiguous = unique_match(["abc123", "abc789"], "abc").unwrap_err();
        assert!(ambiguous.contains("ambiguous"));
        let missing = unique_match(["abc123"], "zzz").unwrap_err();
        assert!(missing.contains("no peer"));
        assert!(unique_match(["abc123"], "").is_err());
        assert!(unique_match(["abc123"], "   ").is_err());
    }

    #[tokio::test]
    async fn control_list_reports_peers_and_approve_applies() {
        let ids = endpoint_ids(2);
        let table = Arc::new(Mutex::new(admission_table(AdmissionMode::Prompt, &ids)));
        let list = process_control_line(&table, r#"{"command":"list"}"#).await;
        assert_eq!(list["ok"], true);
        assert_eq!(list["admission"], "prompt");
        assert_eq!(list["peers"].as_array().unwrap().len(), 2);
        assert_eq!(list["peers"][0]["state"], "pending");
        assert_eq!(list["peers"][0]["connected"], false);
        assert!(list["peers"][0]["guest"].as_str().unwrap().len() <= 12);

        let target = unique_prefix(&ids);
        let approve = process_control_line(
            &table,
            &format!(r#"{{"command":"approve","guest":"{target}"}}"#),
        )
        .await;
        assert_eq!(approve["ok"], true);
        let id = ids
            .iter()
            .find(|id| id.to_string().starts_with(&target))
            .unwrap();
        assert_eq!(approve["id"], id.to_string());
    }

    #[tokio::test]
    async fn control_rejects_malformed_requests() {
        let table = Arc::new(Mutex::new(AdmissionTable::new(AdmissionMode::Open)));
        for line in [
            "not json",
            "{}",
            r#"{"command":"wat"}"#,
            r#"{"command":"approve"}"#,
            r#"{"command":"approve","guest":"deadbeef"}"#,
        ] {
            let response = process_control_line(&table, line).await;
            assert_eq!(response["ok"], false, "line {line}");
        }
    }

    #[tokio::test]
    async fn control_protocol_round_trips_over_loopback() {
        let ids = endpoint_ids(1);
        let table = Arc::new(Mutex::new(admission_table(AdmissionMode::Prompt, &ids)));
        let listener = TcpListener::bind(("127.0.0.1", 0)).await.unwrap();
        let port = listener.local_addr().unwrap().port();
        let task = tokio::spawn(control_loop(listener, "ctl".to_owned(), table.clone()));

        let stream = TcpStream::connect(("127.0.0.1", port)).await.unwrap();
        let (read_half, mut write_half) = stream.into_split();
        let mut reader = BufReader::new(read_half);
        write_half
            .write_all(b"ROOKCTL1 ctl\n{\"command\":\"list\"}\n")
            .await
            .unwrap();
        let line = timeout(
            Duration::from_secs(5),
            read_control_line(&mut reader, MAX_CONTROL_LINE),
        )
        .await
        .unwrap()
        .unwrap();
        let response: Value = serde_json::from_str(line.trim_end()).unwrap();
        assert_eq!(response["ok"], true);
        assert_eq!(response["admission"], "prompt");
        assert_eq!(response["peers"].as_array().unwrap().len(), 1);

        // A wrong token is rejected in a JSON error and the token is never echoed.
        let stream = TcpStream::connect(("127.0.0.1", port)).await.unwrap();
        let (read_half, mut write_half) = stream.into_split();
        let mut reader = BufReader::new(read_half);
        write_half.write_all(b"ROOKCTL1 nope\n").await.unwrap();
        let line = timeout(
            Duration::from_secs(5),
            read_control_line(&mut reader, MAX_CONTROL_LINE),
        )
        .await
        .unwrap()
        .unwrap();
        assert!(!line.contains("ctl"));
        let response: Value = serde_json::from_str(line.trim_end()).unwrap();
        assert_eq!(response["ok"], false);

        task.abort();
    }

    #[test]
    fn stats_file_is_replaced_atomically_with_the_latest_event() {
        let path = std::env::temp_dir().join(format!(
            "rook-net-stats-{}-{}.json",
            std::process::id(),
            now_millis()
        ));
        let first = json!({
            "event": "stats",
            "rttMs": 17,
            "path": "relay",
            "relay": "https://relay.example/",
            "sentBytes": 100,
            "receivedBytes": 200,
            "connections": 2,
            "updatedAt": 1234,
        });
        assert!(write_stats_file(&path, &first));
        let stored: Value =
            serde_json::from_str(&std::fs::read_to_string(&path).unwrap()).unwrap();
        assert_eq!(stored["event"], "stats");
        assert_eq!(stored["rttMs"], 17);
        assert_eq!(stored["relay"], "https://relay.example/");

        let latest = json!({
            "event": "stats",
            "rttMs": 23,
            "path": "direct",
            "sentBytes": 300,
            "receivedBytes": 400,
            "connections": 1,
            "updatedAt": 5678,
        });
        assert!(write_stats_file(&path, &latest));
        let stored: Value =
            serde_json::from_str(&std::fs::read_to_string(&path).unwrap()).unwrap();
        assert_eq!(stored["rttMs"], 23);
        assert_eq!(stored["path"], "direct");
        assert_eq!(stored["sentBytes"], 300);
        assert!(!stats_temp_path(&path).exists());
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn failed_stats_replace_preserves_previous_file_and_removes_temp() {
        let path = std::env::temp_dir().join(format!(
            "rook-net-stats-replace-fail-{}-{}.json",
            std::process::id(),
            now_millis()
        ));
        let initial = json!({"event":"stats","rttMs":11,"updatedAt":1});
        assert!(write_stats_file(&path, &initial));
        let before = std::fs::read_to_string(&path).unwrap();
        let replacement = serde_json::to_vec(&json!({"event":"stats","rttMs":99})).unwrap();

        let replaced = write_stats_bytes(&path, &replacement, |_, _| false);

        assert!(!replaced);
        assert_eq!(std::fs::read_to_string(&path).unwrap(), before);
        assert!(!stats_temp_path(&path).exists());
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn failed_directory_replace_cleans_temp_and_leaves_destination_untouched() {
        let root = std::env::temp_dir().join(format!(
            "rook-net-stats-replace-dir-{}-{}",
            std::process::id(),
            now_millis()
        ));
        std::fs::create_dir_all(&root).unwrap();
        let path = root.join("live.json");
        std::fs::create_dir(&path).unwrap();

        assert!(!write_stats_file(&path, &json!({"event":"stats","rttMs":4})));

        assert!(path.is_dir());
        assert!(!stats_temp_path(&path).exists());
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn concurrent_readers_observe_only_complete_stats_snapshots() {
        let path = std::env::temp_dir().join(format!(
            "rook-net-stats-concurrent-{}-{}.json",
            std::process::id(),
            now_millis()
        ));
        assert!(write_stats_file(&path, &json!({"event":"stats","rttMs":0,"sequence":0})));
        let done = Arc::new(AtomicBool::new(false));
        let reader_path = path.clone();
        let reader_done = done.clone();
        let reader = std::thread::spawn(move || {
            let mut reads = 0usize;
            while !reader_done.load(Ordering::Acquire) {
                match std::fs::read_to_string(&reader_path) {
                    Ok(text) => {
                        let value: Value = serde_json::from_str(&text)
                            .expect("a reader must never observe a partial stats snapshot");
                        assert_eq!(value["event"], "stats");
                        reads += 1;
                    }
                    Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
                    Err(error) => panic!("stats read failed: {error}"),
                }
                std::thread::yield_now();
            }
            reads
        });

        for sequence in 1..=100 {
            let _ = write_stats_file(
                &path,
                &json!({"event":"stats","rttMs":sequence,"sequence":sequence}),
            );
        }
        done.store(true, Ordering::Release);
        let reads = reader.join().unwrap();
        assert!(reads > 0, "the reader must observe complete snapshots");
        let _ = std::fs::remove_file(&path);
    }

    #[tokio::test]
    async fn stats_loop_writes_the_durable_sink_after_its_interval() {
        let path = std::env::temp_dir().join(format!(
            "rook-net-stats-loop-{}-{}.json",
            std::process::id(),
            now_millis()
        ));
        let registry = new_stats_registry();
        let link = Arc::new(Mutex::new(LinkStatus::default()));
        let task = tokio::spawn(stats_loop(
            "host",
            registry,
            link,
            Duration::from_millis(20),
            Some(path.clone()),
        ));

        let mut stored = None;
        for _ in 0..50 {
            tokio::time::sleep(Duration::from_millis(20)).await;
            if let Ok(text) = std::fs::read_to_string(&path) {
                if let Ok(value) = serde_json::from_str::<Value>(&text) {
                    stored = Some(value);
                    break;
                }
            }
        }
        task.abort();
        let stored = stored.expect("stats loop must persist a snapshot after one interval");
        assert_eq!(stored["event"], "stats");
        assert_eq!(stored["role"], "host");
        let _ = std::fs::remove_file(&path);
    }
}

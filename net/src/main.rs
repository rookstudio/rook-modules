use std::collections::HashMap;
use std::future::Future;
use std::io::Write;
use std::net::SocketAddr;
use std::sync::Arc;
use std::time::Duration;

use anyhow::{anyhow, bail, Context, Result};
use iroh::{
    endpoint::{presets, Connection},
    Endpoint,
};
use iroh_tickets::{endpoint::EndpointTicket, Ticket};
use serde_json::json;
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream, UdpSocket};
use tokio::sync::{mpsc, Mutex, Semaphore};
use tokio::time::timeout;

const ALPN: &[u8] = b"rook/net/1";
const CONTROL_V1: &str = "ROOKNET1";
const CONTROL_V2: &str = "ROOKNET2";
const HANDSHAKE_TIMEOUT: Duration = Duration::from_secs(15);
const MAX_CONNECTIONS: usize = 64;
const MAX_FLOWS: usize = 128;
const MAX_DATAGRAM: usize = 65_535;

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

fn usage() {
    eprintln!(
        "rook-net host [--port <tcp-port>] [--udp-port <udp-port>] [--ttl <seconds>]\n\
         rook-net join --ticket <endpoint-ticket> [--local-port <tcp-port>] \
         [--udp-local-port <udp-port>] [--ttl <seconds>]\n\
         The session token is read from ROOK_NET_TOKEN (or --token for a manual run)."
    );
}

#[derive(Debug, Default)]
struct Options {
    port: Option<u16>,
    udp_port: Option<u16>,
    token: Option<String>,
    ticket: Option<String>,
    local_port: u16,
    udp_local_port: Option<u16>,
    ttl: Option<Duration>,
}

impl Options {
    fn parse(args: &[String]) -> Result<Self> {
        let mut options = Options::default();
        let mut index = 0;
        while index < args.len() {
            let flag = args[index].as_str();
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
        self.token
            .clone()
            .or_else(|| std::env::var("ROOK_NET_TOKEN").ok())
            .filter(|token| !token.is_empty())
            .ok_or_else(|| anyhow!("ROOK_NET_TOKEN (or --token) is required"))
    }
}

async fn host(options: Options) -> Result<()> {
    let tcp_port = options.port.filter(|port| *port != 0);
    let udp_port = options.udp_port.filter(|port| *port != 0);
    if tcp_port.is_none() && udp_port.is_none() {
        bail!("--port and/or --udp-port must be between 1 and 65535");
    }
    let token = options.token()?;

    let endpoint = Endpoint::builder(presets::N0)
        .alpns(vec![ALPN.to_vec()])
        .bind()
        .await
        .context("bind iroh endpoint")?;
    endpoint.online().await;

    let ticket = EndpointTicket::new(endpoint.addr()).encode_string();
    print_event(json!({
        "event": "hosting",
        "ticket": ticket,
        "endpointId": endpoint.id().to_string(),
        "tcpPort": tcp_port,
        "udpPort": udp_port,
    }))?;

    let connections = Arc::new(Semaphore::new(MAX_CONNECTIONS));
    let accept = async {
        while let Some(incoming) = endpoint.accept().await {
            let token = token.clone();
            let Ok(permit) = connections.clone().acquire_owned().await else {
                break;
            };
            tokio::spawn(async move {
                let _permit = permit;
                match incoming.await {
                    Ok(connection) => {
                        if let Err(error) = serve(connection, tcp_port, udp_port, token).await {
                            eprintln!("rook-net: guest closed: {error:#}");
                        }
                    }
                    Err(error) => eprintln!("rook-net: accept failed: {error:#}"),
                }
            });
        }
        Ok(())
    };

    wait_or_ttl(accept, options.ttl).await?;
    endpoint.close().await;
    print_event(json!({"event": "stopped"}))?;
    Ok(())
}

async fn join(options: Options) -> Result<()> {
    let token = options.token()?;
    let ticket = options
        .ticket
        .as_deref()
        .ok_or_else(|| anyhow!("--ticket is required"))?;
    let ticket: EndpointTicket = ticket.parse().context("parse endpoint ticket")?;
    let wants_udp = options.udp_local_port.is_some();

    let endpoint = Endpoint::bind(presets::N0)
        .await
        .context("bind iroh endpoint")?;
    let connection = timeout(
        HANDSHAKE_TIMEOUT,
        endpoint.connect(ticket.endpoint_addr().clone(), ALPN),
    )
    .await
    .context("connect to host timed out")?
    .context("connect to host")?;

    let (mut send, mut recv) = timeout(HANDSHAKE_TIMEOUT, connection.open_bi())
        .await
        .context("open control stream timed out")??;
    let control = if wants_udp { CONTROL_V2 } else { CONTROL_V1 };
    send.write_all(format!("{control} {token}\n").as_bytes())
        .await?;
    send.finish()?;
    let mut answer = Vec::new();
    timeout(HANDSHAKE_TIMEOUT, recv.read_to_end(16))
        .await
        .context("control handshake timed out")??
        .clone_into(&mut answer);
    if !(answer == b"OK\n" || answer == b"OK2\n") {
        bail!("host rejected the session token or the UDP-capable protocol");
    }
    if wants_udp && answer != b"OK2\n" {
        bail!("host does not support UDP forwarding");
    }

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
    }))?;

    let tcp_accept = async {
        loop {
            match listener.accept().await {
                Ok((tcp, _)) => {
                    let connection = connection.clone();
                    tokio::spawn(async move {
                        let result = if wants_udp {
                            forward_v2(tcp, connection).await
                        } else {
                            forward_v1(tcp, connection).await
                        };
                        if let Err(error) = result {
                            eprintln!("rook-net: proxy failed: {error:#}");
                        }
                    });
                }
                Err(error) => {
                    return Err(anyhow!("local accept failed: {error}"));
                }
            }
        }
    };

    let session = async {
        if let Some(udp) = udp {
            tokio::select! {
                result = tcp_accept => result,
                result = udp_local_loop(connection.clone(), udp) => result,
                _ = connection.closed() => {
                    eprintln!("rook-net: host closed the tunnel");
                    Ok(())
                }
            }
        } else {
            tokio::select! {
                result = tcp_accept => result,
                _ = connection.closed() => {
                    eprintln!("rook-net: host closed the tunnel");
                    Ok(())
                }
            }
        }
    };

    let result = wait_or_ttl(session, options.ttl).await;
    connection.close(0u32.into(), b"rook-net done");
    endpoint.close().await;
    print_event(json!({"event": "stopped"}))?;
    result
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
            eprintln!("rook-net: launcher process exited");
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

async fn serve(
    connection: Connection,
    tcp_port: Option<u16>,
    udp_port: Option<u16>,
    token: String,
) -> Result<()> {
    let (mut send, mut recv) = timeout(HANDSHAKE_TIMEOUT, connection.accept_bi())
        .await
        .context("control stream timed out")??;
    let control = timeout(HANDSHAKE_TIMEOUT, recv.read_to_end(512))
        .await
        .context("control token timed out")??;
    let line = String::from_utf8_lossy(&control);
    let trimmed = line.trim_end();
    let (version, offered) = if let Some(rest) = trimmed.strip_prefix(CONTROL_V1) {
        (1u8, rest.strip_prefix(' ').unwrap_or(""))
    } else if let Some(rest) = trimmed.strip_prefix(CONTROL_V2) {
        (2u8, rest.strip_prefix(' ').unwrap_or(""))
    } else {
        send.write_all(b"NO\n").await?;
        send.finish()?;
        bail!("missing control prefix");
    };
    if offered != token {
        send.write_all(b"NO\n").await?;
        send.finish()?;
        bail!("token mismatch");
    }
    if version == 2 && tcp_port.is_none() && udp_port.is_none() {
        bail!("session has no forwarded ports");
    }
    send.write_all(if version == 2 { b"OK2\n" } else { b"OK\n" })
        .await?;
    send.finish()?;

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
                eprintln!("rook-net: stream closed: {error:#}");
            }
            Ok::<(), anyhow::Error>(())
        });
    }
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
    let (up, down) = tokio::join!(up, down);
    up??;
    down??;
    Ok(())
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
                    eprintln!("rook-net: host UDP frame: {error:#}");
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

async fn forward_v1(tcp: TcpStream, connection: Connection) -> Result<()> {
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
    let (up, down) = tokio::join!(up, down);
    up??;
    down??;
    Ok(())
}

async fn forward_v2(tcp: TcpStream, connection: Connection) -> Result<()> {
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
    let (up, down) = tokio::join!(up, down);
    up??;
    down??;
    Ok(())
}

async fn udp_local_loop(connection: Connection, socket: Arc<UdpSocket>) -> Result<()> {
    let flows: Arc<Mutex<HashMap<SocketAddr, mpsc::Sender<Vec<u8>>>>> =
        Arc::new(Mutex::new(HashMap::new()));
    let mut buffer = vec![0u8; MAX_DATAGRAM];
    loop {
        let (length, source) = socket
            .recv_from(&mut buffer)
            .await
            .context("receive local UDP datagram")?;
        let sender = {
            let mut map = flows.lock().await;
            if let Some(sender) = map.get(&source).filter(|sender| !sender.is_closed()) {
                sender.clone()
            } else {
                let (sender, receiver) = mpsc::channel(64);
                map.insert(source, sender.clone());
                tokio::spawn(udp_flow_to_host(
                    connection.clone(),
                    socket.clone(),
                    source,
                    receiver,
                    flows.clone(),
                ));
                sender
            }
        };
        if sender.try_send(buffer[..length].to_vec()).is_err() {
            eprintln!("rook-net: local UDP flow is backpressured; dropping datagram");
        }
    }
}

async fn udp_flow_to_host(
    connection: Connection,
    socket: Arc<UdpSocket>,
    source: SocketAddr,
    mut receiver: mpsc::Receiver<Vec<u8>>,
    flows: Arc<Mutex<HashMap<SocketAddr, mpsc::Sender<Vec<u8>>>>>,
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
                        eprintln!("rook-net: guest UDP frame: {error:#}");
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
    flows.lock().await.remove(&source);
    if let Err(error) = result {
        eprintln!("rook-net: UDP flow closed: {error:#}");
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

fn print_event(value: serde_json::Value) -> Result<()> {
    println!("{value}");
    std::io::stdout().flush()?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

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
}

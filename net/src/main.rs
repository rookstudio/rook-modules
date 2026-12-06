use std::future::Future;
use std::io::Write;
use std::sync::Arc;
use std::time::Duration;

use anyhow::{anyhow, bail, Context, Result};
use iroh::{
    endpoint::{presets, Connection},
    Endpoint,
};
use iroh_tickets::{endpoint::EndpointTicket, Ticket};
use serde_json::json;
use tokio::io::AsyncWriteExt;
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::Semaphore;
use tokio::time::timeout;

const ALPN: &[u8] = b"rook/net/1";
const CONTROL_PREFIX: &str = "ROOKNET1";
const HANDSHAKE_TIMEOUT: Duration = Duration::from_secs(15);
const MAX_CONNECTIONS: usize = 64;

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
        "rook-net host --port <game-port> [--ttl <seconds>]\n\
         rook-net join --ticket <endpoint-ticket> [--local-port <port>] [--ttl <seconds>]\n\
         The session token is read from ROOK_NET_TOKEN (or --token for a manual run)."
    );
}

#[derive(Debug, Default)]
struct Options {
    port: Option<u16>,
    token: Option<String>,
    ticket: Option<String>,
    local_port: u16,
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
                "--token" => options.token = Some(value.clone()),
                "--ticket" => options.ticket = Some(value.clone()),
                "--local-port" => options.local_port = value.parse()?,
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
    let port = options
        .port
        .filter(|port| *port != 0)
        .ok_or_else(|| anyhow!("--port must be between 1 and 65535"))?;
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
                        if let Err(error) = serve(connection, port, token).await {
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
    send.write_all(format!("{CONTROL_PREFIX} {token}\n").as_bytes())
        .await?;
    send.finish()?;
    let mut answer = [0u8; 3];
    timeout(HANDSHAKE_TIMEOUT, recv.read_exact(&mut answer))
        .await
        .context("control handshake timed out")??;
    if &answer != b"OK\n" {
        bail!("host rejected the session token");
    }

    let listener = TcpListener::bind(("127.0.0.1", options.local_port))
        .await
        .context("bind local proxy")?;
    let local_port = listener.local_addr()?.port();
    print_event(json!({"event": "joined", "localPort": local_port}))?;

    let accept = async {
        loop {
            match listener.accept().await {
                Ok((tcp, _)) => {
                    let connection = connection.clone();
                    tokio::spawn(async move {
                        if let Err(error) = forward(tcp, connection).await {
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
        tokio::select! {
            result = accept => result,
            _ = connection.closed() => {
                eprintln!("rook-net: host closed the tunnel");
                Ok(())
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

async fn serve(connection: Connection, port: u16, token: String) -> Result<()> {
    let (mut send, mut recv) = timeout(HANDSHAKE_TIMEOUT, connection.accept_bi())
        .await
        .context("control stream timed out")??;
    let control = timeout(HANDSHAKE_TIMEOUT, recv.read_to_end(512))
        .await
        .context("control token timed out")??;
    let line = String::from_utf8_lossy(&control);
    let accepted = line
        .trim_end()
        .strip_prefix(CONTROL_PREFIX)
        .and_then(|rest| rest.strip_prefix(' '))
        .is_some_and(|candidate| candidate == token);
    if !accepted {
        send.write_all(b"NO\n").await?;
        send.finish()?;
        bail!("token mismatch");
    }
    send.write_all(b"OK\n").await?;
    send.finish()?;

    loop {
        let (send, recv) = match connection.accept_bi().await {
            Ok(stream) => stream,
            Err(_) => break,
        };
        tokio::spawn(async move {
            if let Err(error) = pipe_to_game(send, recv, port).await {
                eprintln!("rook-net: stream closed: {error:#}");
            }
        });
    }
    Ok(())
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

async fn forward(tcp: TcpStream, connection: Connection) -> Result<()> {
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

use serde::{Deserialize, Serialize};
use std::{
    net::{IpAddr, Ipv6Addr, SocketAddr, SocketAddrV6, ToSocketAddrs},
    process::{Output, Stdio},
    sync::{
        atomic::{AtomicU16, Ordering},
        Arc, OnceLock,
    },
    time::{Duration, Instant},
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::{TcpStream, UdpSocket},
    time::timeout,
};

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct ProbeResult {
    pub target: String,
    pub method: String,
    pub ok: bool,
    pub reachable: bool,
    pub ms: Option<f64>,
    pub elapsed_ms: f64,
    pub status: Option<u16>,
    pub error: String,
    pub category: String,
    pub addresses: Vec<String>,
    #[serde(skip)]
    pub body: String,
}
pub(crate) fn is_native_ipv6(ip: IpAddr) -> bool {
    matches!(ip, IpAddr::V6(v6) if !v6.is_unspecified() && !v6.is_multicast() && v6.to_ipv4_mapped().is_none())
}

async fn bounded_addresses(
    host: String,
    port: u16,
    ipv6_only: bool,
) -> std::io::Result<Vec<SocketAddr>> {
    if let Ok(ip) = host.parse::<IpAddr>() {
        if ipv6_only && !is_native_ipv6(ip) {
            return Err(std::io::Error::other(
                "Для режима «Только IPv6» нужен IPv6-адрес",
            ));
        }
        return Ok(vec![SocketAddr::new(ip, port)]);
    }
    static SLOTS: OnceLock<Arc<tokio::sync::Semaphore>> = OnceLock::new();
    let permit = SLOTS
        .get_or_init(|| Arc::new(tokio::sync::Semaphore::new(2)))
        .clone()
        .acquire_owned()
        .await
        .map_err(std::io::Error::other)?;
    tokio::task::spawn_blocking(move || {
        let _permit = permit;
        let addresses: Vec<_> = (host.as_str(), port)
            .to_socket_addrs()?
            .filter(|addr| !ipv6_only || is_native_ipv6(addr.ip()))
            .collect();
        if ipv6_only && addresses.is_empty() {
            return Err(std::io::Error::other(
                "Системный DNS не вернул подходящий IPv6-адрес (AAAA)",
            ));
        }
        Ok(addresses)
    })
    .await
    .map_err(std::io::Error::other)?
}
#[derive(Debug)]
struct BoundedDns {
    ipv6_only: bool,
}
impl reqwest::dns::Resolve for BoundedDns {
    fn resolve(&self, name: reqwest::dns::Name) -> reqwest::dns::Resolving {
        let host = name.as_str().to_owned();
        let ipv6_only = self.ipv6_only;
        Box::pin(async move {
            let values = bounded_addresses(host, 0, ipv6_only).await?;
            Ok(Box::new(values.into_iter()) as reqwest::dns::Addrs)
        })
    }
}
// Literal IP addresses bypass reqwest's resolver. Validate them both at the
// initial request and on redirects, before the connector creates a socket.
pub(crate) fn check_ipv6_url(url: &url::Url) -> Result<(), String> {
    match url.host() {
        Some(url::Host::Domain(_)) => Ok(()),
        Some(url::Host::Ipv6(ip)) if is_native_ipv6(ip.into()) => Ok(()),
        _ => Err("В режиме «Только IPv6» укажите IPv6-адрес или имя узла с записью AAAA".into()),
    }
}

pub(crate) fn ipv6_http_builder(builder: reqwest::ClientBuilder) -> reqwest::ClientBuilder {
    builder
        .no_proxy()
        .local_address(IpAddr::V6(Ipv6Addr::UNSPECIFIED))
        .dns_resolver(Arc::new(BoundedDns { ipv6_only: true }))
        .redirect(reqwest::redirect::Policy::none())
}
pub fn validate_url(raw: &str) -> Result<String, String> {
    let raw = raw.trim();
    if raw.is_empty() || raw.len() > 2048 {
        return Err("Введите HTTP/HTTPS-адрес".into());
    }
    let text = if raw.contains("://") {
        raw.to_owned()
    } else {
        format!("https://{raw}")
    };
    let u = url::Url::parse(&text).map_err(|_| "Некорректный адрес")?;
    if !matches!(u.scheme(), "http" | "https")
        || u.host_str().is_none()
        || !u.username().is_empty()
        || u.password().is_some()
    {
        return Err("Нужен HTTP/HTTPS-адрес без логина и пароля".into());
    }
    Ok(u.into())
}
pub fn validate_host(raw: &str) -> Result<String, String> {
    let raw = raw.trim();
    if raw.contains("://") {
        let u = url::Url::parse(&validate_url(raw)?).map_err(|e| e.to_string())?;
        return Ok(u
            .host_str()
            .unwrap_or_default()
            .trim_matches(['[', ']'])
            .into());
    }
    let raw = raw.trim_matches(['[', ']']);
    if raw.is_empty()
        || raw.len() > 253
        || raw.starts_with('-')
        || !raw
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || ".-_:%".contains(c))
    {
        return Err("Введите имя узла или IP без параметров команды".into());
    }
    Ok(raw.into())
}
pub fn redact_url(text: &str) -> String {
    if let Ok(mut u) = url::Url::parse(text) {
        if u.host_str().is_some() {
            let _ = u.set_username("");
            let _ = u.set_password(None);
            u.set_query(None);
            u.set_fragment(None);
            return u.into();
        }
    }
    text.into()
}
fn redirect_policy(follow: bool, ipv6_only: bool) -> reqwest::redirect::Policy {
    use reqwest::redirect::Policy;
    if !follow {
        return Policy::none();
    }
    let limited = Policy::limited(4);
    if !ipv6_only {
        return limited;
    }
    Policy::custom(move |attempt| {
        if let Err(reason) = check_ipv6_url(attempt.url()) {
            return attempt.error(reason);
        }
        limited.redirect(attempt)
    })
}

fn client(proxy: Option<&str>, follow: bool, ipv6_only: bool) -> Result<reqwest::Client, String> {
    fn make(proxy: Option<&str>, follow: bool, ipv6_only: bool) -> Result<reqwest::Client, String> {
        let mut b = reqwest::Client::builder()
            .no_proxy()
            .https_only(true)
            .http1_only()
            .pool_max_idle_per_host(0)
            .connect_timeout(Duration::from_secs(3))
            .timeout(Duration::from_secs(7))
            .user_agent(concat!("WTF-NetWatch/", env!("CARGO_PKG_VERSION")));
        b = if ipv6_only {
            ipv6_http_builder(b)
        } else {
            b.dns_resolver(Arc::new(BoundedDns { ipv6_only: false }))
        };
        if let Some(p) = proxy {
            b = b.proxy(reqwest::Proxy::all(p).map_err(|_| "Некорректный прокси")?);
        }
        b.redirect(redirect_policy(follow, ipv6_only))
            .build()
            .map_err(|e| e.to_string())
    }
    static DIRECT: OnceLock<reqwest::Client> = OnceLock::new();
    static FOLLOW: OnceLock<reqwest::Client> = OnceLock::new();
    static DIRECT_V6: OnceLock<reqwest::Client> = OnceLock::new();
    static FOLLOW_V6: OnceLock<reqwest::Client> = OnceLock::new();
    if proxy.is_some() {
        if ipv6_only {
            return Err("В режиме «Только IPv6» проверка через прокси отключена".into());
        }
        return make(proxy, follow, false);
    }
    let slot = match (ipv6_only, follow) {
        (false, false) => &DIRECT,
        (false, true) => &FOLLOW,
        (true, false) => &DIRECT_V6,
        (true, true) => &FOLLOW_V6,
    };
    if let Some(c) = slot.get() {
        return Ok(c.clone());
    }
    let c = make(None, follow, ipv6_only)?;
    let _ = slot.set(c.clone());
    Ok(c)
}
pub async fn https(
    url: &str,
    timeout_ms: u64,
    proxy: Option<&str>,
    follow_redirects: bool,
    ipv6_only: bool,
) -> ProbeResult {
    let start = Instant::now();
    let mut p = ProbeResult {
        target: redact_url(url),
        method: if proxy.is_some() {
            "HTTPS_PROXY"
        } else {
            "HTTPS_DIRECT"
        }
        .into(),
        ..Default::default()
    };
    let result = async {
        if ipv6_only {
            check_ipv6_url(&url::Url::parse(url).map_err(|_| "Некорректный адрес")?)?;
        }
        let c = client(proxy, follow_redirects, ipv6_only)?;
        let mut response = c
            .get(url)
            .timeout(Duration::from_millis(timeout_ms))
            .send()
            .await
            .map_err(|e| {
                use std::error::Error;
                let mut all = e.to_string();
                let mut cause = e.source();
                while let Some(err) = cause {
                    all.push_str(": ");
                    all.push_str(&err.to_string());
                    cause = err.source();
                }
                all
            })?;
        p.status = Some(response.status().as_u16());
        p.reachable = true;
        p.ok = p.status != Some(407);
        p.ms = Some(start.elapsed().as_secs_f64() * 1000.);
        if !p.ok {
            p.category = "proxy_auth".into();
            p.error = "Прокси требует авторизацию (HTTP 407)".into();
        }
        if url.contains("/cdn-cgi/trace") {
            if let Ok(Some(chunk)) = response.chunk().await {
                p.body = String::from_utf8_lossy(&chunk[..chunk.len().min(4096)]).into_owned();
            }
        }
        Ok::<(), String>(())
    };
    match timeout(Duration::from_millis(timeout_ms), result).await {
        Ok(Ok(())) => {}
        Ok(Err(e)) => {
            p.category = error_category(&e).into();
            p.error = redact_error(&e);
        }
        Err(_) => {
            p.category = "timeout".into();
            p.error = format!("Нет полного ответа за {timeout_ms} мс");
        }
    }
    p.elapsed_ms = start.elapsed().as_secs_f64() * 1000.;
    p
}
pub fn error_category(error: &str) -> &'static str {
    let s = error.to_lowercase();
    if [
        "certificate",
        "certificat",
        "cert_e_",
        "untrustedroot",
        "trustfailure",
        "имя участника",
        "недоверен",
    ]
    .iter()
    .any(|k| s.contains(k))
    {
        "certificate"
    } else if s.contains("dns") || s.contains("resolve") || s.contains("host is known") {
        "dns"
    } else if s.contains("timed out") || s.contains("timeout") {
        "timeout"
    } else if s.contains("tls") || s.contains("ssl") || s.contains("handshake") {
        "tls_handshake"
    } else if s.contains("refused") || s.contains("10061") {
        "refused"
    } else {
        "connect"
    }
}
fn redact_error(error: &str) -> String {
    error
        .split_whitespace()
        .map(|w| {
            if w.contains("://") {
                redact_url(w.trim_matches(['(', ')', '\'', '"']))
            } else {
                w.to_owned()
            }
        })
        .collect::<Vec<_>>()
        .join(" ")
        .chars()
        .take(600)
        .collect()
}
pub async fn tcp(host: &str, port: u16, timeout_ms: u64) -> ProbeResult {
    let start = Instant::now();
    let mut p = ProbeResult {
        target: format!("{host}:{port}"),
        method: "TCP".into(),
        ..Default::default()
    };
    match timeout(
        Duration::from_millis(timeout_ms),
        TcpStream::connect((host, port)),
    )
    .await
    {
        Ok(Ok(_)) => {
            p.ok = true;
            p.reachable = true;
            p.ms = Some(start.elapsed().as_secs_f64() * 1000.);
        }
        Ok(Err(e)) => {
            p.reachable = e.kind() == std::io::ErrorKind::ConnectionRefused;
            p.category = if p.reachable { "refused" } else { "connect" }.into();
            p.error = e.to_string();
        }
        Err(_) => {
            p.category = "timeout".into();
            p.error = "Таймаут подключения".into();
        }
    }
    p.elapsed_ms = start.elapsed().as_secs_f64() * 1000.;
    p
}
pub async fn resolve(host: &str, timeout_ms: u64, ipv6_only: bool) -> ProbeResult {
    let start = Instant::now();
    let mut p = ProbeResult {
        target: host.into(),
        method: if ipv6_only {
            "SYSTEM_DNS_AAAA"
        } else {
            "SYSTEM_DNS"
        }
        .into(),
        ..Default::default()
    };
    match timeout(
        Duration::from_millis(timeout_ms),
        bounded_addresses(host.to_owned(), 443, ipv6_only),
    )
    .await
    {
        Ok(Ok(result)) => {
            for ip in result.into_iter().map(|a| a.ip().to_string()) {
                if !p.addresses.contains(&ip) {
                    p.addresses.push(ip)
                }
            }
            p.ok = !p.addresses.is_empty();
            if p.ok {
                p.ms = Some(start.elapsed().as_secs_f64() * 1000.)
            } else {
                p.category = "empty_answer".into();
            }
        }
        Ok(Err(e)) => {
            p.category = "dns".into();
            p.error = e.to_string();
        }
        Err(_) => {
            p.category = "timeout".into();
            p.error = "Системный DNS не ответил вовремя".into();
        }
    }
    p.elapsed_ms = start.elapsed().as_secs_f64() * 1000.;
    p
}
pub async fn dns(server: &str, host: &str, timeout_ms: u64, ipv6_only: bool) -> ProbeResult {
    let start = Instant::now();
    let mut p = ProbeResult {
        target: if server.contains(':') {
            format!("[{server}]:53/{host}")
        } else {
            format!("{server}:53/{host}")
        },
        method: if ipv6_only { "UDP_DNS_AAAA" } else { "UDP_DNS" }.into(),
        ..Default::default()
    };
    if server.is_empty() {
        p.category = "not_configured".into();
        if ipv6_only {
            p.target = host.into();
            p.error = "Нет IPv6-адреса для прямой проверки DNS".into();
        }
        return p;
    }
    let work = async {
        static ID: AtomicU16 = AtomicU16::new(0x4150);
        let id = ID.fetch_add(1, Ordering::Relaxed);
        let packet = dns_packet(id, host, ipv6_only)?;
        let dest = dns_socket(server)?;
        if ipv6_only && !is_native_ipv6(dest.ip()) {
            return Err("Прямая проверка DNS требует IPv6-адреса сервера".into());
        }
        let socket = UdpSocket::bind(if dest.is_ipv6() {
            "[::]:0"
        } else {
            "0.0.0.0:0"
        })
        .await
        .map_err(|e| e.to_string())?;
        socket.connect(dest).await.map_err(|e| e.to_string())?;
        socket.send(&packet).await.map_err(|e| e.to_string())?;
        let mut response = vec![0u8; 4096];
        let n = socket
            .recv(&mut response)
            .await
            .map_err(|e| e.to_string())?;
        response.truncate(n);
        if response.len() >= 4 && response[2] & 2 != 0 {
            p.method = if ipv6_only {
                "DNS_TCP_FALLBACK_AAAA"
            } else {
                "DNS_TCP_FALLBACK"
            }
            .into();
            let mut stream = TcpStream::connect(dest).await.map_err(|e| e.to_string())?;
            stream
                .write_all(&(packet.len() as u16).to_be_bytes())
                .await
                .map_err(|e| e.to_string())?;
            stream.write_all(&packet).await.map_err(|e| e.to_string())?;
            let size = stream.read_u16().await.map_err(|e| e.to_string())?;
            response.resize(size as usize, 0);
            stream
                .read_exact(&mut response)
                .await
                .map_err(|e| e.to_string())?;
        }
        p.addresses = parse_dns(&response, id, ipv6_only)?;
        p.ok = !p.addresses.is_empty();
        p.ms = Some(start.elapsed().as_secs_f64() * 1000.);
        Ok::<(), String>(())
    };
    match timeout(Duration::from_millis(timeout_ms), work).await {
        Ok(Ok(())) => {}
        Ok(Err(e)) => {
            p.category = "dns".into();
            p.error = e;
        }
        Err(_) => {
            p.category = "timeout".into();
            p.error = "DNS не ответил за отведённое время".into();
        }
    }
    p.elapsed_ms = start.elapsed().as_secs_f64() * 1000.;
    p
}
fn dns_socket(server: &str) -> Result<SocketAddr, String> {
    if let Some((ip, scope)) = server.rsplit_once('%') {
        let address: std::net::Ipv6Addr = ip.parse().map_err(|_| "Некорректный IPv6 DNS")?;
        let scope = scope
            .parse::<u32>()
            .map_err(|_| "Нужен числовой индекс IPv6-интерфейса")?;
        Ok(SocketAddr::V6(SocketAddrV6::new(address, 53, 0, scope)))
    } else {
        Ok(SocketAddr::new(
            server.parse().map_err(|_| "Нужен IP DNS-сервера")?,
            53,
        ))
    }
}
fn dns_packet(id: u16, host: &str, ipv6_only: bool) -> Result<Vec<u8>, String> {
    let mut p = vec![(id >> 8) as u8, id as u8, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0];
    for label in host.trim_end_matches('.').split('.') {
        if label.is_empty() || label.len() > 63 || !label.is_ascii() {
            return Err("Некорректное DNS-имя".into());
        }
        p.push(label.len() as u8);
        p.extend_from_slice(label.as_bytes());
    }
    let qtype = if ipv6_only { 28 } else { 1 };
    p.extend_from_slice(&[0, 0, qtype, 0, 1]);
    Ok(p)
}
fn skip_name(bytes: &[u8], pos: &mut usize) -> Result<(), String> {
    for _ in 0..128 {
        let n = *bytes.get(*pos).ok_or("Обрезанное DNS-имя")?;
        *pos += 1;
        if n == 0 {
            return Ok(());
        }
        if n & 0xc0 == 0xc0 {
            if bytes.get(*pos).is_none() {
                break;
            }
            *pos += 1;
            return Ok(());
        }
        if n > 63 {
            break;
        }
        *pos += n as usize;
        if *pos > bytes.len() {
            break;
        }
    }
    Err("Некорректное DNS-имя в ответе".into())
}
fn parse_dns(bytes: &[u8], id: u16, ipv6_only: bool) -> Result<Vec<String>, String> {
    if bytes.len() < 12 || u16::from_be_bytes([bytes[0], bytes[1]]) != id || bytes[2] & 0x80 == 0 {
        return Err("Несоответствующий DNS-ответ".into());
    }
    let rcode = bytes[3] & 15;
    if rcode != 0 {
        return Err(format!(
            "DNS RCODE {rcode} ({})",
            match rcode {
                2 => "SERVFAIL",
                3 => "NXDOMAIN",
                5 => "REFUSED",
                _ => "ошибка",
            }
        ));
    }
    let q = u16::from_be_bytes([bytes[4], bytes[5]]);
    let count = u16::from_be_bytes([bytes[6], bytes[7]]);
    if q > 16 || count > 512 {
        return Err("Слишком большой DNS-ответ".into());
    }
    let mut pos = 12;
    for _ in 0..q {
        skip_name(bytes, &mut pos)?;
        pos += 4;
    }
    let mut ips = vec![];
    for _ in 0..count {
        skip_name(bytes, &mut pos)?;
        let header = bytes.get(pos..pos + 10).ok_or("Обрезанный DNS-ответ")?;
        let kind = u16::from_be_bytes([header[0], header[1]]);
        let class = u16::from_be_bytes([header[2], header[3]]);
        let n = u16::from_be_bytes([header[8], header[9]]) as usize;
        pos += 10;
        let data = bytes.get(pos..pos + n).ok_or("Обрезанная DNS-запись")?;
        pos += n;
        if class == 1 && kind == 1 && n == 4 && !ipv6_only {
            ips.push(std::net::Ipv4Addr::new(data[0], data[1], data[2], data[3]).to_string());
        } else if class == 1 && kind == 28 && n == 16 {
            let ip = Ipv6Addr::from(<[u8; 16]>::try_from(data).unwrap());
            if !ipv6_only || is_native_ipv6(ip.into()) {
                ips.push(ip.to_string());
            }
        }
    }
    if ips.is_empty() && ipv6_only {
        Err("DNS не вернул подходящий IPv6-адрес (AAAA)".into())
    } else if ips.is_empty() {
        Err("DNS ответил без A/AAAA записей".into())
    } else {
        Ok(ips)
    }
}
pub(crate) enum NetworkCommand {
    Ping,
    Trace,
}

impl NetworkCommand {
    fn name(&self) -> &'static str {
        match self {
            Self::Ping => "ping",
            Self::Trace if cfg!(windows) => "tracert",
            Self::Trace => "traceroute",
        }
    }

    fn executable(&self) -> std::path::PathBuf {
        if cfg!(windows) {
            let system = std::env::var_os("SystemRoot").unwrap_or_else(|| "C:\\Windows".into());
            std::path::PathBuf::from(system)
                .join("System32")
                .join(format!("{}.exe", self.name()))
        } else {
            std::path::Path::new("/usr/bin").join(self.name())
        }
    }
}

pub(crate) async fn network_command(
    tool: NetworkCommand,
    args: &[String],
) -> Result<Output, String> {
    if !cfg!(any(windows, target_os = "linux")) {
        return Err("Системные ICMP-инструменты предусмотрены для Windows и Linux".into());
    }
    // Both callers supply fixed option names and validated destinations. No shell is used.
    let mut command = tokio::process::Command::new(tool.executable());
    command
        .args(args)
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .kill_on_drop(true);
    #[cfg(windows)]
    command.creation_flags(0x08000000);
    #[cfg(target_os = "linux")]
    command.env("LC_ALL", "C");
    let output = command
        .output()
        .await
        .map_err(|error| format!("Не удалось запустить {}: {error}", tool.name()))?;
    if output.stdout.len() > 128 * 1024 || output.stderr.len() > 8 * 1024 {
        return Err(format!("Вывод {} превысил лимит", tool.name()));
    }
    Ok(output)
}

pub(crate) fn console_text(bytes: &[u8]) -> String {
    match std::str::from_utf8(bytes) {
        Ok(text) => text.to_owned(),
        Err(_) if cfg!(windows) => encoding_rs::IBM866.decode(bytes).0.into_owned(),
        Err(_) => String::from_utf8_lossy(bytes).into_owned(),
    }
}

pub(crate) fn command_failure(tool: &str, output: &Output) -> String {
    let reason: String = console_text(&output.stderr)
        .lines()
        .next()
        .unwrap_or_default()
        .chars()
        .filter(|c| !c.is_control())
        .take(240)
        .collect();
    if reason.is_empty() {
        format!("{tool} завершился с ошибкой ({})", output.status)
    } else {
        format!("{tool}: {reason}")
    }
}

fn ping_args(host: &str, timeout_ms: u64) -> Vec<String> {
    let family = if host.contains(':') { "-6" } else { "-4" };
    if cfg!(windows) {
        vec![
            family.into(),
            "-n".into(),
            "1".into(),
            "-w".into(),
            timeout_ms.to_string(),
            host.into(),
        ]
    } else {
        vec![
            family.into(),
            "-n".into(),
            "-c".into(),
            "1".into(),
            "-W".into(),
            format!("{}.{:03}", timeout_ms / 1000, timeout_ms % 1000),
            "--".into(),
            host.into(),
        ]
    }
}

async fn ping_command(host: &str, timeout_ms: u64) -> Result<Option<f64>, String> {
    let host = validate_host(host)?;
    let output = network_command(NetworkCommand::Ping, &ping_args(&host, timeout_ms)).await?;
    // iputils reports missing replies with status 1 and an operational error with status 2.
    if cfg!(target_os = "linux") && !output.status.success() && output.status.code() != Some(1) {
        return Err(command_failure("ping", &output));
    }
    Ok(parse_ping(&console_text(&output.stdout)))
}

pub(crate) async fn ping(host: &str, timeout_ms: u64) -> Result<Option<f64>, String> {
    timeout(
        Duration::from_millis(timeout_ms.saturating_add(1500)),
        ping_command(host, timeout_ms),
    )
    .await
    .map_err(|_| "Таймаут ICMP-проверки".to_owned())?
}

pub async fn icmp(host: &str, timeout_ms: u64) -> ProbeResult {
    let start = Instant::now();
    let mut p = ProbeResult {
        target: host.into(),
        method: "ICMP".into(),
        ..Default::default()
    };
    if host.is_empty() {
        p.category = "not_available".into();
        return p;
    }
    match timeout(
        Duration::from_millis(timeout_ms.saturating_add(1500)),
        ping_command(host, timeout_ms),
    )
    .await
    {
        Ok(Ok(rtt)) => {
            p.ms = rtt;
            p.ok = p.ms.is_some();
            p.reachable = p.ok;
            if !p.ok {
                p.category = "icmp_no_reply".into();
                p.error = "Нет ICMP-ответа; возможна фильтрация".into();
            }
        }
        Ok(Err(e)) => {
            p.error = e.to_string();
            p.category = "process".into();
        }
        Err(_) => {
            p.category = "timeout".into();
            p.error = "Таймаут ICMP-проверки".into();
        }
    }
    p.elapsed_ms = start.elapsed().as_secs_f64() * 1000.;
    p
}
pub(crate) fn parse_ping(text: &str) -> Option<f64> {
    static R: OnceLock<regex::Regex> = OnceLock::new();
    let r = R.get_or_init(|| {
        regex::Regex::new(r"(?i)(?:time|время)\s*([=<])\s*(\d+(?:[.,]\d+)?)\s*(?:ms|мс)").unwrap()
    });
    let cap = r.captures(text)?;
    if &cap[1] == "<" {
        cap[2]
            .replace(',', ".")
            .parse::<f64>()
            .ok()
            .map(|limit| limit / 2.0)
    } else {
        cap[2].replace(',', ".").parse().ok()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn safe_targets() {
        for x in ["-n 5", "1.1.1.1 & calc", ";cmd", ""] {
            assert!(validate_host(x).is_err());
        }
        assert!(validate_host("::1").is_ok());
        assert!(validate_url("file:///c:/secret").is_err());
        assert!(validate_url("https://user:pass@example.com").is_err());
    }
    #[test]
    fn tls_reset_is_not_certificate_proof() {
        assert_eq!(
            error_category("TLS handshake connection reset"),
            "tls_handshake"
        );
        assert_eq!(error_category("certificate expired"), "certificate");
    }
    #[test]
    fn localised_ipv6_ping() {
        assert_eq!(parse_ping("Reply from ::1: time<1ms"), Some(0.5));
        assert_eq!(parse_ping("Ответ от 1.1.1.1: время=20мс TTL=58"), Some(20.));
        assert!(parse_ping("Destination host unreachable").is_none());
        assert_eq!(
            parse_ping("64 bytes from ::1: icmp_seq=1 ttl=64 time=0.034 ms\nrtt min/avg/max/mdev = 0.034/0.034/0.034/0.000 ms"),
            Some(0.034)
        );
        assert!(parse_ping("From 127.0.0.1 icmp_seq=1 Destination Host Unreachable\n1 packets transmitted, 0 received, 100% packet loss, time 0ms").is_none());
    }
    #[test]
    fn secrets_not_logged() {
        assert_eq!(
            redact_url("https://user:password@example.com/path?token=secret#secret"),
            "https://example.com/path"
        );
    }
    #[test]
    fn malformed_dns_rejected() {
        assert!(parse_dns(&[0; 11], 1, false).is_err());
        let mut empty = vec![0, 1, 0x81, 0x80, 0, 0, 0, 0, 0, 0, 0, 0];
        assert!(parse_dns(&empty, 1, false).is_err());
        empty[3] = 0x83;
        assert!(parse_dns(&empty, 1, false)
            .unwrap_err()
            .contains("NXDOMAIN"));
    }
    #[test]
    fn link_local_dns_keeps_scope() {
        let address = dns_socket("fe80::1%12").unwrap();
        assert!(matches!(address,SocketAddr::V6(ip)if ip.scope_id()==12));
    }

    #[test]
    fn ipv6_dns_requests_aaaa_and_ignores_a_and_mapped_answers() {
        let auto = dns_packet(11, "example.test", false).unwrap();
        let mut reply = dns_packet(11, "example.test", true).unwrap();
        assert!(auto.ends_with(&[0, 1, 0, 1]));
        assert!(reply.ends_with(&[0, 28, 0, 1]));
        reply[2] |= 0x80;
        reply[7] = 2;
        reply.extend_from_slice(&[0xc0, 12, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 192, 0, 2, 1]);
        let aaaa = [0xc0, 12, 0, 28, 0, 1, 0, 0, 0, 60, 0, 16];
        reply.extend_from_slice(&aaaa);
        reply.extend_from_slice(&"::ffff:192.0.2.1".parse::<Ipv6Addr>().unwrap().octets());
        assert!(parse_dns(&reply, 11, true).unwrap_err().contains("AAAA"));
        assert!(parse_dns(&reply, 11, false)
            .unwrap()
            .contains(&"192.0.2.1".to_owned()));
        reply[7] = 3;
        reply.extend_from_slice(&aaaa);
        reply.extend_from_slice(&"2001:db8::1".parse::<Ipv6Addr>().unwrap().octets());
        assert_eq!(parse_dns(&reply, 11, true).unwrap(), ["2001:db8::1"]);
    }

    #[tokio::test]
    async fn ipv6_only_filters_the_resolver_and_direct_dns_servers() {
        for server in ["127.0.0.1", "::ffff:127.0.0.1"] {
            assert!(!resolve(server, 500, true).await.ok);
            assert!(resolve(server, 500, false).await.ok);
            let blocked = dns(server, "example.test", 500, true).await;
            assert!(!blocked.ok && blocked.error.contains("IPv6"));
        }
        assert_eq!(resolve("::1", 500, true).await.addresses, ["::1"]);
        assert_eq!(
            dns("", "example.test", 500, true).await.category,
            "not_configured"
        );
    }

    #[tokio::test]
    async fn ipv6_only_blocks_numeric_ipv4_and_proxies_before_connecting() {
        let v4 = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = v4.local_addr().unwrap().port();
        for host in ["127.0.0.1", "[::ffff:127.0.0.1]", "0x7f000001"] {
            let url = format!("https://{host}:{port}/");
            let blocked = https(&url, 500, None, true, true).await;
            assert!(!blocked.ok && blocked.error.contains("IPv6"));
        }
        let proxy = format!("http://127.0.0.1:{port}");
        let blocked = https("https://[::1]/", 500, Some(&proxy), false, true).await;
        assert!(!blocked.ok && blocked.error.contains("прокси"));
        assert!(timeout(Duration::from_millis(50), v4.accept())
            .await
            .is_err());
    }

    #[tokio::test]
    async fn ipv6_only_cannot_follow_a_redirect_to_ipv4() {
        let v4 = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let v6 = tokio::net::TcpListener::bind("[::1]:0").await.unwrap();
        let target = format!("http://{}/", v6.local_addr().unwrap());
        let redirect = format!(
            "HTTP/1.1 302 Found\r\nLocation: http://{}/\r\nContent-Length: 0\r\n\r\n",
            v4.local_addr().unwrap()
        );
        let server = tokio::spawn(async move {
            let (mut stream, _) = v6.accept().await.unwrap();
            let mut buffer = [0; 1024];
            assert!(stream.read(&mut buffer).await.unwrap() > 0);
            stream.write_all(redirect.as_bytes()).await.unwrap();
        });
        let client = ipv6_http_builder(reqwest::Client::builder())
            .redirect(redirect_policy(true, true))
            .timeout(Duration::from_secs(2))
            .build()
            .unwrap();
        assert!(client.get(target).send().await.unwrap_err().is_redirect());
        server.await.unwrap();
        assert!(timeout(Duration::from_millis(50), v4.accept())
            .await
            .is_err());
    }
}

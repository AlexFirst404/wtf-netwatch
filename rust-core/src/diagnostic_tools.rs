//! On-demand diagnostics. Every operation has a deadline and cooperative cancellation.
//! Network observations describe the tested endpoint; they do not assign blame to an ISP.
use chrono::{DateTime, Utc};
use serde_json::{json, Value};
use std::{
    collections::HashMap,
    future::Future,
    net::{IpAddr, SocketAddr, ToSocketAddrs},
    pin::Pin,
    sync::{
        atomic::{AtomicU64, Ordering},
        Arc, Mutex, OnceLock,
    },
    time::Duration,
};
use tokio::{
    io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt},
    net::TcpStream,
    time::{timeout_at, Instant},
};
use tokio_util::sync::CancellationToken;
use url::Url;
use x509_parser::prelude::FromDer;

const CANCELLED: &str = "Проверка отменена";
const TIMEOUT: &str = "Истекло общее время ожидания";
const HEADER_LIMIT: usize = 64 * 1024;
const SPEED_CAP: u64 = 25 * 1024 * 1024;
#[path = "speed_test.rs"]
mod speed_test;
#[derive(Default)]
struct Jobs {
    active: HashMap<String, CancellationToken>,
    pending_cancel: HashMap<String, Instant>,
}
static TOKENS: OnceLock<Mutex<Jobs>> = OnceLock::new();
static NEXT_ID: AtomicU64 = AtomicU64::new(1);
static DNS_SLOTS: OnceLock<Arc<tokio::sync::Semaphore>> = OnceLock::new();
static SPEED_SLOT: OnceLock<Arc<tokio::sync::Semaphore>> = OnceLock::new();

fn speed_permit() -> Result<tokio::sync::OwnedSemaphorePermit, String> {
    SPEED_SLOT.get_or_init(||Arc::new(tokio::sync::Semaphore::new(1))).clone()
        .try_acquire_owned().map_err(|_|"Другой замер скорости уже выполняется. Дождитесь его завершения или отмените: одновременные загрузки искажают результат".into())
}

fn tokens() -> &'static Mutex<Jobs> {
    TOKENS.get_or_init(|| Mutex::new(Jobs::default()))
}
fn valid_id(id: &str) -> bool {
    !id.is_empty()
        && id.len() <= 96
        && id
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || "_-".contains(c))
}
fn prune_cancels(jobs: &mut Jobs) {
    jobs.pending_cancel
        .retain(|_, at| at.elapsed() < Duration::from_secs(30));
}
struct Registration {
    id: String,
    token: CancellationToken,
}
impl Drop for Registration {
    fn drop(&mut self) {
        self.token.cancel();
        if let Ok(mut map) = tokens().lock() {
            map.active.remove(&self.id);
        }
    }
}

pub fn cancel(id: Option<&str>) -> Result<Value, String> {
    if id.is_some_and(|id| !valid_id(id)) {
        return Err("Некорректный идентификатор отмены".into());
    }
    let mut map = tokens()
        .lock()
        .map_err(|_| "Не удалось получить состояние задач")?;
    let mut count = 0;
    for (key, token) in map.active.iter() {
        if id.is_none() || id == Some(key.as_str()) {
            token.cancel();
            count += 1;
        }
    }
    prune_cancels(&mut map);
    if let Some(id) = id.filter(|_| count == 0) {
        // The managed UI may request cancellation before its worker enters nw_call.
        // Remember that intent under the same lock used for registration.
        if map.pending_cancel.len() >= 256 {
            if let Some(oldest) = map
                .pending_cancel
                .iter()
                .min_by_key(|(_, at)| **at)
                .map(|(key, _)| key.clone())
            {
                map.pending_cancel.remove(&oldest);
            }
        }
        map.pending_cancel.insert(id.to_owned(), Instant::now());
    }
    drop(map);
    crate::logging::record(
        "tool_cancel_requested",
        &json!({"Id":id,"Count":count,"Pending":id.is_some()&&count==0}),
    );
    Ok(json!({"Cancelled": count > 0, "Count": count,"Pending":id.is_some()&&count==0}))
}

pub async fn execute(request: &Value) -> Result<Value, String> {
    let started = Instant::now();
    let result = execute_inner(request).await;
    let summary = request_summary(request);
    let status = if result.as_ref().is_ok_and(|r| r["Cancelled"] == true)
        || result.as_ref().is_err_and(|e| e == CANCELLED)
    {
        "cancelled"
    } else if result.is_err() {
        "error"
    } else {
        "completed"
    };
    crate::logging::record(
        "tool_completed",
        &json!({"Id":summary["Id"],"Action":summary["Action"],
        "Status":status,"DurationMs":ms(started),"Request":summary,
        "Result":result.as_ref().ok(),"Error":result.as_ref().err()}),
    );
    result
}

fn request_summary(request: &Value) -> Value {
    let mut safe = json!({"Action":match request["action"].as_str().unwrap_or("") {
        "site"=>"site","trace"=>"trace","stability"=>"stability","ping"=>"ping","speed"=>"speed","cancel"=>"cancel",_=>"unknown"
    },"Id":request["id"].as_str().filter(|s|s.len()<=96 && s.chars().all(|c|c.is_ascii_alphanumeric()||"_-".contains(c)))});
    if let Some(raw) = request["url"].as_str() {
        safe["Url"] = json!(parse_url(raw)
            .map(|u| public_url(&u))
            .unwrap_or_else(|_| "[невалидный или скрытый адрес]".into()));
    }
    if let Some(raw) = request["target"].as_str() {
        safe["Target"] = json!(host(raw).unwrap_or_else(|_| "[невалидный узел]".into()));
    }
    for key in ["timeout_ms", "max_hops", "count", "seconds"] {
        if let Some(value) = request[key].as_u64() {
            safe[key] = json!(value);
        }
    }
    if let Some(value) = request["icmp"].as_bool() {
        safe["icmp"] = json!(value);
    }
    safe
}

async fn execute_inner(request: &Value) -> Result<Value, String> {
    let action = request["action"].as_str().ok_or("Не указано действие")?;
    if action == "cancel" {
        return cancel(request["id"].as_str());
    }
    let id = request["id"]
        .as_str()
        .map(str::to_owned)
        .unwrap_or_else(|| format!("tool-{}", NEXT_ID.fetch_add(1, Ordering::Relaxed)));
    if !valid_id(&id) {
        return Err("Некорректный идентификатор проверки".into());
    }
    let token = CancellationToken::new();
    {
        let mut map = tokens().lock().map_err(|_| "Не удалось создать задачу")?;
        prune_cancels(&mut map);
        if map.pending_cancel.remove(&id).is_some() {
            return Err(CANCELLED.into());
        }
        if map.active.contains_key(&id) {
            return Err("Проверка с таким идентификатором уже выполняется".into());
        }
        if map.active.len() >= 8 {
            return Err(
                "Уже выполняются 8 проверок; дождитесь завершения или отмените лишние".into(),
            );
        }
        map.active.insert(id.clone(), token.clone());
    }
    let _registration = Registration {
        id: id.clone(),
        token: token.clone(),
    };
    match action {
        "site" => {
            site(
                request["url"].as_str().unwrap_or(""),
                number(request, "timeout_ms", 8000, 500, 30000),
                &token,
            )
            .await
        }
        "trace" => {
            trace(
                request["target"].as_str().unwrap_or("1.1.1.1"),
                number(request, "max_hops", 16, 1, 30) as u32,
                &token,
                &id,
            )
            .await
        }
        "stability" | "ping" => {
            stability(
                request["target"].as_str().unwrap_or("1.1.1.1"),
                number(request, "count", 30, 1, 150) as usize,
                action == "ping" || request["icmp"].as_bool().unwrap_or(false),
                &token,
                &id,
            )
            .await
        }
        "speed" if request["mode"] == "full" => {
            speed_test::full(number(request, "seconds", 12, 3, 20), &token, &id).await
        }
        "speed" => speed(number(request, "seconds", 10, 3, 30), &token, &id).await,
        _ => Err("Неизвестный инструмент".into()),
    }
}

fn number(value: &Value, key: &str, default: u64, min: u64, max: u64) -> u64 {
    value[key].as_u64().unwrap_or(default).clamp(min, max)
}
fn ms(start: Instant) -> f64 {
    (start.elapsed().as_secs_f64() * 10000.0).round() / 10.0
}
fn round(value: f64) -> f64 {
    (value * 100.0).round() / 100.0
}
fn progress(id: &str, data: Value) {
    crate::emit("progress", data, Some(id));
}
fn system_reason(error: impl std::fmt::Display) -> String {
    let raw: String = error
        .to_string()
        .chars()
        .filter(|c| !c.is_control())
        .take(500)
        .collect();
    crate::logging::sanitize(&json!(raw))
        .as_str()
        .unwrap_or("ошибка системы")
        .to_owned()
}

async fn bounded<F, T>(token: &CancellationToken, deadline: Instant, work: F) -> Result<T, String>
where
    F: Future<Output = Result<T, String>>,
{
    tokio::select! {
        biased;
        _ = token.cancelled() => Err(CANCELLED.into()),
        result = timeout_at(deadline, work) => result.map_err(|_| TIMEOUT.to_string())?,
    }
}

fn parse_url(input: &str) -> Result<Url, String> {
    let input = input.trim();
    if input.is_empty() || input.len() > 4096 || input.chars().any(|c| c.is_control()) {
        return Err("Укажите HTTP/HTTPS-адрес длиной до 4096 символов".into());
    }
    let normalized = if input.contains("://") {
        input.to_owned()
    } else {
        format!("https://{input}")
    };
    let mut url = Url::parse(&normalized).map_err(|_| "Не удалось разобрать адрес")?;
    if !matches!(url.scheme(), "http" | "https") || url.host_str().is_none() {
        return Err("Поддерживаются только HTTP и HTTPS".into());
    }
    if !url.username().is_empty() || url.password().is_some() {
        return Err(
            "Адрес с логином или паролем не поддерживается; уберите данные доступа из URL".into(),
        );
    }
    url.set_fragment(None);
    Ok(url)
}

/// A report never receives URL credentials, query strings or fragments.
fn public_url(url: &Url) -> String {
    let mut safe = url.clone();
    let _ = safe.set_username("");
    let _ = safe.set_password(None);
    safe.set_query(None);
    safe.set_fragment(None);
    safe.to_string()
}

fn host(input: &str) -> Result<String, String> {
    let text = input.trim().trim_end_matches('.');
    if let Ok(ip) = text.trim_matches(['[', ']']).parse::<IpAddr>() {
        return Ok(ip.to_string());
    }
    let address = text.trim_matches(['[', ']']);
    if let Some((ip, scope)) = address.split_once('%') {
        if let (Ok(ip), Ok(scope)) = (ip.parse::<std::net::Ipv6Addr>(), scope.parse::<u32>()) {
            return Ok(format!("{ip}%{scope}"));
        }
    }
    if text.is_empty()
        || text.len() > 253
        || text.starts_with('-')
        || !text.split('.').all(|label| {
            !label.is_empty()
                && label.len() <= 63
                && !label.starts_with('-')
                && !label.ends_with('-')
                && label.chars().all(|c| c.is_ascii_alphanumeric() || c == '-')
        })
    {
        return Err("Укажите IP-адрес или имя узла без протокола, пути и параметров".into());
    }
    Ok(text.to_owned())
}

async fn resolve(
    name: &str,
    port: u16,
    token: &CancellationToken,
    deadline: Instant,
) -> Result<Vec<SocketAddr>, String> {
    if let Ok(ip) = name.trim_matches(['[', ']']).parse::<IpAddr>() {
        return Ok(vec![SocketAddr::new(ip, port)]);
    }
    if name.contains('%') {
        let address = format!("[{name}]:{port}")
            .parse::<std::net::SocketAddrV6>()
            .map_err(|_| "Некорректный IPv6-адрес с номером интерфейса")?;
        return Ok(vec![SocketAddr::V6(address)]);
    }
    bounded(token, deadline, async {
        // A system resolver call cannot be forcibly cancelled. Its permit stays
        // with the blocking closure, limiting abandoned work to two calls.
        let slots = DNS_SLOTS.get_or_init(|| Arc::new(tokio::sync::Semaphore::new(2)));
        let permit = slots
            .clone()
            .acquire_owned()
            .await
            .map_err(|_| "DNS занят")?;
        let owned_name = name.to_owned();
        tokio::task::spawn_blocking(move || {
            let _permit = permit;
            let values = (owned_name.as_str(), port)
                .to_socket_addrs()
                .map_err(|error| {
                    format!(
                        "Системный DNS не разрешил имя: {}. Это не доказывает общий сбой DNS",
                        system_reason(error)
                    )
                })?;
            let mut result = Vec::new();
            for value in values.take(32) {
                if !result.contains(&value) {
                    result.push(value);
                }
            }
            if result.is_empty() {
                Err("DNS не вернул адресов для этого имени".into())
            } else {
                Ok(result)
            }
        })
        .await
        .map_err(|_| "Системный DNS завершился с ошибкой".to_string())?
    })
    .await
}

async fn connect(
    addresses: &[SocketAddr],
    token: &CancellationToken,
    deadline: Instant,
) -> Result<TcpStream, String> {
    let mut attempts = tokio::task::JoinSet::new();
    for address in addresses.iter().copied().take(16) {
        attempts.spawn(async move { (address, TcpStream::connect(address).await) });
    }
    bounded(token, deadline, async {
        let mut errors = Vec::new();
        while let Some(result) = attempts.join_next().await {
            match result {
                Ok((_, Ok(stream))) => return Ok(stream),
                Ok((address, Err(error))) if errors.len() < 4 => {
                    errors.push(format!("{address}: {}", system_reason(error)))
                }
                _ => {}
            }
        }
        Err(format!("TCP-подключение не удалось. {}", errors.join("; ")))
    })
    .await
    // Dropping JoinSet aborts and drops all other sockets, including on cancellation.
}

trait NetworkIo: AsyncRead + AsyncWrite + Unpin + Send {}
impl<T: AsyncRead + AsyncWrite + Unpin + Send> NetworkIo for T {}
type Transport = Pin<Box<dyn NetworkIo>>;

#[derive(Default)]
struct HopResult {
    ips: Vec<String>,
    ip: String,
    dns_ms: Option<f64>,
    connect_ms: Option<f64>,
    tls_ms: Option<f64>,
    ttfb_ms: Option<f64>,
    status: u16,
    location: Option<String>,
    server: String,
    content_type: String,
    content_length: i64,
    cert_valid: bool,
    cert_subject: String,
    cert_issuer: String,
    cert_until: Option<String>,
}

async fn fetch_hop(
    url: &Url,
    token: &CancellationToken,
    deadline: Instant,
    output: &mut HopResult,
    stage: &mut String,
) -> Result<(), String> {
    let hostname = url
        .host_str()
        .ok_or("В адресе нет имени узла")?
        .trim_matches(['[', ']']);
    let port = url.port_or_known_default().ok_or("В адресе нет порта")?;
    *stage = "DNS".into();
    let start = Instant::now();
    let addresses = resolve(hostname, port, token, deadline).await?;
    output.dns_ms = Some(ms(start));
    output.ips = addresses.iter().map(|a| a.ip().to_string()).collect();
    *stage = "TCP".into();
    let start = Instant::now();
    let tcp = connect(&addresses, token, deadline).await?;
    output.connect_ms = Some(ms(start));
    output.ip = tcp
        .peer_addr()
        .map(|a| a.ip().to_string())
        .unwrap_or_default();
    let _ = tcp.set_nodelay(true);
    let mut io: Transport = if url.scheme() == "https" {
        *stage = "TLS".into();
        let start = Instant::now();
        let connector = native_tls::TlsConnector::builder()
            .min_protocol_version(Some(native_tls::Protocol::Tlsv12))
            .build()
            .map_err(|_| "Не удалось подготовить системную проверку TLS".to_string())?;
        let connector = tokio_native_tls::TlsConnector::from(connector);
        let stream = bounded(token, deadline, async {
            connector.connect(hostname, tcp).await.map_err(|error| {
                format!("TLS-рукопожатие или проверка сертификата не прошли: {}. Возможны ошибка сертификата, времени системы, фильтрация или сбой сервера; подмена не доказана",system_reason(error))
            })
        }).await?;
        output.tls_ms = Some(ms(start));
        output.cert_valid = true;
        if let Ok(Some(cert)) = stream.get_ref().peer_certificate() {
            if let Ok(der) = cert.to_der() {
                if let Ok((_, certificate)) =
                    x509_parser::certificate::X509Certificate::from_der(&der)
                {
                    output.cert_subject = certificate.subject().to_string();
                    output.cert_issuer = certificate.issuer().to_string();
                    output.cert_until = DateTime::<Utc>::from_timestamp(
                        certificate.validity().not_after.timestamp(),
                        0,
                    )
                    .map(|t| t.to_rfc3339());
                }
            }
        }
        Box::pin(stream)
    } else {
        Box::pin(tcp)
    };
    *stage = "HTTP".into();
    let mut path = url.path().to_owned();
    if path.is_empty() {
        path.push('/');
    }
    if let Some(query) = url.query() {
        path.push('?');
        path.push_str(query);
    }
    let authority = &url[url::Position::BeforeHost..url::Position::AfterPort];
    let request = format!("GET {path} HTTP/1.1\r\nHost: {authority}\r\nUser-Agent: NetWatch/4.4\r\nAccept: */*\r\nConnection: close\r\n\r\n");
    bounded(token, deadline, async {
        io.write_all(request.as_bytes())
            .await
            .map_err(|_| "Не удалось отправить HTTP-запрос".into())
    })
    .await?;
    let first_byte = Instant::now();
    let mut byte = [0u8; 1];
    bounded(token, deadline, async {
        io.read_exact(&mut byte)
            .await
            .map(|_| ())
            .map_err(|_| "Сервер закрыл соединение до HTTP-ответа".into())
    })
    .await?;
    output.ttfb_ms = Some(ms(first_byte));
    let mut bytes = vec![byte[0]];
    while !bytes.windows(4).any(|w| w == b"\r\n\r\n") {
        if bytes.len() >= HEADER_LIMIT {
            return Err("HTTP-заголовки превышают лимит 64 КБ".into());
        }
        let mut buffer = [0u8; 2048];
        let n = bounded(token, deadline, async {
            io.read(&mut buffer)
                .await
                .map_err(|_| "Ошибка чтения HTTP-заголовков".into())
        })
        .await?;
        if n == 0 {
            return Err("HTTP-заголовки оборвались".into());
        }
        bytes.extend_from_slice(&buffer[..n]);
    }
    parse_headers(&bytes, output)?;
    Ok(())
}

fn parse_headers(bytes: &[u8], output: &mut HopResult) -> Result<(), String> {
    let end = bytes
        .windows(4)
        .position(|w| w == b"\r\n\r\n")
        .ok_or("Неполные HTTP-заголовки")?;
    if end > HEADER_LIMIT {
        return Err("HTTP-заголовки превышают лимит".into());
    }
    let headers = String::from_utf8_lossy(&bytes[..end]);
    let mut lines = headers.split("\r\n");
    let mut first = lines.next().unwrap_or("").split_whitespace();
    if !first.next().unwrap_or("").starts_with("HTTP/1.") {
        return Err("Ответ не является HTTP/1.x".into());
    }
    output.status = first
        .next()
        .and_then(|s| s.parse().ok())
        .filter(|n| (200..=599).contains(n))
        .ok_or("Неожиданный код HTTP-ответа")?;
    output.content_length = -1;
    for line in lines {
        if let Some((key, value)) = line.split_once(':') {
            let value = value.trim();
            match key.to_ascii_lowercase().as_str() {
                "location" => output.location = Some(value.to_owned()),
                "server" => output.server = value.chars().take(256).collect(),
                "content-type" => output.content_type = value.chars().take(256).collect(),
                "content-length" => output.content_length = value.parse::<i64>().unwrap_or(-1),
                _ => {}
            }
        }
    }
    Ok(())
}

fn redirect(current: &Url, location: &str) -> Result<Url, String> {
    let next = current
        .join(location)
        .map_err(|_| "Сервер вернул некорректный адрес перенаправления")?;
    let next = parse_url(next.as_str())?;
    if current.scheme() == "https" && next.scheme() == "http" {
        return Err(
            "Остановлено перенаправление HTTPS → HTTP: проверка не понижает защиту соединения"
                .into(),
        );
    }
    Ok(next)
}

pub async fn check_site(url: &str, timeout_ms: u64) -> Result<Value, String> {
    Ok(site(url, timeout_ms.clamp(500, 30000), &CancellationToken::new()).await?["Basic"].clone())
}

async fn site(input: &str, timeout_ms: u64, token: &CancellationToken) -> Result<Value, String> {
    let started = Instant::now();
    let original = parse_url(input)?;
    let mut current = original.clone();
    let deadline = started + Duration::from_millis(timeout_ms);
    let mut redirects = Vec::new();
    let mut visited = vec![current.to_string()];
    let mut hop = HopResult::default();
    let mut stage = String::new();
    let mut error = String::new();
    for index in 0..=5 {
        hop = HopResult::default();
        if let Err(e) = fetch_hop(&current, token, deadline, &mut hop, &mut stage).await {
            if e == CANCELLED {
                return Err(e);
            }
            error = e;
            break;
        }
        if matches!(hop.status, 301 | 302 | 303 | 307 | 308) {
            if let Some(location) = &hop.location {
                if index == 5 {
                    error = "Превышен лимит: 5 перенаправлений".into();
                    stage = "перенаправление".into();
                    break;
                }
                match redirect(&current, location) {
                    Ok(next) => {
                        redirects.push(format!("{} → {}", hop.status, public_url(&next)));
                        if visited.contains(&next.to_string()) {
                            error = "Обнаружен цикл перенаправлений".into();
                            stage = "перенаправление".into();
                            break;
                        }
                        visited.push(next.to_string());
                        current = next;
                        continue;
                    }
                    Err(e) => {
                        error = e;
                        stage = "перенаправление".into();
                        break;
                    }
                }
            }
        }
        if hop.status >= 500 {
            error = format!(
                "Сервер ответил HTTP {}. Соединение доступно; ошибка на уровне сервиса",
                hop.status
            );
        }
        break;
    }
    let ok = error.is_empty() && (200..500).contains(&hop.status);
    let cert_problem = if current.scheme() != "https" {
        "HTTPS не использован; сертификат не проверялся"
    } else if hop.cert_valid {
        ""
    } else {
        "TLS не завершён: доверие сертификату не подтверждено"
    };
    let details = "Прямое соединение без системного HTTP/SOCKS-прокси; TUN-маршрут ОС сохраняется. Этапы DNS/TCP/TLS/TTFB относятся к последнему узлу перенаправления, Total — ко всей проверке. TTFB: от отправки запроса до первого байта. Читаются только заголовки (до 64 КБ); тело и загрузка страницы не проверяются. TLS проверяет имя и системное доверие, версия и шифр здесь не извлекаются. Параметры URL исключены из результата.";
    Ok(json!({
        "Basic": {"Url":public_url(&original), "Host":original.host_str().unwrap_or(""), "Ok":ok,
            "Stage":if ok {""} else {stage.as_str()}, "Error":error, "Status":hop.status,
            "DnsMs":hop.dns_ms,"ConnectMs":hop.connect_ms,"TlsMs":hop.tls_ms,"TtfbMs":hop.ttfb_ms,
            "TotalMs":ms(started),"Ip":hop.ip,"At":Utc::now().to_rfc3339()},
        "AllIps":hop.ips,"TlsProtocol":if hop.cert_valid {"TLS"} else {""},"TlsCipher":"",
        "CertSubject":hop.cert_subject,"CertIssuer":hop.cert_issuer,"CertUntil":hop.cert_until,
        "CertValid":hop.cert_valid,"CertProblem":cert_problem,"Redirects":redirects,
        "Server":hop.server,"ContentType":hop.content_type,"ContentLength":hop.content_length,
        "FinalUrl":public_url(&current),"Details":details,"Cancelled":false
    }))
}

fn address_host(address: SocketAddr) -> String {
    match address {
        SocketAddr::V6(ip) if ip.scope_id() != 0 => format!("{}%{}", ip.ip(), ip.scope_id()),
        _ => address.ip().to_string(),
    }
}

fn trace_ip(token: &str) -> Option<IpAddr> {
    let token = token.trim_matches(['[', ']']);
    token.split('%').next()?.parse().ok()
}

fn trace_rtt(text: &str) -> Option<f64> {
    let value = text.trim_start_matches('<').parse::<f64>().ok()?;
    Some(if text.starts_with('<') {
        value / 2.0
    } else {
        value
    })
}

fn windows_trace_reply(line: &str, fields: &[&str]) -> (Option<IpAddr>, Option<f64>) {
    static RX: OnceLock<regex::Regex> = OnceLock::new();
    let rx = RX.get_or_init(|| regex::Regex::new(r"(?i)(<?\d+(?:\.\d+)?)\s*(?:ms|мс)").unwrap());
    let ip = fields.iter().rev().find_map(|s| trace_ip(s));
    let rtts: Vec<f64> = rx
        .captures_iter(line)
        .filter_map(|m| trace_rtt(&m[1]))
        .collect();
    (ip, mean(&rtts))
}

struct TraceResponse {
    ip: IpAddr,
    ms: f64,
    error: Option<String>,
}

fn linux_trace_reply(
    fields: &[&str],
    target: IpAddr,
) -> (Option<IpAddr>, Option<f64>, bool, Option<String>) {
    // traceroute prints the address once, then repeats RTTs for that address.
    // Follow address changes on ECMP routes so the displayed RTT stays attached
    // to the displayed host. !H, !N, !X and other !codes mark ICMP errors.
    let mut address = None;
    let mut responses = Vec::new();
    let mut fields = fields.iter().skip(1).copied().peekable();
    while let Some(field) = fields.next() {
        if let Some(ip) = trace_ip(field) {
            address = Some(ip);
        } else if let Some(ms) = trace_rtt(field).filter(|_| fields.peek() == Some(&"ms")) {
            fields.next();
            let error = fields
                .next_if(|annotation| annotation.starts_with('!'))
                .map(|value| value.chars().take(12).collect::<String>());
            if let Some(ip) = address {
                responses.push(TraceResponse { ip, ms, error });
            }
        }
    }
    let Some(reply) = responses
        .iter()
        .find(|response| response.ip == target && response.error.is_none())
        .or_else(|| responses.first())
    else {
        return (None, None, false, None);
    };
    let reached = reply.ip == target && reply.error.is_none();
    let rtts: Vec<f64> = responses
        .iter()
        .filter(|response| response.ip == reply.ip && response.error == reply.error)
        .map(|response| response.ms)
        .collect();
    (Some(reply.ip), mean(&rtts), reached, reply.error.clone())
}

fn trace_nodes(text: &str, target: IpAddr, linux: bool) -> Vec<Value> {
    let mut nodes = Vec::new();
    for line in text.lines() {
        let fields: Vec<&str> = line.split_whitespace().collect();
        let Some(hop) = fields
            .first()
            .and_then(|s| s.parse::<u32>().ok())
            .filter(|n| (1..=30).contains(n))
        else {
            continue;
        };
        let (ip, rtt, reached, marker) = if linux {
            linux_trace_reply(&fields, target)
        } else {
            let (ip, rtt) = windows_trace_reply(line, &fields);
            (ip, rtt, ip == Some(target), None)
        };
        let note = if let Some(marker) = marker {
            format!("ICMP-ответ с ошибкой {marker}; достижение цели не подтверждено")
        } else if reached && linux {
            "Получен ответ на трассировочную UDP-пробу к цели".into()
        } else if reached {
            "Адрес назначения ответил на ICMP".into()
        } else if ip.is_some() {
            "Ответ на истечение TTL; принадлежность узла и потери транзитного трафика не определяются".into()
        } else {
            "Нет ICMP-ответа: узел может фильтровать или ограничивать ответы. Это не доказывает обрыв".into()
        };
        nodes.push(json!({"Hop":hop,"Ip":ip.map(|i|i.to_string()).unwrap_or_else(||"не ответил".into()),
            "Rtt":rtt,"Responds":ip.is_some(),"Role":if reached {"цель"} else {"промежуточный узел"},
            "Note":note}));
        if reached {
            break;
        }
    }
    nodes
}

fn trace_args(target: SocketAddr, max_hops: u32) -> Vec<String> {
    let family = if target.is_ipv6() { "-6" } else { "-4" };
    if cfg!(windows) {
        vec![
            family.into(),
            "-d".into(),
            "-h".into(),
            max_hops.to_string(),
            "-w".into(),
            "800".into(),
            address_host(target),
        ]
    } else {
        vec![
            family.into(),
            "-n".into(),
            "-m".into(),
            max_hops.to_string(),
            "-q".into(),
            "3".into(),
            "-N".into(),
            "1".into(),
            "-w".into(),
            "0.8".into(),
            address_host(target),
        ]
    }
}

async fn trace(
    input: &str,
    max_hops: u32,
    token: &CancellationToken,
    id: &str,
) -> Result<Value, String> {
    let name = host(input)?;
    let addresses = resolve(&name, 0, token, Instant::now() + Duration::from_secs(4)).await?;
    let address = addresses[0];
    progress(id, json!({"fraction":0.0,"total":max_hops,"sent":0}));
    let args = trace_args(address, max_hops);
    let output = bounded(
        token,
        Instant::now() + Duration::from_millis(u64::from(max_hops) * 2400 + 3000),
        crate::probes::network_command(crate::probes::NetworkCommand::Trace, &args),
    )
    .await?;
    if !output.status.success() && cfg!(target_os = "linux") {
        return Err(crate::probes::command_failure("traceroute", &output));
    }
    let text = crate::probes::console_text(&output.stdout);
    let nodes = trace_nodes(&text, address.ip(), cfg!(target_os = "linux"));
    if nodes.is_empty() {
        return Err("Трассировка не вернула распознаваемых узлов".into());
    }
    progress(
        id,
        json!({"fraction":1.0,"sent":nodes.len(),"total":max_hops}),
    );
    Ok(Value::Array(nodes))
}

fn mean(values: &[f64]) -> Option<f64> {
    if values.is_empty() {
        None
    } else {
        Some(round(values.iter().sum::<f64>() / values.len() as f64))
    }
}

fn metrics(samples: &[Option<f64>]) -> Value {
    let values: Vec<f64> = samples.iter().flatten().copied().collect();
    let mut sorted = values.clone();
    sorted.sort_by(f64::total_cmp);
    let differences: Vec<f64> = samples
        .windows(2)
        .filter_map(|p| Some((p[1]? - p[0]?).abs()))
        .collect();
    let p95 = if sorted.is_empty() {
        0.0
    } else {
        sorted[((sorted.len() as f64 * 0.95).ceil() as usize).saturating_sub(1)]
    };
    json!({"Sent":samples.len(),"Received":values.len(),"Min":sorted.first().copied().unwrap_or(0.0),
        "Max":sorted.last().copied().unwrap_or(0.0),"Avg":mean(&values).unwrap_or(0.0),"P95":p95,
        "Jitter":mean(&differences).unwrap_or(0.0),"JitterKnown":!differences.is_empty(),
        "LossPct":if samples.is_empty(){0.0}else{round((samples.len()-values.len()) as f64*100.0/samples.len() as f64)},
        "Samples":samples})
}

async fn https_latency(
    url: &Url,
    token: &CancellationToken,
    deadline: Instant,
) -> Result<f64, String> {
    let start = Instant::now();
    let mut hop = HopResult::default();
    fetch_hop(url, token, deadline, &mut hop, &mut String::new()).await?;
    if hop.status >= 500 || hop.status == 407 {
        return Err("Контрольный сервис вернул ошибку".into());
    }
    Ok(ms(start))
}

async fn stability(
    input: &str,
    count: usize,
    icmp: bool,
    token: &CancellationToken,
    id: &str,
) -> Result<Value, String> {
    let name = host(input)?;
    enum Target {
        Icmp(String),
        Https(Url),
    }
    let target = if icmp {
        let address = resolve(&name, 0, token, Instant::now() + Duration::from_secs(4)).await?[0];
        Target::Icmp(address_host(address))
    } else {
        let authority = if name.parse::<std::net::Ipv6Addr>().is_ok() {
            format!("[{name}]")
        } else {
            name.clone()
        };
        Target::Https(parse_url(&format!("https://{authority}/"))?)
    };
    let total_deadline = Instant::now() + Duration::from_secs(180);
    let mut samples = Vec::new();
    let mut failures = Vec::new();
    let mut probe_errors = 0;
    for index in 0..count {
        if token.is_cancelled() || Instant::now() >= total_deadline {
            break;
        }
        let probe_deadline = total_deadline.min(Instant::now() + Duration::from_millis(2200));
        let result = match &target {
            Target::Icmp(ip) => bounded(token, probe_deadline, crate::probes::ping(ip, 1200)).await,
            Target::Https(url) => https_latency(url, token, probe_deadline).await.map(Some),
        };
        if token.is_cancelled() {
            break;
        }
        if let Err(reason) = &result {
            probe_errors += 1;
            if failures.len() < 3 && !failures.contains(reason) {
                failures.push(reason.clone());
            }
        }
        samples.push(result.ok().flatten());
        progress(
            id,
            json!({"fraction":(index+1) as f64/count as f64,"sent":index+1,"total":count,"ms":samples.last().copied().flatten()}),
        );
        tokio::select! { _ = token.cancelled() => break, _ = tokio::time::sleep(Duration::from_millis(120)) => {} }
    }
    let mut result = metrics(&samples);
    let received = result["Received"].as_u64().unwrap_or(0);
    let loss = result["LossPct"].as_f64().unwrap_or(0.0);
    let jitter = result["Jitter"].as_f64().unwrap_or(0.0);
    let avg = result["Avg"].as_f64().unwrap_or(0.0);
    let (verdict, advice): (String, String) = if token.is_cancelled() {
        (
            "ПРОВЕРКА ОТМЕНЕНА".into(),
            "Показаны только завершённые попытки.".into(),
        )
    } else if icmp && probe_errors > 0 && probe_errors == samples.len() {
        (
            "НЕ УДАЛОСЬ ВЫПОЛНИТЬ ICMP-ПРОВЕРКУ".into(),
            "Подробности системного инструмента указаны ниже.".into(),
        )
    } else if received == 0 {
        ("ЦЕЛЬ НЕ ОТВЕТИЛА".into(), if icmp {"Нет ICMP-ответов от выбранной цели. ICMP может быть запрещён; это не доказывает отсутствие интернета."} else {"Проверки HTTPS выбранной цели не прошли. Проверь другой узел: ошибка может относиться к цели, сертификату или маршруту."}.into())
    } else if loss > 0.0 {
        (format!("ЕСТЬ СБОИ: {loss}% проверок"), "Это доля неудачных проверок выбранной цели, а не доказанная потеря транзитных пакетов или вина провайдера.".into())
    } else if jitter > 50.0 || avg > 300.0 {
        ("ОТКЛИК НЕРОВНЫЙ ИЛИ ВЫСОКИЙ".into(), "Сравни с другой целью и с обычным откликом этого соединения. Задержка HTTPS включает установление нового соединения.".into())
    } else {
        ("СТАБИЛЬНО В ЭТОЙ ПРОВЕРКЕ".into(), "Все завершённые попытки успешны. Короткий тест одной цели не гарантирует дальнейшую стабильность.".into())
    };
    result["Target"] = json!(name);
    result["Method"] = json!(if icmp {
        "ICMP, один разрешённый адрес"
    } else {
        "HTTPS напрямую: DNS + TCP + проверенный TLS + первый ответ"
    });
    result["Verdict"] = json!(verdict);
    result["Advice"] = json!(advice);
    result["Cancelled"] = json!(token.is_cancelled());
    result["FailureReasons"] = json!(failures);
    result["Details"] = json!(format!("Завершено {} из {} попыток. Предел 180 секунд. Пропуски сохранены на графике. P95 — ближайший верхний ранг; джиттер — средняя разница только соседних успешных попыток. {} {}", samples.len(), count,
        if result["JitterKnown"].as_bool() == Some(true) {""} else {"Данных для джиттера недостаточно; числовой ноль не является измерением."},
        if failures.is_empty(){String::new()}else{format!("Причины сбоев: {}",failures.join("; "))}));
    Ok(result)
}

async fn speed(seconds: u64, token: &CancellationToken, id: &str) -> Result<Value, String> {
    // Shared by automatic and manual tests, including their idle-latency phase.
    let _speed_permit = speed_permit()?;
    let latency_url = parse_url("https://one.one.one.one/cdn-cgi/trace")?;
    let mut idle = Vec::new();
    for _ in 0..3 {
        if token.is_cancelled() {
            break;
        }
        if let Ok(value) = https_latency(
            &latency_url,
            token,
            Instant::now() + Duration::from_millis(1200),
        )
        .await
        {
            idle.push(value);
        }
    }
    let started = Instant::now();
    let deadline = started + Duration::from_secs(seconds);
    let load_stop = token.child_token();
    let worker_stop = load_stop.clone();
    let transfer_ready = Arc::new(tokio::sync::Notify::new());
    let worker_ready = transfer_ready.clone();
    let latency_task = tokio::spawn(async move {
        let mut loaded = Vec::new();
        tokio::select! {
            biased;
            _ = worker_stop.cancelled() => return loaded,
            _ = worker_ready.notified() => {}
        }
        while !worker_stop.is_cancelled() {
            if let Ok(value) = https_latency(
                &latency_url,
                &worker_stop,
                Instant::now() + Duration::from_millis(1500),
            )
            .await
            {
                loaded.push(value);
            }
            tokio::select! { _ = worker_stop.cancelled() => break, _ = tokio::time::sleep(Duration::from_millis(250)) => {} }
        }
        loaded
    });
    let mut total = 0u64;
    let mut samples = Vec::new();
    let mut error = String::new();
    let mut transfer_start = None;
    let download = async {
        let client = reqwest::Client::builder()
            .no_proxy()
            .redirect(reqwest::redirect::Policy::none())
            .connect_timeout(Duration::from_secs(3))
            .timeout(Duration::from_secs(seconds))
            .user_agent("NetWatch/4.4")
            .build()
            .map_err(|_| "Не удалось подготовить загрузку".to_string())?;
        let mut response = client
            .get(format!(
                "https://speed.cloudflare.com/__down?bytes={SPEED_CAP}"
            ))
            .send()
            .await
            .map_err(|_| "Контрольный сервер загрузки недоступен".to_string())?;
        if !response.status().is_success() {
            return Err(format!(
                "Контрольный сервер вернул HTTP {}",
                response.status().as_u16()
            ));
        }
        let stream_start = Instant::now();
        transfer_start = Some(stream_start);
        transfer_ready.notify_one();
        let mut previous = stream_start;
        let mut previous_bytes = 0u64;
        while total < SPEED_CAP {
            let Some(chunk) = response
                .chunk()
                .await
                .map_err(|_| "Чтение потока завершилось ошибкой".to_string())?
            else {
                break;
            };
            total += (chunk.len() as u64).min(SPEED_CAP - total);
            let interval = previous.elapsed().as_secs_f64();
            if interval >= 0.25 {
                let mbps = round((total - previous_bytes) as f64 * 8.0 / interval / 1e6);
                samples.push(mbps);
                progress(
                    id,
                    json!({"fraction":(started.elapsed().as_secs_f64()/seconds as f64).max(total as f64/SPEED_CAP as f64).min(1.0),"mbps":mbps,"bytes":total}),
                );
                previous = Instant::now();
                previous_bytes = total;
            }
        }
        Ok(())
    };
    if let Err(e) = bounded(token, deadline, download).await {
        if e != TIMEOUT && e != CANCELLED {
            error = e;
        }
    }
    let duration = transfer_start
        .map(|s: Instant| s.elapsed().as_secs_f64())
        .unwrap_or(0.0);
    load_stop.cancel();
    // Cancellation drops the in-flight socket; await the worker before returning the result.
    let loaded = latency_task.await.unwrap_or_default();
    let idle_latency = mean(&idle);
    let loaded_latency = mean(&loaded);
    let bloat = idle_latency.zip(loaded_latency).map(|(i, l)| round(l - i));
    let mbps = if duration > 0.0 {
        round(total as f64 * 8.0 / duration / 1e6)
    } else {
        0.0
    };
    if samples.is_empty() && total > 0 {
        samples.push(mbps);
    }
    let cancelled = token.is_cancelled();
    let verdict = if cancelled {
        "ЗАМЕР ОТМЕНЁН — показана завершённая часть".into()
    } else if total == 0 {
        if error.is_empty() {
            "Загрузка не началась за отведённое время".into()
        } else {
            error.clone()
        }
    } else if !error.is_empty() {
        format!("Загрузка прервалась: {error}. Скорость рассчитана по полученной части")
    } else if let Some(delta) = bloat {
        if delta > 100.0 {
            format!("Под нагрузкой отклик вырос на {delta} мс. Возможна очередь пакетов; причина не локализована")
        } else {
            "В этой короткой проверке значительного роста отклика не измерено".into()
        }
    } else {
        "Скорость измерена; данных для оценки задержки под нагрузкой недостаточно".into()
    };
    Ok(
        json!({"Mbps":mbps,"IdleLatency":idle_latency,"LoadedLatency":loaded_latency,"Bufferbloat":bloat,
        "Bytes":total,"Seconds":round(duration),"Samples":samples,"Verdict":verdict,"Cancelled":cancelled,
        "Details":format!("Один HTTPS-поток Cloudflare, напрямую без системного прокси. Общий предел загрузки {seconds} с, максимум 25 МиБ; перед загрузкой до 3,6 с на исходный отклик. Это короткая оценка скачивания, не тарифная скорость и не тест отдачи. TLS проверяется. Скорость: байты тела / время потока; DNS/TCP/TLS до тела исключены. Проб задержки до/при загрузке: {}/{}. {}", idle.len(), loaded.len(), if total>=SPEED_CAP {"Достигнут лимит 25 МиБ."} else {""})}),
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn concurrent_speed_test_declines_before_any_network_work() {
        let permit = speed_permit().unwrap();
        let started = Instant::now();
        let result =
            execute(&json!({"action":"speed","seconds":3,"id":"speed-busy-fixture"})).await;
        assert!(result.unwrap_err().contains("уже выполняется"));
        assert!(started.elapsed() < Duration::from_millis(500));
        drop(permit);
        assert!(speed_permit().is_ok());
    }

    #[tokio::test]
    async fn cancellation_before_registration_is_consumed_once() {
        let id = "cancel-before-register-test";
        assert_eq!(cancel(Some(id)).unwrap()["Pending"], true);
        let request = json!({"action":"site","url":"http://127.0.0.1:1/","id":id});
        assert_eq!(execute(&request).await.unwrap_err(), CANCELLED);
        assert!(!tokens().lock().unwrap().active.contains_key(id));
        assert!(!tokens().lock().unwrap().pending_cancel.contains_key(id));
        // A later operation is allowed to reuse the consumed id.
        assert_ne!(
            execute(&json!({"action":"unknown","id":id}))
                .await
                .unwrap_err(),
            CANCELLED
        );
    }

    #[test]
    fn pending_cancellation_expiry_is_bounded() {
        let mut jobs = Jobs::default();
        jobs.pending_cancel
            .insert("old".into(), Instant::now() - Duration::from_secs(31));
        jobs.pending_cancel.insert("fresh".into(), Instant::now());
        prune_cancels(&mut jobs);
        assert_eq!(jobs.pending_cancel.len(), 1);
        assert!(jobs.pending_cancel.contains_key("fresh"));
    }

    #[test]
    fn preserves_failures_and_does_not_bridge_jitter_gaps() {
        let value = metrics(&[Some(20.0), None, Some(40.0)]);
        assert_eq!(value["Sent"], 3);
        assert_eq!(value["Received"], 2);
        assert_eq!(value["Samples"][1], Value::Null);
        assert_eq!(value["JitterKnown"], false);
        assert_eq!(value["P95"], 40.0);
        assert_eq!(value["LossPct"], 33.33);
    }
    #[test]
    fn nearest_rank_p95_and_adjacent_jitter() {
        let samples: Vec<_> = (1..=20).map(|v| Some(v as f64)).collect();
        let value = metrics(&samples);
        assert_eq!(value["P95"], 19.0);
        assert_eq!(value["Jitter"], 1.0);
        assert_eq!(mean(&[]), None);
    }
    #[test]
    fn url_secrets_and_unsafe_redirects_never_reach_results() {
        assert!(parse_url("https://alice:secret@example.com/").is_err());
        assert!(parse_url("file:///etc/passwd").is_err());
        let url = parse_url("https://example.com/a?token=SECRET#fragment").unwrap();
        assert_eq!(public_url(&url), "https://example.com/a");
        assert!(redirect(&url, "http://example.com/").is_err());
        assert!(redirect(&url, "https://bob:secret@example.com/").is_err());
        assert!(host("-n 500 example.com").is_err());
        assert_eq!(host("::1").unwrap(), "::1");
        let safe = request_summary(
            &json!({"action":"site","url":"example.com/a?token=SECRET#fragment","UnknownKey":"SECRET"}),
        );
        assert!(!safe.to_string().contains("SECRET"));
        assert!(
            !request_summary(&json!({"url":"https://user:SECRET@example.com"}))
                .to_string()
                .contains("SECRET")
        );
    }
    #[tokio::test]
    async fn icmp_resolution_keeps_ipv6_scope() {
        let host = host("fe80::1%12").unwrap();
        let socket = resolve(&host, 0, &CancellationToken::new(), Instant::now())
            .await
            .unwrap()[0];
        assert_eq!(address_host(socket), host);
    }
    #[test]
    fn trace_does_not_blame_unanswered_hop() {
        let nodes = trace_nodes("  1    <1 ms   <1 ms   <1 ms  192.168.1.1\r\n  2     *        *        *     Request timed out.\r\n  3    20 ms   21 ms   22 ms  1.1.1.1", "1.1.1.1".parse().unwrap(), false);
        assert_eq!(nodes.len(), 3);
        assert_eq!(nodes[1]["Responds"], false);
        assert_eq!(nodes[1]["Rtt"], Value::Null);
        assert_eq!(nodes[2]["Role"], "цель");
    }
    #[test]
    fn linux_trace_keeps_decimal_rtt_and_detects_icmp_errors() {
        let trace = "traceroute to ::1 (::1), 5 hops max\n 1  fe80::1%eth0  2.150 ms  fe80::2%eth0  20.813 ms  *\n 2  * * *\n 3  ::1  0.036 ms !H  0.041 ms !H";
        let nodes = trace_nodes(trace, "::1".parse().unwrap(), true);
        assert_eq!(nodes.len(), 3);
        assert_eq!(nodes[0]["Ip"], "fe80::1");
        assert_eq!(nodes[0]["Rtt"], 2.15);
        assert_eq!(nodes[1]["Responds"], false);
        assert_ne!(nodes[2]["Role"], "цель");
        assert!(nodes[2]["Note"].as_str().unwrap().contains("!H"));
        let reached = trace_nodes(" 1  ::1  0.035 ms  0.045 ms", "::1".parse().unwrap(), true);
        assert_eq!(reached[0]["Role"], "цель");
        assert_eq!(reached[0]["Rtt"], 0.04);
    }
    #[tokio::test]
    async fn site_uses_real_http_timing_and_redacts_query() {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let address = listener.local_addr().unwrap();
        let server = tokio::spawn(async move {
            let (mut stream, _) = listener.accept().await.unwrap();
            let mut request = vec![0; 4096];
            let n = stream.read(&mut request).await.unwrap();
            assert!(String::from_utf8_lossy(&request[..n]).contains("?token=SECRET"));
            tokio::time::sleep(Duration::from_millis(45)).await;
            stream
                .write_all(b"HTTP/1.1 200 OK\r\nContent-Length: 0\r\nServer: local-fixture\r\n\r\n")
                .await
                .unwrap();
        });
        let result = site(
            &format!("http://{address}/?token=SECRET"),
            1000,
            &CancellationToken::new(),
        )
        .await
        .unwrap();
        assert_eq!(result["Basic"]["Ok"], true);
        assert_eq!(result["CertValid"], false);
        assert!(result["Basic"]["TtfbMs"].as_f64().unwrap() >= 35.0);
        assert!(!result.to_string().contains("SECRET"));
        server.await.unwrap();
    }
    #[tokio::test]
    async fn stalled_http_is_bounded_and_cancel_drops_socket() {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let address = listener.local_addr().unwrap();
        let server = tokio::spawn(async move {
            let (mut stream, _) = listener.accept().await.unwrap();
            let mut bytes = [0; 4096];
            let _ = stream.read(&mut bytes).await;
            stream.read(&mut bytes).await.unwrap()
        });
        let token = CancellationToken::new();
        let killer = token.clone();
        tokio::spawn(async move {
            tokio::time::sleep(Duration::from_millis(50)).await;
            killer.cancel();
        });
        let start = Instant::now();
        assert_eq!(
            site(&format!("http://{address}/"), 1000, &token)
                .await
                .unwrap_err(),
            CANCELLED
        );
        assert!(start.elapsed() < Duration::from_millis(500));
        assert_eq!(
            tokio::time::timeout(Duration::from_secs(1), server)
                .await
                .unwrap()
                .unwrap(),
            0
        );
    }
    #[tokio::test]
    async fn redirect_loop_has_one_global_deadline() {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let address = listener.local_addr().unwrap();
        let server = tokio::spawn(async move {
            let (mut stream, _) = listener.accept().await.unwrap();
            let mut bytes = [0; 4096];
            let _ = stream.read(&mut bytes).await;
            stream
                .write_all(b"HTTP/1.1 302 Found\r\nLocation: /\r\nContent-Length: 0\r\n\r\n")
                .await
                .unwrap();
        });
        let result = site(
            &format!("http://{address}/"),
            1000,
            &CancellationToken::new(),
        )
        .await
        .unwrap();
        assert_eq!(result["Basic"]["Ok"], false);
        assert_eq!(result["Basic"]["Stage"], "перенаправление");
        server.await.unwrap();
    }
}

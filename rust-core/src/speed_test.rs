//! Bounded, opt-in manual throughput test. The background download stays separate.
//! Public compatibility endpoints follow the open-source cloudflare/speedtest
//! protocol. No account API credentials, telemetry or result submission are used.
use super::{bounded, mean, progress, round, speed_permit, CANCELLED, TIMEOUT};
use serde_json::{json, Value};
use std::{
    io,
    pin::Pin,
    sync::{
        atomic::{AtomicU64, Ordering},
        Arc, Mutex,
    },
    task::{Context, Poll},
    time::Duration,
};
use tokio::{
    io::{AsyncRead, ReadBuf},
    task::JoinSet,
    time::Instant,
};
use tokio_util::{io::ReaderStream, sync::CancellationToken};
use url::Url;

const MIB: u64 = 1024 * 1024;
const MAX_CONNECTIONS: usize = 4;
const INITIAL_CHUNK: u64 = 256 * 1024;
const MIN_CHUNK: u64 = 64 * 1024;
const MAX_CHUNK: u64 = 32 * MIB;
const SERVER: &str = "Cloudflare · speed.cloudflare.com";
const METHOD: &str = "HTTPS / HTTP/1.1 · до 4 параллельных соединений · напрямую";

#[derive(Clone)]
struct Options {
    ipv6_only: bool,
    duration: Duration,
    download_limit: u64,
    upload_limit: u64,
    download: Url,
    upload: Url,
    idle_attempts: usize,
    latency_timeout: Duration,
    interval: Duration,
    initial_chunk: u64,
    min_chunk: u64,
    max_chunk: u64,
}
impl Options {
    fn public(seconds: u64) -> Self {
        Self {
            ipv6_only: false,
            duration: Duration::from_secs(seconds),
            download_limit: 256 * MIB,
            upload_limit: 128 * MIB,
            download: Url::parse("https://speed.cloudflare.com/__down").unwrap(),
            upload: Url::parse("https://speed.cloudflare.com/__up").unwrap(),
            idle_attempts: 5,
            latency_timeout: Duration::from_millis(1200),
            interval: Duration::from_millis(250),
            initial_chunk: INITIAL_CHUNK,
            min_chunk: MIN_CHUNK,
            max_chunk: MAX_CHUNK,
        }
    }

    fn from_request(request: &Value) -> Self {
        let mut options = if request["extended"] == true {
            Self {
                download_limit: 1536 * MIB,
                upload_limit: 768 * MIB,
                ..Self::public(45)
            }
        } else {
            Self::public(super::number(request, "seconds", 12, 3, 20))
        };
        options.ipv6_only = request["ipv6_only"] == true;
        options
    }
}

#[derive(Clone, Debug)]
struct Failure {
    status: &'static str,
    message: String,
}
impl Failure {
    fn transport(message: &str) -> Self {
        Self {
            status: "transfer_error",
            message: message.into(),
        }
    }
    fn status(code: u16) -> Self {
        let (status, reason) = match code {
            401 | 403 => (
                "authorization_required",
                "Сервис отклонил доступ; автоматического обхода или повторного запроса нет",
            ),
            429 => (
                "rate_limited",
                "Сервис ограничил запросы; повторите замер позже",
            ),
            _ => ("http_error", "Сервис измерения вернул ошибку"),
        };
        Self {
            status,
            message: format!("{reason} (HTTP {code})"),
        }
    }
    fn from_bound(error: String) -> Self {
        match error.as_str() {
            CANCELLED => Self {
                status: "cancelled",
                message: error,
            },
            TIMEOUT => Self {
                status: "timeout",
                message: error,
            },
            _ => Self::transport(&error),
        }
    }
}

#[derive(Default)]
struct Shared {
    bytes: AtomicU64,
    attempted: AtomicU64,
    reserved: AtomicU64,
    chunk_size: AtomicU64,
    requests: AtomicU64,
    first_data: Mutex<Option<Instant>>,
    last_confirmation: Mutex<Option<Instant>>,
}
impl Shared {
    fn reserve(&self, desired: u64, limit: u64) -> u64 {
        let mut previous = self.reserved.load(Ordering::Relaxed);
        loop {
            let size = desired.min(limit.saturating_sub(previous));
            if size == 0 {
                return 0;
            }
            match self.reserved.compare_exchange_weak(
                previous,
                previous + size,
                Ordering::AcqRel,
                Ordering::Relaxed,
            ) {
                Ok(_) => return size,
                Err(current) => previous = current,
            }
        }
    }
    fn began(&self) {
        self.first_data
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .get_or_insert_with(Instant::now);
    }
    fn elapsed(&self) -> f64 {
        self.first_data
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .map_or(0.0, |time| time.elapsed().as_secs_f64())
    }
    fn confirmed_elapsed(&self) -> f64 {
        let first = *self.first_data.lock().unwrap_or_else(|e| e.into_inner());
        let last = *self
            .last_confirmation
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        first.zip(last).map_or(0.0, |(first, last)| {
            last.saturating_duration_since(first).as_secs_f64()
        })
    }
}

// Bytes pulled into the HTTP transport are an attempt, not proof of receipt.
// Upload throughput only credits a complete 200 response after the full body.
struct UploadBody {
    remaining: u64,
    provided: Arc<AtomicU64>,
    shared: Arc<Shared>,
    state: u64,
}
impl AsyncRead for UploadBody {
    fn poll_read(
        mut self: Pin<&mut Self>,
        _: &mut Context<'_>,
        output: &mut ReadBuf<'_>,
    ) -> Poll<io::Result<()>> {
        let count = self.remaining.min(output.remaining() as u64).min(64 * 1024) as usize;
        if count == 0 {
            return Poll::Ready(Ok(()));
        }
        let mut buffer = [0u8; 64 * 1024];
        for value in &mut buffer[..count] {
            self.state ^= self.state << 13;
            self.state ^= self.state >> 7;
            self.state ^= self.state << 17;
            *value = self.state as u8;
        }
        output.put_slice(&buffer[..count]);
        self.remaining -= count as u64;
        self.shared.began();
        self.provided.fetch_add(count as u64, Ordering::Relaxed);
        self.shared
            .attempted
            .fetch_add(count as u64, Ordering::Relaxed);
        Poll::Ready(Ok(()))
    }
}

pub(super) fn client_builder(ipv6_only: bool) -> reqwest::ClientBuilder {
    let builder = reqwest::Client::builder()
        .no_proxy()
        .redirect(reqwest::redirect::Policy::none())
        .connect_timeout(Duration::from_secs(3))
        .user_agent(concat!("NetWatch/", env!("CARGO_PKG_VERSION")));
    if ipv6_only {
        crate::probes::ipv6_http_builder(builder)
    } else {
        builder
    }
}

fn client(ipv6_only: bool) -> Result<reqwest::Client, String> {
    client_builder(ipv6_only)
        .http1_only()
        .pool_max_idle_per_host(MAX_CONNECTIONS)
        .build()
        .map_err(|_| "Не удалось подготовить HTTP-клиент замера".into())
}
fn endpoint(base: &Url, bytes: u64) -> Url {
    let mut url = base.clone();
    url.query_pairs_mut()
        .clear()
        .append_pair("bytes", &bytes.to_string());
    url
}

async fn latency(
    client: &reqwest::Client,
    url: &Url,
    token: &CancellationToken,
    deadline: Instant,
) -> Result<f64, Failure> {
    let start = Instant::now();
    let result = bounded(token, deadline, async {
        let response = client
            .get(endpoint(url, 0))
            .header("Cache-Control", "no-store")
            .header("Accept-Encoding", "identity")
            .send()
            .await
            .map_err(|_| "Проверка отклика сервиса недоступна".to_string())?;
        if response.status().as_u16() != 200 {
            return Ok(Err(Failure::status(response.status().as_u16())));
        }
        if response.content_length().is_some_and(|size| size != 0) {
            return Ok(Err(Failure::transport(
                "Сервис вернул данные вместо нулевого измерения отклика",
            )));
        }
        let mut response = response;
        if response
            .chunk()
            .await
            .map_err(|_| "Не завершён ответ измерения отклика".to_string())?
            .is_some_and(|chunk| !chunk.is_empty())
        {
            return Ok(Err(Failure::transport(
                "Некорректный ответ измерения отклика",
            )));
        }
        Ok(Ok(round(start.elapsed().as_secs_f64() * 1000.0)))
    })
    .await;
    result.map_err(Failure::from_bound)?
}

async fn transfer(
    client: &reqwest::Client,
    options: &Options,
    upload: bool,
    bytes: u64,
    shared: &Arc<Shared>,
    token: &CancellationToken,
    deadline: Instant,
) -> Result<(), Failure> {
    let provided = Arc::new(AtomicU64::new(0));
    let outcome = bounded(token, deadline, async {
        let request = if upload {
            let reader = UploadBody {
                remaining: bytes,
                provided: provided.clone(),
                shared: shared.clone(),
                state: 0x9e3779b97f4a7c15,
            };
            client
                .post(endpoint(&options.upload, bytes))
                .header("Content-Type", "application/octet-stream")
                .header("Content-Length", bytes)
                .body(reqwest::Body::wrap_stream(ReaderStream::with_capacity(
                    reader,
                    64 * 1024,
                )))
        } else {
            client.get(endpoint(&options.download, bytes))
        };
        let mut response = request
            .header("Cache-Control", "no-store")
            .header("Accept-Encoding", "identity")
            .send()
            .await
            .map_err(|_| "Сбой соединения с сервисом измерения".to_string())?;
        if response.status().as_u16() != 200 {
            return Ok(Err(Failure::status(response.status().as_u16())));
        }
        if !upload && response.content_length().is_some_and(|size| size != bytes) {
            return Ok(Err(Failure::transport(
                "Размер ответа сервиса не совпал с запрошенным",
            )));
        }
        let mut received = 0u64;
        while let Some(chunk) = response
            .chunk()
            .await
            .map_err(|_| "Поток измерения прерван".to_string())?
        {
            received += chunk.len() as u64;
            if upload {
                if received > 64 * 1024 {
                    return Ok(Err(Failure::transport("Некорректный ответ сервера отдачи")));
                }
            } else {
                if received > bytes {
                    return Ok(Err(Failure::transport(
                        "Сервис превысил запрошенный размер ответа",
                    )));
                }
                shared.began();
                shared
                    .bytes
                    .fetch_add(chunk.len() as u64, Ordering::Relaxed);
            }
        }
        if upload {
            if provided.load(Ordering::Relaxed) != bytes {
                return Ok(Err(Failure::transport(
                    "Сервер ответил до завершения отправки; приём данных не подтверждён",
                )));
            }
            shared.bytes.fetch_add(bytes, Ordering::Relaxed);
        } else if received != bytes {
            return Ok(Err(Failure::transport(
                "Ответ сервиса завершился раньше запрошенного размера",
            )));
        }
        shared.requests.fetch_add(1, Ordering::Relaxed);
        *shared
            .last_confirmation
            .lock()
            .unwrap_or_else(|e| e.into_inner()) = Some(Instant::now());
        Ok(Ok(()))
    })
    .await;
    outcome.map_err(Failure::from_bound)?
}

async fn worker(
    client: reqwest::Client,
    options: Options,
    upload: bool,
    shared: Arc<Shared>,
    token: CancellationToken,
    deadline: Instant,
) -> Result<(), Failure> {
    let limit = if upload {
        options.upload_limit
    } else {
        options.download_limit
    };
    loop {
        let remaining = deadline.saturating_duration_since(Instant::now());
        // Leave time for the response that confirms each finite upload body.
        if remaining < options.interval {
            return Ok(());
        }
        let desired = shared
            .chunk_size
            .load(Ordering::Relaxed)
            .max(options.min_chunk);
        let desired = (desired as f64 * (remaining.as_secs_f64() / 0.8).min(1.0)).max(1.0) as u64;
        let size = shared.reserve(desired, limit);
        if size == 0 {
            return Ok(());
        }
        let start = Instant::now();
        transfer(&client, &options, upload, size, &shared, &token, deadline).await?;
        let elapsed = start.elapsed().as_secs_f64().max(0.001);
        let next = (size as f64 / elapsed * 0.65) as u64;
        shared.chunk_size.store(
            next.clamp(options.min_chunk, options.max_chunk),
            Ordering::Relaxed,
        );
    }
}

struct Direction {
    bytes: u64,
    attempted: u64,
    seconds: f64,
    mbps: Option<f64>,
    samples: Vec<f64>,
    latency: Vec<Option<f64>>,
    status: &'static str,
    error: String,
    connections: usize,
    complete: bool,
}
impl Default for Direction {
    fn default() -> Self {
        Self {
            bytes: 0,
            attempted: 0,
            seconds: 0.0,
            mbps: None,
            samples: Vec::new(),
            latency: Vec::new(),
            status: "not_started",
            error: String::new(),
            connections: 0,
            complete: false,
        }
    }
}

async fn direction(
    options: &Options,
    upload: bool,
    client: &reqwest::Client,
    latency_client: &reqwest::Client,
    token: &CancellationToken,
    id: &str,
    already_downloaded: u64,
) -> Direction {
    let start = Instant::now();
    let deadline = start + options.duration;
    let shared = Arc::new(Shared::default());
    shared
        .chunk_size
        .store(options.initial_chunk, Ordering::Relaxed);
    let stop = token.child_token();
    let latency_stop = stop.clone();
    let latency_shared = shared.clone();
    let latency_client = latency_client.clone();
    let latency_options = options.clone();
    let latency_task = tokio::spawn(async move {
        let mut samples = Vec::new();
        while !latency_stop.is_cancelled() {
            if latency_shared
                .first_data
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .is_some()
            {
                let value = latency(
                    &latency_client,
                    &latency_options.download,
                    &latency_stop,
                    (Instant::now() + latency_options.latency_timeout).min(deadline),
                )
                .await;
                if !latency_stop.is_cancelled() {
                    samples.push(value.ok());
                }
            }
            tokio::select! { _ = latency_stop.cancelled() => break, _ = tokio::time::sleep(latency_options.interval) => {} }
        }
        samples
    });
    let mut tasks = JoinSet::new();
    tasks.spawn(worker(
        client.clone(),
        options.clone(),
        upload,
        shared.clone(),
        stop.clone(),
        deadline,
    ));
    let mut connections = 1usize;
    let mut result = Direction::default();
    let mut ticker = tokio::time::interval(options.interval);
    ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
    loop {
        tokio::select! {
            biased;
            _ = token.cancelled() => { result.status = "cancelled"; break; }
            _ = tokio::time::sleep_until(deadline) => { result.status = "completed"; break; }
            task = tasks.join_next(), if !tasks.is_empty() => {
                match task {
                    Some(Ok(Err(error))) => { result.status = error.status; result.error = error.message; break; }
                    Some(Err(_)) => { result.status = "transfer_error"; result.error = "Внутренняя задача передачи прервана".into(); break; }
                    _ => {}
                }
                if tasks.is_empty() { result.status = "completed"; break; }
            }
            _ = ticker.tick() => {
                let elapsed = if upload { shared.confirmed_elapsed() } else { shared.elapsed() };
                let bytes = shared.bytes.load(Ordering::Relaxed);
                let rate = if elapsed > 0.0 { bytes as f64 * 8.0 / elapsed / 1e6 } else { 0.0 };
                if elapsed > 0.0 { result.samples.push(round(rate)); }
                // Slow links need one stream; additional streams help overcome
                // per-connection limits once an initial transfer has succeeded.
                let wanted = if rate >= 20.0 { 4 } else if rate >= 4.0 { 2 } else { 1 };
                if shared.requests.load(Ordering::Relaxed) > 0 && start.elapsed() >= options.interval {
                    while connections < wanted {
                        tasks.spawn(worker(client.clone(), options.clone(), upload, shared.clone(), stop.clone(), deadline));
                        connections += 1;
                    }
                }
                let limit = if upload { options.upload_limit } else { options.download_limit };
                let fraction = (start.elapsed().as_secs_f64() / options.duration.as_secs_f64()).max(bytes as f64 / limit as f64).min(1.0);
                progress(id, json!({"phase":if upload {"upload"}else{"download"},"phase_fraction":fraction,
                    "fraction":if upload{0.56+fraction*0.44}else{0.12+fraction*0.44},"mbps":round(rate),"bytes":bytes,
                    "download_bytes":if upload{already_downloaded}else{bytes},"upload_bytes":if upload{bytes}else{0},
                    "upload_attempted_bytes":if upload{shared.attempted.load(Ordering::Relaxed)}else{0},
                    "download_mbps":if upload{None}else{Some(round(rate))},"upload_mbps":if upload{Some(round(rate))}else{None}}));
            }
        }
    }
    stop.cancel();
    tasks.abort_all();
    while tasks.join_next().await.is_some() {}
    result.seconds = if upload {
        shared.confirmed_elapsed()
    } else {
        shared.elapsed()
    };
    result.bytes = shared.bytes.load(Ordering::Relaxed);
    result.attempted = shared.attempted.load(Ordering::Relaxed);
    result.connections = connections;
    result.latency = latency_task.await.unwrap_or_default();
    result.mbps = (result.bytes > 0 && result.seconds > 0.0)
        .then(|| round(result.bytes as f64 * 8.0 / result.seconds / 1e6));
    let limit = if upload {
        options.upload_limit
    } else {
        options.download_limit
    };
    if result.status == "completed" {
        result.status = if result.bytes >= limit {
            "traffic_limit"
        } else if result.bytes < options.min_chunk
            || result.seconds < (options.duration.as_secs_f64() * 0.65).min(3.0)
        {
            "insufficient_data"
        } else {
            "completed"
        };
    }
    result.complete = matches!(result.status, "completed" | "traffic_limit")
        && result.bytes >= options.min_chunk
        && result.seconds >= (options.duration.as_secs_f64() * 0.65).min(3.0)
        && shared.requests.load(Ordering::Relaxed) >= 2;
    if result.samples.is_empty() {
        if let Some(rate) = result.mbps {
            result.samples.push(rate);
        }
    }
    result
}

fn latency_stats(samples: &[Option<f64>]) -> (Option<f64>, Option<f64>) {
    let mut values: Vec<f64> = samples.iter().flatten().copied().collect();
    values.sort_by(f64::total_cmp);
    let pairs: Vec<f64> = samples
        .windows(2)
        .filter_map(|pair| Some((pair[1]? - pair[0]?).abs()))
        .collect();
    let median = if values.is_empty() {
        None
    } else if values.len() % 2 == 1 {
        Some(values[values.len() / 2])
    } else {
        Some((values[values.len() / 2 - 1] + values[values.len() / 2]) / 2.0)
    };
    (median.map(round), mean(&pairs).map(round))
}

pub(super) async fn full(
    request: &Value,
    token: &CancellationToken,
    id: &str,
) -> Result<Value, String> {
    let _permit = speed_permit()?;
    run(Options::from_request(request), token, id).await
}

async fn run(options: Options, token: &CancellationToken, id: &str) -> Result<Value, String> {
    let start = Instant::now();
    if options.ipv6_only {
        crate::probes::check_ipv6_url(&options.download)?;
        crate::probes::check_ipv6_url(&options.upload)?;
    }
    let client = client(options.ipv6_only)?;
    let latency_client = self::client(options.ipv6_only)?;
    let mut idle = Vec::new();
    let mut initial_error = String::new();
    let mut initial_status = "not_started";
    let mut stop_service = false;
    progress(
        id,
        json!({"phase":"latency","phase_fraction":0.0,"fraction":0.0,"mbps":0.0,"bytes":0,"download_bytes":0,"upload_bytes":0}),
    );
    // Warm DNS/TCP/TLS and the persistent measurement connection. A cold
    // connection is a useful access preflight, not a round-trip latency sample.
    if let Err(error) = latency(
        &latency_client,
        &options.download,
        token,
        Instant::now() + options.latency_timeout,
    )
    .await
    {
        initial_error = if options.ipv6_only {
            format!("IPv6 · {}", error.message)
        } else {
            error.message
        };
        initial_status = error.status;
        stop_service = true;
    }
    for attempt in 0..options.idle_attempts {
        if token.is_cancelled() || stop_service {
            break;
        }
        progress(
            id,
            json!({"phase":"latency","phase_fraction":attempt as f64/options.idle_attempts as f64,
            "fraction":0.12*attempt as f64/options.idle_attempts as f64,"mbps":0.0,"bytes":0,"download_bytes":0,"upload_bytes":0}),
        );
        let value = latency(
            &latency_client,
            &options.download,
            token,
            Instant::now() + options.latency_timeout,
        )
        .await;
        match value {
            Ok(value) => idle.push(Some(value)),
            Err(error) => {
                initial_error = error.message;
                initial_status = error.status;
                idle.push(None);
                if matches!(
                    error.status,
                    "authorization_required" | "rate_limited" | "http_error"
                ) {
                    stop_service = true;
                    break;
                }
            }
        }
        tokio::select! { _ = token.cancelled() => break, _ = tokio::time::sleep(Duration::from_millis(80)) => {} }
    }
    let mut down = Direction::default();
    let mut up = Direction::default();
    if stop_service {
        down.status = initial_status;
        down.error = initial_error.clone();
    }
    if !token.is_cancelled() && !stop_service && idle.iter().any(Option::is_some) {
        down = direction(&options, false, &client, &latency_client, token, id, 0).await;
        if !token.is_cancelled()
            && down.bytes > 0
            && !matches!(
                down.status,
                "authorization_required" | "rate_limited" | "http_error"
            )
        {
            up = direction(
                &options,
                true,
                &client,
                &latency_client,
                token,
                id,
                down.bytes,
            )
            .await;
        }
    }
    let (idle_latency, idle_jitter) = latency_stats(&idle);
    let (download_latency, download_jitter) = latency_stats(&down.latency);
    let (upload_latency, upload_jitter) = latency_stats(&up.latency);
    let cancelled = token.is_cancelled();
    let latency_complete = idle_latency.is_some()
        && idle_jitter.is_some()
        && download_latency.is_some()
        && download_jitter.is_some()
        && upload_latency.is_some()
        && upload_jitter.is_some();
    let complete = !cancelled && down.complete && up.complete && latency_complete;
    let status = if cancelled {
        "cancelled"
    } else if complete {
        "completed"
    } else if down.bytes == 0 && up.bytes == 0 {
        "error"
    } else {
        "partial"
    };
    let error = if !down.error.is_empty() {
        &down.error
    } else if !up.error.is_empty() {
        &up.error
    } else {
        &initial_error
    };
    let verdict = if cancelled {
        "ЗАМЕР ОТМЕНЁН — сохранена измеренная часть"
    } else if status == "error" {
        "ЗАМЕР НЕ УДАЛСЯ — данные скорости не получены"
    } else if !complete {
        "НЕПОЛНЫЙ ЗАМЕР — проверьте статусы скачивания и отдачи"
    } else {
        "СКАЧИВАНИЕ И ОТДАЧА ИЗМЕРЕНЫ до выбранного сервера"
    };
    let details = format!("{METHOD}. До {} с на направление, предел скачивания {} МиБ и отдачи {} МиБ полезных данных; служебный HTTP/TLS трафик дополнительно. Скорость — фактические байты тела / измеренное время, не пиковый отсчёт. Отдача учитывает только полностью подтверждённые сервером POST и время от начала тела до последнего подтверждения; незавершённый хвост {} байт исключён. Данные из клиентского буфера отдельно в UploadAttemptedBytes. Исходный отклик и отклик под каждой нагрузкой — HTTP RTT с проверкой TLS, джиттер — средняя разница соседних успешных проб, без соединения через пропуски. Проб idle/download/upload: {}/{}/{}. Соединений download/upload: {}/{}. Один сервис не гарантирует тарифную скорость. {} {} {}",
        options.duration.as_secs_f64(),options.download_limit/MIB,options.upload_limit/MIB,up.attempted.saturating_sub(up.bytes),idle.iter().flatten().count(),down.latency.iter().flatten().count(),up.latency.iter().flatten().count(),down.connections,up.connections,
        if latency_complete {""}else{"Части данных задержки недостаточно."},
        if down.status=="traffic_limit"||up.status=="traffic_limit" {"Достигнут лимит трафика; слишком короткое окно помечается неполным."}else{""},error);
    Ok(json!({
        "Mbps":down.mbps.unwrap_or(0.0),"Bytes":down.bytes,"Seconds":round(down.seconds),"Samples":down.samples,
        "IdleLatency":idle_latency,"LoadedLatency":download_latency,"Bufferbloat":idle_latency.zip(download_latency).map(|(i,l)|round(l-i)),
        "DownloadMbps":down.mbps,"UploadMbps":up.mbps,"DownloadBytes":down.bytes,"UploadBytes":up.bytes,"UploadAttemptedBytes":up.attempted,
        "UploadUnconfirmedBytes":up.attempted.saturating_sub(up.bytes),"LatencyMethod":"Медиана HTTP RTT по прогретому HTTPS-соединению; первый холодный запрос исключён",
        "DownloadSeconds":round(down.seconds),"UploadSeconds":round(up.seconds),"DurationSeconds":round(start.elapsed().as_secs_f64()),
        "DownloadSamples":down.samples,"UploadSamples":up.samples,
        "IdleJitter":idle_jitter,"DownloadLatency":download_latency,"DownloadJitter":download_jitter,"UploadLatency":upload_latency,"UploadJitter":upload_jitter,
        "IdleLatencySamples":idle,"DownloadLatencySamples":down.latency,"UploadLatencySamples":up.latency,
        "Complete":complete,"Partial":!complete,"Cancelled":cancelled,"LatencyComplete":latency_complete,
        "DownloadComplete":down.complete,"UploadComplete":up.complete,
        "Status":status,"DownloadStatus":down.status,"UploadStatus":up.status,"Error":error,"DownloadError":down.error,"UploadError":up.error,
        "Server":SERVER,"Method":if options.ipv6_only {format!("IPv6 · {METHOD}")} else {METHOD.to_owned()},"TrafficLimitBytes":options.download_limit+options.upload_limit,
        "DownloadLimitBytes":options.download_limit,"UploadLimitBytes":options.upload_limit,"DownloadConnections":down.connections,"UploadConnections":up.connections,
        "Verdict":verdict,"Details":details
    }))
}

#[cfg(test)]
#[path = "speed_test_tests.rs"]
mod tests;

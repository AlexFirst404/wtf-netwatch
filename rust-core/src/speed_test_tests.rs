use super::*;
use tokio::{
    io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader},
    net::{TcpListener, TcpStream},
};

#[test]
fn extended_request_has_larger_bounded_windows_and_budgets() {
    let standard = Options::from_request(&json!({"mode":"full"}));
    assert_eq!(standard.duration, Duration::from_secs(12));
    assert_eq!(standard.download_limit, 256 * MIB);
    assert_eq!(standard.upload_limit, 128 * MIB);
    assert_eq!(
        Options::from_request(&json!({"mode":"full","seconds":999})).duration,
        Duration::from_secs(20)
    );

    let extended = Options::from_request(&json!({"mode":"full","extended":true,"seconds":999}));
    assert_eq!(extended.duration, Duration::from_secs(45));
    assert_eq!(extended.download_limit, 1536 * MIB);
    assert_eq!(extended.upload_limit, 768 * MIB);
    assert_eq!(extended.max_chunk, standard.max_chunk);
}

#[derive(Clone, Copy)]
struct Behavior {
    chunk_bytes: usize,
    chunk_delay: Duration,
    download_status: u16,
    upload_status: u16,
    truncate: bool,
    stall_upload: bool,
    stall_download: bool,
    unconfirmed_upload_tail: bool,
    cold_delay: Duration,
}
impl Default for Behavior {
    fn default() -> Self {
        Self {
            chunk_bytes: 2048,
            chunk_delay: Duration::from_millis(15),
            download_status: 200,
            upload_status: 200,
            truncate: false,
            stall_upload: false,
            stall_download: false,
            unconfirmed_upload_tail: false,
            cold_delay: Duration::ZERO,
        }
    }
}
#[derive(Default)]
struct State {
    downloads: AtomicU64,
    uploads: AtomicU64,
    received_upload: AtomicU64,
    confirmed_upload: AtomicU64,
    load: AtomicU64,
    probes: AtomicU64,
}
struct Fixture {
    options: Options,
    state: Arc<State>,
    stop: CancellationToken,
    task: tokio::task::JoinHandle<()>,
}
impl Drop for Fixture {
    fn drop(&mut self) {
        self.stop.cancel();
        self.task.abort();
    }
}
async fn fixture(behavior: Behavior) -> Fixture {
    fixture_on(behavior, "127.0.0.1:0").await
}
async fn fixture_on(behavior: Behavior, bind: &str) -> Fixture {
    let listener = TcpListener::bind(bind).await.unwrap();
    let address = listener.local_addr().unwrap();
    let mut options = Options::public(1);
    options.duration = Duration::from_millis(900);
    options.download_limit = 512 * 1024;
    options.upload_limit = 256 * 1024;
    options.download = Url::parse(&format!("http://{address}/__down")).unwrap();
    options.upload = Url::parse(&format!("http://{address}/__up")).unwrap();
    options.idle_attempts = 3;
    options.latency_timeout = Duration::from_millis(350);
    options.interval = Duration::from_millis(40);
    options.initial_chunk = 16 * 1024;
    options.min_chunk = 4 * 1024;
    options.max_chunk = 32 * 1024;
    let state = Arc::new(State::default());
    let server_state = state.clone();
    let stop = CancellationToken::new();
    let server_stop = stop.clone();
    let task = tokio::spawn(async move {
        let mut connections = JoinSet::new();
        loop {
            tokio::select! {
                _=server_stop.cancelled()=>break,
                accepted=listener.accept()=>{
                    let Ok((stream,_))=accepted else{break};
                    let state=server_state.clone();
                    connections.spawn(async move{let _=serve(stream,state,behavior).await;});
                }
                _=connections.join_next(),if !connections.is_empty()=>{}
            }
        }
        connections.abort_all();
    });
    Fixture {
        options,
        state,
        stop,
        task,
    }
}
struct Loading(Arc<State>);
impl Loading {
    fn new(state: &Arc<State>) -> Self {
        state.load.fetch_add(1, Ordering::Relaxed);
        Self(state.clone())
    }
}
impl Drop for Loading {
    fn drop(&mut self) {
        self.0.load.fetch_sub(1, Ordering::Relaxed);
    }
}

async fn serve(stream: TcpStream, state: Arc<State>, behavior: Behavior) -> io::Result<()> {
    let mut io = BufReader::new(stream);
    loop {
        let mut line = String::new();
        if io.read_line(&mut line).await? == 0 {
            return Ok(());
        }
        let parts: Vec<_> = line.split_whitespace().collect();
        if parts.len() < 2 {
            return Ok(());
        }
        let upload = parts[0] == "POST";
        let request = Url::parse(&format!("http://fixture{}", parts[1])).unwrap();
        let requested = request
            .query_pairs()
            .find(|(k, _)| k == "bytes")
            .and_then(|(_, v)| v.parse::<usize>().ok())
            .unwrap_or(0);
        let mut length = 0usize;
        loop {
            line.clear();
            if io.read_line(&mut line).await? == 0 {
                return Ok(());
            }
            if line == "\r\n" {
                break;
            }
            if let Some((key, value)) = line.split_once(':') {
                if key.eq_ignore_ascii_case("content-length") {
                    length = value.trim().parse().unwrap();
                }
            }
        }
        if !upload && requested == 0 {
            let probe = state.probes.fetch_add(1, Ordering::Relaxed);
            let delay = if probe == 0 {
                behavior.cold_delay
            } else if state.load.load(Ordering::Relaxed) > 0 {
                Duration::from_millis(35)
            } else {
                Duration::from_millis(7)
            };
            tokio::time::sleep(delay).await;
            io.get_mut()
                .write_all(
                    b"HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: keep-alive\r\n\r\n",
                )
                .await?;
            continue;
        }
        let _load = Loading::new(&state);
        let code = if upload {
            behavior.upload_status
        } else {
            behavior.download_status
        };
        let upload_sequence = if upload {
            state.uploads.fetch_add(1, Ordering::Relaxed) + 1
        } else {
            state.downloads.fetch_add(1, Ordering::Relaxed);
            0
        };
        if code != 200 {
            if upload {
                // Read the finite request before rejecting it. Closing with unread
                // bytes may produce RST on Windows and hide the HTTP error itself.
                let mut remaining = length;
                let mut discarded = [0u8; 4096];
                while remaining > 0 {
                    let size = remaining.min(discarded.len());
                    io.read_exact(&mut discarded[..size]).await?;
                    remaining -= size;
                    state
                        .received_upload
                        .fetch_add(size as u64, Ordering::Relaxed);
                }
            }
            io.get_mut()
                .write_all(
                    format!(
                        "HTTP/1.1 {code} Fixture\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                    )
                    .as_bytes(),
                )
                .await?;
            return Ok(());
        }
        if (upload && behavior.stall_upload) || (!upload && behavior.stall_download) {
            let mut byte = [0u8; 1];
            if upload {
                tokio::time::sleep(Duration::from_secs(30)).await;
            } else {
                io.get_mut()
                    .write_all(
                        format!("HTTP/1.1 200 OK\r\nContent-Length: {requested}\r\n\r\n")
                            .as_bytes(),
                    )
                    .await?;
                let _ = io.read(&mut byte).await?;
            }
            return Ok(());
        }
        let mut remaining = if upload {
            length
        } else if behavior.truncate {
            requested / 2
        } else {
            requested
        };
        if !upload {
            io.get_mut().write_all(format!("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {requested}\r\nConnection: keep-alive\r\n\r\n").as_bytes()).await?;
        }
        let mut buffer = vec![0x65u8; behavior.chunk_bytes];
        while remaining > 0 {
            let size = remaining.min(buffer.len());
            tokio::time::sleep(behavior.chunk_delay).await;
            if upload {
                io.read_exact(&mut buffer[..size]).await?;
                state
                    .received_upload
                    .fetch_add(size as u64, Ordering::Relaxed);
            } else {
                io.get_mut().write_all(&buffer[..size]).await?;
            }
            remaining -= size;
        }
        if upload {
            if behavior.unconfirmed_upload_tail {
                if upload_sequence >= 3 {
                    // The third finite body has been received, but deliberately
                    // lacks a response proving acceptance to the client.
                    tokio::time::sleep(Duration::from_secs(30)).await;
                    return Ok(());
                }
                // Two confirmed requests form a >3-second measurement window,
                // independently of OS socket throughput and timer resolution.
                tokio::time::sleep(Duration::from_millis(1600)).await;
            }
            io.get_mut()
                .write_all(
                    b"HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: keep-alive\r\n\r\n",
                )
                .await?;
            state
                .confirmed_upload
                .fetch_add(length as u64, Ordering::Relaxed);
        } else if behavior.truncate {
            return Ok(());
        }
    }
}

#[tokio::test]
async fn throttle_measures_download_upload_actual_bytes_time_and_loaded_latency() {
    let mut f = fixture(Behavior {
        cold_delay: Duration::from_millis(150),
        ..Behavior::default()
    })
    .await;
    // Leave room for the final delayed chunks and the confirming response on
    // coarse Windows timers. The test compares server and client byte counts.
    f.options.interval = Duration::from_millis(150);
    let value = run(
        f.options.clone(),
        &CancellationToken::new(),
        "speed-fixture-complete",
    )
    .await
    .unwrap();
    for (rate, bytes, seconds) in [
        ("DownloadMbps", "DownloadBytes", "DownloadSeconds"),
        ("UploadMbps", "UploadBytes", "UploadSeconds"),
    ] {
        let rate = value[rate].as_f64().unwrap();
        let received = value[bytes].as_u64().unwrap();
        let duration = value[seconds].as_f64().unwrap();
        assert!(rate > 0.45 && rate < 1.6, "{value:#}");
        assert!(
            (rate - received as f64 * 8.0 / duration / 1e6).abs() < 0.04,
            "{value:#}"
        );
    }
    assert!(
        value["IdleLatency"].as_f64().unwrap() < 50.0,
        "cold preflight must not bias RTT: {value:#}"
    );
    assert!(value["DownloadLatency"].as_f64().unwrap() > 20.0);
    assert!(value["UploadLatency"].as_f64().unwrap() > 20.0);
    assert!(
        value["IdleJitter"].is_number()
            && value["DownloadJitter"].is_number()
            && value["UploadJitter"].is_number()
    );
    assert!(
        value["DownloadComplete"] == true && value["UploadComplete"] == true,
        "{value:#}"
    );
    assert_eq!(value["Complete"], true, "{value:#}");
    assert_eq!(
        value["UploadBytes"].as_u64().unwrap(),
        f.state.confirmed_upload.load(Ordering::Relaxed)
    );
    assert_eq!(value["Mbps"], value["DownloadMbps"]);
    assert_eq!(value["Bytes"], value["DownloadBytes"]);
    assert_eq!(value["Samples"], value["DownloadSamples"]);
}

#[tokio::test]
async fn normal_window_keeps_confirmed_upload_complete_with_an_unconfirmed_tail() {
    let mut f = fixture(Behavior {
        unconfirmed_upload_tail: true,
        ..Behavior::default()
    })
    .await;
    f.options.duration = Duration::from_secs(6);
    f.options.upload_limit = MIB;
    f.options.initial_chunk = 4096;
    f.options.min_chunk = 4096;
    f.options.max_chunk = 4096;
    let client = client(false).unwrap();
    let value = direction(
        &f.options,
        true,
        &client,
        &client,
        &CancellationToken::new(),
        "speed-tail",
        0,
    )
    .await;
    assert!(value.attempted > value.bytes, "fixture must leave a tail");
    assert_eq!(value.bytes, 2 * 4096);
    assert_eq!(value.attempted, 3 * 4096);
    assert_eq!(f.state.uploads.load(Ordering::Relaxed), 3);
    assert_eq!(f.state.received_upload.load(Ordering::Relaxed), 3 * 4096);
    assert!(
        value.complete,
        "status={} seconds={} bytes={}",
        value.status, value.seconds, value.bytes
    );
    assert_eq!(value.status, "completed");
    assert_eq!(
        value.bytes,
        f.state.confirmed_upload.load(Ordering::Relaxed)
    );
    assert!((value.mbps.unwrap() - value.bytes as f64 * 8.0 / value.seconds / 1e6).abs() < 0.011);
}

#[tokio::test]
async fn ipv6_only_speed_tests_both_directions_and_blocks_v4_endpoints() {
    for extended in [true, false] {
        assert!(Options::from_request(&json!({"extended":extended, "ipv6_only":true})).ipv6_only);
    }
    let mut f = fixture_on(Behavior::default(), "[::1]:0").await;
    f.options.ipv6_only = true;
    f.options.download_limit = 16 * 1024;
    f.options.upload_limit = 16 * 1024;
    let token = CancellationToken::new();
    let result = run(f.options.clone(), &token, "speed-ipv6").await.unwrap();
    assert!(result["Method"].as_str().unwrap().contains("IPv6"));
    assert_eq!(result["DownloadBytes"], 16 * 1024);
    assert_eq!(result["UploadBytes"], 16 * 1024);
    for dest in ["http://127.0.0.1/", "http://[::ffff:127.0.0.1]/"] {
        let mut options = f.options.clone();
        options.upload = Url::parse(dest).unwrap();
        assert!(run(options, &token, "speed-ipv6")
            .await
            .unwrap_err()
            .contains("IPv6"));
    }
}

#[tokio::test]
async fn early_traffic_cap_is_partial_and_body_budget_is_strict() {
    let mut f = fixture(Behavior::default()).await;
    f.options.download_limit = 20 * 1024;
    f.options.upload_limit = 12 * 1024;
    let value = run(f.options.clone(), &CancellationToken::new(), "speed-cap")
        .await
        .unwrap();
    assert!(value["DownloadBytes"].as_u64().unwrap() <= 20 * 1024);
    assert!(value["UploadAttemptedBytes"].as_u64().unwrap() <= 12 * 1024);
    assert_eq!(value["DownloadStatus"], "traffic_limit");
    assert_eq!(value["Partial"], true);
    assert_eq!(value["Complete"], false);
}

#[tokio::test]
async fn throttle_uses_multiple_connections_only_after_measured_capacity() {
    let mut f = fixture(Behavior {
        chunk_bytes: 16 * 1024,
        chunk_delay: Duration::from_millis(1),
        ..Behavior::default()
    })
    .await;
    f.options.duration = Duration::from_millis(450);
    f.options.max_chunk = 256 * 1024;
    f.options.download_limit = 16 * MIB;
    let client = client(false).unwrap();
    let value = direction(
        &f.options,
        false,
        &client,
        &client,
        &CancellationToken::new(),
        "speed-adaptive",
        0,
    )
    .await;
    assert!(
        (2..=4).contains(&value.connections),
        "connections={}",
        value.connections
    );
    assert!(value.bytes <= f.options.download_limit);
    assert!(f.state.downloads.load(Ordering::Relaxed) >= 2);
}

#[tokio::test]
async fn server_rate_limit_stops_without_retrying_or_starting_upload() {
    let f = fixture(Behavior {
        download_status: 429,
        ..Behavior::default()
    })
    .await;
    let value = run(
        f.options.clone(),
        &CancellationToken::new(),
        "speed-rate-limit",
    )
    .await
    .unwrap();
    assert_eq!(value["DownloadStatus"], "rate_limited");
    assert!(value["DownloadMbps"].is_null() && value["UploadMbps"].is_null());
    assert_eq!(value["UploadStatus"], "not_started");
    assert_eq!(f.state.downloads.load(Ordering::Relaxed), 1);
    assert_eq!(f.state.uploads.load(Ordering::Relaxed), 0);
    assert_eq!(value["Partial"], true);
}

#[tokio::test]
async fn rejected_upload_never_counts_unacknowledged_client_buffer_as_throughput() {
    let f = fixture(Behavior {
        upload_status: 403,
        ..Behavior::default()
    })
    .await;
    let value = run(
        f.options.clone(),
        &CancellationToken::new(),
        "speed-upload-denied",
    )
    .await
    .unwrap();
    assert_eq!(value["UploadStatus"], "authorization_required");
    assert!(value["UploadMbps"].is_null());
    assert_eq!(value["UploadBytes"], 0);
    assert_eq!(value["Partial"], true);
    assert_eq!(f.state.uploads.load(Ordering::Relaxed), 1);
}

#[tokio::test]
async fn truncated_download_preserves_received_part_and_reports_failure() {
    let f = fixture(Behavior {
        truncate: true,
        ..Behavior::default()
    })
    .await;
    let value = run(
        f.options.clone(),
        &CancellationToken::new(),
        "speed-truncated",
    )
    .await
    .unwrap();
    assert_eq!(value["DownloadStatus"], "transfer_error");
    assert!(value["DownloadBytes"].as_u64().unwrap() > 0);
    assert_eq!(value["DownloadComplete"], false);
    assert_eq!(value["Partial"], true);
}

#[tokio::test]
async fn cancellation_drops_pending_upload_and_preserves_no_false_confirmation() {
    let f = fixture(Behavior {
        stall_upload: true,
        ..Behavior::default()
    })
    .await;
    let token = CancellationToken::new();
    let cancel = token.clone();
    let state = f.state.clone();
    let job = tokio::spawn(async move {
        while state.uploads.load(Ordering::Relaxed) == 0 {
            tokio::time::sleep(Duration::from_millis(5)).await;
        }
        cancel.cancel();
    });
    let started = Instant::now();
    let value = run(f.options.clone(), &token, "speed-upload-cancel")
        .await
        .unwrap();
    job.await.unwrap();
    assert!(started.elapsed() < Duration::from_secs(3));
    assert_eq!(value["Cancelled"], true);
    assert_eq!(value["UploadBytes"], 0);
    assert!(value["UploadMbps"].is_null());
    assert_eq!(value["UploadComplete"], false);
}

#[tokio::test]
async fn stalled_download_is_bounded_and_not_reported_as_zero_speed_success() {
    let f = fixture(Behavior {
        stall_download: true,
        ..Behavior::default()
    })
    .await;
    let started = Instant::now();
    let value = run(
        f.options.clone(),
        &CancellationToken::new(),
        "speed-stalled",
    )
    .await
    .unwrap();
    assert!(started.elapsed() < Duration::from_secs(2));
    assert!(value["DownloadMbps"].is_null());
    assert_eq!(value["Complete"], false);
    assert_eq!(value["UploadStatus"], "not_started");
    assert_eq!(f.state.uploads.load(Ordering::Relaxed), 0);
}

#[test]
fn latency_uses_median_and_never_bridges_missing_jitter_samples() {
    assert_eq!(
        latency_stats(&[Some(8.0), Some(9.0), Some(90.0)]).0,
        Some(9.0)
    );
    assert_eq!(latency_stats(&[Some(8.0), None, Some(90.0)]).1, None);
    assert_eq!(latency_stats(&[]), (None, None));
}

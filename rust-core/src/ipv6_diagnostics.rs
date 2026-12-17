//! A single direct IPv6 HTTP(S) hop. DNS is resolved by the OS, while all
//! endpoint probes use the IPv6 family and the requested local address.
use super::{
    address_host, connect, ipv6_ping, ms, parse_url, request_over_tcp, resolve, system_reason,
    HopResult, CANCELLED,
};
use serde_json::{json, Value};
use std::{
    io,
    net::{Ipv6Addr, SocketAddr, SocketAddrV6},
    time::Duration,
};
use tokio::{
    net::{TcpSocket, TcpStream},
    time::Instant,
};
use tokio_util::sync::CancellationToken;
use url::Url;

fn unicast(ip: Ipv6Addr) -> bool {
    !ip.is_unspecified() && !ip.is_multicast() && ip.to_ipv4_mapped().is_none()
}

fn source_address(request: &Value) -> Result<Option<SocketAddrV6>, String> {
    let raw = match request.get("source") {
        None | Some(Value::Null) => return Ok(None),
        Some(Value::String(s)) => s.trim(),
        _ => return Err("Исходный IPv6-адрес нужно передать строкой".into()),
    };
    if raw.is_empty() {
        return Ok(None);
    }
    let source = format!("[{raw}]:0")
        .parse::<SocketAddrV6>()
        .map_err(|_| "Проверьте исходный IPv6-адрес и числовой индекс интерфейса")?;
    if !unicast(*source.ip()) {
        return Err("Выберите локальный одноадресный IPv6-адрес".into());
    }
    if source.ip().is_unicast_link_local() && source.scope_id() == 0 {
        return Err(
            "Для локального IPv6-адреса нужен индекс интерфейса, например fe80::1%12".into(),
        );
    }
    Ok(Some(source))
}

// URL parsers do not represent IPv6 zones. Retain the numeric scope separately
// for the socket only, never in the HTTP Host field or TLS identity.
fn target_url(raw: &str) -> Result<(Url, u32), String> {
    let raw = raw.trim();
    if raw.len() > 4096 {
        return Err("Адрес длиннее 4096 символов".into());
    }
    if let Ok(ip) = format!("[{raw}]:0").parse::<SocketAddrV6>() {
        return Ok((
            parse_url(&format!("https://[{}]/", ip.ip()))?,
            ip.scope_id(),
        ));
    }
    let (scheme, rest) = raw.split_once("://").unwrap_or(("https", raw));
    if let Some((literal, suffix)) = rest.strip_prefix('[').and_then(|s| s.split_once(']')) {
        if literal.contains('%') {
            let ip = format!("[{literal}]:0")
                .parse::<SocketAddrV6>()
                .map_err(|_| "Для IPv6 укажите числовой индекс интерфейса после %")?;
            let url = parse_url(&format!("{scheme}://[{}]{suffix}", ip.ip()))?;
            return Ok((url, ip.scope_id()));
        }
    }
    Ok((parse_url(raw)?, 0))
}

pub(super) async fn connect_from(
    source: SocketAddrV6,
    target: SocketAddr,
) -> io::Result<TcpStream> {
    let socket = TcpSocket::new_v6()?;
    socket.bind(SocketAddr::V6(source)).map_err(|error| {
        io::Error::new(
            error.kind(),
            format!("Привязка исходного IPv6-адреса не удалась: {error}"),
        )
    })?;
    socket.connect(target).await
}

fn addresses_v6(
    resolved: Vec<SocketAddr>,
    scope: u32,
    source: Option<SocketAddrV6>,
) -> Vec<SocketAddr> {
    resolved
        .into_iter()
        .filter_map(|addr| {
            let SocketAddr::V6(mut v6) = addr else {
                return None;
            };
            if !unicast(*v6.ip()) {
                return None;
            }
            if scope != 0 {
                v6.set_scope_id(scope);
            } else if v6.ip().is_unicast_link_local() && v6.scope_id() == 0 {
                v6.set_scope_id(source.map_or(0, |local| local.scope_id()));
            }
            Some(SocketAddr::V6(v6))
        })
        .collect()
}

async fn ping_line(
    target: SocketAddrV6,
    source: Option<SocketAddrV6>,
    token: &CancellationToken,
) -> String {
    let destination = address_host(SocketAddr::V6(target));
    let status = match ipv6_ping::ping(target, source, token).await {
        Ok(Some(rtt)) => format!("{rtt} мс"),
        Ok(None) => "ответ не получен, возможна фильтрация ICMPv6".to_owned(),
        Err(error) => system_reason(error),
    };
    format!("ICMPv6 · {destination} · {status}")
}

async fn probe(
    url: &Url,
    scope: u32,
    source: Option<SocketAddrV6>,
    token: &CancellationToken,
    lines: &mut Vec<String>,
) -> Result<(), String> {
    let host = url
        .host_str()
        .ok_or("Укажите узел")?
        .trim_matches(['[', ']']);
    let port = url.port_or_known_default().ok_or("Укажите порт")?;
    if matches!(url.host(), Some(url::Host::Ipv4(_))) {
        return Err("Указан IPv4-адрес. Введите IPv6-адрес или имя узла с записью AAAA.".into());
    }
    let started = Instant::now();
    let resolved = resolve(host, port, token, started + Duration::from_secs(4))
        .await
        .map_err(|reason| format!("Системный DNS · {reason}"))?;
    let mut addresses = addresses_v6(resolved, scope, source);
    if addresses.is_empty() {
        return Err(
            "Система не вернула подходящий IPv6-адрес. Проверьте адрес цели и наличие записи AAAA."
                .into(),
        );
    }
    if url.domain().is_some() {
        let ips = addresses
            .iter()
            .copied()
            .map(address_host)
            .collect::<Vec<_>>()
            .join(", ");
        lines.push(format!(
            "Системное разрешение имени (AAAA) · {} мс · {ips}",
            ms(started)
        ));
    } else {
        lines.push(format!(
            "Задан IPv6-адрес · {} · DNS не требуется",
            address_host(addresses[0])
        ));
    }

    // A name can resolve to both a link-local address and a usable global one.
    // Discard only the unusable routes, regardless of resolver order.
    addresses.retain(|address| match address {
        SocketAddr::V6(v6) if v6.ip().is_unicast_link_local() => {
            v6.scope_id() != 0
                && source.is_none_or(|s| s.scope_id() == 0 || s.scope_id() == v6.scope_id())
        }
        _ => true,
    });
    let Some(SocketAddr::V6(first)) = addresses.first().copied() else {
        return Err("Для локальной цели укажите индекс интерфейса после %, например fe80::1%12. Он должен совпадать с интерфейсом источника.".into());
    };
    let tcp_started = Instant::now();
    let attempt = connect(
        &addresses,
        source,
        token,
        tcp_started + Duration::from_secs(5),
    )
    .await;
    let elapsed = ms(tcp_started);
    let tcp = match attempt {
        Ok(tcp) => tcp,
        Err(reason) => {
            lines.push(ping_line(first, source, token).await);
            return Err(format!("TCP · {elapsed} мс · {reason}\nПроверьте, назначен ли выбранный адрес, а также маршрут IPv6 и доступность порта {port}."));
        }
    };
    let SocketAddr::V6(local) = tcp.local_addr().map_err(system_reason)? else {
        return Err("Не удалось подтвердить исходный IPv6-адрес.".into());
    };
    let SocketAddr::V6(peer) = tcp.peer_addr().map_err(system_reason)? else {
        return Err("Не удалось подтвердить IPv6-адрес узла.".into());
    };
    lines.push(format!("TCP · {elapsed} мс · {local} → {peer}"));
    if source.is_some_and(|selected| selected.ip() != local.ip()) {
        return Err("Фактический исходный IPv6-адрес отличается от выбранного.".into());
    }

    let mut hop = HopResult::default();
    let mut stage = String::new();
    let deadline = Instant::now() + Duration::from_secs(6);
    let (ping, response) = tokio::join!(
        ping_line(peer, source.or(Some(local)), token),
        request_over_tcp(url, tcp, token, deadline, &mut hop, &mut stage),
    );
    lines.push(ping);
    if let Some(tls) = hop.tls_ms {
        lines.push(format!("TLS · {tls} мс · сертификат проверен"));
    }
    if let Some(ttfb) = hop.ttfb_ms {
        lines.push(format!("Первый байт ответа · {ttfb} мс"));
    }
    response.map_err(|error| format!("{stage} · {error}"))?;
    lines.push(format!(
        "HTTP {} · соединение по IPv6 подтверждено",
        hop.status
    ));
    if hop.status >= 500 {
        return Err("Сервер сообщил об ошибке сервиса.".into());
    }
    if (300..400).contains(&hop.status) && hop.location.is_some() {
        lines.push("Сервер вернул перенаправление. Проверен исходный узел.".into());
    }
    Ok(())
}

pub(crate) async fn run(request: &Value, token: &CancellationToken) -> Result<Value, String> {
    if token.is_cancelled() {
        return Err(CANCELLED.into());
    }
    let (url, scope) = target_url(request["target"].as_str().unwrap_or_default())?;
    let source = source_address(request)?;
    let origin = &url[..url::Position::AfterPort];
    let selected = source.map_or_else(
        || "автоматически".into(),
        |s| address_host(SocketAddr::V6(s)),
    );
    let mut lines = vec![
        format!("Диагностика IPv6 · {origin}"),
        format!("Исходный адрес · {selected}"),
    ];
    let result = probe(&url, scope, source, token, &mut lines).await;
    if token.is_cancelled() {
        return Err(CANCELLED.into());
    }
    if let Err(error) = &result {
        lines.push(error.clone());
    }
    Ok(json!({ "Ok": result.is_ok(), "Report": lines.join("\n") }))
}

#[cfg(test)]
mod tests {
    use super::*;
    use tokio::{
        io::{AsyncReadExt, AsyncWriteExt},
        net::TcpListener,
        time::timeout,
    };

    #[test]
    fn scopes_are_kept_out_of_http_authority() {
        let source = source_address(&json!({"source":"fe80::2%10"}))
            .unwrap()
            .unwrap();
        assert_eq!(source.scope_id(), 10);
        for raw in ["fe80::1%12", "https://[fe80::1%12]/", "[fe80::1%12]"] {
            let (url, scope) = target_url(raw).unwrap();
            assert_eq!(url.as_str(), "https://[fe80::1]/");
            assert_eq!(scope, 12);
        }
        let local = "[fe80::1]:443".parse().unwrap();
        assert_eq!(
            address_host(addresses_v6(vec![local], 0, Some(source))[0]),
            "fe80::1%10"
        );
        assert!(target_url("http://[fe80::1%bad]/").is_err());
        assert!(target_url("https://user:SECRET@localhost/").is_err());
    }

    #[test]
    fn dual_stack_resolution_keeps_only_native_ipv6() {
        let v6 = "[::1]:80".parse().unwrap();
        let all = vec![
            "127.0.0.1:80".parse().unwrap(),
            "[::ffff:127.0.0.1]:80".parse().unwrap(),
            "[::]:80".parse().unwrap(),
            "[ff02::1]:80".parse().unwrap(),
            v6,
        ];
        assert_eq!(addresses_v6(all, 0, None), vec![v6]);
        for raw in ["127.0.0.1", "::ffff:127.0.0.1", "::", "ff02::1", "fe80::1"] {
            assert!(source_address(&json!({"source":raw})).is_err());
        }
    }

    #[tokio::test]
    async fn literal_ipv4_and_mapped_ipv4_never_reach_the_listener() {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = listener.local_addr().unwrap().port();
        for host in ["127.0.0.1", "[::ffff:127.0.0.1]"] {
            let request = json!({"target": format!("http://{host}:{port}/")});
            let result = run(&request, &CancellationToken::new()).await.unwrap();
            assert_eq!(result["Ok"], false);
        }
        assert!(timeout(Duration::from_millis(50), listener.accept())
            .await
            .is_err());
    }

    #[tokio::test]
    async fn ipv6_http_observes_bound_source_and_reports_only_origin() {
        let listener = TcpListener::bind("[::1]:0").await.unwrap();
        let target = listener.local_addr().unwrap();
        let server = tokio::spawn(async move {
            let (mut stream, source) = listener.accept().await.unwrap();
            assert_eq!(source.ip(), Ipv6Addr::LOCALHOST);
            let mut buffer = [0; 4096];
            let n = stream.read(&mut buffer).await.unwrap();
            let request = String::from_utf8_lossy(&buffer[..n]);
            assert!(request.contains("/SECRET?code=PRIVATE"));
            stream.write_all(b"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1/SECRET\r\nContent-Length: 0\r\n\r\n").await.unwrap();
            source
        });
        let result = super::super::execute(&json!({
            "action":"ipv6", "source":"::1", "target": format!("http://{target}/SECRET?code=PRIVATE")
        })).await.unwrap();
        assert_eq!(result["Ok"], true);
        let source = server.await.unwrap();
        let report = result["Report"].as_str().unwrap();
        assert!(report.contains(&format!("{source} → {target}")));
        assert!(report.contains("HTTP 302") && report.contains("ICMPv6"));
        assert!(!report.contains("SECRET") && !report.contains("PRIVATE"));
    }

    #[tokio::test]
    async fn unassigned_source_is_not_replaced_by_the_default_address() {
        let listener = TcpListener::bind("[::1]:0").await.unwrap();
        let target = listener.local_addr().unwrap();
        let request = json!({"source":"2001:db8:ffff::1234", "target":format!("http://{target}/")});
        let result = run(&request, &CancellationToken::new()).await.unwrap();
        assert_eq!(result["Ok"], false);
        assert!(result["Report"]
            .as_str()
            .unwrap()
            .contains("2001:db8:ffff::1234"));
        assert!(timeout(Duration::from_millis(50), listener.accept())
            .await
            .is_err());
    }

    #[tokio::test]
    async fn cancelling_an_inflight_ipv6_probe_drops_the_socket() {
        let listener = TcpListener::bind("[::1]:0").await.unwrap();
        let target = listener.local_addr().unwrap();
        let token = CancellationToken::new();
        let stop = token.clone();
        let server = tokio::spawn(async move {
            let (mut stream, _) = listener.accept().await.unwrap();
            let mut buffer = [0; 4096];
            assert!(stream.read(&mut buffer).await.unwrap() > 0);
            stop.cancel();
            stream.read(&mut buffer).await.unwrap()
        });
        let request = json!({"target": format!("http://{target}/")});
        assert_eq!(run(&request, &token).await.unwrap_err(), CANCELLED);
        assert_eq!(
            timeout(Duration::from_secs(2), server)
                .await
                .unwrap()
                .unwrap(),
            0
        );
    }
}

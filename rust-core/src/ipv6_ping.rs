use super::{address_host, bounded};
use crate::probes::{command_failure, console_text, network_command, parse_ping, NetworkCommand};
use std::{net::SocketAddrV6, time::Duration};
use tokio::time::Instant;
use tokio_util::sync::CancellationToken;

fn source_arg(source: SocketAddrV6) -> Result<String, String> {
    #[cfg(target_os = "linux")]
    if source.scope_id() != 0 {
        // iputils accepts a numeric zone for the destination, but -I requires
        // the interface name after %. Match the address and index together.
        let interfaces = std::fs::read_to_string("/proc/net/if_inet6")
            .map_err(|error| format!("Не удалось прочитать список IPv6-интерфейсов: {error}"))?;
        let address = format!("{:032x}", source.ip().to_bits());
        for line in interfaces.lines() {
            let mut fields = line.split_whitespace();
            if fields.next() != Some(address.as_str())
                || fields.next().and_then(|v| u32::from_str_radix(v, 16).ok())
                    != Some(source.scope_id())
            {
                continue;
            }
            if let Some(name) = fields.nth(3) {
                return Ok(format!("{}%{name}", source.ip()));
            }
        }
        return Err("Исходный IPv6-адрес отсутствует на выбранном интерфейсе".into());
    }
    Ok(address_host(source.into()))
}

fn arguments(target: SocketAddrV6, source: Option<SocketAddrV6>) -> Result<Vec<String>, String> {
    let mut args: Vec<String> = if cfg!(windows) {
        ["-6", "-n", "1", "-w", "1200"].map(String::from).into()
    } else {
        ["-6", "-n", "-c", "1", "-W", "1.200"]
            .map(String::from)
            .into()
    };
    if let Some(source) = source {
        args.push(if cfg!(windows) { "-S" } else { "-I" }.into());
        args.push(source_arg(source)?);
    }
    if !cfg!(windows) {
        args.push("--".into());
    }
    args.push(address_host(target.into()));
    Ok(args)
}

pub(crate) async fn ping(
    target: SocketAddrV6,
    source: Option<SocketAddrV6>,
    token: &CancellationToken,
) -> Result<Option<f64>, String> {
    let args = arguments(target, source)?;
    let output = bounded(
        token,
        Instant::now() + Duration::from_millis(2500),
        network_command(NetworkCommand::Ping, &args),
    )
    .await?;
    if !output.status.success() && output.status.code() != Some(1) {
        return Err(command_failure("ping", &output));
    }
    Ok(parse_ping(&console_text(&output.stdout)))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn selects_one_numeric_source_and_preserves_target_zone() {
        let target = "[fe80::a%7]:443".parse().unwrap();
        let local = "[2001:db8::2]:51000".parse().unwrap();
        let args = arguments(target, Some(local)).unwrap();
        let flag = if cfg!(windows) { "-S" } else { "-I" };
        assert_eq!(args[0], "-6");
        assert_eq!(args.last().unwrap(), "fe80::a%7");
        assert!(args.windows(2).any(|pair| pair == [flag, "2001:db8::2"]));
        assert!(!arguments(target, None)
            .unwrap()
            .iter()
            .any(|arg| arg == flag));
    }

    #[tokio::test]
    async fn cancellation_prevents_starting_the_probe() {
        let token = CancellationToken::new();
        token.cancel();
        let loopback = "[::1]:443".parse().unwrap();
        let result = ping(loopback, Some(loopback), &token).await;
        assert_eq!(result.unwrap_err(), super::super::CANCELLED);
    }
}

use super::{route_targets, Adapter, Context, CONTROL_IPV6};
use serde::de::DeserializeOwned;
use serde::Deserialize;
use std::collections::BTreeMap;
use std::env;
use std::fs;
use std::io;
use std::net::IpAddr;
use std::path::Path;
use std::process::{Command, Output};
use std::time::{Duration, Instant};
use url::Url;

// Optional desktop services can wait on IPC. Keep the entire snapshot shorter than
// the Rust engine's three-second deadline and reap processes that stop responding.
struct Commands(Instant);

impl Commands {
    fn run(&self, name: &str, args: &[&str]) -> io::Result<Output> {
        let remaining = self.0.saturating_duration_since(Instant::now());
        if remaining <= Duration::from_millis(100) {
            return Err(io::Error::new(
                io::ErrorKind::TimedOut,
                "network metadata deadline",
            ));
        }
        let timeout = remaining
            .saturating_sub(Duration::from_millis(100))
            .min(Duration::from_millis(400));
        Command::new("timeout")
            .arg("--kill-after=0.1s")
            .arg(format!("{:.3}s", timeout.as_secs_f64()))
            .arg(name)
            .args(args)
            .env("LC_ALL", "C")
            .output()
    }

    fn text(&self, name: &str, args: &[&str]) -> Option<String> {
        let output = self.run(name, args).ok()?;
        output
            .status
            .success()
            .then(|| String::from_utf8_lossy(&output.stdout).into_owned())
    }

    fn ip<T: DeserializeOwned>(&self, args: &[&str]) -> Option<T> {
        let mut command = vec!["-j"];
        command.extend_from_slice(args);
        serde_json::from_str(&self.text("ip", &command)?).ok()
    }
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct Link {
    ifindex: u32,
    ifname: String,
    flags: Vec<String>,
    operstate: String,
    link_type: String,
    linkinfo: LinkInfo,
    mtu: u32,
    addr_info: Vec<Address>,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct LinkInfo {
    info_kind: String,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct Address {
    local: String,
    scope: String,
    tentative: bool,
    dadfailed: bool,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct Route {
    dst: String,
    dev: String,
    gateway: String,
    prefsrc: String,
    src: String,
    metric: u32,
}

fn tunnel_kind(info_kind: &str) -> bool {
    matches!(
        info_kind,
        "tun" | "wireguard" | "amneziawg" | "ovpn" | "ovpn-dco" | "xfrm" | "vti" | "vti6"
    )
}

fn tun_device_kind(flags: &str) -> Option<&'static str> {
    // This sysfs attribute is exported by the kernel TUN/TAP driver. Neither
    // a suggestive interface name nor generic POINTOPOINT/NOARP flags prove VPN.
    let flags = flags.trim();
    let bits = u32::from_str_radix(flags.strip_prefix("0x")?, 16).ok()?;
    match bits & 0x3 {
        0x1 => Some("tun"),
        0x2 => Some("tap"),
        _ => None,
    }
}

fn scoped_address(value: &str, index: u32, name: &str) -> Option<String> {
    // resolvectl may append #tls-server-name to a configured DNS-over-TLS address.
    let value = value.split('#').next()?.trim();
    let (address, zone) = value
        .split_once('%')
        .map_or((value, None), |(ip, id)| (ip, Some(id)));
    let ip = address.parse::<IpAddr>().ok()?;
    if ip.is_unspecified() || ip.is_multicast() {
        return None;
    }
    if matches!(ip, IpAddr::V6(v6) if v6.is_unicast_link_local()) {
        let scope = match zone {
            None => index,
            Some(id) if id == name && !name.is_empty() => index,
            Some(id) => id.parse::<u32>().ok().or_else(|| interface_index(id))?,
        };
        return (scope != 0).then(|| format!("{ip}%{scope}"));
    }
    Some(ip.to_string())
}

fn interface_index(name: &str) -> Option<u32> {
    let entry = fs::read_to_string(interface_path(name)?.join("ifindex")).ok()?;
    entry.trim().parse().ok()
}

fn interface_path(name: &str) -> Option<std::path::PathBuf> {
    let path = Path::new(name);
    if !matches!(
        path.components().collect::<Vec<_>>().as_slice(),
        [std::path::Component::Normal(_)]
    ) {
        return None;
    }
    Some(Path::new("/sys/class/net").join(path))
}

fn append_unique(items: &mut Vec<String>, value: String) {
    if !items.contains(&value) {
        items.push(value);
    }
}

fn parse_resolved_dns(output: &str) -> (BTreeMap<u32, Vec<String>>, Vec<String>) {
    let mut links = BTreeMap::<u32, Vec<String>>::new();
    let mut global = Vec::new();
    for line in output.lines() {
        let Some((link, servers)) = line.split_once(':') else {
            continue;
        };
        if link == "Global" {
            for server in servers
                .split_whitespace()
                .filter_map(|s| scoped_address(s, 0, ""))
            {
                append_unique(&mut global, server);
            }
            continue;
        }
        let Some((index, name)) = link.strip_prefix("Link ").and_then(|s| s.split_once(" ("))
        else {
            continue;
        };
        let Some(name) = name.strip_suffix(')') else {
            continue;
        };
        let Ok(index) = index.parse::<u32>() else {
            continue;
        };
        let entry = links.entry(index).or_default();
        for server in servers
            .split_whitespace()
            .filter_map(|s| scoped_address(s, index, name))
        {
            append_unique(entry, server);
        }
    }
    (links, global)
}

fn resolv_conf(output: &str) -> impl Iterator<Item = String> + '_ {
    output.lines().filter_map(|line| {
        let mut parts = line.split_whitespace();
        if parts.next()? != "nameserver" {
            return None;
        }
        scoped_address(parts.next()?, 0, "")
    })
}

fn metadata(link: Link) -> Adapter {
    let sysfs = interface_path(&link.ifname);
    let wireless = sysfs
        .as_ref()
        .is_some_and(|p| p.join("wireless").exists() || p.join("phy80211").exists());
    let tun_kind = sysfs
        .as_ref()
        .and_then(|path| fs::read_to_string(path.join("tun_flags")).ok())
        .and_then(|flags| tun_device_kind(&flags));
    let tunnel = tunnel_kind(&link.linkinfo.info_kind) || tun_kind.is_some();
    let kind = if wireless {
        "Wireless80211"
    } else if tunnel {
        "Tunnel"
    } else if link.link_type == "ether" {
        "Ethernet"
    } else {
        "Other"
    };
    let addresses = link
        .addr_info
        .iter()
        .filter(|a| a.scope != "host" && !a.tentative && !a.dadfailed)
        .filter_map(|a| scoped_address(&a.local, link.ifindex, &link.ifname))
        .collect();
    let has_flag = |flag: &str| link.flags.iter().any(|f| f == flag);
    let up = has_flag("UP")
        && (has_flag("LOWER_UP")
            || (!has_flag("NO-CARRIER") && matches!(link.operstate.as_str(), "UP" | "UNKNOWN")));
    let link_mbps = sysfs
        .and_then(|p| fs::read_to_string(p.join("speed")).ok())
        .and_then(|s| s.trim().parse::<f64>().ok())
        .filter(|&v| v.is_finite() && v > 0.0);
    Adapter {
        index: link.ifindex,
        ipv6_index: link.ifindex,
        name: link.ifname,
        description: if link.linkinfo.info_kind.is_empty() {
            tun_kind.unwrap_or_default().into()
        } else {
            link.linkinfo.info_kind
        },
        kind: kind.into(),
        up,
        addresses,
        mtu: link.mtu,
        metric: u32::MAX,
        link_mbps,
        tunnel,
        ..Default::default()
    }
}

fn proxy_url(value: &str) -> Option<Url> {
    let value = value.trim();
    let text = if value.contains("://") {
        value.to_owned()
    } else {
        format!("http://{value}")
    };
    let mut url = Url::parse(&text).ok()?;
    if !matches!(url.scheme(), "http" | "https" | "socks5" | "socks5h") || url.host_str().is_none()
    {
        return None;
    }
    url.set_path("");
    url.set_query(None);
    url.set_fragment(None);
    Some(url)
}

fn set_proxy(context: &mut Context, mut endpoint: Url, source: &str) {
    context.proxy_endpoint_with_auth = endpoint.to_string();
    let _ = endpoint.set_username("");
    let _ = endpoint.set_password(None);
    context.proxy_address = endpoint.to_string();
    context.proxy_enabled = true;
    context.proxy_source_name = source.to_owned();
}

fn gvariant_string(value: &str) -> Option<String> {
    let value = value.trim();
    let inner = value.strip_prefix('\'')?.strip_suffix('\'')?;
    Some(inner.replace("\\'", "'").replace("\\\\", "\\"))
}

fn read_proxy(commands: &Commands, context: &mut Context) {
    context.proxy_bypass = env::var("no_proxy")
        .ok()
        .or_else(|| env::var("NO_PROXY").ok())
        .unwrap_or_default();
    for name in ["https_proxy", "HTTPS_PROXY", "all_proxy", "ALL_PROXY"] {
        let Ok(value) = env::var(name) else { continue };
        if !value.trim().is_empty() {
            if let Some(endpoint) = proxy_url(&value) {
                set_proxy(context, endpoint, &format!("Linux: переменная {name}"));
            } else {
                context.proxy_enabled = true;
                context.proxy_source_name = format!("Linux: неверный адрес в {name}");
            }
            return;
        }
    }
    // GNOME and compatible desktops expose per-user settings on the session bus.
    if env::var_os("DBUS_SESSION_BUS_ADDRESS").is_none()
        || !env::var("XDG_CURRENT_DESKTOP")
            .unwrap_or_default()
            .to_ascii_lowercase()
            .split(':')
            .any(|name| matches!(name, "gnome" | "unity" | "cinnamon" | "budgie" | "ubuntu"))
    {
        return;
    }
    let settings = "org.gnome.system.proxy";
    let mode = commands
        .text("gsettings", &["get", settings, "mode"])
        .and_then(|s| gvariant_string(&s));
    match mode.as_deref() {
        Some("auto") => {
            // Presence only: a PAC URL might contain private tokens or intranet paths.
            context.pac_url = "настроен в GNOME".into();
            context.proxy_source_name = "GNOME: автоматический прокси (PAC не выполняется)".into();
        }
        Some("manual") => {
            context.proxy_bypass = commands
                .text("gsettings", &["get", settings, "ignore-hosts"])
                .map(|s| {
                    s.split('\'')
                        .skip(1)
                        .step_by(2)
                        .collect::<Vec<_>>()
                        .join(",")
                })
                .unwrap_or_default();
            for (schema, protocol) in [
                ("org.gnome.system.proxy.https", "http"),
                ("org.gnome.system.proxy.socks", "socks5h"),
            ] {
                let host = commands
                    .text("gsettings", &["get", schema, "host"])
                    .and_then(|s| gvariant_string(&s));
                let Some(host) = host.filter(|s| !s.is_empty()) else {
                    continue;
                };
                let Some(port) = commands
                    .text("gsettings", &["get", schema, "port"])
                    .and_then(|s| s.trim().parse::<u16>().ok())
                    .filter(|p| *p != 0)
                else {
                    continue;
                };
                let address = if matches!(host.parse::<IpAddr>(), Ok(IpAddr::V6(_))) {
                    format!("[{host}]")
                } else {
                    host
                };
                if let Some(endpoint) = proxy_url(&format!("{protocol}://{address}:{port}")) {
                    set_proxy(context, endpoint, "GNOME: ручная настройка прокси");
                    break;
                }
            }
        }
        _ => {}
    }
}

fn signal_percent(dbm: f64) -> u32 {
    (2.0 * (dbm + 100.0)).round().clamp(0.0, 100.0) as u32
}

fn read_wifi(commands: &Commands, context: &mut Context, iface: &str) {
    if let Some(link) = commands.text("iw", &["dev", iface, "link"]) {
        for line in link.lines().map(str::trim) {
            if let Some(mac) = line
                .strip_prefix("Connected to ")
                .and_then(|s| s.split_whitespace().next())
            {
                context.wifi_bssid = mac.to_owned();
            } else if let Some(name) = line.strip_prefix("SSID: ") {
                context.wifi_ssid = name.to_owned();
            } else if let Some(signal) = line
                .strip_prefix("signal: ")
                .and_then(|s| s.split_whitespace().next())
                .and_then(|s| s.parse::<f64>().ok())
            {
                context.wifi_signal = Some(signal_percent(signal));
            }
        }
    }
    if context.wifi_signal.is_none() {
        context.wifi_signal = fs::read_to_string("/proc/net/wireless")
            .ok()
            .and_then(|data| {
                let (_, values) = data
                    .lines()
                    .filter_map(|line| line.split_once(':'))
                    .find(|(name, _)| name.trim() == iface)?;
                let level = values.split_whitespace().nth(2)?.parse::<f64>().ok()?;
                (-120.0..0.0)
                    .contains(&level)
                    .then(|| signal_percent(level))
            });
    }
}

pub fn snapshot_for(ipv6_only: bool) -> Context {
    let commands = Commands(Instant::now() + Duration::from_millis(2600));
    let Some(links) = commands.ip::<Vec<Link>>(&["-d", "address", "show"]) else {
        return Context {
            error: "Не удалось получить интерфейсы Linux через iproute2".into(),
            ..Default::default()
        };
    };
    let mut context = Context {
        available: true,
        adapters: links
            .into_iter()
            .filter(|l| !l.flags.iter().any(|f| f == "LOOPBACK"))
            .take(256)
            .map(metadata)
            .collect(),
        ..Default::default()
    };

    let mut selected_route: Option<(usize, &str, &str, Route)> = None;
    let mut route_results = 0;
    let targets = route_targets(ipv6_only);
    for &target in targets {
        let family = if target == CONTROL_IPV6 { "-6" } else { "-4" };
        // Match our HTTPS probes, including policy rules restricted to TCP/443.
        // The kernel also applies UID rules to this local route lookup; guessing
        // from the main table's default would miss wg-quick and split routing.
        let result = commands.run(
            "ip",
            &[
                "-j", family, "route", "get", target, "ipproto", "tcp", "dport", "443",
            ],
        );
        let Ok(output) = result else { continue };
        if !output.status.success() {
            let error = String::from_utf8_lossy(&output.stderr);
            if error.contains("Network is unreachable") || error.contains("No route to host") {
                route_results += 1;
            }
            continue;
        }
        let Some(route) = serde_json::from_slice::<Vec<Route>>(&output.stdout)
            .ok()
            .and_then(|routes| routes.into_iter().next())
        else {
            continue;
        };
        route_results += 1;
        context.route_available = true;
        let Some(index) = context.adapters.iter().position(|a| a.name == route.dev) else {
            continue;
        };
        // If only one address family uses the tunnel, monitor that concrete
        // route. VpnTunnel describes RouteTarget/ExitIf, not all machine traffic.
        // A tunnel used solely for unrelated subnets remains only VpnActive.
        if selected_route.as_ref().is_none_or(|(current, _, _, _)| {
            !context.adapters[*current].tunnel && context.adapters[index].tunnel
        }) {
            selected_route = Some((index, family, target, route));
        }
    }
    let selected_index = selected_route.as_ref().map(|(index, _, _, _)| *index);
    if let Some((index, family, target, route)) = selected_route {
        let adapter = &context.adapters[index];
        context.route_target = target.to_owned();
        let source = if route.prefsrc.is_empty() {
            &route.src
        } else {
            &route.prefsrc
        };
        context.exit_ip = scoped_address(source, adapter.index, &adapter.name).unwrap_or_default();
        context.gateway =
            scoped_address(&route.gateway, adapter.index, &adapter.name).unwrap_or_default();
        context.route_prefix = commands
            .ip::<Vec<Route>>(&[
                family, "route", "get", "fibmatch", target, "ipproto", "tcp", "dport", "443",
            ])
            .and_then(|routes| routes.into_iter().next())
            .map(|r| r.dst)
            .filter(|s| !s.is_empty())
            .unwrap_or_default();
        if context.route_prefix == "default" {
            context.route_prefix = if family == "-4" { "0.0.0.0/0" } else { "::/0" }.into();
        }
    }
    if !context.route_available && route_results < targets.len() {
        context.available = false;
        context.error = "Не удалось проверить маршруты Linux через iproute2".into();
    }

    for family in ["-4", "-6"] {
        if let Some(defaults) =
            commands.ip::<Vec<Route>>(&[family, "route", "show", "table", "all", "default"])
        {
            for route in defaults {
                if let Some(link) = context.adapters.iter_mut().find(|a| a.name == route.dev) {
                    link.metric = route.metric.min(link.metric);
                    if let Some(ip) = scoped_address(&route.gateway, link.index, &link.name) {
                        append_unique(&mut link.gateways, ip);
                    }
                }
            }
        }
    }
    if let Some(index) = selected_index {
        let adapter = &mut context.adapters[index];
        if !context.gateway.is_empty() {
            adapter.gateways.retain(|a| a != &context.gateway);
            adapter.gateways.insert(0, context.gateway.clone());
        }
    }
    let (mut link_dns, global_dns) = commands
        .text("resolvectl", &["dns"])
        .map(|output| parse_resolved_dns(&output))
        .unwrap_or_default();
    if let Some(link) = selected_index.map(|index| &context.adapters[index]) {
        let dns = link_dns.entry(link.index).or_default();
        if dns.is_empty() {
            if let Some(servers) = commands.text(
                "nmcli",
                &[
                    "-g",
                    "IP4.DNS,IP6.DNS",
                    "--escape",
                    "no",
                    "device",
                    "show",
                    &link.name,
                ],
            ) {
                for server in servers
                    .lines()
                    .filter_map(|s| scoped_address(s, link.index, &link.name))
                {
                    append_unique(dns, server);
                }
            }
        }
    }
    for adapter in &mut context.adapters {
        adapter.dns = link_dns.remove(&adapter.index).unwrap_or_default();
    }
    if let Ok(conf) = fs::read_to_string("/etc/resolv.conf") {
        for server in resolv_conf(&conf) {
            append_unique(&mut context.system_dns, server);
        }
    }
    for server in global_dns {
        append_unique(&mut context.system_dns, server);
    }

    context.selected = selected_index.map(|index| context.adapters[index].clone());
    context.physical = context
        .selected
        .as_ref()
        .filter(|a| !a.tunnel)
        .cloned()
        .or_else(|| {
            context
                .adapters
                .iter()
                .filter(|a| a.up && !a.tunnel && !a.gateways.is_empty())
                .min_by_key(|a| a.metric)
                .cloned()
        });
    context.vpn_active = context.adapters.iter().any(|a| a.up && a.tunnel);
    context.vpn_tunnel = context.selected.as_ref().is_some_and(|a| a.tunnel);
    context.vpn_name = context
        .adapters
        .iter()
        .filter(|a| a.up && a.tunnel)
        .map(|a| a.name.as_str())
        .collect::<Vec<_>>()
        .join(", ");
    read_proxy(&commands, &mut context);
    if let Some(iface) = context
        .physical
        .as_ref()
        .filter(|a| a.kind == "Wireless80211")
        .map(|a| a.name.clone())
    {
        read_wifi(&commands, &mut context, &iface);
    }
    context
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resolved_keeps_link_local_dns_scope() {
        let (links, global) = parse_resolved_dns("Global: 9.9.9.9\nLink 2 (eth0): fe80::1%eth0 192.0.2.1\nLink 8 (wg0): 198.51.100.10#example.net");
        assert_eq!(global, ["9.9.9.9"]);
        assert_eq!(links[&2], ["fe80::1%2", "192.0.2.1"]);
        assert_eq!(links[&8], ["198.51.100.10"]);
    }

    #[test]
    fn only_known_tunnel_link_kinds_affect_the_vpn_decision() {
        assert!(tunnel_kind("wireguard"));
        assert!(tunnel_kind("amneziawg"));
        assert!(tunnel_kind("ovpn"));
        assert!(tunnel_kind("ovpn-dco"));
        assert!(tunnel_kind("tun"));
        assert!(!tunnel_kind("sit"));
        assert!(!tunnel_kind("ppp")); // PPP may be the internet uplink itself.
        assert!(!tunnel_kind("bridge"));
        assert!(!tunnel_kind("veth"));
    }

    #[test]
    fn kernel_tun_flags_require_an_actual_tun_or_tap_device() {
        assert_eq!(tun_device_kind("0x1001\n"), Some("tun"));
        assert_eq!(tun_device_kind("0x1002\n"), Some("tap"));
        assert_eq!(tun_device_kind("0x5101"), Some("tun"));
        for value in ["", "UP,POINTOPOINT", "0x0", "0x3", "0x1000", "garbage"] {
            assert_eq!(tun_device_kind(value), None);
        }
    }

    #[test]
    fn arbitrary_names_and_legacy_drivers_use_kernel_link_kind() {
        for kind in ["tun", "wireguard", "amneziawg", "ovpn", "ovpn-dco", "xfrm"] {
            let link: Link = serde_json::from_value(serde_json::json!({
                "ifindex":9001,"ifname":"friend-custom","link_type":"none",
                "flags":["UP","POINTOPOINT","LOWER_UP"],"operstate":"UNKNOWN",
                "linkinfo":{"info_kind":kind},
                "addr_info":[{"local":"10.88.0.2","scope":"global"}]
            }))
            .unwrap();
            let adapter = metadata(link);
            assert!(adapter.tunnel && adapter.up, "driver {kind}");
            assert_eq!(adapter.kind, "Tunnel");
        }
    }

    #[test]
    fn names_and_point_to_point_flags_alone_do_not_prove_a_vpn() {
        for kind in ["dummy", "bridge", "veth", "ppp", "sit", ""] {
            let link: Link = serde_json::from_value(serde_json::json!({
                "ifindex":9002,"ifname":"wg-vpn-tun","link_type":"none",
                "flags":["UP","POINTOPOINT","NOARP"],"operstate":"UNKNOWN",
                "linkinfo":{"info_kind":kind}
            }))
            .unwrap();
            assert!(!metadata(link).tunnel, "driver {kind}");
        }
    }

    #[test]
    fn disconnected_persistent_tun_is_detected_but_not_active() {
        for state in ["DOWN", "UNKNOWN"] {
            let link: Link = serde_json::from_value(serde_json::json!({
                "ifindex":9003,"ifname":"friend-inactive","link_type":"none",
                "flags":["NO-CARRIER","POINTOPOINT","NOARP","UP"],"operstate":state,
                "linkinfo":{"info_kind":"tun"}
            }))
            .unwrap();
            let adapter = metadata(link);
            assert!(adapter.tunnel);
            assert!(!adapter.up);
        }
    }

    // Explicitly opt in: this regression test creates devices/routes only in a
    // disposable network namespace, and sysfs mounts only in a private mount
    // namespace. It never needs a VPN peer, keys or external network access.
    #[cfg(target_arch = "x86_64")]
    #[test]
    #[ignore = "requires root/CAP_SYS_ADMIN, iproute2 and unshare"]
    fn kernel_namespace_regressions() {
        const TEST: &str = "network::linux::tests::kernel_namespace_regressions";
        if let Ok(case) = env::var("NETWATCH_LINUX_CASE") {
            namespace_case(&case);
            return;
        }
        for case in [
            "tun-custom",
            "tap-custom",
            "wireguard-policy",
            "https-policy",
            "private-split",
            "ipv6-tunnel",
            "ipv6-https-policy",
            "inactive-tun",
            "suggestive-ethernet-name",
            "dual-stack",
            "ipv4-only",
            "no-default-route",
        ] {
            let output = Command::new("unshare")
                .args(["--net", "--mount", "--fork", "--propagation", "private"])
                .arg(env::current_exe().unwrap())
                .args(["--exact", TEST, "--ignored", "--nocapture"])
                .env("NETWATCH_LINUX_CASE", case)
                .output()
                .unwrap();
            assert!(
                output.status.success(),
                "{case}:\n{}\n{}",
                String::from_utf8_lossy(&output.stdout),
                String::from_utf8_lossy(&output.stderr)
            );
            println!("PASS Linux namespace: {case}");
        }
    }

    #[cfg(target_arch = "x86_64")]
    fn namespace_case(case: &str) {
        use std::os::fd::AsRawFd;
        assert!(env::var_os("NETWATCH_LINUX_CASE").is_some());
        assert_ne!(
            fs::read_link("/proc/self/ns/net").unwrap(),
            fs::read_link("/proc/1/ns/net").unwrap(),
            "refusing to alter the host network namespace"
        );
        // unshare made mount propagation private before this helper was started.
        command("mount", &["-t", "sysfs", "sysfs", "/sys"]);
        command("ip", &["link", "add", "uplink0", "type", "dummy"]);
        command("ip", &["link", "set", "uplink0", "up"]);
        command("ip", &["address", "add", "192.0.2.2/24", "dev", "uplink0"]);
        if case != "no-default-route" {
            command(
                "ip",
                &[
                    "route",
                    "add",
                    "default",
                    "via",
                    "192.0.2.1",
                    "dev",
                    "uplink0",
                    "metric",
                    "100",
                ],
            );
        }
        let tunnel_name = "friend-custom";
        let mut tun_file = None;
        let plain_network = matches!(case, "dual-stack" | "ipv4-only" | "no-default-route");
        if case == "wireguard-policy" {
            command("ip", &["link", "add", tunnel_name, "type", "wireguard"]);
        } else if case == "suggestive-ethernet-name" {
            command("ip", &["link", "set", "uplink0", "name", "wg-vpn-tun"]);
        } else if !plain_network {
            let tap = case == "tap-custom";
            if case == "inactive-tun" {
                command("ip", &["tuntap", "add", "dev", tunnel_name, "mode", "tun"]);
            } else {
                // Create the interface with a live userspace endpoint. Only the
                // inactive case is persistent without an attached descriptor.
                let file = fs::OpenOptions::new()
                    .read(true)
                    .write(true)
                    .open("/dev/net/tun")
                    .unwrap();
                let mut ifreq = [0u8; 40];
                ifreq[..tunnel_name.len()].copy_from_slice(tunnel_name.as_bytes());
                let flags: u16 = 0x1000 | if tap { 0x2 } else { 0x1 };
                ifreq[16..18].copy_from_slice(&flags.to_ne_bytes());
                unsafe extern "C" {
                    fn ioctl(
                        fd: std::ffi::c_int,
                        request: std::ffi::c_ulong,
                        arg: *mut std::ffi::c_void,
                    ) -> std::ffi::c_int;
                }
                let result =
                    unsafe { ioctl(file.as_raw_fd(), 0x400454ca, ifreq.as_mut_ptr().cast()) };
                assert_eq!(result, 0, "TUNSETIFF: {}", io::Error::last_os_error());
                tun_file = Some(file);
            }
        }
        if case != "suggestive-ethernet-name" && !plain_network {
            command(
                "ip",
                &["address", "add", "10.88.0.2/24", "dev", tunnel_name],
            );
            command("ip", &["link", "set", tunnel_name, "up"]);
        }
        if case == "inactive-tun" {
            // Linkwatch publishes operstate asynchronously after descriptor close.
            let state_path = interface_path(tunnel_name).unwrap().join("operstate");
            let deadline = Instant::now() + Duration::from_secs(2);
            while fs::read_to_string(&state_path).unwrap().trim() != "down" {
                assert!(Instant::now() < deadline, "inactive TUN did not settle");
                std::thread::sleep(Duration::from_millis(20));
            }
        }
        match case {
            "dual-stack" => {
                for address in ["2001:db8:49::a/64", "2001:db8:49::b/64"] {
                    command(
                        "ip",
                        &["-6", "address", "add", address, "dev", "uplink0", "nodad"],
                    );
                }
                command(
                    "ip",
                    &[
                        "-6",
                        "route",
                        "add",
                        "default",
                        "via",
                        "fe80::1",
                        "dev",
                        "uplink0",
                        "src",
                        "2001:db8:49::b",
                    ],
                );
            }
            "tun-custom" | "tap-custom" => {
                command("ip", &["route", "replace", "default", "dev", tunnel_name]);
                // Simulate older/minimal link JSON without info_kind; the real
                // namespace kernel sysfs still positively identifies TUN/TAP.
                let commands = Commands(Instant::now() + Duration::from_secs(2));
                let mut links = commands
                    .ip::<Vec<Link>>(&["-d", "address", "show", "dev", tunnel_name])
                    .unwrap();
                links[0].linkinfo = LinkInfo::default();
                assert!(metadata(links.remove(0)).tunnel);
            }
            "wireguard-policy" => {
                command(
                    "ip",
                    &[
                        "route",
                        "add",
                        "default",
                        "dev",
                        tunnel_name,
                        "table",
                        "51820",
                    ],
                );
                command(
                    "ip",
                    &[
                        "rule",
                        "add",
                        "pref",
                        "1000",
                        "lookup",
                        "main",
                        "suppress_prefixlength",
                        "0",
                    ],
                );
                command(
                    "ip",
                    &[
                        "rule", "add", "pref", "1001", "not", "fwmark", "51820", "lookup", "51820",
                    ],
                );
            }
            "https-policy" => {
                command(
                    "ip",
                    &[
                        "route",
                        "add",
                        "default",
                        "dev",
                        tunnel_name,
                        "table",
                        "123",
                    ],
                );
                command(
                    "ip",
                    &[
                        "rule", "add", "pref", "100", "ipproto", "tcp", "dport", "443", "lookup",
                        "123",
                    ],
                );
            }
            "private-split" => {
                command("ip", &["route", "add", "10.99.0.0/16", "dev", tunnel_name]);
            }
            "ipv6-tunnel" | "ipv6-https-policy" => {
                command(
                    "ip",
                    &[
                        "-6",
                        "address",
                        "add",
                        "fd77::2/64",
                        "dev",
                        tunnel_name,
                        "nodad",
                    ],
                );
                if case == "ipv6-tunnel" {
                    command("ip", &["-6", "route", "add", "default", "dev", tunnel_name]);
                } else {
                    command(
                        "ip",
                        &[
                            "-6",
                            "address",
                            "add",
                            "2001:db8:2::2/64",
                            "dev",
                            "uplink0",
                            "nodad",
                        ],
                    );
                    command(
                        "ip",
                        &[
                            "-6",
                            "route",
                            "add",
                            "default",
                            "via",
                            "2001:db8:2::1",
                            "dev",
                            "uplink0",
                        ],
                    );
                    command(
                        "ip",
                        &[
                            "-6",
                            "route",
                            "add",
                            "default",
                            "dev",
                            tunnel_name,
                            "table",
                            "123",
                        ],
                    );
                    command(
                        "ip",
                        &[
                            "-6", "rule", "add", "pref", "100", "ipproto", "tcp", "dport", "443",
                            "lookup", "123",
                        ],
                    );
                }
            }
            _ => {}
        }
        let context = super::super::snapshot();
        assert!(context.available, "{case}: {}", context.error);
        if case == "no-default-route" {
            assert!(!context.route_available && context.selected.is_none());
            return;
        }
        assert!(context.route_available);
        if plain_network {
            assert_eq!(context.route_target, "1.1.1.1");
            assert_eq!(context.exit_ip, "192.0.2.2");
            let strict = snapshot_for(true);
            assert!(strict.available, "{case}: {}", strict.error);
            assert!(strict
                .adapters
                .iter()
                .any(|nic| nic.addresses.iter().any(|ip| ip == "192.0.2.2")));
            if case == "dual-stack" {
                let nic = strict.selected.as_ref().unwrap();
                assert!(strict.route_available);
                assert_eq!(strict.route_target, CONTROL_IPV6);
                assert_eq!(strict.local_ipv6(), "2001:db8:49::b");
                assert_eq!(strict.gateway_ipv6(), format!("fe80::1%{}", nic.ipv6_index));
                assert!(nic.addresses.iter().any(|ip| ip == "2001:db8:49::a"));
            } else {
                assert!(!strict.route_available && strict.selected.is_none());
                assert!(strict.local_ipv6().is_empty() && strict.gateway_ipv6().is_empty());
            }
            return;
        }
        let selected = context.selected.as_ref().unwrap();
        if matches!(
            case,
            "private-split" | "inactive-tun" | "suggestive-ethernet-name"
        ) {
            assert!(!context.vpn_tunnel, "{case}: {context:?}");
            assert_eq!(
                context.vpn_active,
                case == "private-split",
                "{case}: {context:?}"
            );
            assert_eq!(
                selected.name,
                if case == "suggestive-ethernet-name" {
                    "wg-vpn-tun"
                } else {
                    "uplink0"
                }
            );
        } else {
            assert!(
                context.vpn_active && context.vpn_tunnel,
                "{case}: {context:?}"
            );
            assert_eq!(selected.name, tunnel_name);
            assert_eq!(context.vpn_name, tunnel_name);
            assert_eq!(context.physical.as_ref().unwrap().name, "uplink0");
            if case.starts_with("ipv6-") {
                assert_eq!(context.route_target, CONTROL_IPV6);
                assert_eq!(context.exit_ip, "fd77::2");
                assert_eq!(context.route_prefix, "::/0");
            } else {
                assert_eq!(context.route_target, "1.1.1.1");
                assert_eq!(context.exit_ip, "10.88.0.2");
                assert_eq!(context.route_prefix, "0.0.0.0/0");
            }
        }
        drop(tun_file);
    }

    #[cfg(target_arch = "x86_64")]
    fn command(name: &str, args: &[&str]) {
        let result = Command::new(name).args(args).output().unwrap();
        assert!(
            result.status.success(),
            "{name} {args:?}: {}",
            String::from_utf8_lossy(&result.stderr)
        );
    }

    #[test]
    fn proxy_credentials_stay_out_of_context_and_bypass_is_respected() {
        let mut ctx = Context {
            proxy_bypass: ".example.com,other.test:80".into(),
            ..Default::default()
        };
        let url = proxy_url("http://user:exampleSecret@127.0.0.1:8080/a?token=xyz").unwrap();
        set_proxy(&mut ctx, url, "Linux: test");
        let output = serde_json::to_string(&ctx).unwrap();
        assert!(!output.contains("exampleSecret"));
        assert!(!output.contains("token"));
        assert!(ctx.proxy_endpoint().unwrap().contains("exampleSecret"));
        assert!(ctx.proxy_bypasses("sub.example.com"));
        assert!(!ctx.proxy_bypasses("notexample.com"));
        assert!(!ctx.proxy_bypasses("other.test"));
    }
}

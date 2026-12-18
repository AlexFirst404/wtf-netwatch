use serde::{Deserialize, Serialize};
#[cfg(windows)]
use std::net::{IpAddr, Ipv4Addr, Ipv6Addr};

#[cfg(target_os = "linux")]
#[path = "network_linux.rs"]
mod linux;
#[cfg(target_os = "linux")]
pub use linux::snapshot_for;

const CONTROL_IPV6: &str = "2606:4700:4700::1111";
fn route_targets(ipv6_only: bool) -> &'static [&'static str] {
    if ipv6_only {
        &[CONTROL_IPV6]
    } else {
        &["1.1.1.1", CONTROL_IPV6]
    }
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct Adapter {
    pub index: u32,
    pub ipv6_index: u32,
    pub name: String,
    pub description: String,
    pub kind: String,
    pub up: bool,
    pub addresses: Vec<String>,
    pub gateways: Vec<String>,
    pub dns: Vec<String>,
    pub metric: u32,
    pub mtu: u32,
    pub link_mbps: Option<f64>,
    pub tunnel: bool,
}
#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct Context {
    pub available: bool,
    pub error: String,
    pub adapters: Vec<Adapter>,
    pub selected: Option<Adapter>,
    pub physical: Option<Adapter>,
    pub exit_ip: String,
    pub gateway: String,
    pub route_available: bool,
    pub route_prefix: String,
    pub route_target: String,
    pub vpn_active: bool,
    pub vpn_tunnel: bool,
    pub vpn_name: String,
    pub proxy_enabled: bool,
    pub proxy_address: String,
    #[serde(skip)]
    pub(crate) proxy_endpoint_with_auth: String,
    #[serde(skip_serializing)]
    pub proxy_bypass: String,
    pub proxy_source_name: String,
    pub pac_url: String,
    pub wifi_ssid: String,
    pub wifi_bssid: String,
    pub wifi_signal: Option<u32>,
    pub system_dns: Vec<String>,
}
impl Context {
    // Both GetBestRoute2 and ip route get report the chosen source. The first
    // address in the adapter inventory may be IPv4 or a different privacy address.
    fn route_ipv6(&self, value: &str) -> String {
        let Ok(address) = format!("[{value}]:0").parse::<std::net::SocketAddrV6>() else {
            return String::new();
        };
        let ip = address.ip();
        if ip.is_unspecified()
            || ip.is_loopback()
            || ip.is_multicast()
            || ip.to_ipv4_mapped().is_some()
        {
            return String::new();
        }
        if ip.is_unicast_link_local() {
            let scope = match address.scope_id() {
                0 => self.selected.as_ref().map_or(0, |nic| nic.ipv6_index),
                index => index,
            };
            if scope == 0 {
                return String::new();
            }
            return format!("{ip}%{scope}");
        }
        ip.to_string()
    }

    pub fn local_ipv6(&self) -> String {
        self.route_ipv6(&self.exit_ip)
    }

    pub fn gateway_ipv6(&self) -> String {
        self.route_ipv6(&self.gateway)
    }

    pub fn dns_servers(&self) -> Vec<String> {
        let mut dns = self
            .selected
            .as_ref()
            .map(|a| a.dns.clone())
            .unwrap_or_default();
        for d in &self.system_dns {
            if !dns.contains(d) {
                dns.push(d.clone())
            }
        }
        for a in self.adapters.iter().filter(|a| a.up) {
            for d in &a.dns {
                if !dns.contains(d) {
                    dns.push(d.clone())
                }
            }
        }
        dns
    }
    pub fn link_up(&self) -> bool {
        self.adapters
            .iter()
            .any(|a| a.up && !a.addresses.is_empty())
    }
    pub fn proxy_endpoint(&self) -> Option<String> {
        if !self.proxy_enabled {
            return None;
        }
        if !self.proxy_endpoint_with_auth.is_empty() {
            return Some(self.proxy_endpoint_with_auth.clone());
        }
        let s = &self.proxy_address;
        let part = if s.contains('=') {
            ["https=", "http=", "socks="].iter().find_map(|prefix| {
                s.split(';')
                    .map(str::trim)
                    .find_map(|v| v.strip_prefix(prefix).map(|p| (*prefix, p)))
            })
        } else {
            Some(("", s.as_str()))
        }?;
        if part.1.trim().is_empty() {
            return None;
        }
        let result = if part.1.contains("://") {
            part.1.to_owned()
        } else {
            format!(
                "{}://{}",
                if part.0 == "socks=" {
                    "socks5h"
                } else {
                    "http"
                },
                part.1
            )
        };
        let parsed = url::Url::parse(&result).ok()?;
        if !matches!(parsed.scheme(), "http" | "https" | "socks5" | "socks5h")
            || parsed.host_str().is_none()
        {
            return None;
        }
        Some(result)
    }

    pub fn proxy_source(&self) -> &str {
        if !self.proxy_source_name.is_empty() {
            return &self.proxy_source_name;
        }
        if cfg!(windows) && self.proxy_enabled {
            "Windows: явный прокси"
        } else if cfg!(windows) && !self.pac_url.is_empty() {
            "Windows: PAC, не выполняется"
        } else {
            "Явный прокси не обнаружен"
        }
    }

    pub fn proxy_bypasses(&self, host: &str) -> bool {
        let host = host.trim_end_matches('.').to_ascii_lowercase();
        self.proxy_bypass.split([',', ';']).any(|rule| {
            let rule = rule.trim().to_ascii_lowercase();
            if rule == "*" {
                return true;
            }
            if rule == "<local>" {
                return !host.contains('.') && !host.contains(':');
            }
            // Only HTTPS uses these probes. A rule for another port does not apply.
            let rule = rule.strip_suffix(":443").unwrap_or(&rule);
            let suffix = rule.trim_start_matches("*.").trim_start_matches('.');
            !suffix.is_empty()
                && (host == suffix || host.strip_suffix(suffix).is_some_and(|s| s.ends_with('.')))
        })
    }
}
#[cfg(any(windows, test))]
fn looks_tunnel(name: &str, description: &str, kind: u32) -> bool {
    if matches!(kind, 23 | 131) {
        return true;
    }
    let tag = format!("{name} {description}").to_lowercase();
    [
        "vpn",
        "wintun",
        "wireguard",
        "tailscale",
        "zerotier",
        "warp",
        "openvpn",
        "tap-windows",
        "tun2socks",
        "sing-box",
        "clash",
        "v2ray",
    ]
    .iter()
    .any(|s| tag.contains(s))
}
pub fn snapshot() -> Context {
    snapshot_for(false)
}

#[cfg(not(any(windows, target_os = "linux")))]
pub fn snapshot_for(_ipv6_only: bool) -> Context {
    Context {
        error: "Снимок сети не поддерживается на этой платформе".into(),
        ..Default::default()
    }
}

#[cfg(windows)]
pub fn snapshot_for(ipv6_only: bool) -> Context {
    unsafe { windows_snapshot(ipv6_only) }
}

#[cfg(windows)]
unsafe fn windows_snapshot(ipv6_only: bool) -> Context {
    use std::{mem::size_of, ptr::null};
    use windows_sys::Win32::{
        NetworkManagement::{IpHelper::*, Ndis::IfOperStatusUp},
        Networking::WinSock::*,
    };
    let mut c = Context::default();
    // A u64 allocation supplies the alignment required by the Windows linked structures.
    let mut size = 24_000u32;
    let mut memory = Vec::<u64>::new();
    let mut status = 111;
    for _ in 0..3 {
        memory.resize((size as usize).div_ceil(8), 0);
        status = GetAdaptersAddresses(
            AF_UNSPEC as u32,
            GAA_FLAG_INCLUDE_GATEWAYS,
            null(),
            memory.as_mut_ptr().cast(),
            &mut size,
        );
        if status != 111 {
            break;
        }
        if size > 2_000_000 {
            break;
        }
    }
    if status != 0 {
        c.error = format!("GetAdaptersAddresses: Windows {status}");
        return c;
    }
    let mut ptr = memory.as_ptr().cast::<IP_ADAPTER_ADDRESSES_LH>();
    while !ptr.is_null() && c.adapters.len() < 256 {
        let a = &*ptr;
        ptr = a.Next;
        if a.IfType == 24 {
            continue;
        }
        let mut row = Adapter {
            index: a.Anonymous1.Anonymous.IfIndex,
            ipv6_index: a.Ipv6IfIndex,
            name: wide(a.FriendlyName),
            description: wide(a.Description),
            kind: match a.IfType {
                71 => "Wireless80211",
                6 => "Ethernet",
                23 => "PPP",
                131 => "Tunnel",
                _ => "Other",
            }
            .into(),
            up: a.OperStatus == IfOperStatusUp,
            metric: if ipv6_only {
                a.Ipv6Metric
            } else {
                a.Ipv4Metric.min(a.Ipv6Metric)
            },
            mtu: a.Mtu,
            link_mbps: (a.TransmitLinkSpeed > 0).then_some(a.TransmitLinkSpeed as f64 / 1e6),
            ..Default::default()
        };
        row.tunnel = looks_tunnel(&row.name, &row.description, a.IfType);
        let mut p = a.FirstUnicastAddress;
        let mut limit = 0;
        while !p.is_null() && limit < 128 {
            limit += 1;
            let u = &*p;
            p = u.Next;
            if let Some(ip) = socket_ip(u.Address.lpSockaddr) {
                row.addresses
                    .push(socket_text(u.Address.lpSockaddr).unwrap_or_else(|| ip.to_string()));
            }
        }
        let mut p = a.FirstGatewayAddress;
        let mut limit = 0;
        while !p.is_null() && limit < 128 {
            limit += 1;
            let g = &*p;
            p = g.Next;
            if let Some(ip) = socket_ip(g.Address.lpSockaddr) {
                if !ip.is_unspecified() {
                    row.gateways
                        .push(socket_text(g.Address.lpSockaddr).unwrap_or_else(|| ip.to_string()));
                }
            }
        }
        let mut p = a.FirstDnsServerAddress;
        let mut limit = 0;
        while !p.is_null() && limit < 128 {
            limit += 1;
            let d = &*p;
            p = d.Next;
            if let Some(ip) = socket_ip(d.Address.lpSockaddr) {
                row.dns
                    .push(socket_text(d.Address.lpSockaddr).unwrap_or_else(|| ip.to_string()));
            }
        }
        c.adapters.push(row);
    }
    c.available = true;
    // GetBestRoute2 applies both prefix specificity and effective interface/route metrics.
    for &target in route_targets(ipv6_only) {
        let dest = inet(target.parse().unwrap());
        let mut route = MIB_IPFORWARD_ROW2::default();
        let mut source = SOCKADDR_INET::default();
        if GetBestRoute2(null(), 0, null(), &dest, 0, &mut route, &mut source) == 0 {
            c.route_available = true;
            c.route_target = target.into();
            c.exit_ip = socket_text((&source as *const SOCKADDR_INET).cast()).unwrap_or_default();
            c.gateway = if socket_ip((&route.NextHop as *const SOCKADDR_INET).cast())
                .is_some_and(|x| !x.is_unspecified())
            {
                socket_text((&route.NextHop as *const SOCKADDR_INET).cast()).unwrap_or_default()
            } else {
                String::new()
            };
            c.route_prefix = format!(
                "{}/{}",
                socket_ip((&route.DestinationPrefix.Prefix as *const SOCKADDR_INET).cast())
                    .map(|x| x.to_string())
                    .unwrap_or_default(),
                route.DestinationPrefix.PrefixLength
            );
            c.selected = c
                .adapters
                .iter()
                .find(|a| {
                    if target == CONTROL_IPV6 {
                        a.ipv6_index == route.InterfaceIndex
                    } else {
                        a.index == route.InterfaceIndex
                    }
                })
                .cloned();
            if c.selected.is_some() {
                break;
            }
        }
    }
    c.physical = c
        .selected
        .as_ref()
        .filter(|a| !a.tunnel)
        .cloned()
        .or_else(|| {
            c.adapters
                .iter()
                .filter(|a| a.up && !a.tunnel && !a.gateways.is_empty())
                .min_by_key(|a| a.metric)
                .cloned()
        });
    c.vpn_active = c.adapters.iter().any(|a| a.up && a.tunnel);
    c.vpn_tunnel = c.selected.as_ref().is_some_and(|a| a.tunnel);
    c.vpn_name = c
        .adapters
        .iter()
        .filter(|a| a.up && a.tunnel)
        .map(|a| a.name.as_str())
        .collect::<Vec<_>>()
        .join(", ");
    c.proxy_enabled = reg_dword("ProxyEnable") == Some(1);
    c.proxy_address = reg_string("ProxyServer");
    c.proxy_bypass = reg_string("ProxyOverride");
    c.pac_url = reg_string("AutoConfigURL");
    if c.physical
        .as_ref()
        .is_some_and(|a| a.kind == "Wireless80211")
    {
        wifi(&mut c);
    }
    let _ = size_of::<SOCKADDR_IN>();
    c
}
#[cfg(windows)]
unsafe fn wide(p: *const u16) -> String {
    if p.is_null() {
        return String::new();
    }
    let mut n = 0;
    while n < 8192 && *p.add(n) != 0 {
        n += 1;
    }
    String::from_utf16_lossy(std::slice::from_raw_parts(p, n))
}
#[cfg(windows)]
unsafe fn socket_ip(p: *const windows_sys::Win32::Networking::WinSock::SOCKADDR) -> Option<IpAddr> {
    use windows_sys::Win32::Networking::WinSock::*;
    if p.is_null() {
        return None;
    }
    match (*p).sa_family {
        AF_INET => Some(
            Ipv4Addr::from(
                (*(p.cast::<SOCKADDR_IN>()))
                    .sin_addr
                    .S_un
                    .S_addr
                    .to_ne_bytes(),
            )
            .into(),
        ),
        AF_INET6 => Some(Ipv6Addr::from((*(p.cast::<SOCKADDR_IN6>())).sin6_addr.u.Byte).into()),
        _ => None,
    }
}
#[cfg(windows)]
unsafe fn socket_text(
    p: *const windows_sys::Win32::Networking::WinSock::SOCKADDR,
) -> Option<String> {
    use windows_sys::Win32::Networking::WinSock::*;
    let ip = socket_ip(p)?;
    if (*p).sa_family == AF_INET6 {
        let scope = (*(p.cast::<SOCKADDR_IN6>())).Anonymous.sin6_scope_id;
        if scope > 0 {
            return Some(format!("{ip}%{scope}"));
        }
    }
    Some(ip.to_string())
}
#[cfg(windows)]
unsafe fn inet(ip: IpAddr) -> windows_sys::Win32::Networking::WinSock::SOCKADDR_INET {
    use windows_sys::Win32::Networking::WinSock::*;
    match ip {
        IpAddr::V4(ip) => {
            let mut a = SOCKADDR_IN {
                sin_family: AF_INET,
                ..Default::default()
            };
            a.sin_addr.S_un.S_addr = u32::from_ne_bytes(ip.octets());
            SOCKADDR_INET { Ipv4: a }
        }
        IpAddr::V6(ip) => {
            let mut a = SOCKADDR_IN6 {
                sin6_family: AF_INET6,
                ..Default::default()
            };
            a.sin6_addr.u.Byte = ip.octets();
            SOCKADDR_INET { Ipv6: a }
        }
    }
}
#[cfg(windows)]
unsafe fn registry(name: &str, flag: u32) -> Option<Vec<u8>> {
    use windows_sys::Win32::System::Registry::*;
    let key: Vec<u16> = r"Software\Microsoft\Windows\CurrentVersion\Internet Settings"
        .encode_utf16()
        .chain(Some(0))
        .collect();
    let name: Vec<u16> = name.encode_utf16().chain(Some(0)).collect();
    let mut size = 0;
    if RegGetValueW(
        HKEY_CURRENT_USER,
        key.as_ptr(),
        name.as_ptr(),
        flag,
        std::ptr::null_mut(),
        std::ptr::null_mut(),
        &mut size,
    ) != 0
        || size > 65536
    {
        return None;
    }
    let mut data = vec![0u8; size as usize];
    (RegGetValueW(
        HKEY_CURRENT_USER,
        key.as_ptr(),
        name.as_ptr(),
        flag,
        std::ptr::null_mut(),
        data.as_mut_ptr().cast(),
        &mut size,
    ) == 0)
        .then_some(data)
}
#[cfg(windows)]
unsafe fn reg_string(name: &str) -> String {
    registry(name, windows_sys::Win32::System::Registry::RRF_RT_REG_SZ)
        .map(|b| {
            String::from_utf16_lossy(
                &b.as_chunks::<2>()
                    .0
                    .iter()
                    .map(|s| u16::from_le_bytes([s[0], s[1]]))
                    .take_while(|x| *x != 0)
                    .collect::<Vec<_>>(),
            )
        })
        .unwrap_or_default()
}
#[cfg(windows)]
unsafe fn reg_dword(name: &str) -> Option<u32> {
    let b = registry(name, windows_sys::Win32::System::Registry::RRF_RT_REG_DWORD)?;
    Some(u32::from_le_bytes(b.get(..4)?.try_into().ok()?))
}
#[cfg(windows)]
unsafe fn wifi(c: &mut Context) {
    use std::ptr::{null, null_mut};
    use windows_sys::Win32::NetworkManagement::WiFi::*;
    let mut handle = null_mut();
    let mut version = 0;
    if WlanOpenHandle(2, null(), &mut version, &mut handle) != 0 {
        return;
    }
    let mut list = null_mut();
    if WlanEnumInterfaces(handle, null(), &mut list) == 0 && !list.is_null() {
        let rows = std::slice::from_raw_parts(
            (*list).InterfaceInfo.as_ptr(),
            (*list).dwNumberOfItems.min(64) as usize,
        );
        for row in rows {
            let mut size = 0;
            let mut data = null_mut();
            let mut kind = 0;
            if WlanQueryInterface(
                handle,
                &row.InterfaceGuid,
                wlan_intf_opcode_current_connection,
                null(),
                &mut size,
                &mut data,
                &mut kind,
            ) == 0
                && !data.is_null()
            {
                if size as usize >= std::mem::size_of::<WLAN_CONNECTION_ATTRIBUTES>() {
                    let a =
                        &(*(data.cast::<WLAN_CONNECTION_ATTRIBUTES>())).wlanAssociationAttributes;
                    c.wifi_ssid = String::from_utf8_lossy(
                        &a.dot11Ssid.ucSSID[..(a.dot11Ssid.uSSIDLength as usize).min(32)],
                    )
                    .into_owned();
                    c.wifi_bssid = a
                        .dot11Bssid
                        .iter()
                        .map(|b| format!("{b:02x}"))
                        .collect::<Vec<_>>()
                        .join(":");
                    c.wifi_signal = Some(a.wlanSignalQuality);
                }
                WlanFreeMemory(data);
                break;
            }
        }
        WlanFreeMemory(list.cast());
    }
    WlanCloseHandle(handle, null());
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn strict_route_lookup_only_uses_the_ipv6_destination() {
        assert_eq!(route_targets(false), ["1.1.1.1", "2606:4700:4700::1111"]);
        assert_eq!(route_targets(true), ["2606:4700:4700::1111"]);
    }

    #[test]
    fn ipv6_route_preserves_selected_source_and_scopes_next_hop() {
        let mut c = Context {
            route_available: true,
            route_target: CONTROL_IPV6.into(),
            exit_ip: "2001:db8::b".into(),
            gateway: "fe80::1".into(),
            selected: Some(Adapter {
                index: 4,
                ipv6_index: 16,
                addresses: vec![
                    "192.0.2.1".into(),
                    "2001:db8::a".into(),
                    "2001:db8::b".into(),
                ],
                gateways: vec!["192.0.2.254".into(), "fe80::1".into()],
                ..Default::default()
            }),
            ..Default::default()
        };
        assert_eq!(c.local_ipv6(), "2001:db8::b");
        assert_eq!(c.gateway_ipv6(), "fe80::1%16");
        c.gateway = "fe80::2%10".into();
        assert_eq!(c.gateway_ipv6(), "fe80::2%10");
        for invalid in ["", "192.0.2.1", "::ffff:192.0.2.1", "::1", "::", "ff02::1"] {
            c.exit_ip = invalid.into();
            c.gateway = invalid.into();
            assert!(c.local_ipv6().is_empty());
            assert!(c.gateway_ipv6().is_empty());
        }
    }

    #[test]
    fn two_physical_nics_do_not_imply_vpn() {
        assert!(!looks_tunnel("Ethernet 2", "Intel Ethernet", 6));
        assert!(!looks_tunnel("Wi-Fi", "MediaTek wireless", 71));
        assert!(looks_tunnel("vpn0", "Wintun", 6));
    }
    #[test]
    fn proxy_protocol_and_no_proxy() {
        let mut c = Context {
            proxy_address: "https=localhost:8888;socks=localhost:1080".into(),
            ..Default::default()
        };
        assert!(c.proxy_endpoint().is_none());
        c.proxy_enabled = true;
        assert_eq!(c.proxy_endpoint().unwrap(), "http://localhost:8888");
        c.proxy_address = "socks=localhost:1080".into();
        assert_eq!(c.proxy_endpoint().unwrap(), "socks5h://localhost:1080");
    }
}

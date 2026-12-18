use crate::{
    diagnosis::{self, Evidence},
    logging,
    network::{self, Context},
    probes::{self, ProbeResult},
};
use chrono::{Local, SecondsFormat};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::{
    collections::{HashMap, VecDeque},
    sync::{Arc, Mutex, OnceLock, RwLock},
    time::{Duration, Instant},
};
use tokio::task::JoinHandle;
use tokio_util::sync::CancellationToken;

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(default, rename_all = "PascalCase")]
pub struct Config {
    pub pulse_seconds: u64,
    pub full_seconds: u64,
    pub heavy_minutes: u64,
    pub alert_latency_ms: u64,
    pub alert_jitter_ms: u64,
    pub alert_loss_pct: f64,
    pub log_keep_days: u64,
    pub log_dir: String,
    pub site_check_enabled: bool,
    pub site_check_minutes: u64,
    pub sites: Vec<String>,
    pub speed_test_enabled: bool,
    pub speed_test_minutes: u64,
    pub ipv6_only: bool,
    pub ipv6_enabled: bool,
    pub ipv6_minutes: u64,
    pub ipv6_source: String,
    pub ipv6_target: String,
}
impl Default for Config {
    fn default() -> Self {
        Self {
            pulse_seconds: 1,
            full_seconds: 15,
            heavy_minutes: 5,
            alert_latency_ms: 1500,
            alert_jitter_ms: 300,
            alert_loss_pct: 20.,
            log_keep_days: 14,
            log_dir: String::new(),
            site_check_enabled: true,
            site_check_minutes: 5,
            sites: vec![
                "https://www.google.com".into(),
                "https://ya.ru".into(),
                "https://github.com".into(),
            ],
            speed_test_enabled: false,
            speed_test_minutes: 60,
            ipv6_only: false,
            ipv6_enabled: false,
            ipv6_minutes: 5,
            ipv6_source: "all".into(),
            ipv6_target: "https://example.com/".into(),
        }
    }
}
impl Config {
    fn parse(value: Value) -> Result<Self, String> {
        let mut c: Self =
            serde_json::from_value(value).map_err(|e| format!("Настройки ядра: {e}"))?;
        c.pulse_seconds = c.pulse_seconds.clamp(1, 60);
        c.full_seconds = c.full_seconds.clamp(3, 3600);
        c.heavy_minutes = c.heavy_minutes.clamp(1, 1440);
        c.site_check_minutes = c.site_check_minutes.clamp(1, 1440);
        c.speed_test_minutes = c.speed_test_minutes.clamp(5, 10080);
        c.ipv6_minutes = c.ipv6_minutes.clamp(1, 1440);
        c.alert_latency_ms = c.alert_latency_ms.clamp(20, 60000);
        c.alert_jitter_ms = c.alert_jitter_ms.clamp(5, 60000);
        c.alert_loss_pct = c.alert_loss_pct.clamp(1., 100.);
        if c.sites.len() > 64 {
            return Err("Допускается не больше 64 сайтов для фоновых проверок".into());
        }
        for site in &c.sites {
            probes::validate_url(site)?;
        }
        if c.log_keep_days > 36500 {
            return Err("Срок хранения слишком велик; 0 означает без срока".into());
        }
        Ok(c)
    }
}
struct Engine {
    config: Arc<RwLock<Config>>,
    token: CancellationToken,
    jobs: Vec<JoinHandle<()>>,
}
static ENGINE: OnceLock<Mutex<Option<Engine>>> = OnceLock::new();
fn engine() -> &'static Mutex<Option<Engine>> {
    ENGINE.get_or_init(|| Mutex::new(None))
}
fn stamp() -> String {
    Local::now().to_rfc3339_opts(SecondsFormat::Millis, false)
}
fn send(kind: &str, data: Value) {
    logging::record(kind, &data);
    crate::emit(kind, data, None);
}

fn send_measurement(kind: &str, mut data: Value, ipv6_only: bool) {
    data["Ipv6Only"] = json!(ipv6_only);
    send(kind, data);
}

pub fn start(value: Value) -> Result<Value, String> {
    let c = Config::parse(value)?;
    let mut engine = engine().lock().map_err(|_| "Ядро недоступно")?;
    if let Some(e) = engine.as_mut() {
        logging::configure(&c.log_dir, c.log_keep_days)?;
        e.apply(c);
        return Ok(json!({"Running":true,"AlreadyStarted":true}));
    }
    logging::configure(&c.log_dir, c.log_keep_days)?;
    crate::queue()
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .clear();
    *engine = Some(spawn_workers(c));
    send(
        "log",
        json!({"Level":"info","Message":"Rust-ядро запущено: независимые пробы, проверяемый TLS и структурированные журналы.","Version":env!("CARGO_PKG_VERSION"),"At":stamp()}),
    );
    Ok(json!({"Running":true,"Engine":"Rust"}))
}

fn spawn_workers(c: Config) -> Engine {
    let config = Arc::new(RwLock::new(c));
    let context = Arc::new(RwLock::new(Context::default()));
    let token = CancellationToken::new();
    let urgent = Arc::new(tokio::sync::Notify::new());
    let jobs = vec![
        crate::runtime().spawn(full_worker(
            config.clone(),
            context.clone(),
            token.clone(),
            urgent.clone(),
        )),
        crate::runtime().spawn(pulse_worker(
            config.clone(),
            context.clone(),
            token.clone(),
            urgent,
        )),
        crate::runtime().spawn(extras_worker(config.clone(), token.clone())),
        crate::runtime().spawn(ipv6_worker(config.clone(), context, token.clone())),
    ];
    Engine {
        config,
        token,
        jobs,
    }
}

impl Engine {
    fn apply(&mut self, next: Config) {
        let mut current = self.config.write().unwrap_or_else(|e| e.into_inner());
        if current.ipv6_only == next.ipv6_only {
            *current = next;
            return;
        }
        // Interrupt probes, including a sleeping full cycle. Never reuse the
        // old route, pulse quality window or outage state under the new mode.
        drop(current);
        self.token.cancel();
        logging::record(
            "ip_mode_changed",
            &json!({"At":stamp(),"Ipv6Only":next.ipv6_only}),
        );
        *self = spawn_workers(next);
    }
}

pub fn configure(value: Value) -> Result<Value, String> {
    let c = Config::parse(value)?;
    let mut engine = engine().lock().map_err(|_| "Ядро недоступно")?;
    if let Some(e) = engine.as_mut() {
        let previous = e.config.read().unwrap_or_else(|e| e.into_inner());
        if previous.log_dir != c.log_dir || previous.log_keep_days != c.log_keep_days {
            logging::configure(&c.log_dir, c.log_keep_days)?;
        }
        drop(previous);
        e.apply(c);
        Ok(json!({"Running":true,"Applied":true}))
    } else {
        Ok(json!({"Running":false,"Applied":false}))
    }
}
pub fn stop() -> Result<Value, String> {
    let running = engine().lock().map_err(|_| "Ядро недоступно")?.take();
    if let Some(e) = running {
        e.token.cancel();
        crate::runtime().block_on(async {
            let _ = tokio::time::timeout(Duration::from_secs(3), async {
                for job in e.jobs {
                    let _ = job.await;
                }
            })
            .await;
        });
        send(
            "log",
            json!({"Level":"info","Message":"Наблюдение остановлено. Восстановление открытого инцидента при остановке не подтверждается.","At":stamp()}),
        );
    }
    Ok(json!({"Running":false}))
}
async fn sleep_or_cancel(seconds: u64, token: &CancellationToken) -> bool {
    tokio::select! {_ = token.cancelled()=>false,_=tokio::time::sleep(Duration::from_secs(seconds))=>true}
}
async fn context(ipv6_only: bool) -> Context {
    static SLOT: OnceLock<Arc<tokio::sync::Semaphore>> = OnceLock::new();
    let slot = SLOT
        .get_or_init(|| Arc::new(tokio::sync::Semaphore::new(1)))
        .clone();
    let permit = match tokio::time::timeout(Duration::from_millis(100), slot.acquire_owned()).await
    {
        Ok(Ok(p)) => p,
        _ => {
            return Context {
                error: "Предыдущий запрос конфигурации ещё выполняется".into(),
                ..Default::default()
            }
        }
    };
    match tokio::time::timeout(
        Duration::from_secs(3),
        tokio::task::spawn_blocking(move || {
            let _permit = permit;
            network::snapshot_for(ipv6_only)
        }),
    )
    .await
    {
        Ok(Ok(c)) => c,
        _ => Context {
            error: "Не удалось прочитать сетевую конфигурацию за 3 секунды".into(),
            ..Default::default()
        },
    }
}

async fn pulse_worker(
    config: Arc<RwLock<Config>>,
    context: Arc<RwLock<Context>>,
    token: CancellationToken,
    urgent: Arc<tokio::sync::Notify>,
) {
    if !sleep_or_cancel(1, &token).await {
        return;
    }
    let mut previous: Option<Instant> = None;
    let mut recent = VecDeque::<(Instant, bool, Option<f64>)>::new();
    let mut alerts = HashMap::<&'static str, Instant>::new();
    let mut previous_up: Option<bool> = None;
    loop {
        let started = Instant::now();
        let c = config.read().unwrap_or_else(|e| e.into_inner()).clone();
        let net = context.read().unwrap_or_else(|e| e.into_inner()).clone();
        let probe = async {
            let (urls, _) = ip_targets(&net, c.ipv6_only);
            let first = probes::https(urls[0], 1600, None, false, c.ipv6_only).await;
            if first.ok {
                return (first, vec![]);
            }
            let second = probes::https(urls[1], 1600, None, false, c.ipv6_only).await;
            if second.ok {
                return (second, vec![first]);
            }
            let mut failed = vec![first, second];
            // Policy-controlled networks may require a proxy. Honor configured exclusions.
            if let Some(proxy) = net
                .proxy_endpoint()
                .filter(|_| !c.ipv6_only && !net.proxy_bypasses("example.com"))
            {
                let proxied =
                    probes::https("https://example.com/", 2000, Some(&proxy), false, false).await;
                if proxied.ok {
                    return (proxied, failed);
                }
                failed.push(proxied);
            }
            // Native IPv6-only connectivity and selective IP filtering need an independent named endpoint.
            let named = probes::https("https://example.com/", 2000, None, false, c.ipv6_only).await;
            (named, failed)
        };
        let (p, others) = tokio::select! {_ = token.cancelled()=>break,result=probe=>result};
        if previous_up.is_some_and(|up| up != p.ok) || (previous_up.is_none() && !p.ok) {
            urgent.notify_one();
        }
        previous_up = Some(p.ok);
        let finished = Instant::now();
        let interval = previous
            .map(|t| finished.duration_since(t).as_secs_f64())
            .unwrap_or(0.);
        previous = Some(finished);
        let gap = interval > (c.pulse_seconds as f64 + 10.).max(20.);
        if gap {
            send(
                "log",
                json!({"Level":"warning","Message":"Перерыв в измерениях: сон, приостановка процесса или перегрузка. Пропущенное время не подтверждает доступность.","GapSeconds":interval,"At":stamp()}),
            );
            recent.clear();
        }
        let pulse = json!({"Ts":stamp(),"Up":p.ok,"Ms":p.ms,"Src":p.target,"Method":p.method,"IntervalSeconds":interval,"Gap":gap,"ElapsedMs":started.elapsed().as_secs_f64()*1000.,"Error":p.error,"Category":p.category,"Fallbacks":others});
        send_measurement("pulse", pulse, c.ipv6_only);
        recent.push_back((finished, p.ok, p.ms));
        while recent
            .front()
            .is_some_and(|(at, _, _)| finished.duration_since(*at) > Duration::from_secs(60))
        {
            recent.pop_front();
        }
        let quality = quality(&recent);
        let candidates=[("latency",p.ms.filter(|v|*v>c.alert_latency_ms as f64).map(|v|format!("HTTPS-отклик {v:.0} мс; порог {} мс.",c.alert_latency_ms))),
            ("jitter",quality.1.filter(|v|*v>c.alert_jitter_ms as f64).map(|v|format!("Разброс соседних успешных проб {v:.0} мс."))),
            ("loss",(recent.len()>=5&&quality.0>=c.alert_loss_pct).then(||format!("Неуспешных HTTPS-проверок за минуту: {:.1}%. Это доля проб, а не процент потерянных ICMP-пакетов.",quality.0)))];
        for (kind, body) in candidates {
            if let Some(body) = body {
                if alerts
                    .get(kind)
                    .is_none_or(|t| t.elapsed() > Duration::from_secs(120))
                {
                    alerts.insert(kind, finished);
                    send_measurement(
                        "alert",
                        json!({"Kind":kind,"Title":match kind{"latency"=>"Задержка выросла","jitter"=>"Отклик нестабилен",_=>"Часть проверок не проходит"},"Body":body,"Sev":1,"At":stamp()}),
                        c.ipv6_only,
                    );
                }
            }
        }
        let wait = Duration::from_secs(c.pulse_seconds).saturating_sub(started.elapsed());
        tokio::select! {_ = token.cancelled()=>break,_=tokio::time::sleep(wait.max(Duration::from_millis(100)))=>{}}
    }
}
fn quality(recent: &VecDeque<(Instant, bool, Option<f64>)>) -> (f64, Option<f64>) {
    let mut differences = vec![];
    let mut prev: Option<f64> = None;
    for (_, ok, ms) in recent {
        if *ok {
            if let (Some(a), Some(b)) = (prev, *ms) {
                differences.push((a - b).abs());
            }
            prev = *ms;
        } else {
            prev = None;
        }
    }
    let loss = if recent.is_empty() {
        0.
    } else {
        100. * recent.iter().filter(|(_, ok, _)| !*ok).count() as f64 / recent.len() as f64
    };
    (
        loss,
        (!differences.is_empty())
            .then(|| differences.iter().sum::<f64>() / differences.len() as f64),
    )
}

async fn full_worker(
    config: Arc<RwLock<Config>>,
    shared: Arc<RwLock<Context>>,
    token: CancellationToken,
    urgent: Arc<tokio::sync::Notify>,
) {
    let mut previous_code = String::new();
    let mut previous_egress = String::new();
    let mut last: Option<Instant> = None;
    loop {
        let start = Instant::now();
        let c = config.read().unwrap_or_else(|e| e.into_inner()).clone();
        let net = tokio::select! {_ = token.cancelled()=>break,net=context(c.ipv6_only)=>net};
        *shared.write().unwrap_or_else(|e| e.into_inner()) = net.clone();
        let data = tokio::select! {_ = token.cancelled()=>break,result=full_cycle(&net,&c)=>result};
        let mut data = data;
        if let Some(previous) = last {
            if previous.elapsed() > Duration::from_secs((c.full_seconds * 3).max(60)) {
                data["Note"]=json!(format!("Перерыв между полными циклами: {:.0} с. Во время перерыва доступность неизвестна.",previous.elapsed().as_secs_f64()));
                logging::record(
                    "observation_gap",
                    &json!({"Seconds":previous.elapsed().as_secs_f64()}),
                );
            }
        }
        last = Some(start);
        let egress = data["EgressIp"].as_str().unwrap_or_default().to_owned();
        if !egress.is_empty() && !previous_egress.is_empty() && egress != previous_egress {
            logging::record(
                "egress_changed",
                &json!({"Previous":previous_egress,"Current":egress,"VpnRoute":net.vpn_tunnel,"At":stamp()}),
            );
            data["Note"] = json!(
                "Внешний IP изменился. Это не доказывает переподключение VPN или разрыв связи."
            );
        }
        if !egress.is_empty() {
            previous_egress = egress;
        }
        let code = data["Verdict"].as_str().unwrap_or("WAITING").to_owned();
        if code != previous_code {
            logging::record(
                "state_change",
                &json!({"From":previous_code,"To":code,"At":stamp(),"Confidence":data["Confidence"],"Evidence":data["Evidence"]}),
            );
            previous_code = code;
        }
        logging::record(
            "network_context",
            &serde_json::to_value(&net).unwrap_or_default(),
        );
        send_measurement("sample", data, c.ipv6_only);
        // Coalesced pulse transitions trigger a detailed cycle, without a request storm.
        let throttle = Duration::from_secs(1).saturating_sub(start.elapsed());
        tokio::select! {_ = token.cancelled()=>break,_=tokio::time::sleep(throttle)=>{}}
        let wait = Duration::from_secs(c.full_seconds).saturating_sub(start.elapsed());
        tokio::select! {_ = token.cancelled()=>break,_=urgent.notified()=>{},_=tokio::time::sleep(wait)=>{}}
    }
}
fn ip_targets(c: &Context, ipv6_only: bool) -> ([&'static str; 2], [&'static str; 3]) {
    if ipv6_only || c.route_target.contains(':') {
        (
            [
                "https://[2606:4700:4700::1111]/cdn-cgi/trace",
                "https://[2001:4860:4860::8888]/",
            ],
            [
                "2606:4700:4700::1111",
                "2001:4860:4860::8888",
                "2620:fe::fe",
            ],
        )
    } else {
        (
            ["https://1.1.1.1/cdn-cgi/trace", "https://8.8.8.8/"],
            ["1.1.1.1", "8.8.8.8", "77.88.8.8"],
        )
    }
}

fn native_ipv6(value: &str) -> bool {
    value
        .split('%')
        .next()
        .unwrap_or_default()
        .parse()
        .is_ok_and(probes::is_native_ipv6)
}

fn dns_target(c: &Context, ipv6_only: bool) -> String {
    c.dns_servers()
        .into_iter()
        .find(|addr| !ipv6_only || native_ipv6(addr))
        .unwrap_or_default()
}

async fn full_cycle(c: &Context, cfg: &Config) -> Value {
    let start = Instant::now();
    let v6 = cfg.ipv6_only;
    let dns_server = dns_target(c, v6);
    let physical = if v6 {
        c.selected.as_ref()
    } else {
        c.physical.as_ref().or(c.selected.as_ref())
    };
    let gateway = if v6 {
        c.gateway_ipv6()
    } else {
        physical
            .and_then(|a| a.gateways.first())
            .cloned()
            .unwrap_or_else(|| c.gateway.clone())
    };
    let local_ip = if v6 {
        c.local_ipv6()
    } else {
        physical
            .and_then(|a| {
                a.addresses
                    .iter()
                    .find(|x| x.contains('.'))
                    .or(a.addresses.first())
            })
            .cloned()
            .unwrap_or_default()
    };
    let proxy = c.proxy_endpoint();
    let (urls, targets) = ip_targets(c, v6);
    let proxy_probe = async {
        if v6 || c.proxy_bypasses("example.com") {
            None
        } else if let Some(proxy) = proxy.as_deref() {
            Some(probes::https("https://example.com/", 4500, Some(proxy), false, false).await)
        } else if c.proxy_enabled {
            Some(ProbeResult {
                error: "Некорректный адрес системного прокси".into(),
                category: "configuration".into(),
                ..Default::default()
            })
        } else {
            None
        }
    };
    let (a, b, n1, n2, r1, r2, ds, dg, dp, t1, t2, t3, p1, p2, p3, gw, proxy) = tokio::join!(
        probes::https(urls[0], 4500, None, false, v6),
        probes::https(urls[1], 4500, None, false, v6),
        probes::https("https://example.com/", 4500, None, false, v6),
        probes::https("https://www.microsoft.com/", 4500, None, false, v6),
        probes::resolve("example.com", 2500, v6),
        probes::resolve("www.microsoft.com", 2500, v6),
        probes::dns(&dns_server, "example.com", 1800, v6),
        probes::dns(&gateway, "example.com", 1800, v6),
        probes::dns(targets[0], "example.com", 1800, v6),
        probes::tcp(targets[0], 443, 1800),
        probes::tcp(targets[1], 443, 1800),
        probes::tcp(targets[2], 443, 1800),
        probes::icmp(targets[0], 700),
        probes::icmp(targets[1], 700),
        probes::icmp(targets[2], 700),
        probes::icmp(&gateway, 700),
        proxy_probe
    );
    let e = Evidence {
        ip: vec![a, b],
        named: vec![n1, n2],
        resolvers: vec![r1, r2],
        proxy,
        tcp: vec![t1, t2, t3],
        gateway: gw,
    };
    let verdict = diagnosis::classify_mode(c, &e, cfg.alert_latency_ms, v6);
    let pings = [p1, p2, p3];
    let ip = &e.ip[0];
    let trace = |name: &str| {
        ip.body
            .lines()
            .find_map(|line| line.strip_prefix(&format!("{name}=")))
            .unwrap_or_default()
            .to_owned()
    };
    let mut trace_ip = trace("ip");
    if v6 && !native_ipv6(&trace_ip) {
        trace_ip.clear();
    }
    let trace_colo = trace("colo");
    let trace_warp = trace("warp");
    let all_https = e.ip.iter().chain(&e.named).collect::<Vec<_>>();
    let probe_results = json!({"HttpsByIp":e.ip,"HttpsByName":e.named,"SystemDns":e.resolvers,"ConfiguredDns":ds,"RouterDns":dg,"PublicDns":dp,"Tcp":e.tcp,"Icmp":pings,"Gateway":e.gateway,"Proxy":e.proxy});
    let mut detail = verdict.detail;
    detail.push_str(&format!(
        " Уверенность: {}.",
        match verdict.confidence {
            "high" => "высокая",
            "medium" => "средняя",
            _ => "ограниченная",
        }
    ));
    json!({
        "Ts":stamp(),"Sev":verdict.severity,"Verdict":verdict.code,"VerdictText":verdict.text,"Detail":detail,"Confidence":verdict.confidence,"Evidence":verdict.evidence,"Advice":verdict.advice,"ProbeResults":probe_results,
        "Iface":physical.map(|a|a.name.as_str()).unwrap_or_default(),"IfaceType":physical.map(|a|a.kind.as_str()).unwrap_or_default(),"LocalIp":local_ip,
        "PhysUp":c.link_up(),"LinkMbps":physical.and_then(|a|a.link_mbps),"GwIp":gateway,"GwSrc":"ICMP (отсутствие ответа не доказывает отказ)",
        "GwAlive":if e.gateway.ok{Some(true)}else{None::<bool>},"GwRtt":e.gateway.ms,"GwLoss":if e.gateway.ok{0.}else{100.},
        "WifiSsid":c.wifi_ssid,"WifiBssid":c.wifi_bssid,"WifiSignal":c.wifi_signal,
        "TcpOkN":e.tcp.iter().filter(|p|p.ok).count(),"TcpMs":e.tcp.iter().filter_map(|p|p.ms).min_by(f64::total_cmp),"TcpDead":e.tcp.iter().zip(targets).filter(|(p,_)|!p.ok).map(|(_,target)|target).collect::<Vec<_>>(),
        "TcpOk":e.tcp.iter().map(|p|p.ok).collect::<Vec<_>>(),"TcpMsEach":e.tcp.iter().map(|p|p.ms).collect::<Vec<_>>(),
        "IcmpTrusted":!c.vpn_tunnel,"InetOkN":pings.iter().filter(|p|p.ok).count(),"InetRtt":pings.iter().filter_map(|p|p.ms).min_by(f64::total_cmp),"InetLoss":100.*pings.iter().filter(|p|!p.ok).count()as f64/3.,
        "PingOk":pings.iter().map(|p|p.ok).collect::<Vec<_>>(),"PingRtt":pings.iter().map(|p|p.ms).collect::<Vec<_>>(),
        "Hop2Ip":"","Hop2Ok":null,"Hop2Rtt":null,"EpIp":"","EpOk":null,"EpRtt":null,"TunGwIp":if c.vpn_tunnel && v6 {gateway.as_str()}else if c.vpn_tunnel{c.gateway.as_str()}else{""},"TunGwOk":null,"TunGwRtt":null,"PhysConns":null,
        "DnsSysIp":dns_server,"DnsSysOk":ds.ok,"DnsSysMs":ds.ms,"DnsGwOk":dg.ok,"DnsGwMs":dg.ms,"DnsPubOk":dp.ok,"DnsPubMs":dp.ms,
        "ResolverOk":e.resolvers.iter().any(|p|p.ok),"ResolverMs":e.resolvers.iter().filter_map(|p|p.ms).min_by(f64::total_cmp),
        "HttpOk":ip.ok,"HttpMs":ip.ms,"HttpStatus":ip.status.unwrap_or(0),"HttpErr":ip.error,"HttpsOkN":all_https.iter().filter(|p|p.ok).count(),"HttpsProbed":all_https.len(),
        "HttpsDead":all_https.iter().filter(|p|!p.ok).map(|p|p.target.clone()).collect::<Vec<_>>(),"Http2Ok":e.ip[1].ok,"Http2Ms":e.ip[1].ms,
        "EgressIp":trace_ip,"Colo":trace_colo,"Warp":trace_warp,"VpnActive":c.vpn_active,"VpnTunnel":c.vpn_tunnel,"VpnName":c.vpn_name,"ExitIf":c.selected.as_ref().map(|a|a.name.as_str()).unwrap_or_default(),
        "ControlTarget": targets[0],
        "ProxyEnabled":c.proxy_enabled||!c.pac_url.is_empty(),"Proxy":if v6 {json!("")} else {logging::sanitize(&json!({"ProxyAddress":c.proxy_address}))["ProxyAddress"].clone()},"ProxySource":c.proxy_source(),
        "Mtu":0,"AdapterMtu":physical.map(|a|a.mtu),"Note":"MTU пути и первый узел провайдера не выводятся из косвенных признаков. ICMP не определяет доступность самостоятельно.","CycleMs":start.elapsed().as_secs_f64()*1000.
    })
}

fn ipv6_sources(context: &Context, source: &str) -> Vec<String> {
    if source != "all" {
        return vec![source.to_owned()];
    }
    let mut addresses = Vec::new();
    for adapter in context.adapters.iter().filter(|a| a.up) {
        for value in &adapter.addresses {
            let Ok(ip) = value.parse::<std::net::Ipv6Addr>() else {
                continue;
            };
            if ip.is_loopback()
                || ip.is_unspecified()
                || ip.is_multicast()
                || ip.is_unicast_link_local()
                || ip.to_ipv4_mapped().is_some()
            {
                continue;
            }
            let address = ip.to_string();
            if !addresses.contains(&address) {
                addresses.push(address);
            }
        }
    }
    addresses
}

// IPv6 is an opt-in measurement. Its failures never feed the system outage detector.
async fn ipv6_worker(
    config: Arc<RwLock<Config>>,
    context: Arc<RwLock<Context>>,
    token: CancellationToken,
) {
    let mut previous = None;
    let mut due = Instant::now();
    'worker: while sleep_or_cancel(2, &token).await {
        let settings = {
            let c = config.read().unwrap_or_else(|e| e.into_inner());
            c.ipv6_enabled
                .then(|| (c.ipv6_source.clone(), c.ipv6_target.clone(), c.ipv6_minutes))
        };
        let Some((source, target, minutes)) = settings.as_ref() else {
            previous = None;
            continue;
        };
        if settings == previous && Instant::now() < due {
            continue;
        }
        let sources = {
            let net = context.read().unwrap_or_else(|e| e.into_inner());
            // Wait for the first adapter snapshot at startup.
            if source == "all" && !net.available && net.error.is_empty() {
                continue;
            }
            ipv6_sources(&net, source)
        };
        let mut reports = Vec::new();
        for address in &sources {
            let request = json!({"target":target, "source":address});
            let result = tokio::select! {
                _ = token.cancelled() => return,
                result = crate::diagnostic_tools::ipv6_diagnostics::run(&request, &token) => result
            };
            reports.push(match result {
                Ok(data) => data["Report"].as_str().unwrap_or_default().to_owned(),
                Err(error) => format!("IPv6 · {address}\n{error}"),
            });
            let c = config.read().unwrap_or_else(|e| e.into_inner());
            if !c.ipv6_enabled || c.ipv6_source != *source || c.ipv6_target != *target {
                previous = None;
                continue 'worker;
            }
        }
        if sources.is_empty() {
            reports.push("Нет активных IPv6-адресов для групповой проверки. Локальные адреса можно проверить по отдельности.".into());
        }
        send("ipv6", json!({"At":stamp(), "Report":reports.join("\n\n")}));
        due = Instant::now() + Duration::from_secs(minutes * 60);
        previous = settings;
    }
}

async fn extras_worker(config: Arc<RwLock<Config>>, token: CancellationToken) {
    let mut last_sites: Option<Instant> = None;
    let mut last_speed: Option<Instant> = None;
    loop {
        let c = config.read().unwrap_or_else(|e| e.into_inner()).clone();
        if c.site_check_enabled
            && last_sites
                .is_none_or(|t| t.elapsed() >= Duration::from_secs(c.site_check_minutes * 60))
        {
            last_sites = Some(Instant::now());
            for url in &c.sites {
                let result = tokio::select! {_ = token.cancelled()=>return,r=crate::diagnostic_tools::check_site(url,8000,c.ipv6_only)=>r};
                match result {
                    Ok(data) => send_measurement("site", data, c.ipv6_only),
                    Err(error) => send_measurement(
                        "site",
                        json!({"Url":probes::redact_url(url),"Host":"","Ok":false,"Stage":"проверка","Error":error,"Status":0,"At":stamp()}),
                        c.ipv6_only,
                    ),
                }
            }
        }
        if c.speed_test_enabled
            && last_speed
                .is_none_or(|t| t.elapsed() >= Duration::from_secs(c.speed_test_minutes * 60))
        {
            last_speed = Some(Instant::now());
            let request = json!({"action":"speed","seconds":8,"id":"background-speed","ipv6_only":c.ipv6_only});
            let result = tokio::select! {_ = token.cancelled()=>return,r=crate::diagnostic_tools::execute(&request)=>r};
            match result {
                Ok(data) => send_measurement("speed", data, c.ipv6_only),
                Err(error) => send(
                    "log",
                    json!({"Level":"warning","Message":format!("Фоновый замер скорости: {error}")}),
                ),
            }
        }
        if !sleep_or_cancel(2, &token).await {
            return;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn failed_probe_breaks_jitter_sequence() {
        let now = Instant::now();
        let history = VecDeque::from([
            (now, true, Some(10.)),
            (now, false, None),
            (now, true, Some(1000.)),
        ]);
        let (loss, jitter) = quality(&history);
        assert!((loss - 100. / 3.).abs() < 0.001);
        assert!(jitter.is_none());
    }
    #[test]
    fn empty_config_keeps_user_retention_policy() {
        let c = Config::parse(json!({"LogKeepDays":0})).unwrap();
        assert_eq!(c.log_keep_days, 0);
        assert_eq!(c.pulse_seconds, 1);
        assert!(!c.ipv6_only);
        assert!(!c.ipv6_enabled);
    }

    #[test]
    fn ipv6_only_uses_v6_even_before_route_discovery() {
        let cfg = Config::parse(json!({"Ipv6Only":true})).unwrap();
        assert!(cfg.ipv6_only && !cfg.ipv6_enabled);
        let mut net = Context::default();
        for route in ["", "1.1.1.1", "2606:4700:4700::1111"] {
            net.route_target = route.into();
            let (urls, targets) = ip_targets(&net, true);
            assert!(urls.iter().all(|u| u.starts_with("https://[")));
            assert!(targets.iter().all(|t| native_ipv6(t)));
            assert_eq!(
                ip_targets(&net, false).1[0].contains(':'),
                route.contains(':')
            );
        }
        net.system_dns = vec!["192.0.2.1".into(), "::ffff:192.0.2.3".into()];
        assert!(dns_target(&net, true).is_empty());
        net.system_dns.push("fe80::53%4".into());
        assert_eq!(dns_target(&net, true), "fe80::53%4");
        assert_eq!(dns_target(&net, false), "192.0.2.1");
    }

    #[test]
    fn ipv6_batch_keeps_both_sources_and_ignores_local_or_inactive_addresses() {
        let active = network::Adapter {
            up: true,
            addresses: [
                "192.0.2.1",
                "::1",
                "fe80::1%4",
                "fe80::2",
                "::ffff:192.0.2.1",
                "2001:db8::1",
                "2001:db8::2",
                "2001:db8::1",
            ]
            .map(String::from)
            .to_vec(),
            ..Default::default()
        };
        let down = network::Adapter {
            addresses: vec!["2001:db8::3".into()],
            ..Default::default()
        };
        let net = Context {
            adapters: vec![active, down],
            ..Default::default()
        };
        assert_eq!(ipv6_sources(&net, "all"), ["2001:db8::1", "2001:db8::2"]);
        assert_eq!(ipv6_sources(&net, "fe80::1%4"), ["fe80::1%4"]);
        assert_eq!(ipv6_sources(&net, ""), [""]);
    }
}

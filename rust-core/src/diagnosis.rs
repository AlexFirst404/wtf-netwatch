use crate::{network::Context, probes::ProbeResult};
use serde_json::{json, Value};

pub struct Evidence {
    pub ip: Vec<ProbeResult>,
    pub named: Vec<ProbeResult>,
    pub resolvers: Vec<ProbeResult>,
    pub proxy: Option<ProbeResult>,
    pub tcp: Vec<ProbeResult>,
    pub gateway: ProbeResult,
}
pub struct Verdict {
    pub code: &'static str,
    pub severity: i32,
    pub text: &'static str,
    pub detail: String,
    pub confidence: &'static str,
    pub advice: &'static str,
    pub evidence: Vec<String>,
}
const CATALOGUE:&[(&str,i32,&str,&str,&str)]=&[
    ("OK",0,"соединение работает","Дополнительных действий не требуется.","Не требуется"),
    ("WAITING",0,"собираем измерения","Дождитесь первой проверки.","Недостаточно данных"),
    ("GAP",0,"перерыв в наблюдении","Время сна или остановки не является измеренной доступностью.","Нет наблюдений"),
    ("LOCAL_ADAPTER_DOWN",3,"нет активного сетевого подключения","Проверьте кабель, Wi-Fi и состояние адаптера в настройках системы.","Локальная сеть"),
    ("NO_ROUTE",3,"маршрут наружу не определён","Проверьте адрес и шлюз адаптера, DHCP и маршруты VPN.","Маршрутизация"),
    ("IPV6_NO_ROUTE",3,"нет маршрута IPv6","Проверьте, выдан ли IPv6-адрес, есть ли маршрут IPv6 на роутере и поддерживает ли VPN IPv6.","Маршрутизация IPv6"),
    ("OUTAGE",3,"внешнее соединение недоступно","Сравните с другим устройством, затем проверьте роутер и трассировку. Эти пробы не определяют виновника однозначно.","Причина не установлена"),
    ("VPN_OR_UPSTREAM",3,"нет обмена через туннельный маршрут","Сравните тот же тест с VPN и без него. Сам факт туннеля не отделяет проблему VPN от провайдера или фильтрации.","Туннель / внешняя сеть"),
    ("PROXY_ERROR",2,"запрос через прокси не проходит","Проверьте адрес, порт и авторизацию прокси: прямой запрос к тому же сайту проходит.","Прокси"),
    ("PROXY_REQUIRED",0,"соединение доступно через прокси","Прямой обмен ограничен; прокси может быть обязательным для этой сети.","Прокси"),
    ("DNS_SYSTEM",2,"системное разрешение имён не проходит","HTTPS по IP доступен. Проверьте DNS адаптера и VPN; сравните несколько доменов перед сменой DNS.","DNS"),
    ("DNS_PARTIAL",1,"часть DNS-проверок не прошла","Другие запросы по имени работают. Возможны краткий сбой, отказ отдельного имени или разница кэшей.","DNS / отдельное имя"),
    ("TLS_CERT_ERROR",2,"сертификат HTTPS не прошёл проверку","Проверьте системное время, имя сайта и цепочку доверия. Это не доказывает перехват трафика.","TLS / сертификат"),
    ("HTTPS_FAILURE",3,"TCP доступен, HTTPS не отвечает","Соединение установлено, но защищённый обмен не завершён. Возможны TLS, фильтрация или сбой удалённой стороны.","HTTPS / фильтрация"),
    ("PARTIAL_REACHABILITY",1,"часть направлений не отвечает","Проверьте нужный сайт отдельно. Отказ одного узла не означает обрыв всего интернета.","Отдельные направления"),
    ("HIGH_LATENCY",1,"внешний обмен отвечает медленно","Запустите тест стабильности и сравните задержку без фоновых загрузок.","Качество соединения"),
    ("EGRESS_CHANGED",0,"внешний адрес изменился","Адрес мог измениться из-за VPN, DHCP, NAT или смены маршрута; разрыв соединения не подтверждён.","Изменение маршрута"),
];
pub fn catalogue() -> Vec<Value> {
    CATALOGUE.iter().map(|(code,sev,text,fix,culprit)|json!({"Code":code,"Sev":sev,"Text":text,"Fix":fix,"Culprit":culprit})).collect()
}
fn verdict(
    code: &'static str,
    detail: &str,
    confidence: &'static str,
    evidence: Vec<String>,
) -> Verdict {
    let (_, severity, text, advice, _) = CATALOGUE.iter().find(|row| row.0 == code).unwrap();
    Verdict {
        code,
        severity: *severity,
        text,
        detail: detail.into(),
        confidence,
        advice,
        evidence,
    }
}
pub fn classify_mode(
    c: &Context,
    e: &Evidence,
    latency_threshold: u64,
    ipv6_only: bool,
) -> Verdict {
    let mut result = classify(c, e, latency_threshold);
    if ipv6_only {
        if result.code == "NO_ROUTE" {
            result = verdict("IPV6_NO_ROUTE", "ОС не нашла маршрут к контрольному IPv6-адресу. Прямые проверки HTTPS по IPv6 не прошли.", "medium", result.evidence);
        }
        result.evidence.insert(
            0,
            "Режим «Только IPv6». Доступность IPv4 не проверялась. Явный прокси не используется."
                .into(),
        );
    }
    result
}

fn classify(c: &Context, e: &Evidence, latency_threshold: u64) -> Verdict {
    if e.ip.is_empty() && e.named.is_empty() && e.proxy.is_none() {
        return verdict(
            "WAITING",
            "Ещё нет завершённых проверок доступности; отсутствие данных не является обрывом.",
            "low",
            vec![],
        );
    }
    let ips = e.ip.iter().filter(|p| p.ok).count();
    let sites = e.named.iter().filter(|p| p.ok).count();
    let dns = e.resolvers.iter().filter(|p| p.ok).count();
    let proxy_ok = e.proxy.as_ref().is_some_and(|p| p.ok);
    let external = ips > 0 || sites > 0 || proxy_ok;
    let mut facts = vec![
        format!(
            "HTTPS по IP: {ips}/{}; перенаправления отключены, сертификаты проверены.",
            e.ip.len()
        ),
        format!(
            "HTTPS по имени: {sites}/{}; системный резолвер: {dns}/{}.",
            e.named.len(),
            e.resolvers.len()
        ),
        "Прямые пробы следуют системным маршрутам, включая VPN, без явного прокси.".into(),
    ];
    if c.available && !c.route_available {
        facts.push("ОС не определила маршрут к контрольному узлу.".into());
    } else if c.available {
        facts.push(format!(
            "Маршрут к {}: {} → {}. Туннель для этой цели: {}. У других целей маршрут может отличаться.",
            if c.route_target.is_empty() { "контрольному IP" } else { &c.route_target },
            c.selected
                .as_ref()
                .map(|a| a.name.as_str())
                .unwrap_or("не определён"),
            c.route_prefix,
            if c.vpn_tunnel {
                "да"
            } else {
                "не обнаружен"
            }
        ));
    } else {
        facts.push(format!("Конфигурация сети не определена: {}", c.error));
    }
    if !c.pac_url.is_empty() {
        facts.push("PAC обнаружен, но сценарий не выполняется ядром: путь браузера или других приложений может отличаться.".into());
    }
    if let Some(p) = &e.proxy {
        facts.push(format!(
            "Явный прокси, тот же домен: {}.",
            if p.ok {
                "ответ получен"
            } else {
                "ответ не получен"
            }
        ));
    }
    if !e.gateway.ok {
        facts.push("Отсутствие ICMP-ответа шлюза не используется как доказательство неисправности роутера.".into());
    }
    if c.available && !c.link_up() && !external {
        return verdict("LOCAL_ADAPTER_DOWN","Система не показывает активного сетевого адаптера с IP. Внешние HTTPS-пробы также не прошли.","high",facts);
    }
    if c.proxy_enabled && e.proxy.is_some() && !proxy_ok && e.named.first().is_some_and(|p| p.ok) {
        return verdict("PROXY_ERROR","Один и тот же HTTPS-адрес отвечает напрямую, а через настроенный прокси — нет. Сравнение не обходит VPN.","high",facts);
    }
    if proxy_ok && ips == 0 && sites == 0 {
        return verdict("PROXY_REQUIRED","Прокси подтверждает защищённый обмен. Прямые проверки не проходят; это может быть политикой сети.","high",facts);
    }
    if dns < e.resolvers.len() && (ips > 0 || sites > 0) {
        return if dns > 0 || sites > 0 {
            verdict("DNS_PARTIAL","Часть проверок имён не прошла, но обмен по другим проверкам подтверждён. Полный отказ DNS не установлен.","low",facts)
        } else {
            verdict("DNS_SYSTEM","Независимые системные запросы имён не дали адреса, при этом HTTPS по IP проходит. Вероятна проблема разрешения имён.","medium",facts)
        };
    }
    if e.ip
        .iter()
        .chain(&e.named)
        .any(|p| p.category == "certificate")
    {
        return verdict("TLS_CERT_ERROR","Одна из HTTPS-проверок завершилась ошибкой сертификата. Истечение срока, неверное имя и отсутствие доверия проверяются отдельно от сетевого обрыва.","high",facts);
    }
    if !external {
        if c.available && !c.route_available {
            return verdict("NO_ROUTE","Система не определила маршрут к контрольным IPv4/IPv6-адресам. HTTPS-ответы не получены.","medium",facts);
        }
        if e.tcp.iter().any(|p| p.ok) {
            return verdict("HTTPS_FAILURE","TCP-соединение устанавливается хотя бы с одной целью, но независимые HTTPS-проверки не завершились.","medium",facts);
        }
        return if c.vpn_tunnel {
            verdict("VPN_OR_UPSTREAM","Внешние проверки не проходят при активном туннельном маршруте. Нет независимого подтверждения физического выхода: разделить VPN, провайдера и фильтрацию нельзя.","low",facts)
        } else {
            verdict("OUTAGE","Ни одна из независимых HTTPS-проверок по IP и имени не завершилась. Данные подтверждают недоступность проверенных направлений, но не конкретного виновника.","medium",facts)
        };
    }
    if sites > 0 && sites < e.named.len() {
        return verdict("PARTIAL_REACHABILITY","Один домен не ответил при успешном защищённом обмене с другими целями. Причина может относиться к сайту или отдельному направлению.","medium",facts);
    }
    let latency =
        e.ip.iter()
            .chain(&e.named)
            .filter(|p| p.ok)
            .filter_map(|p| p.ms)
            .fold(0., f64::max);
    if latency > latency_threshold as f64 {
        return verdict("HIGH_LATENCY",&format!("Защищённый обмен проходит, но одна из проб заняла {latency:.0} мс при пороге {latency_threshold} мс."),"medium",facts);
    }
    verdict("OK","Независимые HTTPS-проверки подтверждают доступность. ICMP и отдельные TCP-направления не определяют этот вывод самостоятельно.","high",facts)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::network::Adapter;
    fn ok() -> ProbeResult {
        ProbeResult {
            ok: true,
            ms: Some(20.),
            ..Default::default()
        }
    }
    fn good() -> (Context, Evidence) {
        (
            Context {
                available: true,
                route_available: true,
                adapters: vec![Adapter {
                    up: true,
                    addresses: vec!["2001:db8::1".into()],
                    ..Default::default()
                }],
                ..Default::default()
            },
            Evidence {
                ip: vec![ok(), ok()],
                named: vec![ok(), ok()],
                resolvers: vec![ok(), ok()],
                proxy: None,
                tcp: vec![ok()],
                gateway: ProbeResult::default(),
            },
        )
    }
    #[test]
    fn blocked_gateway_ping_does_not_override_https() {
        let (c, e) = good();
        assert_eq!(classify(&c, &e, 1500).code, "OK");
    }
    #[test]
    fn ipv6_only_is_not_adapter_down() {
        let (c, mut e) = good();
        e.ip = vec![ProbeResult::default(); 2];
        assert_eq!(classify(&c, &e, 1500).code, "OK");
    }
    #[test]
    fn active_vpn_not_a_failure() {
        let (mut c, e) = good();
        c.vpn_tunnel = true;
        assert_eq!(classify(&c, &e, 1500).code, "OK");
    }
    #[test]
    fn single_dns_failure_is_not_global() {
        let (c, mut e) = good();
        e.resolvers[0] = ProbeResult::default();
        let v = classify(&c, &e, 1500);
        assert_eq!(v.code, "DNS_PARTIAL");
        assert_eq!(v.confidence, "low");
    }
    #[test]
    fn dns_failure_with_ip_tls_is_distinguished() {
        let (c, mut e) = good();
        e.resolvers = vec![ProbeResult::default(); 2];
        e.named = vec![ProbeResult::default(); 2];
        assert_eq!(classify(&c, &e, 1500).code, "DNS_SYSTEM");
    }
    #[test]
    fn proxy_compare_uses_same_working_site() {
        let (mut c, mut e) = good();
        c.proxy_enabled = true;
        e.proxy = Some(ProbeResult::default());
        assert_eq!(classify(&c, &e, 1500).code, "PROXY_ERROR");
        e.proxy = Some(ok());
        e.ip = vec![ProbeResult::default(); 2];
        e.named = vec![ProbeResult::default(); 2];
        assert_eq!(classify(&c, &e, 1500).code, "PROXY_REQUIRED");
    }
    #[test]
    fn cached_dns_and_tunnel_do_not_prove_isp_or_vpn_fault() {
        let (mut c, mut e) = good();
        c.vpn_tunnel = true;
        e.ip = vec![ProbeResult::default(); 2];
        e.named = vec![ProbeResult::default(); 2];
        e.tcp.clear();
        let v = classify(&c, &e, 1500);
        assert_eq!(v.code, "VPN_OR_UPSTREAM");
        assert_eq!(v.confidence, "low");
    }
    #[test]
    fn certificate_failure_not_proven_mitm() {
        let (c, mut e) = good();
        e.ip[0] = ProbeResult {
            category: "certificate".into(),
            ..Default::default()
        };
        assert_eq!(classify(&c, &e, 1500).code, "TLS_CERT_ERROR");
    }
    #[test]
    fn missing_metadata_does_not_mean_local_adapter_down() {
        let (_, e) = good();
        assert_eq!(classify(&Context::default(), &e, 1500).code, "OK");
    }
    #[test]
    fn no_measurements_means_waiting_not_outage() {
        let (c, mut e) = good();
        e.ip.clear();
        e.named.clear();
        e.tcp.clear();
        e.resolvers.clear();
        assert_eq!(classify(&c, &e, 1500).code, "WAITING");
    }
}

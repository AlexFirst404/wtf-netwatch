use super::{
    address_host, bounded, host, https_latency, ms, number, parse_url, progress, resolve, round,
};
use serde_json::{json, Value};
use std::{collections::VecDeque, time::Duration};
use tokio::time::{sleep_until, Instant};
use tokio_util::sync::CancellationToken;
use url::Url;

const RECENT_POINTS: usize = 600;
const MAX_TIMED_SECONDS: u64 = 365 * 24 * 60 * 60;
const PROBE_TIMEOUT: Duration = Duration::from_millis(2200);
const LATENCY_BUCKETS: usize = 22_001;

enum Length {
    Count(u64),
    Time(Duration),
    Continuous,
}

impl Length {
    fn from_request(request: &Value) -> Result<Self, String> {
        if request["continuous"].as_bool() == Some(true) {
            return Ok(Self::Continuous);
        }
        if !request["seconds"].is_null() {
            let seconds = request["seconds"]
                .as_u64()
                .filter(|&value| (1..=MAX_TIMED_SECONDS).contains(&value))
                .ok_or("Длительность должна составлять от 1 секунды до 365 дней")?;
            return Ok(Self::Time(Duration::from_secs(seconds)));
        }
        Ok(Self::Count(number(request, "count", 30, 1, 150)))
    }

    fn deadline(&self, started: Instant) -> Option<Instant> {
        match self {
            Self::Count(_) => Some(started + Duration::from_secs(180)),
            Self::Time(duration) => Some(started + *duration),
            Self::Continuous => None,
        }
    }

    fn count(&self) -> u64 {
        match self {
            Self::Count(count) => *count,
            _ => 0,
        }
    }

    fn fraction(&self, sent: u64, elapsed: Duration) -> Option<f64> {
        match self {
            Self::Count(count) => Some(sent as f64 / *count as f64),
            Self::Time(duration) => Some((elapsed.as_secs_f64() / duration.as_secs_f64()).min(1.0)),
            Self::Continuous => None,
        }
    }
}

struct Measurements {
    sent: u64,
    received: u64,
    min: f64,
    max: f64,
    sum: f64,
    previous: Option<f64>,
    jitter_sum: f64,
    jitter_pairs: u64,
    recent: VecDeque<Option<f64>>,
    // The per-probe deadline bounds latency. Ten buckets per ms keep the
    // nearest-rank estimate useful after older graph points are dropped.
    histogram: Vec<u64>,
}

impl Measurements {
    fn new() -> Self {
        Self {
            sent: 0,
            received: 0,
            min: f64::INFINITY,
            max: 0.0,
            sum: 0.0,
            previous: None,
            jitter_sum: 0.0,
            jitter_pairs: 0,
            recent: VecDeque::with_capacity(RECENT_POINTS),
            histogram: vec![0; LATENCY_BUCKETS],
        }
    }

    fn record(&mut self, rtt: Option<f64>) {
        self.sent += 1;
        if let Some(value) = rtt {
            self.received += 1;
            self.min = self.min.min(value);
            self.max = self.max.max(value);
            self.sum += value;
            let index = ((value * 10.0).round() as usize).min(LATENCY_BUCKETS - 1);
            self.histogram[index] += 1;
            if let Some(before) = self.previous {
                self.jitter_sum += (value - before).abs();
                self.jitter_pairs += 1;
            }
        }
        self.previous = rtt;
        if self.recent.len() == RECENT_POINTS {
            self.recent.pop_front();
        }
        self.recent.push_back(rtt);
    }

    fn p95(&self) -> f64 {
        if self.received == 0 {
            return 0.0;
        }
        let rank = self.received - self.received / 20;
        if self.sent == self.recent.len() as u64 {
            let mut values: Vec<_> = self.recent.iter().flatten().copied().collect();
            values.sort_by(f64::total_cmp);
            return values[rank as usize - 1];
        }
        let mut cumulative = 0;
        for (index, count) in self.histogram.iter().enumerate() {
            cumulative += count;
            if cumulative >= rank {
                return (index as f64 / 10.0).clamp(self.min, self.max);
            }
        }
        self.max
    }

    fn average(&self) -> f64 {
        round(self.sum / self.received.max(1) as f64)
    }

    fn jitter(&self) -> f64 {
        round(self.jitter_sum / self.jitter_pairs.max(1) as f64)
    }

    fn loss(&self) -> f64 {
        round((self.sent - self.received) as f64 * 100.0 / self.sent.max(1) as f64)
    }

    fn result(&self) -> Value {
        json!({
            "Sent": self.sent, "Received": self.received,
            "Min": if self.received == 0 { 0.0 } else { self.min }, "Max": self.max,
            "Avg": self.average(), "P95": self.p95(),
            "Jitter": self.jitter(), "JitterKnown": self.jitter_pairs != 0,
            "LossPct": self.loss(), "Samples": self.recent,
            "SampleStart": self.sent - self.recent.len() as u64 + 1
        })
    }
}

pub(super) async fn run(
    request: &Value,
    ping: bool,
    token: &CancellationToken,
    id: &str,
) -> Result<Value, String> {
    let length = Length::from_request(request)?;
    let name = host(super::control_target(request))?;
    let ipv6_only = request["ipv6_only"] == true;
    let icmp = ping || request["icmp"].as_bool().unwrap_or(false);
    enum Target {
        Icmp(String),
        Https(Url),
    }
    let target = if icmp {
        let address = resolve(
            &name,
            0,
            token,
            Instant::now() + Duration::from_secs(4),
            ipv6_only,
        )
        .await?[0];
        Target::Icmp(address_host(address))
    } else {
        let authority = if name.parse::<std::net::Ipv6Addr>().is_ok() {
            format!("[{name}]")
        } else {
            name.clone()
        };
        let url = parse_url(&format!("https://{authority}/"))?;
        if ipv6_only {
            // Avoid an indefinite stream of predictable failures on IPv4 literals.
            crate::probes::check_ipv6_url(&url)?;
        }
        Target::Https(url)
    };

    let started = Instant::now();
    let deadline = length.deadline(started);
    let count = length.count();
    let mut measurements = Measurements::new();
    let mut failures = Vec::new();
    let mut probe_errors = 0;

    while count == 0 || measurements.sent < count {
        let now = Instant::now();
        if token.is_cancelled() || deadline.is_some_and(|end| now >= end) {
            break;
        }
        let probe_end = now + PROBE_TIMEOUT;
        let probe_deadline = deadline.map_or(probe_end, |end| end.min(probe_end));
        let result = match &target {
            Target::Icmp(ip) => bounded(token, probe_deadline, crate::probes::ping(ip, 1200)).await,
            Target::Https(url) => https_latency(url, token, probe_deadline, ipv6_only)
                .await
                .map(Some),
        };
        if token.is_cancelled()
            || (result.is_err() && deadline.is_some_and(|end| Instant::now() >= end))
        {
            break;
        }
        if let Err(reason) = &result {
            probe_errors += 1;
            if failures.len() < 3 && !failures.contains(reason) {
                failures.push(reason.clone());
            }
        }
        let rtt = result.ok().flatten();
        measurements.record(rtt);
        progress(
            id,
            json!({
                "fraction": length.fraction(measurements.sent, started.elapsed()),
                "sent": measurements.sent, "received": measurements.received,
                "total": count, "ms": rtt, "elapsed_ms": ms(started) as u64
            }),
        );
        if count != 0 && measurements.sent == count {
            break;
        }
        let next = if count == 0 {
            now + Duration::from_secs(1)
        } else {
            Instant::now() + Duration::from_millis(120)
        };
        let next = deadline.map_or(next, |end| end.min(next));
        tokio::select! {
            _ = token.cancelled() => break,
            _ = sleep_until(next) => {}
        }
    }

    let cancelled = token.is_cancelled();
    let (verdict, advice): (String, &str) = if cancelled {
        (
            "ПРОВЕРКА ОСТАНОВЛЕНА".into(),
            "Показаны все завершённые попытки.",
        )
    } else if measurements.sent == 0 {
        (
            "НЕДОСТАТОЧНО ДАННЫХ".into(),
            "За выбранное время ни одна проба не завершилась.",
        )
    } else if icmp && probe_errors == measurements.sent {
        (
            "НЕ УДАЛОСЬ ВЫПОЛНИТЬ ICMP-ПРОВЕРКУ".into(),
            "Подробности системного инструмента указаны ниже.",
        )
    } else if measurements.received == 0 {
        (
            "ЦЕЛЬ НЕ ОТВЕТИЛА".into(),
            if icmp {
                "Ответов ICMP нет. Этот протокол может фильтроваться на выбранном маршруте."
            } else {
                "HTTPS-проверка выбранной цели не прошла. Сравните с другой целью."
            },
        )
    } else if measurements.sent != measurements.received {
        (
            format!("ЕСТЬ СБОИ: {}% проверок", measurements.loss()),
            "Показана доля неудачных проб выбранной цели.",
        )
    } else if measurements.jitter() > 50.0 || measurements.average() > 300.0 {
        (
            "ОТКЛИК НЕРОВНЫЙ ИЛИ ВЫСОКИЙ".into(),
            "Сравните с другой целью и с обычным откликом этого соединения.",
        )
    } else {
        (
            "СТАБИЛЬНО В ЭТОЙ ПРОВЕРКЕ".into(),
            "Все завершённые попытки успешны.",
        )
    };
    let mut result = measurements.result();
    result["Target"] = json!(name);
    result["Method"] = json!(match (&target, ipv6_only) {
        (Target::Icmp(ip), true) => format!("ICMPv6 · {ip}"),
        (Target::Icmp(_), false) => "ICMP, один разрешённый адрес".into(),
        (Target::Https(_), true) => "HTTPS по IPv6 · DNS, TCP, TLS и первый ответ".into(),
        (Target::Https(_), false) => "HTTPS напрямую: DNS, TCP, TLS и первый ответ".into(),
    });
    result["Verdict"] = json!(verdict);
    result["Advice"] = json!(advice);
    result["Cancelled"] = json!(cancelled);
    result["ElapsedMs"] = json!(ms(started) as u64);
    result["FailureReasons"] = json!(failures);

    let mut details = Vec::new();
    if count > 0 && measurements.sent < count && !cancelled {
        details.push(format!(
            "За 3 минуты завершено {} из {count} проб.",
            measurements.sent
        ));
    }
    if measurements.sent > RECENT_POINTS as u64 {
        details.push(format!("Статистика по всему тесту, на графике последние {RECENT_POINTS} проб. Точность P95 до 0,1 мс."));
    }
    if !failures.is_empty() {
        details.push(format!("Причины сбоев: {}.", failures.join(". ")));
    }
    result["Details"] = json!(details.join(" "));
    Ok(result)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn gaps_preserve_failures_and_break_jitter_pairs() {
        let mut measurements = Measurements::new();
        for rtt in [Some(20.0), None, Some(40.0)] {
            measurements.record(rtt);
        }
        let value = measurements.result();
        assert_eq!(value["Sent"], 3);
        assert_eq!(value["Received"], 2);
        assert_eq!(value["Samples"][1], Value::Null);
        assert_eq!(value["JitterKnown"], false);
        assert_eq!(value["P95"], 40.0);
        assert_eq!(value["LossPct"], 33.33);
    }

    #[test]
    fn nearest_rank_and_adjacent_jitter() {
        let mut measurements = Measurements::new();
        for value in 1..=20 {
            measurements.record(Some(value as f64));
        }
        assert_eq!(measurements.p95(), 19.0);
        assert_eq!(measurements.jitter(), 1.0);
    }

    #[test]
    fn bounded_graph_retains_global_statistics() {
        let mut measurements = Measurements::new();
        for _ in 0..1000 {
            measurements.record(Some(12.346));
        }
        for _ in 0..1000 {
            measurements.record(None);
        }
        let result = measurements.result();
        assert_eq!(result["Sent"], 2000);
        assert_eq!(result["Received"], 1000);
        assert_eq!(result["Avg"], 12.35);
        assert_eq!(result["LossPct"], 50.0);
        assert_eq!(result["P95"], 12.346);
        assert_eq!(result["SampleStart"], 1401);
        assert_eq!(result["Samples"].as_array().unwrap().len(), RECENT_POINTS);
    }

    #[test]
    fn duration_and_continuous_modes_have_distinct_progress() {
        let started = Instant::now();
        let timed = Length::from_request(&json!({"seconds":600})).unwrap();
        assert_eq!(
            timed.deadline(started),
            Some(started + Duration::from_secs(600))
        );
        assert_eq!(timed.fraction(5, Duration::from_secs(300)), Some(0.5));
        let continuous = Length::from_request(&json!({"continuous":true})).unwrap();
        assert_eq!(continuous.deadline(started), None);
        assert_eq!(continuous.fraction(5, Duration::from_secs(300)), None);
        assert!(Length::from_request(&json!({"seconds":0})).is_err());
    }
}

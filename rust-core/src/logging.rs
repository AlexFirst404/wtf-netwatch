use chrono::{Local, NaiveDate};
use serde_json::{json, Value};
use std::{
    fs::{self, OpenOptions},
    io::Write,
    path::{Path, PathBuf},
    sync::{Mutex, OnceLock},
    time::{Duration, Instant},
};

struct Writer {
    dir: PathBuf,
    keep_days: u64,
    last_cleanup: Option<Instant>,
    last_error: Option<Instant>,
}
static WRITER: OnceLock<Mutex<Option<Writer>>> = OnceLock::new();
fn writer() -> &'static Mutex<Option<Writer>> {
    WRITER.get_or_init(|| Mutex::new(None))
}
pub fn configure(dir: &str, keep_days: u64) -> Result<(), String> {
    let path = PathBuf::from(dir);
    if dir.trim().is_empty() {
        return Err("Не задан каталог журналов".into());
    }
    fs::create_dir_all(&path).map_err(|e| format!("Каталог журналов: {e}"))?;
    *writer().lock().unwrap_or_else(|e| e.into_inner()) = Some(Writer {
        dir: path,
        keep_days,
        last_cleanup: None,
        last_error: None,
    });
    Ok(())
}
pub fn sanitize(value: &Value) -> Value {
    match value {
        Value::Object(map) => Value::Object(
            map.iter()
                .filter(|(k, _)| {
                    !matches!(
                        k.to_lowercase().as_str(),
                        "body" | "responsebody" | "headers"
                    )
                })
                .map(|(key, value)| {
                    (
                        key.clone(),
                        if ["password", "token", "authorization", "cookie", "secret"]
                            .iter()
                            .any(|s| key.to_lowercase().contains(s))
                        {
                            json!("[скрыто]")
                        } else if key.to_lowercase().contains("proxy") && value.is_string() {
                            json!(redact_proxy(value.as_str().unwrap()))
                        } else {
                            sanitize(value)
                        },
                    )
                })
                .collect(),
        ),
        Value::Array(values) => Value::Array(values.iter().map(sanitize).collect()),
        Value::String(s) => {
            static URL: OnceLock<regex::Regex> = OnceLock::new();
            let regex = URL.get_or_init(|| {
                regex::Regex::new(r#"(?i)(?:https?|socks5h?)://[^\s"'<>]+"#).unwrap()
            });
            Value::String(
                regex
                    .replace_all(s, |caps: &regex::Captures| {
                        crate::probes::redact_url(&caps[0])
                    })
                    .into_owned(),
            )
        }
        _ => value.clone(),
    }
}
fn redact_proxy(raw: &str) -> String {
    raw.split(';')
        .map(|part| {
            if let Some((_, host)) = part.rsplit_once('@') {
                format!("[скрыто]@{host}")
            } else {
                crate::probes::redact_url(part)
            }
        })
        .collect::<Vec<_>>()
        .join(";")
}
pub fn record(kind: &str, data: &Value) {
    let mut slot = writer().lock().unwrap_or_else(|e| e.into_inner());
    let Some(w) = slot.as_mut() else {
        return;
    };
    let result = (|| -> Result<(), String> {
        if w.last_cleanup
            .is_none_or(|t| t.elapsed() > Duration::from_secs(3600))
        {
            prune(&w.dir, w.keep_days);
            w.last_cleanup = Some(Instant::now());
        }
        let path = w.dir.join(format!(
            "netwatch-core-{}.jsonl",
            Local::now().format("%Y-%m-%d")
        ));
        if fs::metadata(&path).is_ok_and(|m| m.len() >= 8 * 1024 * 1024) {
            let p1 = path.with_extension("1.jsonl");
            let p2 = path.with_extension("2.jsonl");
            if p2.exists() {
                fs::remove_file(&p2).map_err(|e| e.to_string())?;
            }
            if p1.exists() {
                fs::rename(&p1, &p2).map_err(|e| e.to_string())?;
            }
            fs::rename(&path, &p1).map_err(|e| e.to_string())?;
        }
        let row = json!({"schema":1,"at":Local::now().to_rfc3339_opts(chrono::SecondsFormat::Millis,false),"engine":env!("CARGO_PKG_VERSION"),"kind":kind,"data":sanitize(data)});
        let mut f = OpenOptions::new()
            .create(true)
            .append(true)
            .open(path)
            .map_err(|e| e.to_string())?;
        writeln!(f, "{row}").map_err(|e| e.to_string())?;
        Ok(())
    })();
    if let Err(error) = result {
        if w.last_error
            .is_none_or(|t| t.elapsed() > Duration::from_secs(60))
        {
            w.last_error = Some(Instant::now());
            drop(slot);
            crate::emit(
                "log",
                json!({"Level":"error","Message":format!("Не удалось записать журнал: {error}")}),
                None,
            );
        }
    }
}
fn owned_date(name: &str) -> Option<NaiveDate> {
    let suffix = if let Some(s) = name.strip_prefix("netwatch-core-") {
        if !s.ends_with(".jsonl") {
            return None;
        }
        s
    } else if let Some(s) = name.strip_prefix("netwatch_") {
        if !s.ends_with(".csv") {
            return None;
        }
        s
    } else if let Some(s) = name.strip_prefix("pulse_") {
        if !s.ends_with(".csv") {
            return None;
        }
        s
    } else {
        let s = name.strip_prefix("incidents_")?;
        if !s.ends_with(".log") {
            return None;
        }
        s
    };
    NaiveDate::parse_from_str(suffix.get(..10)?, "%Y-%m-%d").ok()
}
fn prune(dir: &Path, days: u64) {
    if days == 0 {
        return;
    }
    let cutoff = Local::now().date_naive() - chrono::Duration::days(days as i64);
    if let Ok(files) = fs::read_dir(dir) {
        for file in files.flatten() {
            if !file.file_type().is_ok_and(|t| t.is_file()) {
                continue;
            }
            let name = file.file_name();
            let name = name.to_string_lossy();
            if owned_date(&name).is_some_and(|date| date < cutoff)
                || ((name.starts_with("diagnostics_") || name.starts_with("diag_"))
                    && name.ends_with(".txt")
                    && file
                        .metadata()
                        .ok()
                        .and_then(|m| m.modified().ok())
                        .and_then(|t| t.elapsed().ok())
                        .is_some_and(|age| age.as_secs() > days * 86400))
            {
                let _ = fs::remove_file(file.path());
            }
        }
    }
    let diag = dir.join("diag");
    if let Ok(files) = fs::read_dir(diag) {
        for file in files.flatten() {
            if !file.file_type().is_ok_and(|t| t.is_file()) {
                continue;
            }
            let name = file.file_name();
            let name = name.to_string_lossy();
            if (name.starts_with("diagnostics_") || name.starts_with("diag_"))
                && name.ends_with(".txt")
                && file
                    .metadata()
                    .ok()
                    .and_then(|m| m.modified().ok())
                    .and_then(|t| t.elapsed().ok())
                    .is_some_and(|age| age.as_secs() > days * 86400)
            {
                let _ = fs::remove_file(file.path());
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn secrets_redacted_recursively() {
        let data = json!({"Url":"https://user:pass@example.com/a?api_key=SECRET#fragment","Context":{"Token":"SECRET"},"Error":"request https://a:b@example.com/b?token=SECRET failed"});
        let redacted = sanitize(&data).to_string();
        assert!(!redacted.contains("SECRET"));
        assert!(!redacted.contains("user:pass"));
        assert!(redacted.contains("example.com/a"));
    }
    #[test]
    fn retention_only_recognizes_owned_log_names() {
        assert!(owned_date("netwatch_2020-01-01.csv").is_some());
        assert!(owned_date("incidents_2020-01-01.log").is_some());
        assert!(owned_date("netwatch-core-2020-01-01.2.jsonl").is_some());
        assert!(owned_date("report_2020-01-01.html").is_none());
        assert!(owned_date("preferences.json").is_none());
    }
    #[test]
    fn zero_retention_preserves_old_logs() {
        let dir = std::env::temp_dir().join(format!("netwatch-retention-{}", std::process::id()));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join("netwatch_2000-01-01.csv");
        fs::write(&path, b"old").unwrap();
        prune(&dir, 0);
        assert!(path.exists());
        fs::remove_file(path).unwrap();
        fs::remove_dir(dir).unwrap();
    }
    #[test]
    fn proxy_credentials_without_scheme_are_hidden() {
        let clean = sanitize(
            &json!({"ProxyAddress":"https=user:secret@host:8080;http=alice:password@other:80"}),
        )
        .to_string();
        assert!(!clean.contains("secret"));
        assert!(!clean.contains("alice"));
        assert!(!clean.contains("password"));
    }
}

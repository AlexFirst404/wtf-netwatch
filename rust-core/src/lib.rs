//! C ABI boundary. The original Avalonia application owns presentation only.
#![recursion_limit = "512"]
mod diagnosis;
mod diagnostic_tools;
mod logging;
mod monitoring;
pub mod network;
pub mod probes;

use serde_json::{json, Value};
use std::{
    collections::VecDeque,
    ffi::{c_char, CStr, CString},
    panic::{catch_unwind, AssertUnwindSafe},
    sync::{Mutex, OnceLock},
};

static EVENTS: OnceLock<Mutex<VecDeque<Value>>> = OnceLock::new();
static DROPPED: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
fn queue() -> &'static Mutex<VecDeque<Value>> {
    EVENTS.get_or_init(|| Mutex::new(VecDeque::new()))
}
pub fn emit(kind: &str, data: Value, id: Option<&str>) {
    let event = json!({"kind":kind,"data":data,"id":id});
    let mut q = queue().lock().unwrap_or_else(|e| e.into_inner());
    // Monitoring is never stalled by a hidden or failed presentation process.
    if q.len() >= 2048 {
        q.pop_front();
        DROPPED.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    }
    q.push_back(event);
}
pub fn runtime() -> &'static tokio::runtime::Runtime {
    static RT: OnceLock<tokio::runtime::Runtime> = OnceLock::new();
    RT.get_or_init(|| {
        tokio::runtime::Builder::new_multi_thread()
            .worker_threads(3)
            .max_blocking_threads(8)
            .enable_all()
            .thread_name("netwatch-core")
            .build()
            .expect("Rust runtime initialization")
    })
}
fn dispatch(request: &Value) -> Result<Value, String> {
    let action = request
        .get("action")
        .and_then(Value::as_str)
        .ok_or("Не указано действие ядра")?;
    match action {
        "info" => Ok(
            json!({"engine":"Rust","version":env!("CARGO_PKG_VERSION"),"abi":1,"browserServer":false,"verdicts":diagnosis::catalogue()}),
        ),
        "start" => monitoring::start(request.get("config").cloned().unwrap_or(json!({}))),
        "config" => monitoring::configure(request.get("config").cloned().unwrap_or(json!({}))),
        "stop" => {
            let _ = diagnostic_tools::cancel(None);
            monitoring::stop()
        }
        "poll" => {
            let mut q = queue().lock().unwrap_or_else(|e| e.into_inner());
            let n = q.len().min(255);
            let mut events: Vec<Value> = q.drain(..n).collect();
            let lost = DROPPED.swap(0, std::sync::atomic::Ordering::AcqRel);
            if lost > 0 {
                events.insert(0,json!({"kind":"log","data":{"Level":"warning","Message":format!("Интерфейс не успевал читать события: пропущено {lost}. Полные измерения находятся в журнале; этот промежуток нельзя считать непрерывным наблюдением.")}}));
            }
            Ok(Value::Array(events))
        }
        "cancel" => diagnostic_tools::cancel(request.get("id").and_then(Value::as_str)),
        "context" => serde_json::to_value(network::snapshot_for(request["ipv6_only"] == true))
            .map_err(|e| e.to_string()),
        _ => runtime().block_on(diagnostic_tools::execute(request)),
    }
}

/// Input must be a readable NUL-terminated UTF-8 string owned by the caller.
/// Returned memory belongs to this DLL and must be released exactly once with nw_free.
///
/// # Safety
/// A non-null `request` must point to a readable, NUL-terminated byte string for the
/// duration of this call. The caller must not modify or free it concurrently.
#[no_mangle]
pub unsafe extern "C" fn nw_call(request: *const c_char) -> *mut c_char {
    let response = catch_unwind(AssertUnwindSafe(|| {
        if request.is_null() {
            return json!({"ok":false,"error":"Пустой запрос ядра"});
        }
        let bytes = CStr::from_ptr(request).to_bytes();
        if bytes.len() > 1024 * 1024 {
            return json!({"ok":false,"error":"Запрос превышает 1 MiB"});
        }
        match serde_json::from_slice::<Value>(bytes)
            .map_err(|e| format!("Некорректный JSON: {e}"))
            .and_then(|v| dispatch(&v))
        {
            Ok(result) => json!({"ok":true,"result":result}),
            Err(error) => json!({"ok":false,"error":error}),
        }
    }))
    .unwrap_or_else(|_| json!({"ok":false,"error":"Внутренняя ошибка Rust-ядра; запрос завершён"}));
    CString::new(response.to_string())
        .unwrap_or_default()
        .into_raw()
}
/// Only pointers returned by nw_call may be supplied. NULL is accepted.
///
/// # Safety
/// A non-null pointer must be an unfreed return value from this DLL's `nw_call`.
/// The caller must not retain references to the response after freeing it.
#[no_mangle]
pub unsafe extern "C" fn nw_free(response: *mut c_char) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !response.is_null() {
            drop(CString::from_raw(response));
        }
    }));
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn ffi_errors_and_owned_utf8_roundtrip() {
        unsafe {
            for request in ["{", r#"{"action":"not-supported"}"#] {
                let input = CString::new(request).unwrap();
                let ptr = nw_call(input.as_ptr());
                let value: Value = serde_json::from_slice(CStr::from_ptr(ptr).to_bytes()).unwrap();
                assert_eq!(value["ok"], false);
                nw_free(ptr);
            }
            let input = CString::new(r#"{"action":"info"}"#).unwrap();
            let ptr = nw_call(input.as_ptr());
            let value: Value = serde_json::from_slice(CStr::from_ptr(ptr).to_bytes()).unwrap();
            assert_eq!(value["result"]["engine"], "Rust");
            nw_free(ptr);
            nw_free(std::ptr::null_mut());
        }
    }
}

//! Local crash reports.
//!
//! The official desktop ships a crash reporter that uploads to a hosted service. This host does
//! not own such a service, so reports are written to the user profile instead:
//! `<home>/.zcode/gui-crashes/crash-*.json` (0600 on Unix, newest 20 kept). Both Rust panics and
//! uncaught renderer errors are captured, which is enough for a user to attach the file to a bug
//! report without any network egress.

use serde_json::{json, Value as J};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU8, Ordering};
use std::time::{SystemTime, UNIX_EPOCH};

const MAX_REPORTS: usize = 20;
const MAX_MESSAGE: usize = 8 * 1024;
const MAX_STACK: usize = 64 * 1024;

static JS_REPORTS: AtomicU8 = AtomicU8::new(0);

pub fn crash_dir(home: &Path) -> PathBuf {
    home.join(".zcode/gui-crashes")
}

fn now_ms() -> u128 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_millis())
        .unwrap_or(0)
}

fn write_report(home: &Path, payload: &J) -> Result<PathBuf, String> {
    let dir = crash_dir(home);
    std::fs::create_dir_all(&dir).map_err(|e| format!("create {}: {e}", dir.display()))?;
    let kind = payload
        .get("kind")
        .and_then(|value| value.as_str())
        .unwrap_or("crash");
    let path = dir.join(format!(
        "crash-{}-{}-{}.json",
        now_ms(),
        std::process::id(),
        kind.replace(|c: char| !c.is_ascii_alphanumeric() && c != '-', "_")
    ));
    let body = serde_json::to_vec_pretty(payload).map_err(|e| e.to_string())?;
    let mut options = std::fs::OpenOptions::new();
    options.write(true).create_new(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.mode(0o600);
    }
    let mut file = options
        .open(&path)
        .map_err(|e| format!("write {}: {e}", path.display()))?;
    file.write_all(&body)
        .and_then(|_| file.flush())
        .map_err(|e| format!("write {}: {e}", path.display()))?;
    rotate(&dir);
    Ok(path)
}

fn rotate(dir: &Path) {
    let Ok(entries) = std::fs::read_dir(dir) else {
        return;
    };
    let mut files: Vec<PathBuf> = entries
        .flatten()
        .filter(|entry| entry.file_name().to_string_lossy().starts_with("crash-"))
        .map(|entry| entry.path())
        .collect();
    if files.len() <= MAX_REPORTS {
        return;
    }
    files.sort();
    let excess = files.len() - MAX_REPORTS;
    for path in files.into_iter().take(excess) {
        let _ = std::fs::remove_file(path);
    }
}

fn base_payload(kind: &str) -> J {
    json!({
        "version": 1,
        "kind": kind,
        "appVersion": env!("CARGO_PKG_VERSION"),
        "os": std::env::consts::OS,
        "arch": std::env::consts::ARCH,
        "time": chrono::Utc::now().to_rfc3339(),
        "pid": std::process::id(),
    })
}

pub fn report_js(
    home: &Path,
    kind: &str,
    message: &str,
    stack: Option<&str>,
    url: Option<&str>,
) -> Result<(), String> {
    // A renderer error loop must not fill the profile; eleven reports per process is plenty.
    if JS_REPORTS.fetch_add(1, Ordering::Relaxed) >= 10 {
        return Ok(());
    }
    let mut payload = base_payload(kind);
    payload["message"] = json!(message.chars().take(MAX_MESSAGE).collect::<String>());
    if let Some(stack) = stack {
        payload["stack"] = json!(stack.chars().take(MAX_STACK).collect::<String>());
    }
    if let Some(url) = url {
        payload["url"] = json!(url.chars().take(2048).collect::<String>());
    }
    let path = write_report(home, &payload)?;
    eprintln!("[zcode-gui] crash report written: {}", path.display());
    Ok(())
}

/// Install the panic hook. Keeps the default stderr message and adds a JSON file.
pub fn install_panic_hook(home: PathBuf) {
    let previous = std::panic::take_hook();
    std::panic::set_hook(Box::new(move |info| {
        let payload = {
            let mut payload = base_payload("panic");
            let message = if let Some(value) = info.payload().downcast_ref::<&str>() {
                (*value).to_string()
            } else if let Some(value) = info.payload().downcast_ref::<String>() {
                value.clone()
            } else {
                "non-string panic payload".to_string()
            };
            payload["message"] = json!(message.chars().take(MAX_MESSAGE).collect::<String>());
            if let Some(location) = info.location() {
                payload["location"] = json!(format!(
                    "{}:{}:{}",
                    location.file(),
                    location.line(),
                    location.column()
                ));
            }
            payload["thread"] = json!(std::thread::current()
                .name()
                .unwrap_or("<unnamed>")
                .to_string());
            payload["backtrace"] = json!(std::backtrace::Backtrace::force_capture().to_string());
            payload
        };
        // The hook runs while unwinding; never let a report failure replace the panic.
        let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            if let Ok(path) = write_report(&home, &payload) {
                eprintln!("[zcode-gui] panic report written: {}", path.display());
            }
        }));
        previous(info);
    }));
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_home(tag: &str) -> PathBuf {
        let home = std::env::temp_dir().join(format!(
            "zcode-crash-{tag}-{}-{}",
            std::process::id(),
            now_ms()
        ));
        std::fs::create_dir_all(&home).unwrap();
        home
    }

    #[test]
    fn writes_js_report_and_rotates() {
        let home = temp_home("js");
        report_js(
            &home,
            "js-error",
            "boom",
            Some("Error: boom\n    at x"),
            Some("tauri://localhost/"),
        )
        .unwrap();
        let dir = crash_dir(&home);
        let files: Vec<_> = std::fs::read_dir(&dir).unwrap().flatten().collect();
        assert_eq!(files.len(), 1);
        let body: J = serde_json::from_slice(&std::fs::read(files[0].path()).unwrap()).unwrap();
        assert_eq!(body["kind"], "js-error");
        assert_eq!(body["message"], "boom");
        assert_eq!(body["appVersion"], env!("CARGO_PKG_VERSION"));

        for index in 0..(MAX_REPORTS + 5) {
            let path = dir.join(format!("crash-manual-{index:03}.json"));
            std::fs::write(path, "{}").unwrap();
        }
        rotate(&dir);
        let remaining = std::fs::read_dir(&dir).unwrap().flatten().count();
        assert!(remaining <= MAX_REPORTS, "rotation left {remaining} files");
        let _ = std::fs::remove_dir_all(&home);
    }

    #[test]
    fn caps_oversized_fields() {
        let home = temp_home("cap");
        let huge = "x".repeat(MAX_MESSAGE * 2);
        report_js(&home, "js-error", &huge, None, None).unwrap();
        let path = std::fs::read_dir(crash_dir(&home))
            .unwrap()
            .flatten()
            .next()
            .unwrap()
            .path();
        let body: J = serde_json::from_slice(&std::fs::read(path).unwrap()).unwrap();
        assert_eq!(body["message"].as_str().unwrap().len(), MAX_MESSAGE);
        let _ = std::fs::remove_dir_all(&home);
    }
}

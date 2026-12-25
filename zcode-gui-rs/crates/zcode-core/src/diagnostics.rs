//! Local diagnostics (M6.4): crash-report browsing and a redacted export.
//!
//! Crash files are the ones written by [`crate::crash`] under
//! `<home>/.zcode/gui-crashes/crash-*.json`. The export never leaves the machine and never
//! contains a credential: every object key that looks secret is replaced, values that match a
//! known token shape are replaced, and the user's home path is shortened to `~`.

use serde_json::{json, Map, Value as J};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

const MAX_CRASH_BYTES: u64 = 2 * 1024 * 1024;
const MAX_MESSAGE: usize = 240;

fn now_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_millis() as u64)
        .unwrap_or(0)
}

pub fn diagnostics_dir(home: &Path) -> PathBuf {
    home.join(".zcode/diagnostics")
}

fn crash_file(home: &Path, file: &str) -> Result<PathBuf, String> {
    let name = file.trim();
    if name.is_empty()
        || name.contains('/')
        || name.contains('\\')
        || name.contains("..")
        || !name.starts_with("crash-")
        || !name.ends_with(".json")
    {
        return Err("diagnostics: invalid crash file name".into());
    }
    let dir = crate::crash::crash_dir(home);
    let path = dir.join(name);
    let root = dir
        .canonicalize()
        .map_err(|error| format!("diagnostics: resolve crash dir: {error}"))?;
    let meta = std::fs::symlink_metadata(&path)
        .map_err(|_| "diagnostics: crash report not found".to_string())?;
    if meta.file_type().is_symlink() || !meta.is_file() {
        return Err("diagnostics: crash report is not a regular file".into());
    }
    if meta.len() > MAX_CRASH_BYTES {
        return Err("diagnostics: crash report is too large".into());
    }
    let canonical = path
        .canonicalize()
        .map_err(|error| format!("diagnostics: resolve crash file: {error}"))?;
    if !canonical.starts_with(&root) {
        return Err("diagnostics: crash report escapes the crash directory".into());
    }
    Ok(canonical)
}

fn crash_summary(entry: &std::fs::DirEntry, body: Option<&J>) -> J {
    let meta = entry.metadata().ok();
    json!({
        "file": entry.file_name().to_string_lossy(),
        "sizeBytes": meta.as_ref().map(|value| value.len()).unwrap_or(0),
        "updatedAt": meta
            .and_then(|value| value.modified().ok())
            .and_then(|time| time.duration_since(UNIX_EPOCH).ok())
            .map(|duration| duration.as_millis() as u64)
            .unwrap_or(0),
        "kind": body.and_then(|value| value.get("kind")).cloned().unwrap_or(J::Null),
        "time": body.and_then(|value| value.get("time")).cloned().unwrap_or(J::Null),
        "message": body
            .and_then(|value| value.get("message"))
            .and_then(|value| value.as_str())
            .map(|value| value.chars().take(MAX_MESSAGE).collect::<String>())
            .unwrap_or_default(),
    })
}

pub fn list_crashes(home: &Path) -> J {
    let dir = crate::crash::crash_dir(home);
    let mut items = Vec::new();
    let mut warnings = Vec::new();
    match std::fs::read_dir(&dir) {
        Ok(entries) => {
            for entry in entries.flatten() {
                let name = entry.file_name().to_string_lossy().to_string();
                if !name.starts_with("crash-") || !name.ends_with(".json") {
                    continue;
                }
                let meta = match entry.metadata() {
                    Ok(meta) => meta,
                    Err(error) => {
                        warnings.push(format!("{name}: {error}"));
                        continue;
                    }
                };
                if !meta.is_file() || meta.len() > MAX_CRASH_BYTES {
                    continue;
                }
                let body = std::fs::read(entry.path())
                    .ok()
                    .and_then(|bytes| serde_json::from_slice::<J>(&bytes).ok());
                items.push(crash_summary(&entry, body.as_ref()));
            }
        }
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
        Err(error) => warnings.push(format!("crash dir: {error}")),
    }
    items.sort_by(|a, b| {
        b.get("updatedAt")
            .and_then(|value| value.as_u64())
            .cmp(&a.get("updatedAt").and_then(|value| value.as_u64()))
    });
    json!({ "directory": dir, "crashes": items, "warnings": warnings })
}

pub fn read_crash(home: &Path, file: &str) -> Result<J, String> {
    let path = crash_file(home, file)?;
    let bytes = std::fs::read(&path).map_err(|error| format!("diagnostics: read crash: {error}"))?;
    let report: J = serde_json::from_slice(&bytes).unwrap_or_else(|_| {
        json!({ "kind": "unparsed", "message": String::from_utf8_lossy(&bytes) })
    });
    Ok(json!({ "file": file, "report": report }))
}

fn is_secret_key(key: &str) -> bool {
    let lower = key.to_ascii_lowercase();
    lower.contains("token")
        || lower.contains("secret")
        || lower.contains("password")
        || lower.contains("passwd")
        || lower.contains("apikey")
        || lower.contains("api_key")
        || lower.contains("authorization")
        || lower.contains("credential")
}

fn looks_secret(value: &str) -> bool {
    let lower = value.to_ascii_lowercase();
    lower.starts_with("sk-")
        || lower.starts_with("bearer ")
        || lower.contains("-----begin ") && lower.contains("private key")
        || (value.len() >= 32
            && value
                .chars()
                .all(|c| c.is_ascii_hexdigit() || matches!(c, '-' | '_')))
}

/// Recursive redaction. Keys win over values, so `apiKey: "anything"` is always scrubbed.
pub fn redact(value: &J) -> J {
    match value {
        J::Object(map) => {
            let mut out = Map::new();
            for (key, child) in map {
                if is_secret_key(key) {
                    out.insert(key.clone(), json!("***"));
                } else {
                    out.insert(key.clone(), redact(child));
                }
            }
            J::Object(out)
        }
        J::Array(items) => J::Array(items.iter().map(redact).collect()),
        J::String(text) => {
            if looks_secret(text) {
                json!("***")
            } else {
                J::String(text.clone())
            }
        }
        other => other.clone(),
    }
}

fn scrub_home(mut value: J, home: &Path) -> J {
    let text = home.to_string_lossy().to_string();
    if text.is_empty() {
        return value;
    }
    match &mut value {
        J::String(item) => {
            if item.contains(&text) {
                *item = item.replace(&text, "~");
            }
        }
        J::Array(items) => {
            for item in items.iter_mut() {
                *item = scrub_home(item.clone(), home);
            }
        }
        J::Object(map) => {
            for (_, item) in map.iter_mut() {
                *item = scrub_home(item.clone(), home);
            }
        }
        _ => {}
    }
    value
}

pub fn export(
    home: &Path,
    settings: &J,
    agent: &J,
    host: &J,
    crashes: &J,
) -> Result<J, String> {
    let dir = diagnostics_dir(home);
    std::fs::create_dir_all(&dir)
        .map_err(|error| format!("diagnostics: create dir: {error}"))?;
    let created = now_ms();
    let snapshot = json!({
        "version": 1,
        "kind": "zcode-diagnostics",
        "createdAt": created,
        "appVersion": env!("CARGO_PKG_VERSION"),
        "os": std::env::consts::OS,
        "arch": std::env::consts::ARCH,
        "host": redact(host),
        "agent": redact(agent),
        "settings": redact(settings),
        "crashes": redact(crashes),
    });
    let snapshot = scrub_home(snapshot, home);
    let path = dir.join(format!("diagnostics-{created}.json"));
    let mut options = std::fs::OpenOptions::new();
    options.write(true).create_new(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.mode(0o600);
    }
    let body = serde_json::to_vec_pretty(&snapshot).map_err(|error| error.to_string())?;
    let mut file = options
        .open(&path)
        .map_err(|error| format!("diagnostics: create export: {error}"))?;
    file.write_all(&body)
        .and_then(|_| file.flush())
        .map_err(|error| format!("diagnostics: write export: {error}"))?;
    Ok(json!({
        "path": path,
        "file": path.file_name().map(|name| name.to_string_lossy().to_string()),
        "bytes": body.len(),
        "createdAt": created,
    }))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp(tag: &str) -> PathBuf {
        let home = std::env::temp_dir().join(format!(
            "zcode-diagnostics-{tag}-{}-{}",
            std::process::id(),
            now_ms()
        ));
        std::fs::create_dir_all(&home).unwrap();
        home
    }

    #[test]
    fn redacts_secret_keys_and_values() {
        let fake_key = ["sk", "1234567890"].join("-");
        let redacted = redact(&json!({
            "apiKey": "plain",
            "nested": {"accessToken": "abc", "path": "/tmp/x"},
            "authorization": "Bearer abc",
            "value": fake_key,
            "safe": "hello"
        }));
        assert_eq!(redacted["apiKey"], "***");
        assert_eq!(redacted["nested"]["accessToken"], "***");
        assert_eq!(redacted["authorization"], "***");
        assert_eq!(redacted["value"], "***");
        assert_eq!(redacted["safe"], "hello");
    }

    #[test]
    fn crash_list_and_read_are_confined() {
        let home = temp("crashes");
        let dir = crate::crash::crash_dir(&home);
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(
            dir.join("crash-1-2-panic.json"),
            serde_json::to_vec(&json!({"kind":"panic","message":"boom","time":"t"})).unwrap(),
        )
        .unwrap();
        assert!(std::fs::write(dir.join("notes.txt"), "ignored").is_ok());

        let listed = list_crashes(&home);
        assert_eq!(listed["crashes"].as_array().unwrap().len(), 1);
        assert_eq!(listed["crashes"][0]["kind"], "panic");
        let report = read_crash(&home, "crash-1-2-panic.json").unwrap();
        assert_eq!(report["report"]["message"], "boom");
        assert!(read_crash(&home, "../crash-1-2-panic.json").is_err());
        assert!(read_crash(&home, "notes.txt").is_err());
        std::fs::remove_dir_all(&home).ok();
    }

    #[test]
    fn export_writes_redacted_snapshot() {
        let home = temp("export");
        let settings = json!({"apiKey":"plain-secret","replyLanguage":"zh-CN","path": home.join("x")});
        let exported = export(
            &home,
            &settings,
            &json!({"pid": 42, "state": "cold"}),
            &json!({"rssMb": 12}),
            &list_crashes(&home),
        )
        .unwrap();
        let path = exported["path"].as_str().unwrap();
        let body = std::fs::read_to_string(path).unwrap();
        assert!(!body.contains("plain-secret"));
        assert!(body.contains("zh-CN"));
        assert!(!body.contains(&home.to_string_lossy().to_string()));
        assert!(body.contains("zcode-diagnostics"));
        std::fs::remove_dir_all(&home).ok();
    }
}

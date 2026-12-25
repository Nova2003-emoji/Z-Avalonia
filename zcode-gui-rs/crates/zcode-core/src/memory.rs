//! Local memory files (M6.4).
//!
//! Two managed roots:
//! * **global** — `<home>/.zcode/memories/*.md`
//! * **workspace** — `<workspace>/.zcode/memories/*.md`
//!
//! This module is deliberately small and defensive. User-supplied names never become paths
//! directly: they must match `[A-Za-z0-9_-][A-Za-z0-9._-]*`, may not contain separators or
//! `..`, and are normalised to a `.md` file under the canonical scope root. Reads reject a file
//! that is a symlink or whose canonical path escapes the root; writes are atomic (temp file +
//! rename) and refuse to follow a symlink, so a hostile workspace cannot redirect a write.

use serde_json::{json, Value as J};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

pub const MAX_MEMORY_BYTES: usize = 1024 * 1024;
const MAX_NAME: usize = 128;
const MAX_PREVIEW: usize = 240;

fn now_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_millis() as u64)
        .unwrap_or(0)
}

/// Normalise a public scope string. `None` means "all scopes" for listing only.
pub fn normalise_scope(scope: Option<&str>) -> Result<&'static str, String> {
    match scope.map(|value| value.trim().to_ascii_lowercase()) {
        None => Err("memory: scope is required (global|workspace)".into()),
        Some(value) if value == "global" => Ok("global"),
        Some(value) if value == "workspace" || value == "project" => Ok("workspace"),
        Some(other) => Err(format!("memory: unknown scope '{other}' (global|workspace)")),
    }
}

/// Validate and normalise a memory name into `name.md`.
pub fn normalise_name(name: &str) -> Result<String, String> {
    if name.chars().any(|c| c.is_control()) {
        return Err("memory: name contains control characters".into());
    }
    let trimmed = name.trim();
    if trimmed.is_empty() {
        return Err("memory: name is required".into());
    }
    if trimmed.len() > MAX_NAME {
        return Err(format!("memory: name is longer than {MAX_NAME} bytes"));
    }
    if trimmed.starts_with('.') {
        return Err("memory: name must not start with '.'".into());
    }
    if !trimmed
        .chars()
        .all(|c| c.is_ascii_alphanumeric() || matches!(c, '-' | '_' | '.'))
    {
        return Err("memory: name may contain only letters, digits, '-', '_' and '.'".into());
    }
    if trimmed.contains("..") {
        return Err("memory: name must not contain '..'".into());
    }
    let mut name = trimmed.to_string();
    if !name.to_ascii_lowercase().ends_with(".md") {
        name.push_str(".md");
    }
    Ok(name)
}

pub fn scope_root(home: &Path, workspace: &Path, scope: &str) -> Result<PathBuf, String> {
    let root = match scope {
        "global" => home.join(".zcode/memories"),
        "workspace" => workspace.join(".zcode/memories"),
        other => return Err(format!("memory: unknown scope '{other}'")),
    };
    std::fs::create_dir_all(&root).map_err(|error| format!("memory: create root: {error}"))?;
    root.canonicalize()
        .map_err(|error| format!("memory: resolve root: {error}"))
}

fn validated_file(root: &Path, name: &str) -> Result<PathBuf, String> {
    let normal = normalise_name(name)?;
    let candidate = root.join(&normal);
    let parent = candidate
        .parent()
        .ok_or_else(|| "memory: name has no parent".to_string())?;
    if parent != root {
        return Err("memory: name escapes the memory root".into());
    }
    Ok(candidate)
}

fn metadata(root: &Path, path: &Path) -> Result<J, String> {
    let meta = std::fs::symlink_metadata(path)
        .map_err(|error| format!("memory: stat {}: {error}", path.display()))?;
    if meta.file_type().is_symlink() {
        return Err("memory: refusing to follow a symlink".into());
    }
    if !meta.is_file() {
        return Err("memory: not a regular file".into());
    }
    let canonical = path
        .canonicalize()
        .map_err(|error| format!("memory: resolve {}: {error}", path.display()))?;
    if !canonical.starts_with(root) {
        return Err("memory: file escapes the memory root".into());
    }
    let name = path
        .file_name()
        .and_then(|value| value.to_str())
        .unwrap_or_default()
        .to_string();
    Ok(json!({
        "name": name,
        "sizeBytes": meta.len(),
        "updatedAt": meta
            .modified()
            .ok()
            .and_then(|time| time.duration_since(UNIX_EPOCH).ok())
            .map(|duration| duration.as_millis() as u64)
            .unwrap_or(0),
    }))
}

fn read_text(root: &Path, path: &Path) -> Result<(J, String), String> {
    let meta = metadata(root, path)?;
    if meta
        .get("sizeBytes")
        .and_then(|value| value.as_u64())
        .unwrap_or(0)
        > MAX_MEMORY_BYTES as u64
    {
        return Err(format!("memory: file exceeds {MAX_MEMORY_BYTES} bytes"));
    }
    let content = std::fs::read_to_string(path)
        .map_err(|error| format!("memory: read {}: {error}", path.display()))?;
    Ok((meta, content))
}

/// `<scope>` entries, sorted by name. `scope = None` lists both roots.
pub fn list(home: &Path, workspace: &Path, scope: Option<&str>) -> Result<J, String> {
    let scopes: Vec<&str> = match scope {
        Some(value) => vec![normalise_scope(Some(value))?],
        None => vec!["global", "workspace"],
    };
    let mut memories = Vec::new();
    let mut warnings = Vec::new();
    for scope in scopes {
        let root = scope_root(home, workspace, scope)?;
        let entries = match std::fs::read_dir(&root) {
            Ok(entries) => entries,
            Err(error) => {
                warnings.push(format!("{scope}: {error}"));
                continue;
            }
        };
        for entry in entries.flatten() {
            let path = entry.path();
            if path.extension().and_then(|value| value.to_str()) != Some("md") {
                continue;
            }
            match read_text(&root, &path) {
                Ok((meta, content)) => {
                    let preview: String = content.chars().take(MAX_PREVIEW).collect();
                    memories.push(json!({
                        "scope": scope,
                        "name": meta.get("name").cloned().unwrap_or_default(),
                        "sizeBytes": meta.get("sizeBytes").cloned().unwrap_or_default(),
                        "updatedAt": meta.get("updatedAt").cloned().unwrap_or_default(),
                        "preview": preview,
                    }));
                }
                Err(error) => warnings.push(format!("{scope}: {error}")),
            }
        }
    }
    memories.sort_by(|a, b| {
        let left = (
            a.get("scope").and_then(|value| value.as_str()).unwrap_or_default(),
            a.get("name").and_then(|value| value.as_str()).unwrap_or_default(),
        );
        let right = (
            b.get("scope").and_then(|value| value.as_str()).unwrap_or_default(),
            b.get("name").and_then(|value| value.as_str()).unwrap_or_default(),
        );
        left.cmp(&right)
    });
    Ok(json!({ "memories": memories, "warnings": warnings }))
}

pub fn read(home: &Path, workspace: &Path, scope: &str, name: &str) -> Result<J, String> {
    let scope = normalise_scope(Some(scope))?;
    let root = scope_root(home, workspace, scope)?;
    let path = validated_file(&root, name)?;
    let (meta, content) = read_text(&root, &path)?;
    Ok(json!({
        "scope": scope,
        "name": meta.get("name").cloned().unwrap_or_default(),
        "sizeBytes": meta.get("sizeBytes").cloned().unwrap_or_default(),
        "updatedAt": meta.get("updatedAt").cloned().unwrap_or_default(),
        "content": content,
    }))
}

/// Atomic save. Refuses to overwrite a symlink and never leaves a partial file behind.
pub fn save(home: &Path, workspace: &Path, scope: &str, name: &str, content: &str) -> Result<J, String> {
    let scope = normalise_scope(Some(scope))?;
    if content.len() > MAX_MEMORY_BYTES {
        return Err(format!("memory: content exceeds {MAX_MEMORY_BYTES} bytes"));
    }
    let root = scope_root(home, workspace, scope)?;
    let path = validated_file(&root, name)?;
    if let Ok(meta) = std::fs::symlink_metadata(&path) {
        if meta.file_type().is_symlink() {
            return Err("memory: refusing to overwrite a symlink".into());
        }
    }
    let temp = root.join(format!(".{}.{}.tmp", normalise_name(name)?, now_ms()));
    let mut file = std::fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&temp)
        .map_err(|error| format!("memory: create temp: {error}"))?;
    file.write_all(content.as_bytes())
        .and_then(|_| file.flush())
        .map_err(|error| format!("memory: write temp: {error}"))?;
    drop(file);
    std::fs::rename(&temp, &path)
        .map_err(|error| format!("memory: publish {}: {error}", path.display()))?;
    let meta = metadata(&root, &path)?;
    Ok(json!({
        "saved": true,
        "memory": {
            "scope": scope,
            "name": meta.get("name").cloned().unwrap_or_default(),
            "sizeBytes": meta.get("sizeBytes").cloned().unwrap_or_default(),
            "updatedAt": meta.get("updatedAt").cloned().unwrap_or_default(),
        }
    }))
}

pub fn delete(home: &Path, workspace: &Path, scope: &str, name: &str) -> Result<J, String> {
    let scope = normalise_scope(Some(scope))?;
    let root = scope_root(home, workspace, scope)?;
    let path = validated_file(&root, name)?;
    if !path.exists() && std::fs::symlink_metadata(&path).is_err() {
        return Err("memory: not found".into());
    }
    // `metadata` rejects symlinks / non-regular files before any unlink.
    metadata(&root, &path)?;
    std::fs::remove_file(&path)
        .map_err(|error| format!("memory: delete {}: {error}", path.display()))?;
    Ok(json!({ "deleted": true, "scope": scope, "name": normalise_name(name)? }))
}

pub fn clear(home: &Path, workspace: &Path, scope: &str) -> Result<J, String> {
    let scope = normalise_scope(Some(scope))?;
    let root = scope_root(home, workspace, scope)?;
    let mut removed = 0u64;
    let mut skipped = 0u64;
    let entries = std::fs::read_dir(&root).map_err(|error| format!("memory: list root: {error}"))?;
    for entry in entries.flatten() {
        let path = entry.path();
        if path.extension().and_then(|value| value.to_str()) != Some("md") {
            continue;
        }
        if metadata(&root, &path).is_err() {
            skipped += 1;
            continue;
        }
        match std::fs::remove_file(&path) {
            Ok(()) => removed += 1,
            Err(_) => skipped += 1,
        }
    }
    Ok(json!({ "cleared": removed, "skipped": skipped, "scope": scope }))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp(tag: &str) -> (PathBuf, PathBuf) {
        let base = std::env::temp_dir().join(format!(
            "zcode-memory-{tag}-{}-{}",
            std::process::id(),
            now_ms()
        ));
        let home = base.join("home");
        let workspace = base.join("workspace");
        std::fs::create_dir_all(&home).unwrap();
        std::fs::create_dir_all(&workspace).unwrap();
        (home, workspace)
    }

    #[test]
    fn save_read_list_delete_round_trip() {
        let (home, workspace) = temp("roundtrip");
        let saved = save(&home, &workspace, "global", "notes", "hello memory").unwrap();
        assert_eq!(saved["memory"]["name"], "notes.md");
        let read_back = read(&home, &workspace, "global", "notes.md").unwrap();
        assert_eq!(read_back["content"], "hello memory");
        let listed = list(&home, &workspace, Some("global")).unwrap();
        assert_eq!(listed["memories"].as_array().unwrap().len(), 1);
        assert_eq!(listed["memories"][0]["preview"], "hello memory");
        delete(&home, &workspace, "global", "notes").unwrap();
        assert!(read(&home, &workspace, "global", "notes").is_err());
        std::fs::remove_dir_all(home.parent().unwrap()).ok();
    }

    #[test]
    fn workspace_scope_is_separate_from_global() {
        let (home, workspace) = temp("scopes");
        save(&home, &workspace, "global", "shared", "g").unwrap();
        save(&home, &workspace, "workspace", "shared", "w").unwrap();
        assert_eq!(read(&home, &workspace, "global", "shared").unwrap()["content"], "g");
        assert_eq!(read(&home, &workspace, "workspace", "shared").unwrap()["content"], "w");
        let all = list(&home, &workspace, None).unwrap();
        assert_eq!(all["memories"].as_array().unwrap().len(), 2);
        std::fs::remove_dir_all(home.parent().unwrap()).ok();
    }

    #[test]
    fn rejects_traversal_and_unsafe_names() {
        let (home, workspace) = temp("escape");
        let long = "x".repeat(200);
        for name in ["../evil", "..", ".hidden", "a/b", "a\\b", "name\n", long.as_str()] {
            assert!(normalise_name(name).is_err(), "{name:?} should be rejected");
        }
        assert!(save(&home, &workspace, "global", "../escape", "x").is_err());
        assert!(read(&home, &workspace, "global", "../../etc/passwd").is_err());
        std::fs::remove_dir_all(home.parent().unwrap()).ok();
    }

    #[test]
    fn refuses_to_follow_symlinks() {
        let (home, workspace) = temp("symlink");
        let root = scope_root(&home, &workspace, "global").unwrap();
        let outside = home.join("outside.md");
        std::fs::write(&outside, "secret").unwrap();
        #[cfg(unix)]
        {
            std::os::unix::fs::symlink(&outside, root.join("link.md")).unwrap();
            assert!(read(&home, &workspace, "global", "link").is_err());
            assert!(save(&home, &workspace, "global", "link", "overwrite").is_err());
            let cleared = clear(&home, &workspace, "global").unwrap();
            assert_eq!(cleared["cleared"], 0);
            assert_eq!(cleared["skipped"], 1);
            assert_eq!(std::fs::read_to_string(&outside).unwrap(), "secret");
        }
        std::fs::remove_dir_all(home.parent().unwrap()).ok();
    }

    #[test]
    fn rejects_unknown_scope_and_oversize_content() {
        let (home, workspace) = temp("limits");
        assert!(normalise_scope(Some("system")).is_err());
        assert!(normalise_scope(None).is_err());
        let huge = "x".repeat(MAX_MEMORY_BYTES + 1);
        assert!(save(&home, &workspace, "global", "big", &huge).is_err());
        std::fs::remove_dir_all(home.parent().unwrap()).ok();
    }
}

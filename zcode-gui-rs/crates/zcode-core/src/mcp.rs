//! Host-side MCP config sync, ported from the official `mcp-sync` service.
//!
//! The renderer writes user/workspace MCP servers through this service and reads them back
//! from the CLI-compatible directories. Runtime status/trust still belongs to the agent;
//! trust decisions are forwarded to `workspace/mcp/trust` by `channelserver`.

use serde_json::{json, Map, Value as J};
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};

const ZCODE_SOURCE: &str = "zcode";
const AGENTS_SOURCE: &str = "agents";
const ZCODE_SERVER_KEY: &str = "mcp.servers";
const AGENTS_SERVER_KEY: &str = "mcpServers";
const ENABLED_KEY: &str = "enabled";
const LEGACY_ENABLE_KEY: &str = "enable";

struct Descriptor {
    source: &'static str,
    user_segments: &'static [&'static str],
    workspace_segments: &'static [&'static str],
    file_name: &'static str,
    key: &'static str,
}

const ZCODE: Descriptor = Descriptor {
    source: ZCODE_SOURCE,
    user_segments: &[".zcode", "cli"],
    workspace_segments: &[".zcode"],
    file_name: "config.json",
    key: ZCODE_SERVER_KEY,
};

const AGENTS: Descriptor = Descriptor {
    source: AGENTS_SOURCE,
    user_segments: &[".agents"],
    workspace_segments: &[".agents"],
    file_name: "mcp.json",
    key: AGENTS_SERVER_KEY,
};

fn descriptor(source: &str) -> Option<&'static Descriptor> {
    match source {
        ZCODE_SOURCE => Some(&ZCODE),
        AGENTS_SOURCE => Some(&AGENTS),
        _ => None,
    }
}

fn config_path(desc: &Descriptor, scope: &str, home: &Path, workspace: &Path) -> PathBuf {
    let (base, segments) = if scope == "workspace" {
        (workspace, desc.workspace_segments)
    } else {
        (home, desc.user_segments)
    };
    let mut path = base.to_path_buf();
    for segment in segments {
        path.push(segment);
    }
    path.push(desc.file_name);
    path
}

/// Read the top-level JSON object from `path`.
///
/// A missing file, an empty/whitespace-only file, and a JSON `null` root all mean "no
/// config yet": they carry nothing that could be lost, so callers may rewrite them. That
/// matters because otherwise a crash, an external tool, or a committed empty workspace
/// `.zcode/config.json` leaves every save action (including `delete`) failing forever
/// with no way to repair the file. Every other failure — an unreadable file,
/// invalid JSON, or a non-object root that may hold data — is returned as an error so
/// callers never treat a config they could not fully read as empty and overwrite it.
fn read_json_object(path: &Path) -> Result<Map<String, J>, String> {
    let text = match fs::read_to_string(path) {
        Ok(text) => text,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
            return Ok(Map::new());
        }
        Err(error) => return Err(format!("{}: {error}", path.display())),
    };
    if text.trim().is_empty() {
        return Ok(Map::new());
    }
    match serde_json::from_str::<J>(&text) {
        Ok(J::Object(map)) => Ok(map),
        // `null` is the conventional "no value" marker; it has no keys to preserve.
        Ok(J::Null) => Ok(Map::new()),
        Ok(_) => Err(format!("{}: expected a JSON object", path.display())),
        Err(error) => Err(format!("{}: {error}", path.display())),
    }
}

fn server_map(parsed: &Map<String, J>, key: &str) -> Map<String, J> {
    let raw = if key == ZCODE_SERVER_KEY {
        parsed
            .get("mcp")
            .and_then(|value| value.as_object())
            .and_then(|mcp| mcp.get("servers"))
            .and_then(|value| value.as_object())
    } else {
        parsed.get(key).and_then(|value| value.as_object())
    };
    raw.cloned().unwrap_or_default()
}

fn write_server_map(
    current: &Map<String, J>,
    key: &str,
    servers: Map<String, J>,
) -> Map<String, J> {
    let mut next = current.clone();
    if key == ZCODE_SERVER_KEY {
        let mut mcp = next
            .get("mcp")
            .and_then(|value| value.as_object())
            .cloned()
            .unwrap_or_default();
        mcp.insert("servers".into(), J::Object(servers));
        next.insert("mcp".into(), J::Object(mcp));
    } else {
        next.insert(key.into(), J::Object(servers));
    }
    next
}

fn read_server_enabled(config: &J) -> bool {
    config.get(ENABLED_KEY).and_then(|value| value.as_bool()) != Some(false)
}

fn set_server_enabled(config: &J, enabled: bool) -> J {
    let mut next = config.as_object().cloned().unwrap_or_default();
    next.remove(LEGACY_ENABLE_KEY);
    next.remove(ENABLED_KEY);
    if !enabled {
        next.insert(ENABLED_KEY.into(), J::Bool(false));
    }
    J::Object(next)
}

fn migrate_legacy_enable(mut servers: Map<String, J>) -> (Map<String, J>, bool) {
    let mut changed = false;
    for config in servers.values_mut() {
        let Some(object) = config.as_object_mut() else {
            continue;
        };
        if !object.contains_key(LEGACY_ENABLE_KEY) {
            continue;
        }
        // Conflicting flags mean disabled: older desktop builds wrote enable:false while
        // an imported config still carried enabled:true.
        let disabled = object.get(LEGACY_ENABLE_KEY) == Some(&J::Bool(false))
            || object.get(ENABLED_KEY) == Some(&J::Bool(false));
        object.remove(LEGACY_ENABLE_KEY);
        object.remove(ENABLED_KEY);
        if disabled {
            object.insert(ENABLED_KEY.into(), J::Bool(false));
        }
        changed = true;
    }
    (servers, changed)
}

/// Filesystems that do not implement `fsync` (some network/FUSE mounts) report
/// `EINVAL`/`ENOSYS`/`EOPNOTSUPP` instead of succeeding. Durability there is simply
/// best-effort; refusing every save would make MCP editing impossible on those mounts.
/// Real I/O failures (ENOSPC, EIO, …) still abort the save.
#[cfg(unix)]
fn fsync_unsupported_os(code: Option<i32>) -> bool {
    // EINVAL 22, ENOSYS 38, ENOTSUP 45 (macOS), EOPNOTSUPP 95 (Linux) / 102 (macOS).
    matches!(code, Some(22) | Some(38) | Some(45) | Some(95) | Some(102))
}

#[cfg(windows)]
fn fsync_unsupported_os(code: Option<i32>) -> bool {
    // ERROR_INVALID_FUNCTION 1, ERROR_NOT_SUPPORTED 50.
    matches!(code, Some(1) | Some(50))
}

#[cfg(not(any(unix, windows)))]
fn fsync_unsupported_os(_code: Option<i32>) -> bool {
    false
}

fn fsync_unsupported(error: &std::io::Error) -> bool {
    error.kind() == std::io::ErrorKind::Unsupported || fsync_unsupported_os(error.raw_os_error())
}

/// Write `body` to an already-created temp file and flush it to disk. On failure the
/// caller removes the file.
fn write_and_sync(file: &mut fs::File, temp: &Path, body: &str) -> Result<(), String> {
    file.write_all(body.as_bytes())
        .map_err(|error| format!("write {}: {error}", temp.display()))?;
    file.flush()
        .map_err(|error| format!("flush {}: {error}", temp.display()))?;
    // Make sure the bytes really hit the disk before the rename publishes them.
    match file.sync_all() {
        Ok(()) => {}
        Err(error) if !fsync_unsupported(&error) => {
            return Err(format!("sync {}: {error}", temp.display()));
        }
        // The filesystem cannot fsync at all; publishing the bytes is still the best we
        // can do and is better than failing every save.
        Err(_) => {}
    }
    Ok(())
}

/// Create `temp` exclusively, write `body`, and flush it to disk before the caller
/// publishes it with a rename. On any failure after the file was created, `temp` is
/// removed here so a failed save cannot leak `.tmp-*` files.
fn write_temp_file(temp: &Path, body: &str) -> Result<(), String> {
    let mut options = OpenOptions::new();
    options.write(true).create_new(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.mode(0o600);
    }
    let mut file = options
        .open(temp)
        .map_err(|error| format!("open {}: {error}", temp.display()))?;
    let result = write_and_sync(&mut file, temp, body);
    if result.is_err() {
        let _ = fs::remove_file(temp);
    }
    result
}

/// Best-effort copy of the previous config next to it (`<name>.bak`).
///
/// `fs::copy`/`OpenOptions` follow symlinks, and the config directory can be
/// attacker-controlled (a workspace `.zcode/config.json` is committed repo content).
/// A symlink at either end would therefore read or — worse — truncate and overwrite an
/// arbitrary user file. Only regular files are backed up; anything else is skipped.
fn write_backup(path: &Path, file_name: &str) {
    let Ok(source_meta) = fs::symlink_metadata(path) else {
        return;
    };
    if !source_meta.file_type().is_file() {
        return;
    }
    let backup = path.with_file_name(format!("{file_name}.bak"));
    match fs::symlink_metadata(&backup) {
        // Unlink the existing regular backup first so the exclusive create below cannot
        // be redirected through a link swapped in after the metadata check.
        Ok(meta) if meta.file_type().is_file() => {
            if fs::remove_file(&backup).is_err() {
                return;
            }
        }
        // A symlink, directory, or device here would be followed or written through.
        Ok(_) => return,
        // No backup yet: create one below.
        Err(_) => {}
    }
    let Ok(bytes) = fs::read(path) else {
        return;
    };
    let mut options = OpenOptions::new();
    options.write(true).create_new(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.mode(0o600);
    }
    let Ok(mut file) = options.open(&backup) else {
        return;
    };
    let _ = file.write_all(&bytes);
}

fn write_json_atomic(path: &Path, value: &J, backup: bool) -> Result<(), String> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).map_err(|error| error.to_string())?;
    }
    let body = format!(
        "{}\n",
        serde_json::to_string_pretty(value).map_err(|error| error.to_string())?
    );
    let file_name = path
        .file_name()
        .map(|name| name.to_string_lossy().to_string())
        .unwrap_or_else(|| "config.json".into());
    let temp = path.with_file_name(format!(
        ".{file_name}.tmp-{}-{}",
        std::process::id(),
        chrono::Utc::now().timestamp_nanos_opt().unwrap_or(0)
    ));
    write_temp_file(&temp, &body)?;
    // Best-effort backup of the previous contents for recovery/inspection. Workspace
    // configs live in the user's repository (`.zcode/config.json`, `.agents/mcp.json`),
    // where a `.bak` copy would leak the full MCP config (including `env` API keys) unless
    // the repo happens to ignore it, so only user-directory configs are backed up.
    if backup {
        write_backup(path, &file_name);
    }
    // `fs::rename` replaces an existing destination on both Unix and Windows, so there is
    // no window where the target is missing.
    fs::rename(&temp, path).map_err(|error| {
        let _ = fs::remove_file(&temp);
        format!("rename {}: {error}", temp.display())
    })
}

fn read_records(desc: &Descriptor, scope: &str, home: &Path, workspace: &Path) -> Vec<J> {
    let path = config_path(desc, scope, home, workspace);
    // Read side stays lenient: an unreadable/corrupt config lists no servers, matching the
    // historical behavior. Only writes refuse to proceed on a config they cannot parse.
    let Ok(parsed) = read_json_object(&path) else {
        return Vec::new();
    };
    let (servers, changed) = migrate_legacy_enable(server_map(&parsed, desc.key));
    if changed {
        let next = write_server_map(&parsed, desc.key, servers.clone());
        let _ = write_json_atomic(&path, &J::Object(next), scope == "user");
    }
    let path_string = path.to_string_lossy().to_string();
    let directory = path
        .parent()
        .map(|parent| parent.to_string_lossy().to_string())
        .unwrap_or_default();
    let workspace_string = workspace.to_string_lossy().to_string();
    servers
        .into_iter()
        .map(|(name, config)| {
            let mut record = Map::new();
            record.insert("source".into(), json!("zcodeagentmcp"));
            record.insert("scope".into(), json!(scope));
            record.insert("name".into(), json!(name));
            record.insert("enabled".into(), json!(read_server_enabled(&config)));
            record.insert("config".into(), config);
            if scope == "workspace" && !workspace_string.is_empty() {
                record.insert("projectPath".into(), json!(workspace_string));
            }
            let mut location = Map::new();
            location.insert("source".into(), json!(desc.source));
            location.insert(
                "scope".into(),
                json!(if scope == "workspace" {
                    "project"
                } else {
                    "user"
                }),
            );
            location.insert("directoryPath".into(), json!(directory));
            if scope == "workspace" && !workspace_string.is_empty() {
                location.insert("projectPath".into(), json!(workspace_string));
            }
            record.insert("location".into(), J::Object(location));
            record.insert(
                "file".into(),
                json!({"format": "json", "filePath": path_string}),
            );
            J::Object(record)
        })
        .collect()
}

fn preferred_records(scope: &str, home: &Path, workspace: &Path) -> Vec<J> {
    let zcode = read_records(&ZCODE, scope, home, workspace);
    if !zcode.is_empty() {
        return zcode;
    }
    read_records(&AGENTS, scope, home, workspace)
}

pub fn load(home: &Path, fallback_workspace: &str, request: &J) -> Result<J, String> {
    let workspace = request
        .get("workspacePath")
        .and_then(|value| value.as_str())
        .filter(|value| !value.is_empty())
        .unwrap_or(fallback_workspace)
        .to_string();
    let mut servers = Vec::new();
    if !workspace.is_empty() {
        servers.extend(preferred_records("workspace", home, Path::new(&workspace)));
    }
    servers.extend(preferred_records("user", home, Path::new(&workspace)));
    Ok(json!({ "servers": servers }))
}

fn required_str<'a>(request: &'a J, key: &str) -> Result<&'a str, String> {
    request
        .get(key)
        .and_then(|value| value.as_str())
        .filter(|value| !value.trim().is_empty())
        .ok_or_else(|| format!("{key} is required"))
}

pub fn save(home: &Path, request: &J) -> Result<J, String> {
    let action = required_str(request, "action")?;
    let name = required_str(request, "name")?;
    let project_path = request
        .get("projectPath")
        .and_then(|value| value.as_str())
        .filter(|value| !value.is_empty())
        .map(str::to_string);
    let scope = if project_path.is_some() {
        "workspace"
    } else {
        "user"
    };
    let workspace = project_path
        .as_deref()
        .map(PathBuf::from)
        .unwrap_or_default();

    match action {
        "set-enabled" => {
            let enabled = request
                .get("enabled")
                .and_then(|value| value.as_bool())
                .ok_or_else(|| "Missing enabled value for MCP set-enabled action".to_string())?;
            let location = request.get("location").filter(|value| value.is_object());
            let source = location
                .and_then(|value| value.get("source"))
                .and_then(|value| value.as_str())
                .unwrap_or(ZCODE_SOURCE);
            let desc = descriptor(source)
                .ok_or_else(|| format!("Unsupported MCP settings directory source: {source}"))?;
            let location_scope = location
                .and_then(|value| value.get("scope"))
                .and_then(|value| value.as_str())
                .unwrap_or(if scope == "workspace" {
                    "project"
                } else {
                    "user"
                });
            let effective_scope = if location_scope == "project" {
                "workspace"
            } else {
                "user"
            };
            let effective_workspace = location
                .and_then(|value| value.get("projectPath"))
                .and_then(|value| value.as_str())
                .filter(|value| !value.is_empty())
                .map(PathBuf::from)
                .or_else(|| (!workspace.as_os_str().is_empty()).then(|| workspace.clone()))
                .unwrap_or_default();
            if effective_scope == "workspace" && effective_workspace.as_os_str().is_empty() {
                return Err("Missing workspace path for MCP config".into());
            }
            let path = config_path(desc, effective_scope, home, &effective_workspace);
            let parsed = read_json_object(&path)?;
            let (mut servers, _) = migrate_legacy_enable(server_map(&parsed, desc.key));
            let Some(current) = servers.get(name) else {
                return Ok(json!({ "success": true }));
            };
            let next_config = set_server_enabled(current, enabled);
            servers.insert(name.to_string(), next_config);
            write_json_atomic(
                &path,
                &J::Object(write_server_map(&parsed, desc.key, servers)),
                effective_scope == "user",
            )?;
        }
        "upsert" | "delete" => {
            // `source` selects which on-disk convention the record lives in. Writes stay a
            // read-merge-write of just that server map, so unrelated keys (and unrelated
            // servers) are preserved.
            let source = request
                .get("source")
                .and_then(|value| value.as_str())
                .or_else(|| {
                    request
                        .get("location")
                        .and_then(|value| value.get("source"))
                        .and_then(|value| value.as_str())
                })
                .unwrap_or(ZCODE_SOURCE);
            let desc = descriptor(source)
                .ok_or_else(|| format!("Unsupported MCP settings directory source: {source}"))?;
            let path = config_path(desc, scope, home, &workspace);
            let parsed = read_json_object(&path)?;
            let (mut servers, _) = migrate_legacy_enable(server_map(&parsed, desc.key));
            if action == "upsert" {
                let config = request
                    .get("config")
                    .cloned()
                    .ok_or_else(|| "Missing MCP config for upsert action".to_string())?;
                servers.insert(name.to_string(), config);
            } else {
                servers.remove(name);
            }
            write_json_atomic(
                &path,
                &J::Object(write_server_map(&parsed, desc.key, servers)),
                scope == "user",
            )?;
        }
        _ => return Err(format!("Unsupported MCP save action: {action}")),
    }
    Ok(json!({ "success": true }))
}

// ---------------------------------------------------------------------------
// Legacy common MCP migration
// ---------------------------------------------------------------------------

fn normalize_server_map(value: Option<&J>) -> Map<String, J> {
    let mut out = Map::new();
    let Some(map) = value.and_then(|value| value.as_object()) else {
        return out;
    };
    for (key, item) in map {
        if item.is_object() {
            out.insert(key.clone(), item.clone());
        }
    }
    out
}

fn legacy_servers_from_config(value: &J) -> Option<Map<String, J>> {
    let mcp = value.get("mcp")?.as_object()?;
    if !mcp.contains_key("mcpServers") {
        return None;
    }
    Some(normalize_server_map(mcp.get("mcpServers")))
}

fn migration_result(servers: Map<String, J>, source: Option<&Path>) -> J {
    let total = servers.len();
    let mut result = json!({
        "servers": servers,
        "totalCount": total,
        "importedCount": 0,
        "skippedCount": 0,
    });
    if let Some(path) = source {
        result["sourcePath"] = json!(normalize_path_for_result(path));
    }
    result
}

fn normalize_path_for_result(path: &Path) -> String {
    path.to_string_lossy().replace('\\', "/")
}

/// Read the old Electron `store.json` layout:
/// `{"mcp-storage": "<json string>"}` → `state.config.mcp.mcpServers`.
fn read_legacy_store_json(path: &Path) -> Option<J> {
    let root: J = serde_json::from_str(&fs::read_to_string(path).ok()?).ok()?;
    let storage_raw = root.get("mcp-storage")?.as_str()?;
    let storage: J = serde_json::from_str(storage_raw).ok()?;
    let config = storage.get("state")?.get("config")?;
    let servers = legacy_servers_from_config(config)?;
    if servers.is_empty() {
        return None;
    }
    Some(migration_result(servers, Some(path)))
}

/// Extract a balanced JSON object starting at `start` (which must point at `{`).
/// String literals and escapes are skipped so braces inside values do not confuse depth.
fn extract_balanced_json(bytes: &[u8], start: usize) -> Option<&[u8]> {
    let mut depth = 0usize;
    let mut in_string = false;
    let mut escaped = false;
    for (offset, &byte) in bytes.iter().enumerate().skip(start) {
        if in_string {
            if escaped {
                escaped = false;
            } else if byte == b'\\' {
                escaped = true;
            } else if byte == b'"' {
                in_string = false;
            }
            continue;
        }
        match byte {
            b'"' => in_string = true,
            b'{' => depth += 1,
            b'}' => {
                if depth == 0 {
                    return None;
                }
                depth -= 1;
                if depth == 0 {
                    return bytes.get(start..=offset);
                }
            }
            _ => {}
        }
    }
    None
}

fn find_bytes(haystack: &[u8], needle: &[u8]) -> Option<usize> {
    haystack
        .windows(needle.len())
        .position(|window| window == needle)
}

/// Older builds kept the config in WebView2/Electron Local Storage leveldb. The value is
/// stored as text; scan every `mcp-config` mention for the first valid `mcpServers` map.
fn read_legacy_leveldb_dir(dir: &Path) -> Option<J> {
    let mut entries: Vec<PathBuf> = fs::read_dir(dir)
        .ok()?
        .flatten()
        .map(|entry| entry.path())
        .filter(|path| {
            path.is_file()
                && path
                    .extension()
                    .and_then(|ext| ext.to_str())
                    .map(|ext| ext.eq_ignore_ascii_case("ldb") || ext.eq_ignore_ascii_case("log"))
                    .unwrap_or(false)
        })
        .collect();
    entries.sort_by(|left, right| right.file_name().cmp(&left.file_name()));

    for path in entries {
        let Ok(bytes) = fs::read(&path) else {
            continue;
        };
        let mut search = 0usize;
        while search < bytes.len() {
            let Some(offset) = find_bytes(&bytes[search..], b"mcp-config") else {
                break;
            };
            let key = search + offset;
            let Some(brace_offset) = bytes[key..].iter().position(|&byte| byte == b'{') else {
                break;
            };
            let brace = key + brace_offset;
            if let Some(slice) = extract_balanced_json(&bytes, brace) {
                if let Ok(parsed) = serde_json::from_slice::<J>(slice) {
                    if let Some(servers) = legacy_servers_from_config(&parsed) {
                        if !servers.is_empty() {
                            return Some(migration_result(servers, Some(&path)));
                        }
                    }
                }
            }
            search = key + b"mcp-config".len();
        }
    }
    None
}

fn legacy_storage_candidates(home: &Path, request: &J) -> Vec<PathBuf> {
    let mut candidates: Vec<PathBuf> = Vec::new();
    if let Some(dir) = request
        .get("legacyStorageDir")
        .and_then(|value| value.as_str())
        .filter(|value| !value.trim().is_empty())
    {
        candidates.push(PathBuf::from(dir));
    }

    let app_data = std::env::var_os("APPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(|| home.join("AppData/Roaming"));
    let local_app_data = std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(|| home.join("AppData/Local"));

    // Older desktop builds wrote a single store.json; later builds used WebView2
    // Local Storage (leveldb). Keep the official order: store.json first.
    candidates.push(app_data.join("ai.z.zcode/store.json"));
    candidates.push(local_app_data.join("ai.z.work/EBWebView/Default/Local Storage/leveldb"));
    candidates.push(app_data.join("ZCode/Local Storage/leveldb"));
    candidates.push(app_data.join("ZCode/Partitions/zcode-embedded-browser/Local Storage/leveldb"));
    candidates.push(app_data.join("ZCode Dev/Local Storage/leveldb"));
    candidates
        .push(app_data.join("ZCode Dev/Partitions/zcode-embedded-browser/Local Storage/leveldb"));

    let mut seen = std::collections::HashSet::new();
    candidates.retain(|path| seen.insert(path.clone()));
    candidates
}

/// Port of `migrateLegacyCommonMcp`: never fails, returns empty counts when nothing is found.
pub fn migrate_legacy_common_mcp(home: &Path, request: &J) -> J {
    for candidate in legacy_storage_candidates(home, request) {
        let is_store_json = candidate
            .file_name()
            .and_then(|name| name.to_str())
            .map(|name| name.eq_ignore_ascii_case("store.json"))
            .unwrap_or(false);
        let found = if is_store_json {
            read_legacy_store_json(&candidate)
        } else {
            read_legacy_leveldb_dir(&candidate)
        };
        if let Some(result) = found {
            return result;
        }
    }
    migration_result(Map::new(), None)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(tag: &str) -> PathBuf {
        let path = std::env::temp_dir().join(format!(
            "zcode-mcp-{tag}-{}-{}",
            std::process::id(),
            chrono::Utc::now().timestamp_nanos_opt().unwrap_or(0)
        ));
        fs::create_dir_all(&path).unwrap();
        path
    }

    fn write_json(path: &Path, value: J) {
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(path, serde_json::to_string_pretty(&value).unwrap()).unwrap();
    }

    fn upsert_request() -> J {
        json!({
            "action": "upsert",
            "name": "x",
            "config": {"command": "npx", "args": ["-y", "x"]}
        })
    }

    /// Put `original` at the user config path, run an upsert, and require both an error
    /// and byte-for-byte unchanged contents.
    fn assert_config_untouched(tag: &str, original: &[u8]) {
        let home = temp_dir(tag);
        let config_path = home.join(".zcode/cli/config.json");
        fs::create_dir_all(config_path.parent().unwrap()).unwrap();
        fs::write(&config_path, original).unwrap();

        let result = save(&home, &upsert_request());
        assert!(result.is_err(), "{tag}: save should fail, got {result:?}");
        assert_eq!(
            fs::read(&config_path).unwrap(),
            original,
            "{tag}: unparseable config was rewritten"
        );
        fs::remove_dir_all(home).ok();
    }

    #[test]
    fn save_refuses_invalid_json_instead_of_clearing_config() {
        assert_config_untouched("invalid-json-home", br#"{"provider": "kept", "mcp": {"#);
    }

    #[test]
    fn save_refuses_non_object_json_instead_of_clearing_config() {
        assert_config_untouched("non-object-home", br#"[1, 2, 3]"#);
    }

    #[test]
    fn save_repairs_empty_or_whitespace_config() {
        for (tag, original) in [
            ("empty", b"".as_slice()),
            ("whitespace", b"  \n\t\r\n".as_slice()),
        ] {
            let home = temp_dir(&format!("repair-{tag}-home"));
            let config_path = home.join(".zcode/cli/config.json");
            fs::create_dir_all(config_path.parent().unwrap()).unwrap();
            fs::write(&config_path, original).unwrap();

            save(&home, &upsert_request()).unwrap_or_else(|error| {
                panic!("{tag}: empty config should be repairable: {error}")
            });
            let parsed: J =
                serde_json::from_str(&fs::read_to_string(&config_path).unwrap()).unwrap();
            assert_eq!(parsed["mcp"]["servers"]["x"]["command"], "npx", "{tag}");

            fs::remove_dir_all(home).ok();
        }
    }

    #[test]
    fn save_repairs_null_config() {
        let home = temp_dir("repair-null-home");
        let config_path = home.join(".zcode/cli/config.json");
        fs::create_dir_all(config_path.parent().unwrap()).unwrap();
        fs::write(&config_path, b"null").unwrap();

        save(&home, &upsert_request()).expect("a null root carries no data and is repairable");
        let parsed: J = serde_json::from_str(&fs::read_to_string(&config_path).unwrap()).unwrap();
        assert_eq!(parsed["mcp"]["servers"]["x"]["command"], "npx");

        fs::remove_dir_all(home).ok();
    }

    /// `delete` must still be able to repair a config left empty by a crash; otherwise the
    /// UI lists no servers but every action fails.
    #[test]
    fn delete_succeeds_on_empty_config() {
        let home = temp_dir("delete-empty-home");
        let config_path = home.join(".zcode/cli/config.json");
        fs::create_dir_all(config_path.parent().unwrap()).unwrap();
        fs::write(&config_path, b"").unwrap();

        save(&home, &json!({"action": "delete", "name": "x"}))
            .expect("delete should repair an empty config");
        let parsed: J = serde_json::from_str(&fs::read_to_string(&config_path).unwrap()).unwrap();
        assert!(parsed["mcp"]["servers"].as_object().unwrap().is_empty());

        fs::remove_dir_all(home).ok();
    }

    #[test]
    fn save_refuses_when_config_path_is_a_directory() {
        let home = temp_dir("config-is-dir-home");
        let config_path = home.join(".zcode/cli/config.json");
        fs::create_dir_all(&config_path).unwrap();

        let result = save(&home, &upsert_request());
        assert!(
            result.is_err(),
            "save should fail when the config path is a directory"
        );
        assert!(config_path.is_dir());

        fs::remove_dir_all(home).ok();
    }

    #[cfg(unix)]
    #[test]
    fn save_refuses_unreadable_config() {
        use std::os::unix::fs::PermissionsExt;

        let home = temp_dir("unreadable-home");
        let config_path = home.join(".zcode/cli/config.json");
        fs::create_dir_all(config_path.parent().unwrap()).unwrap();
        let original: &[u8] = br#"{"provider": "kept"}"#;
        fs::write(&config_path, original).unwrap();
        fs::set_permissions(&config_path, fs::Permissions::from_mode(0o000)).unwrap();

        // chmod 000 does not restrict root (or a process holding CAP_DAC_OVERRIDE), so probe
        // whether this process really cannot read the file and only assert then. Probing is
        // enough on its own: under root the open succeeds and the assertion is skipped, while
        // root_squash/FUSE mounts that really deny the read still exercise the negative path.
        if fs::File::open(&config_path).is_err() {
            let result = save(&home, &upsert_request());
            assert!(result.is_err(), "save should fail on an unreadable config");
        }

        fs::set_permissions(&config_path, fs::Permissions::from_mode(0o600)).unwrap();
        assert_eq!(fs::read(&config_path).unwrap(), original);
        fs::remove_dir_all(home).ok();
    }

    #[test]
    fn save_creates_config_on_first_run() {
        let home = temp_dir("first-run-home");
        save(&home, &upsert_request()).unwrap();

        let config_path = home.join(".zcode/cli/config.json");
        let parsed: J = serde_json::from_str(&fs::read_to_string(&config_path).unwrap()).unwrap();
        assert_eq!(parsed["mcp"]["servers"]["x"]["command"], "npx");

        fs::remove_dir_all(home).ok();
    }

    #[test]
    fn save_keeps_previous_config_as_backup() {
        let home = temp_dir("backup-home");
        let config_path = home.join(".zcode/cli/config.json");
        write_json(
            &config_path,
            json!({"provider": "kept", "mcp": {"servers": {}}}),
        );

        save(&home, &upsert_request()).unwrap();

        let backup_path = home.join(".zcode/cli/config.json.bak");
        let backup: J = serde_json::from_str(&fs::read_to_string(&backup_path).unwrap()).unwrap();
        assert_eq!(backup["provider"], "kept");
        let parsed: J = serde_json::from_str(&fs::read_to_string(&config_path).unwrap()).unwrap();
        assert_eq!(parsed["provider"], "kept");
        assert_eq!(parsed["mcp"]["servers"]["x"]["command"], "npx");

        fs::remove_dir_all(home).ok();
    }

    /// A workspace config lives in the user's repository; a `.bak` copy would contain the
    /// full MCP config (including `env` API keys) and is not guaranteed to be ignored by git.
    #[test]
    fn save_workspace_config_skips_backup() {
        let home = temp_dir("workspace-backup-home");
        let workspace = temp_dir("workspace-backup-ws");
        let config_path = workspace.join(".zcode/config.json");
        write_json(
            &config_path,
            json!({"provider": "kept", "mcp": {"servers": {}}}),
        );

        save(
            &home,
            &json!({
                "action": "upsert",
                "name": "x",
                "projectPath": workspace.to_string_lossy(),
                "config": {"command": "npx", "args": ["-y", "x"]}
            }),
        )
        .unwrap();

        let parsed: J = serde_json::from_str(&fs::read_to_string(&config_path).unwrap()).unwrap();
        assert_eq!(parsed["mcp"]["servers"]["x"]["command"], "npx");
        assert!(
            !workspace.join(".zcode/config.json.bak").exists(),
            "workspace config must not leave a .bak copy in the user's repository"
        );

        fs::remove_dir_all(home).ok();
        fs::remove_dir_all(workspace).ok();
    }

    /// A workspace `.zcode/` directory is committed repository content, so `config.json.bak`
    /// can be a symlink to a user file. The backup must never write through it.
    #[cfg(unix)]
    #[test]
    fn backup_does_not_write_through_destination_symlink() {
        use std::os::unix::fs::symlink;

        let home = temp_dir("backup-dest-link-home");
        let config_path = home.join(".zcode/cli/config.json");
        write_json(
            &config_path,
            json!({"provider": "kept", "mcp": {"servers": {}}}),
        );
        let victim = home.join("victim.txt");
        let victim_bytes: &[u8] = b"victim content that must survive";
        fs::write(&victim, victim_bytes).unwrap();
        let backup_path = home.join(".zcode/cli/config.json.bak");
        symlink(&victim, &backup_path).unwrap();

        save(&home, &upsert_request()).unwrap();

        assert_eq!(
            fs::read(&victim).unwrap(),
            victim_bytes,
            "backup followed the destination symlink and overwrote the victim"
        );
        assert!(
            fs::symlink_metadata(&backup_path)
                .unwrap()
                .file_type()
                .is_symlink(),
            "the pre-existing symlink should be left alone, not replaced"
        );
        // The real config was still updated through the atomic rename.
        let parsed: J = serde_json::from_str(&fs::read_to_string(&config_path).unwrap()).unwrap();
        assert_eq!(parsed["mcp"]["servers"]["x"]["command"], "npx");

        fs::remove_dir_all(home).ok();
    }

    /// A config path committed as a symlink must not have its target read into `.bak`
    /// (that would copy e.g. a private key into the repository).
    #[cfg(unix)]
    #[test]
    fn backup_does_not_read_through_source_symlink() {
        use std::os::unix::fs::symlink;

        let home = temp_dir("backup-src-link-home");
        let config_dir = home.join(".zcode/cli");
        fs::create_dir_all(&config_dir).unwrap();
        let victim = home.join("secret.json");
        let victim_bytes: &[u8] = br#"{"secret": "must-not-be-copied"}"#;
        fs::write(&victim, victim_bytes).unwrap();
        let config_path = config_dir.join("config.json");
        symlink(&victim, &config_path).unwrap();

        save(&home, &upsert_request()).unwrap();

        assert_eq!(fs::read(&victim).unwrap(), victim_bytes);
        assert!(
            !config_dir.join("config.json.bak").exists(),
            "source symlink must not be followed into a backup"
        );
        // The rename replaces the link entry itself, leaving a regular config file.
        let meta = fs::symlink_metadata(&config_path).unwrap();
        assert!(meta.file_type().is_file());
        let parsed: J = serde_json::from_str(&fs::read_to_string(&config_path).unwrap()).unwrap();
        assert_eq!(parsed["mcp"]["servers"]["x"]["command"], "npx");

        fs::remove_dir_all(home).ok();
    }

    #[cfg(unix)]
    #[test]
    fn fsync_unsupported_ignores_only_missing_fsync() {
        // EINVAL/ENOSYS/EOPNOTSUPP mean the filesystem cannot fsync; the save must go on.
        for code in [22, 38, 95] {
            assert!(
                fsync_unsupported(&std::io::Error::from_raw_os_error(code)),
                "errno {code} should be treated as unsupported"
            );
        }
        // ENOSPC is a real failure and must still abort the save.
        assert!(!fsync_unsupported(&std::io::Error::from_raw_os_error(28)));
    }

    #[test]
    fn loads_workspace_and_user_with_source_fallback() {
        let home = temp_dir("load-home");
        let workspace = temp_dir("load-ws");
        write_json(
            &home.join(".zcode/cli/config.json"),
            json!({"mcp": {"servers": {
                "alpha": {"command": "npx", "args": ["-y", "alpha"]},
                "beta": {"command": "beta", "enabled": false}
            }}}),
        );
        write_json(
            &workspace.join(".agents/mcp.json"),
            json!({"mcpServers": {"ws": {"command": "ws-server"}}}),
        );

        let out = load(
            &home,
            "",
            &json!({"workspacePath": workspace.to_string_lossy()}),
        )
        .unwrap();
        let servers = out["servers"].as_array().unwrap();
        assert_eq!(servers.len(), 3);
        assert_eq!(servers[0]["scope"], "workspace");
        assert_eq!(servers[0]["name"], "ws");
        assert_eq!(servers[0]["location"]["source"], "agents");
        assert_eq!(servers[0]["location"]["scope"], "project");
        assert_eq!(
            servers[0]["file"]["filePath"],
            workspace
                .join(".agents")
                .join("mcp.json")
                .to_string_lossy()
                .as_ref()
        );
        assert_eq!(servers[1]["name"], "alpha");
        assert_eq!(servers[1]["enabled"], true);
        assert_eq!(servers[1]["location"]["source"], "zcode");
        assert_eq!(servers[1]["location"]["scope"], "user");
        assert_eq!(servers[2]["name"], "beta");
        assert_eq!(servers[2]["enabled"], false);

        fs::remove_dir_all(home).ok();
        fs::remove_dir_all(workspace).ok();
    }

    #[test]
    fn save_upsert_toggle_delete_preserves_other_keys() {
        let home = temp_dir("save-home");
        let config_path = home.join(".zcode/cli/config.json");
        write_json(&config_path, json!({"other": 1, "mcp": {"servers": {}}}));

        save(
            &home,
            &json!({
                "action": "upsert",
                "name": "x",
                "config": {"command": "npx", "args": ["-y", "x"]}
            }),
        )
        .unwrap();
        let parsed: J = serde_json::from_str(&fs::read_to_string(&config_path).unwrap()).unwrap();
        assert_eq!(parsed["other"], 1);
        assert_eq!(parsed["mcp"]["servers"]["x"]["command"], "npx");

        save(
            &home,
            &json!({
                "action": "set-enabled",
                "name": "x",
                "enabled": false,
                "location": {"source": "zcode", "scope": "user", "directoryPath": home.join(".zcode/cli").to_string_lossy()}
            }),
        )
        .unwrap();
        let parsed: J = serde_json::from_str(&fs::read_to_string(&config_path).unwrap()).unwrap();
        assert_eq!(parsed["mcp"]["servers"]["x"]["enabled"], false);
        assert!(parsed["mcp"]["servers"]["x"].get("enable").is_none());

        save(
            &home,
            &json!({
                "action": "set-enabled",
                "name": "x",
                "enabled": true,
                "location": {"source": "zcode", "scope": "user"}
            }),
        )
        .unwrap();
        let parsed: J = serde_json::from_str(&fs::read_to_string(&config_path).unwrap()).unwrap();
        assert!(parsed["mcp"]["servers"]["x"].get("enabled").is_none());

        save(&home, &json!({"action": "delete", "name": "x"})).unwrap();
        let parsed: J = serde_json::from_str(&fs::read_to_string(&config_path).unwrap()).unwrap();
        assert!(parsed["mcp"]["servers"].as_object().unwrap().is_empty());
        assert_eq!(parsed["other"], 1);

        fs::remove_dir_all(home).ok();
    }

    #[test]
    fn delete_from_the_agents_source_keeps_other_servers_and_keys() {
        let home = temp_dir("agents-source");
        let workspace = temp_dir("agents-ws");
        let config_path = workspace.join(".agents/mcp.json");
        write_json(
            &config_path,
            json!({"mcpServers": {"keep": {"command": "keep"}, "drop": {"command": "drop"}}, "other": "x"}),
        );

        save(
            &home,
            &json!({
                "action": "delete",
                "name": "drop",
                "projectPath": workspace.to_string_lossy(),
                "source": "agents"
            }),
        )
        .unwrap();
        let parsed: J = serde_json::from_str(&fs::read_to_string(&config_path).unwrap()).unwrap();
        assert!(parsed["mcpServers"].get("drop").is_none());
        assert_eq!(parsed["mcpServers"]["keep"]["command"], "keep");
        assert_eq!(parsed["other"], "x");

        fs::remove_dir_all(home).ok();
        fs::remove_dir_all(workspace).ok();
    }

    #[test]
    fn legacy_enable_is_migrated_to_enabled() {
        let home = temp_dir("legacy-home");
        let config_path = home.join(".zcode/cli/config.json");
        write_json(
            &config_path,
            json!({"mcp": {"servers": {
                "conflict": {"command": "x", "enable": false, "enabled": true}
            }}}),
        );
        let out = load(&home, "", &json!({})).unwrap();
        assert_eq!(out["servers"][0]["enabled"], false);

        let parsed: J = serde_json::from_str(&fs::read_to_string(&config_path).unwrap()).unwrap();
        let server = &parsed["mcp"]["servers"]["conflict"];
        assert!(server.get("enable").is_none());
        assert_eq!(server["enabled"], false);

        fs::remove_dir_all(home).ok();
    }

    #[test]
    fn save_requires_action_and_name() {
        let home = temp_dir("errors-home");
        assert!(save(&home, &json!({"action": "upsert"})).is_err());
        assert!(save(&home, &json!({"action": "upsert", "name": "x"})).is_err());
        assert!(save(&home, &json!({"action": "nope", "name": "x"})).is_err());
        fs::remove_dir_all(home).ok();
    }

    #[test]
    fn migrates_legacy_store_json() {
        let home = temp_dir("migrate-store-home");
        let storage_dir = temp_dir("migrate-store");
        let store_path = storage_dir.join("store.json");
        let storage = json!({
            "state": {"config": {"mcp": {"mcpServers": {
                "alpha": {"command": "node", "args": ["server.js"]},
                "broken": "not-an-object"
            }}}}
        });
        write_json(&store_path, json!({"mcp-storage": storage.to_string()}));

        let result = migrate_legacy_common_mcp(
            &home,
            &json!({"legacyStorageDir": store_path.to_string_lossy()}),
        );
        assert_eq!(result["totalCount"], 1);
        assert_eq!(result["importedCount"], 0);
        assert_eq!(result["skippedCount"], 0);
        assert_eq!(result["servers"]["alpha"]["command"], "node");
        assert!(result["servers"].get("broken").is_none());
        assert!(result["sourcePath"]
            .as_str()
            .unwrap()
            .ends_with("store.json"));

        fs::remove_dir_all(home).ok();
        fs::remove_dir_all(storage_dir).ok();
    }

    #[test]
    fn migrates_legacy_leveldb_in_numeric_order() {
        let home = temp_dir("migrate-leveldb-home");
        let dir = temp_dir("migrate-leveldb");
        fs::write(dir.join("000001.log"), b"no config here").unwrap();
        fs::write(
            dir.join("000002.log"),
            b"junk mcp-config{\"mcp\":{\"mcpServers\":{\"beta\":{\"url\":\"http://127.0.0.1:1\"}}}} tail",
        )
        .unwrap();

        let result =
            migrate_legacy_common_mcp(&home, &json!({"legacyStorageDir": dir.to_string_lossy()}));
        assert_eq!(result["totalCount"], 1);
        assert_eq!(result["servers"]["beta"]["url"], "http://127.0.0.1:1");
        assert!(result["sourcePath"]
            .as_str()
            .unwrap()
            .ends_with("000002.log"));

        fs::remove_dir_all(home).ok();
        fs::remove_dir_all(dir).ok();
    }

    #[test]
    fn migration_returns_empty_counts_when_nothing_matches() {
        let home = temp_dir("migrate-empty-home");
        let missing = home.join("does-not-exist");
        let result = migrate_legacy_common_mcp(
            &home,
            &json!({"legacyStorageDir": missing.to_string_lossy()}),
        );
        assert_eq!(result["totalCount"], 0);
        assert_eq!(result["servers"], json!({}));
        assert!(result.get("sourcePath").is_none());
        fs::remove_dir_all(home).ok();
    }
}

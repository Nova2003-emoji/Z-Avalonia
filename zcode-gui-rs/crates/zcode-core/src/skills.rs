//! Host-side skills service, ported from the official `skillsService`.
//!
//! Scans `.zcode/skills` / `.agents/skills` for `SKILL.md`, parses the frontmatter and
//! stores enable/disable overrides in the CLI config (`~/.zcode/cli/config.json` →
//! `skills`, keyed by normalized SKILL.md path). Also supports copying/removing skills
//! in the common directory and deleting local skills. Plugin-provided skills are not
//! scanned here because plugin discovery lives in the agent and was not part of this port.

use serde_json::{json, Value as J};
use std::collections::{BTreeMap, BTreeSet, HashSet};
use std::fs;
use std::io::{Read, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};

use crate::pathutil::normalize;

const SKILL_FILE: &str = "SKILL.md";
const SKILL_META_FILE: &str = "_meta.json";
const MAX_SCAN_DEPTH: usize = 8;
/// Safety net for `copy_skill_dir`; real skills nest a handful of levels at most.
const MAX_COPY_DEPTH: usize = 32;
/// Upper bounds for a single copy. A link graph can stay inside the skill directory and
/// still multiply directories; the depth limit alone would take exponential time and
/// disk space, so the copy also stops at a total entry/byte budget.
const MAX_COPY_ENTRIES: usize = 100_000;
const MAX_COPY_BYTES: u64 = 256 * 1024 * 1024;
const MAX_DESCRIPTION_LENGTH: usize = 1024;
const MAX_SKILL_BYTES: u64 = 2 * 1024 * 1024;
const PROVIDER: &str = "glm";

const EXCLUDED_DIRS: [&str; 12] = [
    "node_modules",
    "dist",
    "build",
    "out",
    "target",
    "vendor",
    "coverage",
    ".cache",
    ".next",
    ".turbo",
    ".venv",
    "__pycache__",
];

fn should_walk_dir(name: &str) -> bool {
    if EXCLUDED_DIRS.contains(&name) {
        return false;
    }
    if name.starts_with('.') {
        return name == ".system";
    }
    true
}

fn storage_dir(home: &Path) -> PathBuf {
    let fallback = home.join(".zcode");
    let Ok(raw) = fs::read_to_string(home.join(".zcode/cli/config.json")) else {
        return fallback;
    };
    let Ok(config) = serde_json::from_str::<J>(&raw) else {
        return fallback;
    };
    let Some(dir) = config
        .get("storage")
        .and_then(|value| value.get("dir"))
        .and_then(|value| value.as_str())
        .map(str::trim)
        .filter(|value| !value.is_empty())
    else {
        return fallback;
    };
    if dir == "~" {
        return home.to_path_buf();
    }
    if let Some(rest) = dir.strip_prefix("~/") {
        return home.join(rest);
    }
    let path = PathBuf::from(dir);
    if path.is_absolute() {
        path
    } else {
        home.join(path)
    }
}

fn user_zcode_skill_root(home: &Path) -> PathBuf {
    storage_dir(home).join("skills")
}

fn user_agents_skill_root(home: &Path) -> PathBuf {
    home.join(".agents/skills")
}

fn cli_config_path(home: &Path) -> PathBuf {
    home.join(".zcode/cli/config.json")
}

/// `provider:scope:name:sha256(path)[..12]` — identical shape to the official host so
/// renderer-side caches and selection state keep working across restarts.
fn build_skill_id(scope: &str, name: &str, path: &str) -> String {
    use sha2::{Digest, Sha256};
    let mut hasher = Sha256::new();
    hasher.update(path.as_bytes());
    let digest = hasher.finalize();
    let hex: String = digest[..6]
        .iter()
        .map(|byte| format!("{byte:02x}"))
        .collect();
    format!("{PROVIDER}:{scope}:{name}:{hex}")
}

struct Frontmatter {
    has: bool,
    name: String,
    description: String,
    body: String,
}

fn unquote(value: &str) -> String {
    let trimmed = value.trim();
    let unquoted = if (trimmed.starts_with('"') && trimmed.ends_with('"') && trimmed.len() >= 2)
        || (trimmed.starts_with('\'') && trimmed.ends_with('\'') && trimmed.len() >= 2)
    {
        &trimmed[1..trimmed.len() - 1]
    } else {
        trimmed
    };
    unquoted.replace("\\n", "\n").trim().to_string()
}

/// Loose top-level `key: value` reader. SKILL.md files in the wild come from several
/// ecosystems, so a strict YAML parser is intentionally avoided: unquoted Chinese
/// descriptions containing `: ` would otherwise fail the whole skill.
fn loose_fields(text: &str) -> BTreeMap<String, String> {
    let mut fields = BTreeMap::new();
    let mut current: Option<String> = None;
    for line in text.lines() {
        if line.starts_with(' ') || line.starts_with('\t') {
            if let Some(key) = &current {
                let continuation = line.trim();
                if !continuation.is_empty() {
                    let entry = fields.entry(key.clone()).or_insert_with(String::new);
                    if !entry.is_empty() {
                        entry.push(' ');
                    }
                    entry.push_str(continuation);
                }
            }
            continue;
        }
        current = None;
        let Some((key, value)) = line.split_once(':') else {
            continue;
        };
        let key = key.trim();
        if key.is_empty() {
            continue;
        }
        current = Some(key.to_string());
        fields.insert(key.to_string(), unquote(value));
    }
    // Fold multi-line block scalars back into real newlines is unnecessary for display;
    // keep them as single-line text like the loose reader in the official service.
    fields
}

fn split_frontmatter(text: &str) -> Option<(String, String)> {
    let normalized = text.replace("\r\n", "\n").replace('\r', "\n");
    let rest = normalized.strip_prefix("---\n")?;
    let end = rest.find("\n---")?;
    let metadata = rest[..end].to_string();
    let mut body_start = end + 4;
    if rest[body_start..].starts_with('\n') {
        body_start += 1;
    }
    Some((metadata, rest[body_start..].trim().to_string()))
}

fn read_frontmatter(content: &str) -> Frontmatter {
    let normalized = content.replace("\r\n", "\n").replace('\r', "\n");
    let Some((metadata, body)) = split_frontmatter(content) else {
        return Frontmatter {
            has: false,
            name: String::new(),
            description: String::new(),
            body: normalized.trim().to_string(),
        };
    };
    let fields = loose_fields(&metadata);
    Frontmatter {
        has: true,
        name: fields.get("name").cloned().unwrap_or_default(),
        description: fields.get("description").cloned().unwrap_or_default(),
        body,
    }
}

fn read_skill_metadata(skill_path: &Path) -> Option<J> {
    let meta_path = skill_path.parent()?.join(SKILL_META_FILE);
    let raw = fs::read_to_string(meta_path).ok()?;
    let parsed: J = serde_json::from_str(&raw).ok()?;
    let object = parsed.as_object()?;
    let mut metadata = serde_json::Map::new();
    for (key, field) in [
        ("slug", "slug"),
        ("version", "version"),
        ("ownerId", "ownerId"),
    ] {
        if let Some(value) = object.get(field).and_then(|value| value.as_str()) {
            let trimmed = value.trim();
            if !trimmed.is_empty() {
                metadata.insert(key.into(), json!(trimmed));
            }
        }
    }
    if let Some(value) = object.get("publishedAt").and_then(|value| value.as_f64()) {
        metadata.insert("publishedAt".into(), json!(value));
    }
    if metadata.is_empty() {
        None
    } else {
        Some(J::Object(metadata))
    }
}

struct Found {
    path: PathBuf,
    source_path: PathBuf,
}

fn walk_skills(root: &Path, diagnostics: &mut Vec<J>) -> Vec<Found> {
    let mut found = Vec::new();
    let mut visited: HashSet<PathBuf> = HashSet::new();
    let mut stack = vec![(root.to_path_buf(), 0usize)];
    while let Some((dir, depth)) = stack.pop() {
        let entries = match fs::read_dir(&dir) {
            Ok(entries) => entries,
            Err(error) => {
                diagnostics.push(json!({
                    "code": "skill_scan_failed",
                    "severity": "warning",
                    "message": error.to_string(),
                    "path": normalize(&dir),
                }));
                continue;
            }
        };
        let mut children: Vec<PathBuf> = Vec::new();
        let mut has_skill = false;
        for entry in entries.flatten() {
            let name = entry.file_name().to_string_lossy().to_string();
            let file_type = match entry.file_type() {
                Ok(file_type) => file_type,
                Err(_) => continue,
            };
            if name == SKILL_FILE && !file_type.is_dir() {
                has_skill = true;
                continue;
            }
            if !should_walk_dir(&name) || depth >= MAX_SCAN_DEPTH {
                continue;
            }
            let path = entry.path();
            if file_type.is_dir() {
                children.push(path);
            } else if file_type.is_symlink() {
                let Ok(meta) = fs::metadata(&path) else {
                    continue;
                };
                if meta.is_dir() {
                    let canonical = fs::canonicalize(&path).unwrap_or_else(|_| path.clone());
                    if !visited.insert(canonical) {
                        continue;
                    }
                    children.push(path);
                }
            }
        }
        if has_skill {
            let skill_md = dir.join(SKILL_FILE);
            found.push(Found {
                source_path: skill_md.clone(),
                path: fs::canonicalize(&skill_md).unwrap_or(skill_md),
            });
        }
        for child in children {
            stack.push((child, depth + 1));
        }
    }
    found
}

fn read_enabled_map(home: &Path) -> BTreeMap<String, bool> {
    let path = cli_config_path(home);
    let Ok(text) = fs::read_to_string(path) else {
        return BTreeMap::new();
    };
    let Ok(parsed) = serde_json::from_str::<J>(&text) else {
        return BTreeMap::new();
    };
    let Some(skills) = parsed.get("skills").and_then(|value| value.as_object()) else {
        return BTreeMap::new();
    };
    skills
        .iter()
        .filter_map(|(key, value)| {
            value
                .get("enable")
                .and_then(|value| value.as_bool())
                .map(|enabled| (key.replace('\\', "/"), enabled))
        })
        .collect()
}

/// Only touch `skills`; MCP/plugin settings in the same file survive. Enabled is the
/// default, so enabling removes the override instead of writing `{enable: true}`.
///
/// A private temp file is written next to the config and renamed into place. The name
/// carries a per-process monotonic counter in addition to pid and the clock: concurrent
/// `setEnabled` calls can land on the same clock tick (Windows `SystemTime` granularity is
/// 100ns), and two writers must never share a temp path — otherwise one writer's failure
/// cleanup would delete the other writer's not-yet-renamed file.
fn config_temp_path(path: &Path) -> PathBuf {
    static TEMP_SEQ: AtomicU64 = AtomicU64::new(0);
    path.with_file_name(format!(
        ".config.json.tmp-{}-{}-{}",
        std::process::id(),
        chrono::Utc::now().timestamp_nanos_opt().unwrap_or(0),
        TEMP_SEQ.fetch_add(1, Ordering::Relaxed)
    ))
}

fn write_enabled_override(home: &Path, skill_path: &str, enabled: bool) -> Result<(), String> {
    let path = cli_config_path(home);
    let mut config = match fs::read_to_string(&path) {
        Ok(text) => match serde_json::from_str::<J>(&text) {
            Ok(J::Object(map)) => map,
            Ok(_) => serde_json::Map::new(),
            Err(error) => return Err(format!("{}: {error}", path.display())),
        },
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => serde_json::Map::new(),
        Err(error) => return Err(error.to_string()),
    };
    let mut skills = match config.get("skills") {
        Some(J::Object(map)) => map.clone(),
        _ => serde_json::Map::new(),
    };
    if enabled {
        skills.remove(skill_path);
    } else {
        skills.insert(skill_path.to_string(), json!({ "enable": false }));
    }
    if skills.is_empty() {
        config.remove("skills");
    } else {
        config.insert("skills".into(), J::Object(skills));
    }
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).map_err(|error| error.to_string())?;
    }
    let body = format!(
        "{}\n",
        serde_json::to_string_pretty(&J::Object(config)).map_err(|error| error.to_string())?
    );
    // The config may hold MCP env secrets, so the temp file is created private (0600) and
    // the mode survives the rename. `create_new` also avoids following a planted temp
    // file/symlink with the predictable-looking name.
    let mut created: Option<(PathBuf, fs::File)> = None;
    for _ in 0..16 {
        let candidate = config_temp_path(&path);
        let mut options = fs::OpenOptions::new();
        options.write(true).create_new(true);
        #[cfg(unix)]
        {
            use std::os::unix::fs::OpenOptionsExt;
            options.mode(0o600);
        }
        match options.open(&candidate) {
            Ok(file) => {
                created = Some((candidate, file));
                break;
            }
            // The path is already taken (stale leftover or a highly unlikely collision).
            // Never touch it: it belongs to someone else.
            Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => continue,
            Err(error) => return Err(format!("open {}: {error}", candidate.display())),
        }
    }
    let Some((temp, mut file)) = created else {
        return Err(format!("无法创建临时配置文件: {}", path.display()));
    };
    let write_result = (|| -> Result<(), String> {
        file.write_all(body.as_bytes())
            .map_err(|error| error.to_string())?;
        file.flush().map_err(|error| error.to_string())?;
        // Make sure the bytes really hit the disk before the rename publishes them.
        file.sync_all()
            .map_err(|error| format!("sync {}: {error}", temp.display()))?;
        Ok(())
    })();
    // Close before publishing: some platforms refuse to rename an open file.
    drop(file);
    if let Err(error) = write_result {
        // This path was created by this call, so removing it cannot affect another writer.
        let _ = fs::remove_file(&temp);
        return Err(error);
    }
    fs::rename(&temp, &path).map_err(|error| {
        let _ = fs::remove_file(&temp);
        error.to_string()
    })
}

struct Root {
    scope: &'static str,
    path: PathBuf,
    plugin: Option<(String, String)>,
}

const OFFICIAL_SKILL_MARKETPLACE: &str = "zcode-plugins-official";
const DEFAULT_ENABLED_OFFICIAL_PLUGINS: [&str; 10] = [
    "browser-use@zcode-plugins-official",
    "image-search@zcode-plugins-official",
    "documents@zcode-plugins-official",
    "pdf@zcode-plugins-official",
    "presentations@zcode-plugins-official",
    "spreadsheets@zcode-plugins-official",
    "node-repl-host@zcode-plugins-official",
    "skill-creator@zcode-plugins-official",
    "plugin-creator@zcode-plugins-official",
    "zcode-guide@zcode-plugins-official",
];

fn plugin_storage_root(home: &Path) -> PathBuf {
    let storage = storage_dir(home);
    if storage.file_name().and_then(|v| v.to_str()) == Some("cli") {
        storage
    } else {
        storage.join("cli")
    }
}

fn plugin_manifest(root: &Path) -> Option<J> {
    for relative in [
        ".zcode-plugin/plugin.json",
        ".claude-plugin/plugin.json",
        ".codex-plugin/plugin.json",
    ] {
        let Ok(raw) = fs::read_to_string(root.join(relative)) else {
            continue;
        };
        if let Ok(parsed) = serde_json::from_str::<J>(&raw) {
            if parsed.is_object() {
                return Some(parsed);
            }
        }
    }
    None
}

/// `manifest.skills` roots (inside the plugin) or the conventional `skills/` directory.
fn plugin_skill_paths(root: &Path, manifest: &J) -> Vec<PathBuf> {
    let mut roots = Vec::new();
    let mut seen: HashSet<PathBuf> = HashSet::new();
    let mut add = |relative: &str| {
        let relative = relative.trim().trim_start_matches("./");
        if relative.is_empty()
            || Path::new(relative).is_absolute()
            || Path::new(relative)
                .components()
                .any(|c| matches!(c, std::path::Component::ParentDir))
        {
            return;
        }
        let path = root.join(relative);
        if seen.insert(path.clone()) {
            roots.push(path);
        }
    };
    match manifest.get("skills") {
        Some(J::String(value)) => add(value),
        Some(J::Array(items)) => {
            for item in items.iter().filter_map(|v| v.as_str()) {
                add(item);
            }
        }
        Some(_) => {}
        None => {
            if root.join("skills").is_dir() {
                add("skills");
            }
        }
    }
    roots
}

/// Skills contributed by enabled plugins (inline `plugins.dirs`, official marketplace cache and
/// `installed_plugins.json`). Mirrors the official `resolvePluginSkillRootDescriptors`.
fn plugin_skill_roots(home: &Path) -> Vec<Root> {
    let Ok(raw) = fs::read_to_string(cli_config_path(home)) else {
        return Vec::new();
    };
    let Ok(config) = serde_json::from_str::<J>(&raw) else {
        return Vec::new();
    };
    let Some(plugins) = config.get("plugins") else {
        return Vec::new();
    };
    if plugins.get("enabled").and_then(|v| v.as_bool()) == Some(false) {
        return Vec::new();
    }
    let enabled_plugins = plugins
        .get("enabledPlugins")
        .and_then(|v| v.as_object())
        .cloned()
        .unwrap_or_default();
    let suppressed: Vec<String> = plugins
        .get("suppressedBuiltins")
        .and_then(|v| v.as_array())
        .map(|items| {
            items
                .iter()
                .filter_map(|v| v.as_str())
                .map(String::from)
                .collect()
        })
        .unwrap_or_default();
    let storage = plugin_storage_root(home);
    let mut candidates: Vec<(PathBuf, String, bool)> = Vec::new();
    if let Some(dirs) = plugins.get("dirs").and_then(|v| v.as_array()) {
        for dir in dirs.iter().filter_map(|v| v.as_str()) {
            let path = PathBuf::from(dir);
            let path = if path.is_absolute() {
                path
            } else {
                home.join(path)
            };
            candidates.push((path, "inline".into(), true));
        }
    }
    let cache = storage
        .join("plugins/cache")
        .join(OFFICIAL_SKILL_MARKETPLACE);
    if let Ok(entries) = fs::read_dir(&cache) {
        for entry in entries.flatten() {
            if !entry.path().is_dir() {
                continue;
            }
            let mut versions: Vec<PathBuf> = fs::read_dir(entry.path())
                .map(|items| {
                    items
                        .flatten()
                        .map(|item| item.path())
                        .filter(|path| path.is_dir())
                        .collect()
                })
                .unwrap_or_default();
            versions.sort_by(|a, b| b.file_name().cmp(&a.file_name()));
            if let Some(version) = versions.into_iter().next() {
                candidates.push((version, OFFICIAL_SKILL_MARKETPLACE.to_string(), false));
            }
        }
    }
    if let Ok(raw) = fs::read_to_string(storage.join("plugins/installed_plugins.json")) {
        if let Ok(parsed) = serde_json::from_str::<J>(&raw) {
            if let Some(items) = parsed.get("plugins").and_then(|v| v.as_array()) {
                for item in items {
                    let Some(install_path) = item.get("installPath").and_then(|v| v.as_str())
                    else {
                        continue;
                    };
                    let marketplace = item
                        .get("id")
                        .and_then(|v| v.as_str())
                        .and_then(|id| id.split_once('@').map(|(_, market)| market.to_string()))
                        .unwrap_or_else(|| "inline".into());
                    candidates.push((PathBuf::from(install_path), marketplace, true));
                }
            }
        }
    }

    let mut roots: Vec<Root> = Vec::new();
    let mut seen_plugins: HashSet<String> = HashSet::new();
    for (root, marketplace, default_enabled) in candidates {
        let Some(manifest) = plugin_manifest(&root) else {
            continue;
        };
        let Some(name) = manifest.get("name").and_then(|v| v.as_str()) else {
            continue;
        };
        let plugin_id = format!("{name}@{marketplace}");
        if marketplace == OFFICIAL_SKILL_MARKETPLACE && suppressed.contains(&plugin_id) {
            continue;
        }
        if !seen_plugins.insert(plugin_id.clone()) {
            continue;
        }
        let default =
            default_enabled || DEFAULT_ENABLED_OFFICIAL_PLUGINS.contains(&plugin_id.as_str());
        let enabled = enabled_plugins
            .get(&plugin_id)
            .and_then(|v| v.as_bool())
            .unwrap_or(default);
        if !enabled {
            continue;
        }
        for path in plugin_skill_paths(&root, &manifest) {
            roots.push(Root {
                scope: "plugin",
                path,
                plugin: Some((name.to_string(), plugin_id.clone())),
            });
        }
    }
    roots
}

fn workspace_roots(workspace: &Path) -> Vec<PathBuf> {
    // Same two roots per directory level: the agent merges `.zcode/skills` and
    // `.agents/skills`, so falling back between them would hide skills the model can run.
    let mut dirs = vec![workspace.to_path_buf()];
    let mut current = workspace.to_path_buf();
    while current.pop() {
        if current.join(".git").exists() {
            break;
        }
        dirs.push(current.clone());
    }
    let mut roots = Vec::new();
    for dir in dirs {
        roots.push(dir.join(".zcode/skills"));
        roots.push(dir.join(".agents/skills"));
    }
    roots
}

fn discover(home: &Path, workspace: &str, include_user: bool) -> (Vec<J>, Vec<J>) {
    let mut diagnostics: Vec<J> = Vec::new();
    let mut roots: Vec<Root> = Vec::new();
    if !workspace.is_empty() {
        for path in workspace_roots(Path::new(workspace)) {
            roots.push(Root {
                scope: "workspace",
                path,
                plugin: None,
            });
        }
    }
    if include_user {
        roots.push(Root {
            scope: "user",
            path: user_zcode_skill_root(home),
            plugin: None,
        });
        roots.push(Root {
            scope: "user",
            path: user_agents_skill_root(home),
            plugin: None,
        });
    }
    roots.extend(plugin_skill_roots(home));

    let user_agents_root = user_agents_skill_root(home);
    let zcode_user_root = user_zcode_skill_root(home);
    let mut seen: HashSet<PathBuf> = HashSet::new();
    let mut skills: Vec<J> = Vec::new();

    for root in roots {
        if !root.path.exists() {
            continue;
        }
        for found in walk_skills(&root.path, &mut diagnostics) {
            if root.path == user_agents_root {
                let dir_name = found
                    .source_path
                    .parent()
                    .and_then(|dir| dir.file_name())
                    .map(|name| name.to_string_lossy().to_string())
                    .unwrap_or_default();
                if zcode_user_root.join(&dir_name).join(SKILL_FILE).exists() {
                    continue;
                }
            }
            if !seen.insert(found.path.clone()) {
                continue;
            }
            let markdown = match fs::read_to_string(&found.source_path) {
                Ok(markdown) => markdown,
                Err(error) => {
                    diagnostics.push(json!({
                        "code": "skill_read_failed",
                        "severity": "warning",
                        "message": error.to_string(),
                        "path": normalize(&found.source_path),
                    }));
                    continue;
                }
            };
            let parsed = read_frontmatter(&markdown);
            let folder = found
                .source_path
                .parent()
                .and_then(|dir| dir.file_name())
                .map(|name| name.to_string_lossy().to_string())
                .unwrap_or_default();
            let raw_name = if parsed.has {
                parsed.name.trim().to_string()
            } else {
                folder.clone()
            };
            let name = if raw_name.is_empty() {
                folder
            } else {
                raw_name
            };
            if name.is_empty() {
                diagnostics.push(json!({
                    "code": "skill_missing_name",
                    "severity": "error",
                    "message": format!("Skill frontmatter must include a name: {}", found.source_path.display()),
                    "path": normalize(&found.source_path),
                }));
                continue;
            }
            let description = if parsed.has {
                parsed.description.trim().to_string()
            } else {
                String::new()
            };
            if description.chars().count() > MAX_DESCRIPTION_LENGTH {
                diagnostics.push(json!({
                    "code": "skill_description_too_long",
                    "severity": "error",
                    "message": format!("Skill description is too long (>{MAX_DESCRIPTION_LENGTH}): {name}"),
                    "path": normalize(&found.source_path),
                    "skillName": name,
                }));
                continue;
            }
            let path_string = normalize(&found.path);
            let mut skill = json!({
                "id": build_skill_id(root.scope, &name, &path_string),
                "name": name,
                "description": description,
                "body": parsed.body.trim(),
                "path": path_string,
                "sourcePath": normalize(&found.source_path),
                "scope": root.scope,
                "enabled": true,
            });
            if let Some(metadata) = read_skill_metadata(&found.source_path) {
                skill["metadata"] = metadata;
            }
            if let Some((plugin_name, plugin_id)) = &root.plugin {
                skill["pluginName"] = json!(plugin_name);
                skill["pluginId"] = json!(plugin_id);
            }
            skills.push(skill);
        }
    }

    skills.sort_by(|left, right| {
        let key = |value: &J| {
            (
                value["name"].as_str().unwrap_or("").to_string(),
                value["scope"].as_str().unwrap_or("").to_string(),
                value["path"].as_str().unwrap_or("").to_string(),
            )
        };
        key(left).cmp(&key(right))
    });
    (skills, diagnostics)
}

fn with_enabled(skills: Vec<J>, enabled: &BTreeMap<String, bool>) -> Vec<J> {
    skills
        .into_iter()
        .map(|mut skill| {
            let path = skill["path"].as_str().unwrap_or("").to_string();
            skill["enabled"] = json!(enabled.get(&path).copied().unwrap_or(true));
            skill
        })
        .collect()
}

fn canonical_or(path: &Path) -> PathBuf {
    fs::canonicalize(path).unwrap_or_else(|_| path.to_path_buf())
}

fn required_skill_id(value: &J) -> Result<&str, String> {
    value
        .get("skillId")
        .and_then(|value| value.as_str())
        .filter(|value| !value.is_empty())
        .ok_or_else(|| "skillId is required".to_string())
}

/// Create or update one `SKILL.md` under a managed root.
///
/// Creation only targets `<root>/.zcode/skills/<name>/SKILL.md` for `user` (the CLI storage
/// dir) or `workspace`; the name is validated and becomes exactly one path segment, so a
/// caller cannot escape the root. Updates resolve the existing discovery entry and require
/// its directory to sit under `managed_roots`, which also rejects plugin skills and any
/// symlinked directory that points outside the managed roots.
fn save_skill(home: &Path, workspace: &str, value: &J) -> Result<J, String> {
    let content = skill_content(value)?;
    if content.len() as u64 > MAX_SKILL_BYTES {
        return Err(format!(
            "Skill content is too large (>{MAX_SKILL_BYTES} bytes)"
        ));
    }
    if content.contains('\0') {
        return Err("Skill content must not contain NUL bytes".to_string());
    }
    let requested_id = value
        .get("skillId")
        .and_then(|v| v.as_str())
        .filter(|v| !v.is_empty());
    let (skills, _) = discover(home, workspace, true);

    let (name, scope, dir) = if let Some(skill_id) = requested_id {
        let skill = find_skill(&skills, skill_id)?;
        if skill["scope"].as_str() == Some("plugin") {
            return Err("插件提供的技能为只读，不能修改".to_string());
        }
        let path = skill
            .get("sourcePath")
            .and_then(|v| v.as_str())
            .or_else(|| skill.get("path").and_then(|v| v.as_str()))
            .ok_or_else(|| format!("Skill not found: {skill_id}"))?;
        let dir = Path::new(path)
            .parent()
            .ok_or_else(|| "该技能不可修改".to_string())?
            .to_path_buf();
        let canonical_dir = canonical_or(&dir);
        let contained = managed_roots(home, workspace)
            .iter()
            .any(|root| canonical_dir == *root || canonical_dir.starts_with(root));
        if !contained {
            return Err(format!("该技能不可修改: {path}"));
        }
        let name = skill["name"].as_str().unwrap_or("").to_string();
        let scope = skill["scope"].as_str().unwrap_or("user").to_string();
        (name, scope, dir)
    } else {
        let name = value
            .get("name")
            .and_then(|v| v.as_str())
            .map(str::trim)
            .filter(|v| !v.is_empty())
            .ok_or_else(|| "name is required".to_string())?;
        if !valid_skill_name(name) {
            return Err(
                "Skill name may contain only lowercase letters, digits and hyphens".to_string(),
            );
        }
        let scope = match value.get("scope").and_then(|v| v.as_str()) {
            Some("workspace") => "workspace",
            Some("user") | None => "user",
            Some(other) => return Err(format!("Unsupported skill scope: {other}")),
        };
        if scope == "workspace" && workspace.is_empty() {
            return Err("workspacePath is required for a workspace skill".to_string());
        }
        if skills.iter().any(|skill| {
            skill["name"].as_str() == Some(name)
                && skill["scope"].as_str() == Some(scope)
                && skill["scope"].as_str() != Some("plugin")
        }) {
            return Err(format!(
                "A skill named {name} already exists in {scope} scope"
            ));
        }
        let root = if scope == "workspace" {
            Path::new(workspace).join(".zcode/skills")
        } else {
            user_zcode_skill_root(home)
        };
        (name.to_string(), scope.to_string(), root.join(name))
    };

    let file = dir.join(SKILL_FILE);
    if !dir.exists() {
        fs::create_dir_all(&dir).map_err(|error| format!("create {}: {error}", dir.display()))?;
    }
    write_skill_file_atomic(&file, &content)?;
    let path_string = normalize(&fs::canonicalize(&file).unwrap_or(file));
    let enabled = read_enabled_map(home)
        .get(&path_string)
        .copied()
        .unwrap_or(true);
    let parsed = read_frontmatter(&content);
    Ok(json!({
        "skill": {
            "id": build_skill_id(&scope, &name, &path_string),
            "name": name,
            "description": parsed.description.trim(),
            "body": parsed.body.trim(),
            "path": path_string,
            "sourcePath": path_string,
            "scope": scope,
            "enabled": enabled,
        }
    }))
}

fn skill_content(value: &J) -> Result<String, String> {
    if let Some(content) = value.get("content").and_then(|v| v.as_str()) {
        return Ok(content.to_string());
    }
    let body = value
        .get("body")
        .and_then(|v| v.as_str())
        .unwrap_or_default();
    let description = value
        .get("description")
        .and_then(|v| v.as_str())
        .unwrap_or_default()
        .trim();
    if description.chars().count() > MAX_DESCRIPTION_LENGTH {
        return Err(format!(
            "Skill description is too long (>{MAX_DESCRIPTION_LENGTH})"
        ));
    }
    let name = value
        .get("name")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|v| !v.is_empty())
        .ok_or_else(|| "name is required".to_string())?;
    let quoted = description.replace('\\', "\\\\").replace('"', "\\\"");
    Ok(format!(
        "---\nname: {name}\ndescription: \"{quoted}\"\n---\n{}",
        body.trim_end_matches('\n')
    ))
}

fn valid_skill_name(name: &str) -> bool {
    !name.is_empty()
        && name.len() <= 64
        && !name.starts_with('-')
        && !name.ends_with('-')
        && name
            .bytes()
            .all(|byte| byte.is_ascii_lowercase() || byte.is_ascii_digit() || byte == b'-')
}

fn write_skill_file_atomic(path: &Path, content: &str) -> Result<(), String> {
    let stamp = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_nanos())
        .unwrap_or(0);
    let temp = path.with_file_name(format!(".SKILL.md.{}-{stamp}.tmp", std::process::id()));
    let result = (|| -> std::io::Result<()> {
        fs::write(&temp, content.as_bytes())?;
        fs::rename(&temp, path)
    })();
    if let Err(error) = result {
        let _ = fs::remove_file(&temp);
        return Err(format!("write {}: {error}", path.display()));
    }
    Ok(())
}

fn find_skill(skills: &[J], skill_id: &str) -> Result<J, String> {
    skills
        .iter()
        .find(|skill| skill["id"].as_str() == Some(skill_id))
        .cloned()
        .ok_or_else(|| format!("Skill not found: {skill_id}"))
}

/// Directory that holds `SKILL.md`. `sourcePath` is the discovery-time path (a symlink
/// entry), while `path` is the canonical target; deleting must use the former so a linked
/// skill only removes the link.
fn skill_source_dir(skill: &J) -> Option<PathBuf> {
    let raw = skill
        .get("sourcePath")
        .and_then(|value| value.as_str())
        .or_else(|| skill.get("path").and_then(|value| value.as_str()))?;
    Path::new(raw).parent().map(Path::to_path_buf)
}

/// Copies a skill directory into the common root.
///
/// The target is created exclusively with `create_dir`. `Path::exists()` follows symlinks
/// (so a dangling link looks absent) and it races with a concurrent `copyToCommon`; only
/// the caller that created the directory may clean it up, so a failed copy can never delete
/// another skill or a pre-existing dangling link.
///
/// Symlinks are resolved rather than skipped when their target lives inside the skill
/// directory, so the copy is genuinely self-contained. A link that escapes the skill
/// directory (`~/.ssh`, `/`, a sibling tree), dangles, or points back to an ancestor is
/// *not* an error: it is skipped and reported in the returned warnings. Failing the whole
/// copy would make a skill uninstallable because of a single stray link (the pre-hardening
/// behaviour followed such links), while following an escaping link would leak unrelated
/// data into the workspace. Reporting keeps the copy from being silently incomplete:
/// callers must surface the warnings. A copy whose `SKILL.md` did not materialize is still
/// fatal, because such a skill is unusable. `MAX_COPY_DEPTH` is a second line of defence.
/// Build trees that discovery ignores (`should_walk_dir`: `node_modules`, `.git`, ...) are
/// not copied either. Each `(linking directory, link target)` pair is expanded at most
/// once; a second alias in the same directory reuses the first materialized directory
/// through a relative link, while aliases from different directories each get their own
/// copy. `MAX_COPY_ENTRIES` / `MAX_COPY_BYTES` bound the total work.
fn copy_skill_dir(source: &Path, target: &Path) -> Result<Vec<J>, String> {
    let canonical_source = fs::canonicalize(source)
        .map_err(|error| format!("resolve {}: {error}", source.display()))?;
    match fs::create_dir(target) {
        Ok(()) => {}
        Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => {
            return Err(format!("目标目录已存在: {}", target.display()));
        }
        Err(error) => return Err(error.to_string()),
    }
    let mut ancestors = HashSet::new();
    let mut expanded_links: BTreeMap<(PathBuf, PathBuf), PathBuf> = BTreeMap::new();
    let mut budget = CopyBudget::default();
    let mut warnings: Vec<J> = Vec::new();
    let result = copy_skill_dir_at(
        source,
        target,
        0,
        &canonical_source,
        &mut ancestors,
        &mut expanded_links,
        &mut budget,
        &mut warnings,
    )
    .and_then(|()| {
        // A skill without a regular `SKILL.md` is unusable. Checking here keeps the
        // caller from receiving a successful path to an incomplete copy (e.g. when
        // `SKILL.md` was an unsupported file type and the walk skipped it).
        let has_skill = fs::symlink_metadata(target.join(SKILL_FILE))
            .map(|metadata| metadata.file_type().is_file())
            .unwrap_or(false);
        if has_skill {
            Ok(())
        } else if fs::symlink_metadata(source.join(SKILL_FILE))
            .map(|metadata| metadata.file_type().is_symlink())
            .unwrap_or(false)
        {
            // Deliberate boundary: a per-file stow layout (`SKILL.md -> ~/dotfiles/...`)
            // is not followed, because materializing it would write an arbitrary external
            // file into the workspace. Auxiliary out-of-tree links are skipped with a
            // warning; the skill's required file cannot be, so the copy fails and says why.
            Err(format!(
                "{SKILL_FILE} 是未被复制的符号链接（指向技能目录之外或无法解析），出于安全原因不会跟随: {}",
                source.join(SKILL_FILE).display()
            ))
        } else {
            Err(format!(
                "复制后的技能缺少 {SKILL_FILE}: {}",
                source.display()
            ))
        }
    });
    match result {
        Ok(()) => Ok(warnings),
        Err(error) => {
            // `target` was created by this call, so only our own partial output is removed.
            let _ = fs::remove_dir_all(target);
            Err(error)
        }
    }
}

fn skipped_copy_warning(code: &str, path: &Path, reason: &str) -> J {
    json!({
        "code": code,
        "severity": "warning",
        "message": format!("{reason}: {}", path.display()),
        "path": normalize(path),
    })
}

// The renderer's `SkillDiagnosticCode` union does not know any of these yet. Keep the
// semantics separate on the Rust side so adding them to the shared type/locale later does
// not require guessing which skip a warning meant.
fn skipped_outside_link_warning(path: &Path, reason: &str) -> J {
    skipped_copy_warning("skill_symlink_outside_skipped", path, reason)
}

fn skipped_dangling_link_warning(path: &Path, reason: &str) -> J {
    skipped_copy_warning("skill_symlink_dangling_skipped", path, reason)
}

fn skipped_cycle_link_warning(path: &Path, reason: &str) -> J {
    skipped_copy_warning("skill_symlink_cycle_skipped", path, reason)
}

fn skipped_unreadable_link_warning(path: &Path, reason: &str) -> J {
    skipped_copy_warning("skill_symlink_target_unreadable_skipped", path, reason)
}

fn skipped_duplicate_alias_warning(path: &Path, reason: &str) -> J {
    skipped_copy_warning("skill_duplicate_alias_skipped", path, reason)
}

/// Per-copy work budget. Exceeding it aborts the copy (and the caller removes the partial
/// target) instead of spending unbounded time/space on an adversarial link graph. Errors
/// name the entry that pushed the copy over the limit.
#[derive(Default)]
struct CopyBudget {
    entries: usize,
    bytes: u64,
}

impl CopyBudget {
    fn charge_entry(&mut self, path: &Path) -> Result<(), String> {
        self.entries += 1;
        if self.entries > MAX_COPY_ENTRIES {
            return Err(format!(
                "技能复制条目数超过上限 {MAX_COPY_ENTRIES}，已中止: {}",
                path.display()
            ));
        }
        Ok(())
    }

    fn charge_bytes(&mut self, bytes: u64, path: &Path) -> Result<(), String> {
        self.bytes = self.bytes.saturating_add(bytes);
        if self.bytes > MAX_COPY_BYTES {
            return Err(format!(
                "技能复制体积超过上限 {MAX_COPY_BYTES} 字节，已中止: {}",
                path.display()
            ));
        }
        Ok(())
    }
}

/// Opens a regular file for copying after the caller's type/containment checks.
///
/// `fs::copy` reopens the path, so an attacker can swap the source for an outside symlink
/// (which `fs::copy` follows) or a FIFO (whose blocking `open(O_RDONLY)` would hang the
/// synchronous RPC) between the check and the copy. This opens the verified path without
/// following a final-component symlink and without blocking, then uses `fstat` to confirm
/// the handle still denotes the same regular file (`dev`/`ino` on Unix). `None` means the
/// source changed and must be skipped.
fn open_verified_regular(path: &Path, expected: &fs::Metadata) -> Option<fs::File> {
    let mut options = fs::OpenOptions::new();
    options.read(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK);
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        // FILE_FLAG_OPEN_REPARSE_POINT: open a reparse point itself instead of its target.
        const FILE_FLAG_OPEN_REPARSE_POINT: u32 = 0x0020_0000;
        options.custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    }
    let file = options.open(path).ok()?;
    let opened = file.metadata().ok()?;
    if !opened.is_file() || opened.file_type().is_symlink() {
        return None;
    }
    if !same_file_identity(expected, &opened) {
        return None;
    }
    Some(file)
}

#[cfg(unix)]
fn same_file_identity(expected: &fs::Metadata, opened: &fs::Metadata) -> bool {
    use std::os::unix::fs::MetadataExt;
    expected.dev() == opened.dev() && expected.ino() == opened.ino()
}

#[cfg(not(unix))]
fn same_file_identity(expected: &fs::Metadata, opened: &fs::Metadata) -> bool {
    // std exposes no stable file id on Windows; length plus timestamps are the available
    // identity signals. (A same-length file with identical timestamps is not detected.)
    expected.len() == opened.len()
        && expected.modified().ok() == opened.modified().ok()
        && expected.created().ok() == opened.created().ok()
}

/// Copies one verified regular file from its open handle, so a later path swap cannot
/// redirect the read. At most one byte past the remaining byte budget is read; going over
/// aborts the whole copy (the caller removes the partial target).
fn copy_file_verified(
    from: &Path,
    to: &Path,
    expected: &fs::Metadata,
    budget: &mut CopyBudget,
) -> Result<bool, String> {
    let Some(mut source) = open_verified_regular(from, expected) else {
        return Ok(false);
    };
    let opened = source
        .metadata()
        .map_err(|error| format!("{}: {error}", from.display()))?;
    let remaining = MAX_COPY_BYTES.saturating_sub(budget.bytes);
    let mut reader = (&mut source).take(remaining.saturating_add(1));
    let mut output = fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(to)
        .map_err(|error| format!("{}: {error}", to.display()))?;
    let copied = std::io::copy(&mut reader, &mut output)
        .map_err(|error| format!("{}: {error}", from.display()))?;
    output
        .flush()
        .map_err(|error| format!("{}: {error}", to.display()))?;
    drop(output);
    budget.charge_bytes(copied, from)?;
    fs::set_permissions(to, opened.permissions())
        .map_err(|error| format!("{}: {error}", to.display()))?;
    Ok(true)
}

/// Relative path from directory `base` to `path`; both live inside the copy target.
fn relative_path(base: &Path, path: &Path) -> PathBuf {
    use std::path::Component;
    let base_components: Vec<Component> = base.components().collect();
    let path_components: Vec<Component> = path.components().collect();
    let mut shared = 0;
    while shared < base_components.len()
        && shared < path_components.len()
        && base_components[shared] == path_components[shared]
    {
        shared += 1;
    }
    let mut relative = PathBuf::new();
    for _ in shared..base_components.len() {
        relative.push("..");
    }
    for component in &path_components[shared..] {
        relative.push(component.as_os_str());
    }
    if relative.as_os_str().is_empty() {
        relative.push(".");
    }
    relative
}

/// Gives a duplicate alias its own name by linking it to the directory already materialized
/// for another alias. The link is relative, so the copied skill stays movable.
fn link_alias_dir(link: &Path, existing: &Path) -> std::io::Result<()> {
    let base = link.parent().unwrap_or_else(|| Path::new("."));
    let relative = relative_path(base, existing);
    #[cfg(unix)]
    {
        std::os::unix::fs::symlink(&relative, link)?;
    }
    #[cfg(windows)]
    {
        std::os::windows::fs::symlink_dir(&relative, link)?;
    }
    #[cfg(not(any(unix, windows)))]
    {
        let _ = (&relative, link);
        return Err(std::io::Error::new(
            std::io::ErrorKind::Unsupported,
            "当前平台不支持符号链接",
        ));
    }
    Ok(())
}

#[allow(clippy::too_many_arguments)]
fn copy_skill_dir_at(
    source: &Path,
    target: &Path,
    depth: usize,
    root: &Path,
    ancestors: &mut HashSet<PathBuf>,
    expanded_links: &mut BTreeMap<(PathBuf, PathBuf), PathBuf>,
    budget: &mut CopyBudget,
    warnings: &mut Vec<J>,
) -> Result<(), String> {
    if depth > MAX_COPY_DEPTH {
        // A graph of links that all stay inside the skill can still nest past the limit.
        // Treat it like any other unusable link: skip and report instead of failing the
        // whole copy (which would delete the target and make the skill uninstallable).
        warnings.push(skipped_copy_warning(
            "skill_copy_skipped",
            source,
            "技能目录层级超过上限，已跳过",
        ));
        return Ok(());
    }
    let canonical_dir = fs::canonicalize(source)
        .map_err(|error| format!("resolve {}: {error}", source.display()))?;
    // The caller resolved the link once before deciding to recurse; resolve again here and
    // re-check containment, because the link could have been repointed in between. The
    // top-level directory is the root itself and is always allowed.
    if depth != 0 && !canonical_dir.starts_with(root) {
        warnings.push(skipped_outside_link_warning(
            source,
            "目录在复制期间指向技能目录之外，已跳过（不跟随）",
        ));
        return Ok(());
    }
    if !ancestors.insert(canonical_dir.clone()) {
        return Err(format!("skill 目录存在符号链接环: {}", source.display()));
    }
    // Walk the canonical directory so the entries below are not read through a link that
    // could be swapped after the checks above.
    let result = copy_skill_dir_entries(
        &canonical_dir,
        target,
        depth,
        root,
        ancestors,
        expanded_links,
        budget,
        warnings,
    );
    ancestors.remove(&canonical_dir);
    result
}

#[allow(clippy::too_many_arguments)]
fn copy_skill_dir_entries(
    source: &Path,
    target: &Path,
    depth: usize,
    root: &Path,
    ancestors: &mut HashSet<PathBuf>,
    expanded_links: &mut BTreeMap<(PathBuf, PathBuf), PathBuf>,
    budget: &mut CopyBudget,
    warnings: &mut Vec<J>,
) -> Result<(), String> {
    fs::create_dir_all(target).map_err(|error| error.to_string())?;
    for entry in fs::read_dir(source).map_err(|error| error.to_string())? {
        let entry = entry.map_err(|error| error.to_string())?;
        let from = entry.path();
        let name = entry.file_name().to_string_lossy().to_string();
        let to = target.join(entry.file_name());
        budget.charge_entry(&from)?;
        let metadata = fs::symlink_metadata(&from).map_err(|error| error.to_string())?;
        let file_type = metadata.file_type();
        if file_type.is_symlink() {
            // A link that cannot be resolved carries no data; skip it instead of failing
            // the whole copy. `SKILL.md` is covered by the final check in `copy_skill_dir`.
            let Ok(resolved) = fs::canonicalize(&from) else {
                warnings.push(skipped_dangling_link_warning(
                    &from,
                    "符号链接无法解析，已跳过",
                ));
                continue;
            };
            if !resolved.starts_with(root) {
                // Following this link would copy data from outside the skill; skipping it
                // keeps the skill installable while never silently leaking that data.
                warnings.push(skipped_outside_link_warning(
                    &from,
                    "指向技能目录之外的符号链接已跳过（不跟随）",
                ));
                continue;
            }
            let resolved_metadata = match fs::metadata(&resolved) {
                Ok(metadata) => metadata,
                Err(_) => {
                    warnings.push(skipped_unreadable_link_warning(
                        &from,
                        "符号链接目标不可读，已跳过",
                    ));
                    continue;
                }
            };
            if resolved_metadata.is_dir() {
                if !should_walk_dir(&name) {
                    // Same build-tree exclusions as discovery (`node_modules`, `.git`, ...).
                    continue;
                }
                if ancestors.contains(&resolved) {
                    // A link back to an ancestor would recurse forever; skip that entry.
                    warnings.push(skipped_cycle_link_warning(&from, "符号链接环，已跳过"));
                    continue;
                }
                // Each `(directory containing the link, target directory)` pair is expanded
                // once: a repeated sibling alias would otherwise copy the subtree 2^n times
                // under the depth limit, while aliases from different directories are
                // legitimate and each get their own copy.
                let key = (source.to_path_buf(), resolved.clone());
                if let Some(existing) = expanded_links.get(&key).cloned() {
                    // Keep the second name without copying the subtree again.
                    if let Err(error) = link_alias_dir(&to, &existing) {
                        warnings.push(skipped_duplicate_alias_warning(
                            &from,
                            &format!(
                                "符号链接指向已物化的目录，但复用链接创建失败（{error}），已跳过"
                            ),
                        ));
                    }
                    continue;
                }
                // Recurse through the resolved path so the contents land under the link's
                // name without resolving the link a second time.
                copy_skill_dir_at(
                    &resolved,
                    &to,
                    depth + 1,
                    root,
                    ancestors,
                    expanded_links,
                    budget,
                    warnings,
                )?;
                // Remember only a directory that actually materialized. A depth-skipped
                // link returns `Ok` before creating `to`; an alias seen later at a shallower
                // depth must still be allowed to expand.
                if fs::symlink_metadata(&to)
                    .map(|metadata| metadata.file_type().is_dir())
                    .unwrap_or(false)
                {
                    expanded_links.insert(key, to.clone());
                }
            } else if resolved_metadata.is_file() {
                // Copy from a verified handle (not by path), so a link repointed after the
                // checks cannot redirect the read or block on a FIFO.
                if !copy_file_verified(&resolved, &to, &resolved_metadata, budget)? {
                    warnings.push(skipped_copy_warning(
                        "skill_copy_skipped",
                        &from,
                        "符号链接目标在复制期间发生变化，已跳过",
                    ));
                }
            } else {
                warnings.push(skipped_copy_warning(
                    "skill_special_file_skipped",
                    &from,
                    "符号链接目标不是普通文件或目录（FIFO/socket/设备），已跳过",
                ));
            }
            continue;
        }
        if file_type.is_dir() {
            if !should_walk_dir(&name) {
                continue;
            }
            copy_skill_dir_at(
                &from,
                &to,
                depth + 1,
                root,
                ancestors,
                expanded_links,
                budget,
                warnings,
            )?;
        } else if file_type.is_file() {
            // Canonicalize and re-check containment before copying: a regular entry
            // replaced by a link to the outside between `symlink_metadata` and the copy
            // must not be followed.
            let resolved = match fs::canonicalize(&from) {
                Ok(resolved) => resolved,
                Err(_) => {
                    warnings.push(skipped_copy_warning(
                        "skill_copy_skipped",
                        &from,
                        "文件在复制期间不可读，已跳过",
                    ));
                    continue;
                }
            };
            if !resolved.starts_with(root) {
                warnings.push(skipped_outside_link_warning(
                    &from,
                    "文件在复制期间指向技能目录之外，已跳过（不跟随）",
                ));
                continue;
            }
            // `metadata` is the `symlink_metadata` snapshot from above; the verified open
            // compares against it so a file swapped after that point is skipped.
            if !copy_file_verified(&resolved, &to, &metadata, budget)? {
                warnings.push(skipped_copy_warning(
                    "skill_copy_skipped",
                    &from,
                    "文件在复制期间发生变化，已跳过",
                ));
            }
        } else {
            // Sockets, FIFOs and devices are skipped: copying them could block or fail.
            // Report them so a copy is never silently incomplete.
            warnings.push(skipped_copy_warning(
                "skill_special_file_skipped",
                &from,
                "非普通文件（FIFO/socket/设备）已跳过",
            ));
        }
    }
    Ok(())
}

fn remove_skill_dir(path: &Path) -> Result<(), String> {
    let metadata = fs::symlink_metadata(path).map_err(|error| error.to_string())?;
    if metadata.file_type().is_dir() {
        fs::remove_dir_all(path).map_err(|error| error.to_string())
    } else {
        fs::remove_file(path).map_err(|error| error.to_string())
    }
}

/// Skill roots that may be written/deleted from, after rejecting a managed root that is itself
/// a symlink escaping its owner directory.
///
/// Roots are canonicalized so a symlinked skill directory only removes the link, but a
/// `.agents/skills` link pointing outside the workspace would otherwise make every file under
/// the link "contained". A root is therefore only trusted when its canonical target still sits
/// under its own parent (`<dir>/.zcode`, `<dir>/.agents`, or the user's storage dir).
fn managed_roots(home: &Path, workspace: &str) -> Vec<PathBuf> {
    let mut roots = if workspace.is_empty() {
        Vec::new()
    } else {
        workspace_roots(Path::new(workspace))
    };
    roots.push(user_zcode_skill_root(home));
    roots.push(user_agents_skill_root(home));
    roots
        .into_iter()
        .filter_map(|root| {
            let parent = root.parent()?;
            let canonical_root = canonical_or(&root);
            let canonical_parent = canonical_or(parent);
            canonical_root
                .starts_with(&canonical_parent)
                .then_some(canonical_root)
        })
        .collect()
}

/// Common (`.zcode/skills`) roots only; `.agents/skills` is compatibility input, not a
/// common directory the renderer may remove skills from.
fn common_roots(home: &Path, workspace: &str) -> Vec<PathBuf> {
    let mut roots = if workspace.is_empty() {
        Vec::new()
    } else {
        workspace_roots(Path::new(workspace))
            .into_iter()
            .filter(|root| root.ends_with(Path::new(".zcode").join("skills")))
            .collect()
    };
    roots.push(user_zcode_skill_root(home));
    roots.into_iter().map(|root| canonical_or(&root)).collect()
}

pub fn dispatch(
    home: &Path,
    fallback_workspace: &str,
    method: &str,
    value: &J,
) -> Result<J, String> {
    let workspace = value
        .get("workspacePath")
        .and_then(|value| value.as_str())
        .filter(|value| !value.is_empty())
        .unwrap_or(fallback_workspace)
        .to_string();

    match method {
        "list" => {
            let (skills, diagnostics) = discover(home, &workspace, true);
            let enabled = read_enabled_map(home);
            Ok(json!({
                "skills": with_enabled(skills, &enabled),
                "capability": {"userScopeAvailable": true},
                "diagnostics": diagnostics,
            }))
        }
        "setEnabled" => {
            let skill_id = value
                .get("skillId")
                .and_then(|value| value.as_str())
                .filter(|value| !value.is_empty())
                .ok_or_else(|| "skillId is required".to_string())?;
            let enabled = value
                .get("enabled")
                .and_then(|value| value.as_bool())
                .ok_or_else(|| "enabled is required".to_string())?;
            let (skills, _) = discover(home, &workspace, true);
            let skill = skills
                .iter()
                .find(|skill| skill["id"].as_str() == Some(skill_id))
                .ok_or_else(|| format!("Skill not found: {skill_id}"))?;
            let path = skill["path"].as_str().unwrap_or("").to_string();
            write_enabled_override(home, &path, enabled)?;
            Ok(J::Null)
        }
        "read" => {
            let skill_id = required_skill_id(value)?;
            let (skills, _) = discover(home, &workspace, true);
            let skill = find_skill(&skills, skill_id)?;
            let path = skill
                .get("sourcePath")
                .and_then(|v| v.as_str())
                .or_else(|| skill.get("path").and_then(|v| v.as_str()))
                .ok_or_else(|| format!("Skill not found: {skill_id}"))?;
            let content = fs::read_to_string(path).map_err(|error| error.to_string())?;
            let scope = skill["scope"].as_str().unwrap_or("user");
            Ok(json!({
                "id": skill["id"],
                "name": skill["name"],
                "description": skill["description"],
                "path": skill["path"],
                "scope": scope,
                "readOnly": scope == "plugin",
                "content": content,
            }))
        }
        "save" => save_skill(home, &workspace, value),
        "buildPromptContext" => {
            let prompt = value
                .get("prompt")
                .and_then(|value| value.as_str())
                .unwrap_or("")
                .to_string();
            let mentioned = mentioned_skill_names(&prompt);
            if mentioned.is_empty() {
                return Ok(json!({"prompt": prompt, "activatedSkillNames": []}));
            }
            let (skills, _) = discover(home, &workspace, true);
            let enabled = read_enabled_map(home);
            let activated: Vec<J> = with_enabled(skills, &enabled)
                .into_iter()
                .filter(|skill| {
                    skill["enabled"] == json!(true)
                        && skill["name"]
                            .as_str()
                            .map(|name| mentioned.contains(name))
                            .unwrap_or(false)
                })
                .collect();
            if activated.is_empty() {
                return Ok(json!({"prompt": prompt, "activatedSkillNames": []}));
            }
            let names: Vec<&str> = activated
                .iter()
                .filter_map(|skill| skill["name"].as_str())
                .collect();
            append_audit_log(home, &workspace, &names);
            let block = activated
                .iter()
                .map(|skill| {
                    format!(
                        "<activated_skill name=\"{}\" path=\"{}\">\n{}\n</activated_skill>",
                        escape_xml(skill["name"].as_str().unwrap_or("")),
                        escape_xml(skill["path"].as_str().unwrap_or("")),
                        skill["body"].as_str().unwrap_or("")
                    )
                })
                .collect::<Vec<_>>()
                .join("\n");
            Ok(json!({
                "prompt": format!("{prompt}\n\n<available_skills>\n{block}\n</available_skills>"),
                "activatedSkillNames": names,
            }))
        }
        "copyToCommon" => {
            let skill_id = required_skill_id(value)?;
            let (skills, _) = discover(home, &workspace, true);
            let skill = find_skill(&skills, skill_id)?;
            let path = skill
                .get("path")
                .and_then(|value| value.as_str())
                .ok_or_else(|| format!("Skill not found: {skill_id}"))?;
            // Use the discovery-time entry rather than the canonical `path`: when `SKILL.md`
            // is a symlink, `path` resolves to the link target and its parent may sit outside
            // the skill directory. The un-resolved `sourcePath` names the directory the user
            // actually selected, and `copy_skill_dir` then skips (and reports) links that
            // escape it.
            let source_dir =
                skill_source_dir(&skill).ok_or_else(|| format!("该技能不可复制: {path}"))?;
            let name = source_dir
                .file_name()
                .ok_or_else(|| format!("该技能不可复制: {path}"))?;
            let common_root = if skill["scope"].as_str() == Some("workspace") {
                Path::new(&workspace).join(".zcode/skills")
            } else {
                user_zcode_skill_root(home)
            };
            let target = common_root.join(name);
            // `symlink_metadata` sees a dangling symlink that `Path::exists` reports as
            // absent; such an entry must not be treated as a free target.
            if fs::symlink_metadata(&target).is_ok() {
                return Err(format!(
                    "通用目录已存在同名技能: {}",
                    name.to_string_lossy()
                ));
            }
            fs::create_dir_all(&common_root).map_err(|error| error.to_string())?;
            let warnings = copy_skill_dir(&source_dir, &target)?;
            // Discovery canonicalizes SKILL.md paths; return the same form so callers can match
            // the copied entry even when the workspace path uses an 8.3/verbatim alias.
            let copied = fs::canonicalize(target.join(SKILL_FILE))
                .unwrap_or_else(|_| target.join(SKILL_FILE));
            let mut result = json!({"newPath": normalize(&copied)});
            // The copy succeeds but may be incomplete: links deliberately not followed
            // (out-of-tree, dangling, cyclic), aliases whose relative reuse link could not be
            // created, directories past the depth limit and non-regular files are skipped
            // and reported here. The renderer contract is still `{newPath}`, so the extra
            // field is backward compatible. None of these codes is in the vendored
            // `SkillDiagnosticCode` union or locale yet; surfacing them (and translating
            // `skill_symlink_outside_skipped` / `_dangling_` / `_cycle_` /
            // `_target_unreadable_`, `skill_duplicate_alias_skipped`, `skill_copy_skipped`,
            // `skill_special_file_skipped`) is a renderer-side follow-up.
            if !warnings.is_empty() {
                result["diagnostics"] = J::Array(warnings);
            }
            Ok(result)
        }
        "removeFromCommon" => {
            let skill_id = required_skill_id(value)?;
            let (skills, _) = discover(home, &workspace, true);
            let skill = find_skill(&skills, skill_id)?;
            let path = skill["path"].as_str().unwrap_or("");
            let dir = Path::new(path)
                .parent()
                .ok_or_else(|| "该技能不在通用目录中".to_string())?;
            let canonical_dir = canonical_or(dir);
            let contained = common_roots(home, &workspace)
                .iter()
                .any(|root| canonical_dir != *root && canonical_dir.starts_with(root));
            if !contained {
                return Err("该技能不在通用目录中".to_string());
            }
            remove_skill_dir(&canonical_dir)?;
            Ok(J::Null)
        }
        "deleteSkill" => {
            let skill_id = required_skill_id(value)?;
            let (skills, _) = discover(home, &workspace, true);
            let skill = find_skill(&skills, skill_id)?;
            if skill["scope"].as_str() == Some("plugin") {
                return Err("插件提供的技能不可单独删除，请卸载对应插件".to_string());
            }
            let path = skill["path"].as_str().unwrap_or("");
            let dir = skill_source_dir(&skill).ok_or_else(|| format!("该技能不可删除: {path}"))?;
            let leaf = dir
                .file_name()
                .ok_or_else(|| format!("该技能不可删除: {path}"))?
                .to_os_string();
            let parent = dir
                .parent()
                .ok_or_else(|| format!("该技能不可删除: {path}"))?;
            // Resolve the parent (not the leaf): a linked skill keeps its leaf entry, so
            // deleting removes the link rather than the target, while ancestor links are
            // expanded before the containment check.
            let canonical_parent =
                fs::canonicalize(parent).map_err(|_| format!("该技能不可删除: {path}"))?;
            let contained = managed_roots(home, &workspace)
                .iter()
                .any(|root| canonical_parent == *root || canonical_parent.starts_with(root));
            if !contained {
                return Err(format!("该技能不可删除: {path}"));
            }
            remove_skill_dir(&canonical_parent.join(leaf))?;
            Ok(J::Null)
        }
        _ => Err("skills operation is not supported in this runtime".to_string()),
    }
}

fn escape_xml(value: &str) -> String {
    value
        .replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
}

fn mentioned_skill_names(prompt: &str) -> BTreeSet<String> {
    let bytes = prompt.as_bytes();
    let mut names = BTreeSet::new();
    let mut index = 0;
    while index < bytes.len() {
        if bytes[index] != b'$' {
            index += 1;
            continue;
        }
        let start = index + 1;
        let mut end = start;
        while end < bytes.len()
            && (bytes[end].is_ascii_lowercase()
                || bytes[end].is_ascii_digit()
                || bytes[end] == b'-')
        {
            end += 1;
        }
        if end > start {
            names.insert(prompt[start..end].to_string());
        }
        index = end.max(index + 1);
    }
    names
}

fn append_audit_log(home: &Path, workspace: &str, names: &[&str]) {
    let dir = home.join(".zcode/v2");
    if fs::create_dir_all(&dir).is_err() {
        return;
    }
    let entry = json!({
        "createdAt": chrono::Utc::now().timestamp_millis(),
        "workspacePath": workspace,
        "workspaceIdentity": J::Null,
        "activatedSkillNames": names,
    });
    if let Ok(mut file) = fs::OpenOptions::new()
        .create(true)
        .append(true)
        .open(dir.join("skills-audit.log"))
    {
        let _ = writeln!(file, "{entry}");
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(tag: &str) -> PathBuf {
        // Tests run in parallel; a clock-only suffix can collide and make two tests delete
        // each other's fixtures.
        static TEST_SEQ: AtomicU64 = AtomicU64::new(0);
        let path = std::env::temp_dir().join(format!(
            "zcode-skills-{tag}-{}-{}-{}",
            std::process::id(),
            chrono::Utc::now().timestamp_nanos_opt().unwrap_or(0),
            TEST_SEQ.fetch_add(1, Ordering::Relaxed)
        ));
        fs::create_dir_all(&path).unwrap();
        path
    }

    fn write_skill(root: &Path, dir: &str, content: &str) {
        let path = root.join(dir);
        fs::create_dir_all(&path).unwrap();
        fs::write(path.join(SKILL_FILE), content).unwrap();
    }

    #[test]
    fn frontmatter_parses_loose_chinese_description() {
        let parsed = read_frontmatter(
            "---\nname: demo\ndescription: 触发场景: 想写周报\n---\n\n# Title\n\nBody line\n",
        );
        assert!(parsed.has);
        assert_eq!(parsed.name, "demo");
        assert_eq!(parsed.description, "触发场景: 想写周报");
        assert!(parsed.body.contains("# Title"));
        assert!(parsed.body.contains("Body line"));
    }

    #[test]
    fn normalize_path_strips_windows_verbatim_prefix() {
        assert_eq!(
            normalize(Path::new("\\\\?\\C:\\work\\skill.md")),
            "C:/work/skill.md"
        );
        assert_eq!(
            normalize(Path::new("\\\\?\\UNC\\server\\share\\skill.md")),
            "//server/share/skill.md"
        );
    }

    #[cfg(windows)]
    #[test]
    fn canonicalized_skill_path_has_no_verbatim_prefix() {
        let dir = temp_dir("verbatim");
        let file = dir.join("SKILL.md");
        fs::write(&file, "x").unwrap();
        let normalized = normalize(&fs::canonicalize(&file).unwrap());
        assert!(!normalized.contains("?/"), "{normalized}");
        assert!(!normalized.contains('\\'), "{normalized}");
        fs::remove_dir_all(dir).ok();
    }

    #[test]
    fn discovers_workspace_and_user_skills() {
        let home = temp_dir("home");
        let workspace = temp_dir("ws");
        write_skill(
            &workspace.join(".zcode/skills"),
            "alpha",
            "---\nname: alpha\ndescription: workspace skill\n---\nbody\n",
        );
        write_skill(
            &workspace.join(".agents/skills"),
            "beta",
            "---\nname: beta\ndescription: agents skill\n---\nbody\n",
        );
        write_skill(
            &home.join(".zcode/skills"),
            "gamma",
            "---\nname: gamma\ndescription: user skill\n---\nbody\n",
        );

        let out = dispatch(
            &home,
            "",
            "list",
            &json!({"workspacePath": workspace.to_string_lossy()}),
        )
        .unwrap();
        let skills = out["skills"].as_array().unwrap();
        let names: Vec<&str> = skills.iter().filter_map(|s| s["name"].as_str()).collect();
        assert_eq!(names, vec!["alpha", "beta", "gamma"]);
        assert_eq!(skills[0]["scope"], "workspace");
        assert_eq!(skills[1]["scope"], "workspace");
        assert_eq!(skills[2]["scope"], "user");
        assert_eq!(skills[0]["enabled"], true);
        assert!(skills[0]["id"]
            .as_str()
            .unwrap()
            .starts_with("glm:workspace:alpha:"));
        assert_eq!(out["capability"]["userScopeAvailable"], true);
        assert!(out["diagnostics"].as_array().unwrap().is_empty());

        fs::remove_dir_all(home).ok();
        fs::remove_dir_all(workspace).ok();
    }

    #[test]
    fn set_enabled_roundtrip_and_preserves_other_config() {
        let home = temp_dir("toggle-home");
        let workspace = temp_dir("toggle-ws");
        write_skill(
            &workspace.join(".zcode/skills"),
            "alpha",
            "---\nname: alpha\ndescription: d\n---\nbody\n",
        );
        let config_path = home.join(".zcode/cli/config.json");
        fs::create_dir_all(config_path.parent().unwrap()).unwrap();
        fs::write(&config_path, r#"{"mcp":{"servers":{}}}"#).unwrap();

        let listed = dispatch(
            &home,
            "",
            "list",
            &json!({"workspacePath": workspace.to_string_lossy()}),
        )
        .unwrap();
        let id = listed["skills"][0]["id"].as_str().unwrap().to_string();
        let path = listed["skills"][0]["path"].as_str().unwrap().to_string();

        dispatch(
            &home,
            "",
            "setEnabled",
            &json!({"workspacePath": workspace.to_string_lossy(), "skillId": id, "enabled": false}),
        )
        .unwrap();
        let parsed: J = serde_json::from_str(&fs::read_to_string(&config_path).unwrap()).unwrap();
        assert_eq!(parsed["skills"][&path]["enable"], false);
        assert!(parsed["mcp"].is_object());

        let listed = dispatch(
            &home,
            "",
            "list",
            &json!({"workspacePath": workspace.to_string_lossy()}),
        )
        .unwrap();
        assert_eq!(listed["skills"][0]["enabled"], false);

        dispatch(
            &home,
            "",
            "setEnabled",
            &json!({"workspacePath": workspace.to_string_lossy(), "skillId": id, "enabled": true}),
        )
        .unwrap();
        let parsed: J = serde_json::from_str(&fs::read_to_string(&config_path).unwrap()).unwrap();
        assert!(parsed.get("skills").is_none());
        assert!(parsed["mcp"].is_object());

        fs::remove_dir_all(home).ok();
        fs::remove_dir_all(workspace).ok();
    }

    #[test]
    fn discovers_enabled_plugin_skills() {
        let home = temp_dir("plugin-home");
        let plugin = home.join(".zcode/cli/plugins/acme");
        write_skill(
            &plugin.join("skills"),
            "delta",
            "---\nname: delta\ndescription: plugin skill\n---\nbody\n",
        );
        fs::create_dir_all(plugin.join(".zcode-plugin")).unwrap();
        fs::write(
            plugin.join(".zcode-plugin/plugin.json"),
            r#"{"name":"acme"}"#,
        )
        .unwrap();
        fs::create_dir_all(home.join(".zcode/cli")).unwrap();
        fs::write(
            home.join(".zcode/cli/config.json"),
            r#"{"plugins":{"enabledPlugins":{"acme@inline":true}}}"#,
        )
        .unwrap();
        fs::write(
            home.join(".zcode/cli/plugins/installed_plugins.json"),
            json!({"plugins": [{
                "id": "acme@inline",
                "installPath": plugin.to_string_lossy(),
                "name": "acme"
            }]})
            .to_string(),
        )
        .unwrap();

        let out = dispatch(&home, "", "list", &json!({})).unwrap();
        let skills = out["skills"].as_array().unwrap();
        let delta = skills.iter().find(|s| s["name"] == "delta").unwrap();
        assert_eq!(delta["scope"], "plugin");
        assert_eq!(delta["pluginName"], "acme");
        assert_eq!(delta["pluginId"], "acme@inline");
    }

    #[test]
    fn prompt_context_activates_only_mentioned_enabled_skills() {
        let home = temp_dir("prompt-home");
        let workspace = temp_dir("prompt-ws");
        write_skill(
            &workspace.join(".zcode/skills"),
            "report",
            "---\nname: report\ndescription: d\n---\nwrite a report\n",
        );
        let listed = dispatch(
            &home,
            "",
            "list",
            &json!({"workspacePath": workspace.to_string_lossy()}),
        )
        .unwrap();
        let id = listed["skills"][0]["id"].as_str().unwrap().to_string();

        let context = dispatch(
            &home,
            "",
            "buildPromptContext",
            &json!({"workspacePath": workspace.to_string_lossy(), "prompt": "please $report this"}),
        )
        .unwrap();
        assert_eq!(context["activatedSkillNames"][0], "report");
        let prompt = context["prompt"].as_str().unwrap();
        assert!(prompt.contains("<activated_skill name=\"report\""));
        assert!(prompt.contains("write a report"));

        dispatch(
            &home,
            "",
            "setEnabled",
            &json!({"workspacePath": workspace.to_string_lossy(), "skillId": id, "enabled": false}),
        )
        .unwrap();
        let context = dispatch(
            &home,
            "",
            "buildPromptContext",
            &json!({"workspacePath": workspace.to_string_lossy(), "prompt": "please $report this"}),
        )
        .unwrap();
        assert_eq!(context["prompt"], "please $report this");
        assert!(context["activatedSkillNames"]
            .as_array()
            .unwrap()
            .is_empty());

        fs::remove_dir_all(home).ok();
        fs::remove_dir_all(workspace).ok();
    }

    #[test]
    fn skips_node_modules_and_reports_missing_name() {
        let home = temp_dir("skip-home");
        let workspace = temp_dir("skip-ws");
        let root = workspace.join(".zcode/skills");
        write_skill(
            &root,
            "good",
            "---\nname: good\ndescription: d\n---\nbody\n",
        );
        write_skill(
            &root.join("node_modules"),
            "dep",
            "---\nname: dep\ndescription: d\n---\nbody\n",
        );
        // A skill whose folder name is empty is not reachable from a filesystem, so the
        // missing-name path is exercised through an empty frontmatter name instead.
        write_skill(&root, "fallback", "---\ndescription: d\n---\nbody\n");

        let out = dispatch(
            &home,
            "",
            "list",
            &json!({"workspacePath": workspace.to_string_lossy()}),
        )
        .unwrap();
        let names: Vec<&str> = out["skills"]
            .as_array()
            .unwrap()
            .iter()
            .filter_map(|s| s["name"].as_str())
            .collect();
        assert_eq!(names, vec!["fallback", "good"]);

        fs::remove_dir_all(home).ok();
        fs::remove_dir_all(workspace).ok();
    }

    #[test]
    fn copies_removes_and_deletes_local_skills() {
        let home = temp_dir("manage-home");
        let workspace = temp_dir("manage-ws");
        let agents_root = workspace.join(".agents/skills");
        write_skill(
            &agents_root,
            "alpha",
            "---\nname: alpha\ndescription: d\n---\nbody\n",
        );
        fs::write(agents_root.join("alpha/extra.txt"), "keep me\n").unwrap();
        write_skill(
            &agents_root,
            "beta",
            "---\nname: beta\ndescription: d\n---\nbody\n",
        );

        let listed = dispatch(
            &home,
            "",
            "list",
            &json!({"workspacePath": workspace.to_string_lossy()}),
        )
        .unwrap();
        let alpha_id = listed["skills"]
            .as_array()
            .unwrap()
            .iter()
            .find(|skill| skill["name"] == "alpha")
            .and_then(|skill| skill["id"].as_str())
            .unwrap()
            .to_string();
        let beta_id = listed["skills"]
            .as_array()
            .unwrap()
            .iter()
            .find(|skill| skill["name"] == "beta")
            .and_then(|skill| skill["id"].as_str())
            .unwrap()
            .to_string();

        let copied = dispatch(
            &home,
            "",
            "copyToCommon",
            &json!({"workspacePath": workspace.to_string_lossy(), "skillId": alpha_id}),
        )
        .unwrap();
        let new_path = copied["newPath"].as_str().unwrap().to_string();
        assert!(Path::new(&new_path).is_file());
        assert_eq!(
            fs::read_to_string(workspace.join(".zcode/skills/alpha/extra.txt")).unwrap(),
            "keep me\n"
        );

        // Remove the copy, keeping the original `.agents` skill.
        let relisted = dispatch(
            &home,
            "",
            "list",
            &json!({"workspacePath": workspace.to_string_lossy()}),
        )
        .unwrap();
        let copied_id = relisted["skills"]
            .as_array()
            .unwrap()
            .iter()
            .find(|skill| skill["path"].as_str() == Some(new_path.as_str()))
            .and_then(|skill| skill["id"].as_str())
            .unwrap()
            .to_string();
        dispatch(
            &home,
            "",
            "removeFromCommon",
            &json!({"workspacePath": workspace.to_string_lossy(), "skillId": copied_id}),
        )
        .unwrap();
        assert!(!Path::new(&new_path).exists());
        assert!(agents_root.join("alpha/SKILL.md").is_file());

        // A skill outside the common directory cannot be removed as if it were common.
        let error = dispatch(
            &home,
            "",
            "removeFromCommon",
            &json!({"workspacePath": workspace.to_string_lossy(), "skillId": alpha_id}),
        )
        .unwrap_err();
        assert!(error.contains("不在通用目录"), "{error}");
        assert!(agents_root.join("alpha/SKILL.md").is_file());

        dispatch(
            &home,
            "",
            "deleteSkill",
            &json!({"workspacePath": workspace.to_string_lossy(), "skillId": beta_id}),
        )
        .unwrap();
        assert!(!agents_root.join("beta").exists());
        assert!(dispatch(
            &home,
            "",
            "deleteSkill",
            &json!({"workspacePath": workspace.to_string_lossy(), "skillId": "missing"}),
        )
        .is_err());

        fs::remove_dir_all(home).ok();
        fs::remove_dir_all(workspace).ok();
    }

    #[cfg(unix)]
    #[test]
    fn deleting_linked_skill_removes_link_not_target() {
        use std::os::unix::fs::symlink;

        let home = temp_dir("link-home");
        let workspace = temp_dir("link-ws");
        let outside = temp_dir("link-outside");
        write_skill(
            &outside,
            "linked",
            "---\nname: linked\ndescription: d\n---\nbody\n",
        );
        let common = workspace.join(".zcode/skills");
        fs::create_dir_all(&common).unwrap();
        symlink(outside.join("linked"), common.join("linked")).unwrap();

        let listed = dispatch(
            &home,
            "",
            "list",
            &json!({"workspacePath": workspace.to_string_lossy()}),
        )
        .unwrap();
        let linked_id = listed["skills"]
            .as_array()
            .unwrap()
            .iter()
            .find(|skill| skill["name"] == "linked")
            .and_then(|skill| skill["id"].as_str())
            .unwrap()
            .to_string();

        dispatch(
            &home,
            "",
            "deleteSkill",
            &json!({"workspacePath": workspace.to_string_lossy(), "skillId": linked_id}),
        )
        .unwrap();
        assert!(!common.join("linked").exists(), "link should be removed");
        assert!(
            outside.join("linked/SKILL.md").is_file(),
            "link target must survive"
        );

        fs::remove_dir_all(home).ok();
        fs::remove_dir_all(workspace).ok();
        fs::remove_dir_all(outside).ok();
    }

    #[cfg(unix)]
    #[test]
    fn copy_skill_dir_resolves_internal_symlinks() {
        use std::os::unix::fs::symlink;

        let dir = temp_dir("copy-internal-link");
        let source = dir.join("skill");
        fs::create_dir_all(source.join("references")).unwrap();
        fs::write(source.join(SKILL_FILE), "skill\n").unwrap();
        fs::write(source.join("references/guide.md"), "guide\n").unwrap();
        fs::write(source.join("shared.txt"), "shared\n").unwrap();
        symlink("shared.txt", source.join("alias.txt")).unwrap();
        symlink("references", source.join("docs")).unwrap();

        let target = dir.join("copied");
        copy_skill_dir(&source, &target).unwrap();

        // Links inside the skill are dereferenced, so the copy is self-contained.
        let alias = fs::symlink_metadata(target.join("alias.txt")).unwrap();
        assert!(
            alias.file_type().is_file(),
            "internal file link must be materialized"
        );
        assert_eq!(
            fs::read_to_string(target.join("alias.txt")).unwrap(),
            "shared\n"
        );
        let docs = fs::symlink_metadata(target.join("docs")).unwrap();
        assert!(
            !docs.file_type().is_symlink(),
            "internal dir link must be materialized"
        );
        assert_eq!(
            fs::read_to_string(target.join("docs/guide.md")).unwrap(),
            "guide\n"
        );
        fs::remove_dir_all(dir).ok();
    }

    #[cfg(unix)]
    #[test]
    fn copy_skill_dir_skips_a_symlink_that_escapes() {
        use std::os::unix::fs::symlink;

        let dir = temp_dir("copy-escape-link");
        let source = dir.join("skill");
        let outside = dir.join("outside");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&outside).unwrap();
        fs::write(source.join(SKILL_FILE), "skill\n").unwrap();
        fs::write(source.join("notes.md"), "notes\n").unwrap();
        fs::write(outside.join("secret.txt"), "secret\n").unwrap();
        // Following this link would copy data from outside the skill.
        symlink(&outside, source.join("escape")).unwrap();

        let target = dir.join("copied");
        let warnings = copy_skill_dir(&source, &target).unwrap();

        // The skill still installs; the escaping link is skipped and reported instead of
        // failing the whole copy (HEAD followed it, so failing was a compatibility break).
        assert_eq!(warnings.len(), 1, "{warnings:?}");
        assert_eq!(warnings[0]["code"], "skill_symlink_outside_skipped");
        assert_eq!(warnings[0]["severity"], "warning");
        assert!(
            warnings[0]["path"].as_str().unwrap().ends_with("escape"),
            "{:?}",
            warnings[0]
        );
        assert!(
            !target.join("escape").exists(),
            "an escaping link must not be followed"
        );
        assert_eq!(
            fs::read_to_string(target.join(SKILL_FILE)).unwrap(),
            "skill\n"
        );
        assert_eq!(
            fs::read_to_string(target.join("notes.md")).unwrap(),
            "notes\n"
        );
        assert!(
            outside.join("secret.txt").is_file(),
            "outside data untouched"
        );
        fs::remove_dir_all(dir).ok();
    }

    #[cfg(unix)]
    #[test]
    fn copy_skill_dir_skips_a_dangling_symlink() {
        use std::os::unix::fs::symlink;

        let dir = temp_dir("copy-dangling-link");
        let source = dir.join("skill");
        fs::create_dir_all(&source).unwrap();
        fs::write(source.join(SKILL_FILE), "skill\n").unwrap();
        symlink("missing.txt", source.join("broken.txt")).unwrap();

        let target = dir.join("copied");
        let warnings = copy_skill_dir(&source, &target).unwrap();
        assert_eq!(warnings.len(), 1, "{warnings:?}");
        assert_eq!(warnings[0]["code"], "skill_symlink_dangling_skipped");
        assert!(
            warnings[0]["message"]
                .as_str()
                .unwrap()
                .contains("无法解析"),
            "{:?}",
            warnings[0]
        );
        assert_eq!(
            fs::read_to_string(target.join(SKILL_FILE)).unwrap(),
            "skill\n"
        );
        fs::remove_dir_all(dir).ok();
    }

    #[cfg(unix)]
    #[test]
    fn copy_skill_dir_skips_a_symlink_cycle() {
        use std::os::unix::fs::symlink;

        let dir = temp_dir("copy-link-cycle");
        let source = dir.join("skill");
        fs::create_dir_all(&source).unwrap();
        fs::write(source.join(SKILL_FILE), "skill\n").unwrap();
        symlink(&source, source.join("loop")).unwrap();

        let target = dir.join("copied");
        let warnings = copy_skill_dir(&source, &target).unwrap();
        assert_eq!(warnings.len(), 1, "{warnings:?}");
        assert_eq!(warnings[0]["code"], "skill_symlink_cycle_skipped");
        assert!(
            warnings[0]["message"].as_str().unwrap().contains("环"),
            "{:?}",
            warnings[0]
        );
        assert!(!target.join("loop").exists());
        assert!(target.join(SKILL_FILE).is_file());
        fs::remove_dir_all(dir).ok();
    }

    /// The containment check before recursing resolves the link once. If the link is
    /// repointed between that check and the recursive call, the second resolution in
    /// `copy_skill_dir_at` must reject it rather than copy the outside tree.
    #[cfg(unix)]
    #[test]
    fn copy_skill_dir_at_rechecks_containment_after_repointing() {
        use std::os::unix::fs::symlink;

        let dir = temp_dir("copy-repoint");
        let source = dir.join("skill");
        let outside = dir.join("outside");
        fs::create_dir_all(source.join("inside")).unwrap();
        fs::create_dir_all(&outside).unwrap();
        fs::write(source.join(SKILL_FILE), "skill\n").unwrap();
        fs::write(source.join("inside/data.txt"), "inside\n").unwrap();
        fs::write(outside.join("secret.txt"), "secret\n").unwrap();

        let root = fs::canonicalize(&source).unwrap();
        let link = source.join("alias");
        symlink(source.join("inside"), &link).unwrap();
        // This is the caller's pre-recursion containment check: the target is inside.
        assert!(fs::canonicalize(&link).unwrap().starts_with(&root));
        // Repoint the link before the recursive call re-resolves it.
        fs::remove_file(&link).unwrap();
        symlink(&outside, &link).unwrap();

        let target = dir.join("copied");
        fs::create_dir_all(&target).unwrap();
        let mut ancestors = HashSet::new();
        let mut expanded_links = BTreeMap::new();
        let mut budget = CopyBudget::default();
        let mut warnings = Vec::new();
        copy_skill_dir_at(
            &link,
            &target.join("alias"),
            1,
            &root,
            &mut ancestors,
            &mut expanded_links,
            &mut budget,
            &mut warnings,
        )
        .unwrap();

        assert!(
            !target.join("alias").exists(),
            "a link repointed between checks must not be copied"
        );
        assert!(
            warnings
                .iter()
                .any(|warning| warning["code"] == "skill_symlink_outside_skipped"),
            "{warnings:?}"
        );
        assert!(outside.join("secret.txt").is_file());
        fs::remove_dir_all(dir).ok();
    }

    /// Two sibling links to the same directory, repeated at every level, used to copy the
    /// subtree 2^n times (the depth limit alone does not bound fan-out). Expanding each
    /// `(linking directory, target)` pair once and reusing the result through a relative
    /// link must keep the copy linear without dropping the second alias name.
    #[cfg(unix)]
    #[test]
    fn copy_skill_dir_does_not_multiply_sibling_links() {
        use std::os::unix::fs::symlink;

        const LEVELS: usize = 10;

        let dir = temp_dir("copy-fanout");
        let source = dir.join("skill");
        fs::create_dir_all(source.join("nodes")).unwrap();
        fs::write(source.join(SKILL_FILE), "skill\n").unwrap();
        for level in 0..=LEVELS {
            let node = if level == 0 {
                source.join("nodes/d0")
            } else {
                source.join(format!("nodes/d{level}"))
            };
            fs::create_dir_all(&node).unwrap();
            fs::write(node.join("marker.txt"), "marker\n").unwrap();
            if level < LEVELS {
                let next = source.join(format!("nodes/d{}", level + 1));
                symlink(&next, node.join("a")).unwrap();
                symlink(&next, node.join("b")).unwrap();
            }
        }

        let target = dir.join("copied");
        let warnings = copy_skill_dir(&source, &target).unwrap();

        let mut markers = 0;
        let mut stack = vec![target.clone()];
        while let Some(path) = stack.pop() {
            for entry in fs::read_dir(&path).unwrap() {
                let entry = entry.unwrap();
                let file_type = entry.file_type().unwrap();
                if file_type.is_dir() {
                    stack.push(entry.path());
                } else if entry.file_name().to_string_lossy() == "marker.txt" {
                    markers += 1;
                }
            }
        }
        // Without de-duplication the deepest level alone is copied 2^(LEVELS+1)-1 (2047)
        // times; expanding each pair once leaves the directly walked copies plus one
        // expansion per level.
        assert!(
            markers <= 3 * (LEVELS + 1),
            "sibling links multiplied the copy: {markers} marker copies"
        );
        // Both sibling names still resolve to the subtree: one is the materialized copy,
        // the other a relative link to it. Nothing is silently dropped.
        for alias in ["a", "b"] {
            let path = target.join("nodes/d0").join(alias);
            assert_eq!(
                fs::read_to_string(path.join("marker.txt")).unwrap(),
                "marker\n",
                "sibling alias {alias} must keep its name"
            );
        }
        let link_aliases = ["a", "b"]
            .iter()
            .filter(|alias| {
                fs::symlink_metadata(target.join("nodes/d0").join(alias))
                    .unwrap()
                    .file_type()
                    .is_symlink()
            })
            .count();
        assert_eq!(
            link_aliases, 1,
            "one sibling alias must reuse the materialized directory: {warnings:?}"
        );
        assert!(
            warnings.is_empty(),
            "duplicate aliases are reused, not warned about: {warnings:?}"
        );
        fs::remove_dir_all(dir).ok();
    }

    /// Two different parents linking to the same internal directory are both legitimate
    /// aliases: de-duplication must not let `read_dir` order decide which name survives.
    #[cfg(unix)]
    #[test]
    fn copy_skill_dir_materializes_aliases_from_different_parents() {
        use std::os::unix::fs::symlink;

        let dir = temp_dir("copy-alias-parents");
        let source = dir.join("skill");
        fs::create_dir_all(source.join("common")).unwrap();
        fs::create_dir_all(source.join("a")).unwrap();
        fs::create_dir_all(source.join("b")).unwrap();
        fs::write(source.join(SKILL_FILE), "skill\n").unwrap();
        fs::write(source.join("common/guide.md"), "guide\n").unwrap();
        symlink("../common", source.join("a/shared")).unwrap();
        symlink("../common", source.join("b/shared")).unwrap();

        let target = dir.join("copied");
        let warnings = copy_skill_dir(&source, &target).unwrap();

        for parent in ["a", "b"] {
            let shared = target.join(parent).join("shared");
            let metadata = fs::symlink_metadata(&shared).unwrap();
            assert!(
                metadata.file_type().is_dir(),
                "{parent}/shared must be a real directory, warnings: {warnings:?}"
            );
            assert_eq!(
                fs::read_to_string(shared.join("guide.md")).unwrap(),
                "guide\n"
            );
        }
        fs::remove_dir_all(dir).ok();
    }

    /// Two aliases in the same directory still both keep their names; the second reuses
    /// the first through a relative link instead of being skipped or copied again.
    #[cfg(unix)]
    #[test]
    fn copy_skill_dir_reuses_a_same_parent_alias_by_link() {
        use std::os::unix::fs::symlink;

        let dir = temp_dir("copy-alias-same-parent");
        let source = dir.join("skill");
        fs::create_dir_all(source.join("references")).unwrap();
        fs::write(source.join(SKILL_FILE), "skill\n").unwrap();
        fs::write(source.join("references/guide.md"), "guide\n").unwrap();
        symlink("references", source.join("docs")).unwrap();
        symlink("references", source.join("guide")).unwrap();

        let target = dir.join("copied");
        let warnings = copy_skill_dir(&source, &target).unwrap();

        for alias in ["docs", "guide"] {
            assert_eq!(
                fs::read_to_string(target.join(alias).join("guide.md")).unwrap(),
                "guide\n",
                "{alias} must keep its name"
            );
        }
        let aliases = ["docs", "guide"]
            .iter()
            .filter(|alias| {
                fs::symlink_metadata(target.join(alias))
                    .unwrap()
                    .file_type()
                    .is_symlink()
            })
            .count();
        assert_eq!(aliases, 1, "one alias should reuse the other: {warnings:?}");
        fs::remove_dir_all(dir).ok();
    }

    /// The containment check and the copy must not be separated by a path lookup: after the
    /// check, the source or an ancestor can be repointed at an outside file. The verified
    /// open must reject both instead of reading the outside data.
    #[cfg(unix)]
    #[test]
    fn copy_source_open_rejects_paths_repointed_after_the_check() {
        use std::os::unix::fs::symlink;

        let dir = temp_dir("copy-source-swap");
        let inside = dir.join("inside");
        let outside = dir.join("outside");
        fs::create_dir_all(&inside).unwrap();
        fs::create_dir_all(&outside).unwrap();
        fs::write(inside.join("data.txt"), "inside\n").unwrap();
        fs::write(outside.join("data.txt"), "secret\n").unwrap();
        let expected = fs::symlink_metadata(inside.join("data.txt")).unwrap();

        // Final component swapped for a symlink to the outside file.
        let file = inside.join("data.txt");
        fs::remove_file(&file).unwrap();
        symlink(outside.join("data.txt"), &file).unwrap();
        assert!(
            open_verified_regular(&file, &expected).is_none(),
            "a final-component symlink must be rejected"
        );

        // Whole ancestor directory swapped for a symlink to the outside tree. The final
        // component is a regular file again, so only the dev/ino comparison catches it.
        fs::remove_file(&file).unwrap();
        fs::write(inside.join("data.txt"), "inside\n").unwrap();
        let expected = fs::symlink_metadata(inside.join("data.txt")).unwrap();
        fs::rename(&inside, dir.join("inside-real")).unwrap();
        symlink(&outside, &inside).unwrap();
        assert!(
            open_verified_regular(&inside.join("data.txt"), &expected).is_none(),
            "an ancestor symlink must be rejected by the device/inode check"
        );

        fs::remove_dir_all(dir).ok();
    }

    /// A source swapped for a FIFO between the stat and the copy must not block the
    /// synchronous RPC: `open(O_RDONLY)` would wait forever for a writer without
    /// `O_NONBLOCK`, and the regular-file check must reject it afterwards.
    #[cfg(unix)]
    #[test]
    fn copy_source_open_does_not_block_on_a_fifo() {
        let dir = temp_dir("copy-fifo");
        let path = dir.join("source.bin");
        fs::write(&path, "regular\n").unwrap();
        let expected = fs::symlink_metadata(&path).unwrap();
        fs::remove_file(&path).unwrap();
        use std::os::unix::ffi::OsStrExt;
        let c_path = std::ffi::CString::new(path.as_os_str().as_bytes()).unwrap();
        let rc = unsafe { libc::mkfifo(c_path.as_ptr(), 0o600) };
        assert_eq!(rc, 0, "mkfifo: {}", std::io::Error::last_os_error());

        assert!(
            open_verified_regular(&path, &expected).is_none(),
            "a FIFO must be rejected without blocking"
        );
        fs::remove_dir_all(dir).ok();
    }

    /// Copying must ignore the same build trees discovery ignores, so a `node_modules`
    /// larger than the copy budget can no longer turn an installable skill into a hard
    /// failure.
    #[test]
    fn copy_skill_dir_excludes_build_trees_from_the_copy() {
        let dir = temp_dir("copy-excluded");
        let source = dir.join("skill");
        for relative in ["node_modules/pkg", ".git/objects", "target/debug", "dist"] {
            fs::create_dir_all(source.join(relative)).unwrap();
        }
        fs::write(source.join(SKILL_FILE), "skill\n").unwrap();
        fs::write(source.join("node_modules/pkg/index.js"), "x").unwrap();
        fs::write(source.join(".git/objects/blob"), "x").unwrap();
        fs::write(source.join("target/debug/bin"), "x").unwrap();
        fs::write(source.join("dist/bundle.js"), "x").unwrap();
        // A sparse file larger than the byte budget inside an excluded tree: copying it
        // would abort the whole copy, so skipping the tree keeps the skill installable.
        #[cfg(unix)]
        {
            let huge = fs::File::create(source.join("node_modules/huge.bin")).unwrap();
            huge.set_len(MAX_COPY_BYTES + 1).unwrap();
        }

        let target = dir.join("copied");
        copy_skill_dir(&source, &target).unwrap();

        assert!(target.join(SKILL_FILE).is_file());
        for excluded in ["node_modules", ".git", "target", "dist"] {
            assert!(
                !target.join(excluded).exists(),
                "{excluded} must not be copied"
            );
        }
        fs::remove_dir_all(dir).ok();
    }

    /// A skill nested past `MAX_COPY_DEPTH` must install with a warning instead of failing
    /// the whole copy and deleting the target.
    #[test]
    fn copy_skill_dir_skips_too_deep_directories_with_a_warning() {
        let dir = temp_dir("copy-too-deep");
        let source = dir.join("skill");
        fs::create_dir_all(&source).unwrap();
        fs::write(source.join(SKILL_FILE), "skill\n").unwrap();
        let mut deep = source.clone();
        for _ in 0..=MAX_COPY_DEPTH + 1 {
            deep.push("n");
            fs::create_dir_all(&deep).unwrap();
        }

        let target = dir.join("copied");
        let warnings = copy_skill_dir(&source, &target).unwrap();
        assert!(target.join(SKILL_FILE).is_file());
        assert!(
            warnings
                .iter()
                .any(|warning| warning["code"] == "skill_copy_skipped"
                    && warning["message"]
                        .as_str()
                        .unwrap()
                        .contains("层级超过上限")),
            "{warnings:?}"
        );
        fs::remove_dir_all(dir).ok();
    }

    /// FIFOs/sockets/devices cannot be copied safely, but they must not disappear silently.
    #[cfg(unix)]
    #[test]
    fn copy_skill_dir_warns_about_non_regular_files() {
        use std::os::unix::net::UnixListener;

        let dir = temp_dir("copy-special-file");
        let source = dir.join("skill");
        fs::create_dir_all(&source).unwrap();
        fs::write(source.join(SKILL_FILE), "skill\n").unwrap();
        let listener = UnixListener::bind(source.join("sock")).unwrap();

        let target = dir.join("copied");
        let warnings = copy_skill_dir(&source, &target).unwrap();
        assert!(
            warnings
                .iter()
                .any(|warning| warning["code"] == "skill_special_file_skipped"),
            "{warnings:?}"
        );
        assert!(!target.join("sock").exists());

        drop(listener);
        fs::remove_dir_all(dir).ok();
    }

    /// End-to-end: one out-of-tree link must not make `copyToCommon` reject the skill, and
    /// the skipped link must be visible in the result rather than silently dropped.
    #[cfg(unix)]
    #[test]
    fn copy_to_common_reports_skipped_symlinks() {
        use std::os::unix::fs::symlink;

        let home = temp_dir("copy-skip-home");
        let workspace = temp_dir("copy-skip-ws");
        let outside = temp_dir("copy-skip-outside");
        let skill_dir = workspace.join(".agents/skills/linked");
        fs::create_dir_all(&skill_dir).unwrap();
        fs::write(
            skill_dir.join(SKILL_FILE),
            "---\nname: linked\ndescription: d\n---\nbody\n",
        )
        .unwrap();
        fs::write(skill_dir.join("notes.md"), "notes\n").unwrap();
        fs::write(outside.join("secret.txt"), "secret\n").unwrap();
        symlink(&outside, skill_dir.join("shared")).unwrap();

        let listed = dispatch(
            &home,
            "",
            "list",
            &json!({"workspacePath": workspace.to_string_lossy()}),
        )
        .unwrap();
        let skill_id = listed["skills"]
            .as_array()
            .unwrap()
            .iter()
            .find(|skill| skill["name"] == "linked")
            .and_then(|skill| skill["id"].as_str())
            .unwrap()
            .to_string();

        let copied = dispatch(
            &home,
            "",
            "copyToCommon",
            &json!({"workspacePath": workspace.to_string_lossy(), "skillId": skill_id}),
        )
        .unwrap();
        let new_path = PathBuf::from(copied["newPath"].as_str().unwrap());
        assert!(new_path.is_file(), "SKILL.md must be copied");
        let new_dir = new_path.parent().unwrap();
        assert!(new_dir.join("notes.md").is_file());
        assert!(
            !new_dir.join("shared").exists(),
            "the escaping link must not be followed"
        );

        let diagnostics = copied["diagnostics"].as_array().unwrap();
        assert_eq!(diagnostics.len(), 1, "{diagnostics:?}");
        assert_eq!(diagnostics[0]["code"], "skill_symlink_outside_skipped");
        assert_eq!(diagnostics[0]["severity"], "warning");
        assert!(
            diagnostics[0]["path"].as_str().unwrap().ends_with("shared"),
            "{diagnostics:?}"
        );
        assert!(
            outside.join("secret.txt").is_file(),
            "outside data untouched"
        );

        fs::remove_dir_all(home).ok();
        fs::remove_dir_all(workspace).ok();
        fs::remove_dir_all(outside).ok();
    }

    /// A per-file stow link for `SKILL.md` is the one skipped link that stays fatal: copying
    /// it would materialize an arbitrary outside file, and without it the skill is unusable.
    /// The error must name the link instead of looking like an empty directory.
    #[cfg(unix)]
    #[test]
    fn copy_skill_dir_refuses_a_skill_md_that_escapes() {
        use std::os::unix::fs::symlink;

        let dir = temp_dir("copy-escape-skill-md");
        let source = dir.join("skill");
        let outside = dir.join("dotfiles");
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&outside).unwrap();
        fs::write(
            outside.join("SKILL.md"),
            "---\nname: linked\ndescription: d\n---\nbody\n",
        )
        .unwrap();
        symlink(outside.join("SKILL.md"), source.join(SKILL_FILE)).unwrap();

        let target = dir.join("copied");
        let error = copy_skill_dir(&source, &target).unwrap_err();
        assert!(error.contains("符号链接"), "{error}");
        assert!(
            !target.exists(),
            "a failed copy must not leave a partial target behind"
        );
        assert!(outside.join("SKILL.md").is_file(), "outside data untouched");
        fs::remove_dir_all(dir).ok();
    }

    #[cfg(unix)]
    #[test]
    fn copy_skill_dir_copies_a_symlinked_skill_md() {
        use std::os::unix::fs::symlink;

        let dir = temp_dir("copy-linked-skill-md");
        let source = dir.join("skill");
        fs::create_dir_all(&source).unwrap();
        fs::write(
            source.join("real.md"),
            "---\nname: linked\ndescription: d\n---\nbody\n",
        )
        .unwrap();
        // `SKILL.md` itself is a link to a sibling file: the old code returned Ok while the
        // copy had no SKILL.md at all.
        symlink("real.md", source.join(SKILL_FILE)).unwrap();

        let target = dir.join("copied");
        copy_skill_dir(&source, &target).unwrap();

        let copied = fs::symlink_metadata(target.join(SKILL_FILE)).unwrap();
        assert!(
            copied.file_type().is_file(),
            "SKILL.md must be materialized"
        );
        assert_eq!(
            fs::read_to_string(target.join(SKILL_FILE)).unwrap(),
            "---\nname: linked\ndescription: d\n---\nbody\n"
        );
        fs::remove_dir_all(dir).ok();
    }

    #[cfg(unix)]
    #[test]
    fn copy_to_common_materializes_a_symlinked_skill_md() {
        use std::os::unix::fs::symlink;

        let home = temp_dir("copy-linked-home");
        let workspace = temp_dir("copy-linked-ws");
        let skill_dir = workspace.join(".agents/skills/linked");
        fs::create_dir_all(&skill_dir).unwrap();
        fs::write(
            skill_dir.join("real.md"),
            "---\nname: linked\ndescription: d\n---\nbody\n",
        )
        .unwrap();
        symlink("real.md", skill_dir.join(SKILL_FILE)).unwrap();

        let listed = dispatch(
            &home,
            "",
            "list",
            &json!({"workspacePath": workspace.to_string_lossy()}),
        )
        .unwrap();
        let skill_id = listed["skills"]
            .as_array()
            .unwrap()
            .iter()
            .find(|skill| skill["name"] == "linked")
            .and_then(|skill| skill["id"].as_str())
            .unwrap()
            .to_string();

        // The old code returned success here while the copy had no SKILL.md at all.
        let copied = dispatch(
            &home,
            "",
            "copyToCommon",
            &json!({"workspacePath": workspace.to_string_lossy(), "skillId": skill_id}),
        )
        .unwrap();
        let new_path = PathBuf::from(copied["newPath"].as_str().unwrap());
        let metadata = fs::symlink_metadata(&new_path).unwrap();
        assert!(
            metadata.file_type().is_file(),
            "copyToCommon must not report success without a real SKILL.md"
        );
        assert_eq!(
            fs::read_to_string(&new_path).unwrap(),
            "---\nname: linked\ndescription: d\n---\nbody\n"
        );

        fs::remove_dir_all(home).ok();
        fs::remove_dir_all(workspace).ok();
    }

    #[test]
    fn copy_skill_dir_refuses_to_touch_an_existing_target() {
        let dir = temp_dir("copy-existing-target");
        let source = dir.join("skill");
        let target = dir.join("copied");
        fs::create_dir_all(&source).unwrap();
        fs::write(source.join(SKILL_FILE), "skill\n").unwrap();
        fs::create_dir_all(&target).unwrap();
        fs::write(target.join("keep.txt"), "keep\n").unwrap();

        let error = copy_skill_dir(&source, &target).unwrap_err();
        assert!(error.contains("已存在"), "{error}");
        assert_eq!(
            fs::read_to_string(target.join("keep.txt")).unwrap(),
            "keep\n",
            "a copy must never delete a directory it did not create"
        );
        fs::remove_dir_all(dir).ok();
    }

    #[cfg(unix)]
    #[test]
    fn copy_skill_dir_leaves_a_dangling_target_link_alone() {
        use std::os::unix::fs::symlink;

        let dir = temp_dir("copy-dangling-target");
        let source = dir.join("skill");
        fs::create_dir_all(&source).unwrap();
        fs::write(source.join(SKILL_FILE), "skill\n").unwrap();
        let missing = dir.join("missing");
        let target = dir.join("copied");
        symlink(&missing, &target).unwrap();

        // `Path::exists()` is false for a dangling link, so the old cleanup deleted it.
        let error = copy_skill_dir(&source, &target).unwrap_err();
        assert!(error.contains("已存在"), "{error}");
        let link = fs::symlink_metadata(&target).expect("dangling link must survive");
        assert!(link.file_type().is_symlink());
        assert_eq!(fs::read_link(&target).unwrap(), missing);
        fs::remove_dir_all(dir).ok();
    }

    #[test]
    fn copy_skill_dir_cleans_up_target_on_failure() {
        let dir = temp_dir("copy-depth");
        let source = dir.join("skill");
        let target = dir.join("copied");
        let mut nested = source.clone();
        fs::create_dir_all(&nested).unwrap();
        for _ in 0..=MAX_COPY_DEPTH {
            nested = nested.join("nested");
            fs::create_dir_all(&nested).unwrap();
        }
        fs::write(nested.join(SKILL_FILE), "x").unwrap();

        // Depth overflow is now a warning-and-skip rather than a hard error, so this copy gets
        // as far as the post-copy validation, which refuses a skill without a SKILL.md and
        // cleans the partial target up.
        let error = copy_skill_dir(&source, &target).unwrap_err();
        assert!(error.contains("SKILL.md"), "{error}");
        assert!(
            !target.exists(),
            "a failed copy must not leave a partial target behind"
        );
        fs::remove_dir_all(dir).ok();
    }

    #[cfg(unix)]
    #[test]
    fn config_write_keeps_secrets_private() {
        use std::os::unix::fs::PermissionsExt;

        let home = temp_dir("config-mode");
        let config = home.join(".zcode/cli/config.json");
        fs::create_dir_all(config.parent().unwrap()).unwrap();
        fs::write(&config, r#"{"mcp":{"servers":{}}}"#).unwrap();

        write_enabled_override(&home, "/ws/.zcode/skills/alpha/SKILL.md", false).unwrap();

        let mode = fs::metadata(&config).unwrap().permissions().mode() & 0o777;
        assert_eq!(mode, 0o600, "config may hold MCP env secrets");
        let written = fs::read_to_string(&config).unwrap();
        assert!(written.contains("skills"), "{written}");
        assert!(written.contains("mcp"), "{written}");
        fs::remove_dir_all(home).ok();
    }

    #[test]
    fn config_temp_paths_are_unique_within_a_process() {
        let dir = temp_dir("config-temp-name");
        let config = dir.join("config.json");
        let first = config_temp_path(&config);
        let second = config_temp_path(&config);
        assert_ne!(
            first, second,
            "concurrent writers must not share a temp path"
        );
        assert_eq!(first.parent(), config.parent());
        fs::remove_dir_all(dir).ok();
    }

    #[test]
    fn concurrent_enabled_overrides_do_not_delete_each_others_temp_files() {
        let home = temp_dir("config-concurrent");
        let mut handles = Vec::new();
        for index in 0..8 {
            let home = home.clone();
            handles.push(std::thread::spawn(move || {
                let skill = format!("/ws/.zcode/skills/skill-{index}/SKILL.md");
                write_enabled_override(&home, &skill, false)
            }));
        }
        for handle in handles {
            handle.join().unwrap().unwrap();
        }
        let config = home.join(".zcode/cli/config.json");
        let parsed: J = serde_json::from_str(&fs::read_to_string(&config).unwrap()).unwrap();
        assert!(
            parsed
                .get("skills")
                .and_then(|value| value.as_object())
                .is_some(),
            "last writer left a valid config: {parsed}"
        );
        let leftovers: Vec<_> = fs::read_dir(config.parent().unwrap())
            .unwrap()
            .flatten()
            .filter(|entry| {
                entry
                    .file_name()
                    .to_string_lossy()
                    .starts_with(".config.json.tmp-")
            })
            .collect();
        assert!(
            leftovers.is_empty(),
            "temporary config files were left behind"
        );
        fs::remove_dir_all(home).ok();
    }

    #[test]
    fn save_read_update_and_delete_round_trip() {
        let home = temp_dir("save-home");
        let workspace = temp_dir("save-ws");
        let saved = dispatch(
            &home,
            workspace.to_str().unwrap(),
            "save",
            &json!({
                "name": "weekly-report",
                "description": "写周报",
                "body": "# Steps\n\n1. gather\n",
                "scope": "workspace",
            }),
        )
        .unwrap();
        let skill = &saved["skill"];
        assert_eq!(skill["name"], "weekly-report");
        assert_eq!(skill["scope"], "workspace");
        let id = skill["id"].as_str().unwrap().to_string();
        let path = PathBuf::from(skill["path"].as_str().unwrap());
        assert!(path.starts_with(workspace.join(".zcode/skills")));
        assert!(path.ends_with("SKILL.md"));

        let read = dispatch(
            &home,
            workspace.to_str().unwrap(),
            "read",
            &json!({"skillId": id}),
        )
        .unwrap();
        assert_eq!(read["readOnly"], false);
        assert!(read["content"].as_str().unwrap().contains("写周报"));
        assert!(read["content"].as_str().unwrap().contains("# Steps"));

        dispatch(
            &home,
            workspace.to_str().unwrap(),
            "setEnabled",
            &json!({"skillId": id, "enabled": false}),
        )
        .unwrap();
        let listed = dispatch(&home, workspace.to_str().unwrap(), "list", &json!({})).unwrap();
        let entry = listed["skills"]
            .as_array()
            .unwrap()
            .iter()
            .find(|entry| entry["name"] == "weekly-report")
            .unwrap();
        assert_eq!(entry["enabled"], false);

        let updated = dispatch(
            &home,
            workspace.to_str().unwrap(),
            "save",
            &json!({"skillId": id, "name": "weekly-report", "description": "新的描述", "body": "updated"}),
        )
        .unwrap();
        assert_eq!(updated["skill"]["description"], "新的描述");

        dispatch(
            &home,
            workspace.to_str().unwrap(),
            "deleteSkill",
            &json!({"skillId": id}),
        )
        .unwrap();
        assert!(!path.exists());

        fs::remove_dir_all(home).ok();
        fs::remove_dir_all(workspace).ok();
    }

    #[test]
    fn save_rejects_traversal_names_and_outside_updates() {
        let home = temp_dir("save-guard-home");
        let workspace = temp_dir("save-guard-ws");
        for name in ["../escape", "Bad Name", "-lead"] {
            let err = dispatch(
                &home,
                workspace.to_str().unwrap(),
                "save",
                &json!({"name": name, "body": "x"}),
            )
            .unwrap_err();
            assert!(err.contains("lowercase"), "{name}: {err}");
        }

        // A skill discovered outside the managed roots must not be writable through `save`.
        let outside = temp_dir("outside-skill");
        write_skill(
            &outside,
            "external",
            "---\nname: external\ndescription: outside\n---\nbody\n",
        );
        // The workspace-root walker never sees `outside`, so point the id at a crafted entry
        // through a `.agents` symlink that resolves out of the workspace.
        #[cfg(unix)]
        {
            let link = workspace.join(".agents/skills");
            fs::create_dir_all(link.parent().unwrap()).unwrap();
            std::os::unix::fs::symlink(&outside, &link).unwrap();
            let listed = dispatch(&home, workspace.to_str().unwrap(), "list", &json!({})).unwrap();
            let entry = listed["skills"]
                .as_array()
                .unwrap()
                .iter()
                .find(|entry| entry["name"] == "external")
                .unwrap();
            let id = entry["id"].as_str().unwrap().to_string();
            let err = dispatch(
                &home,
                workspace.to_str().unwrap(),
                "save",
                &json!({"skillId": id, "name": "external", "body": "hijack"}),
            )
            .unwrap_err();
            assert!(err.contains("不可修改"), "{err}");
        }

        fs::remove_dir_all(home).ok();
        fs::remove_dir_all(workspace).ok();
        fs::remove_dir_all(outside).ok();
    }
}

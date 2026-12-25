//! Host-side subagent profiles, ported from the official `subagentsService`.
//!
//! Profiles live in `<storage>/agents/*.md` (user) and `<workspace>/.zcode/agents/*.md`
//! (workspace). The CLI reads the same files, so creating one here makes it usable by the
//! agent immediately. Enable/disable state and built-in model overrides are stored in
//! `<storage>/v2/agents-state.json`.
//!
//! Not ported: plugin-provided profiles (plugin discovery lives in the desktop host) — the
//! settings page simply shows no plugin agents.

use serde_json::{json, Map, Value as J};
use std::collections::BTreeSet;
use std::fs;
use std::path::{Path, PathBuf};

const BUILTIN_NAMES: [&str; 2] = ["general-purpose", "Explore"];
const COLORS: [&str; 8] = [
    "red", "blue", "green", "yellow", "purple", "orange", "pink", "cyan",
];
const PERMISSION_MODES: [&str; 6] = [
    "acceptEdits",
    "auto",
    "bypassPermissions",
    "default",
    "dontAsk",
    "plan",
];

fn storage_root(home: &Path) -> PathBuf {
    let fallback = home.join(".zcode");
    let Ok(raw) = fs::read_to_string(home.join(".zcode/cli/config.json")) else {
        return fallback;
    };
    let Ok(config) = serde_json::from_str::<J>(&raw) else {
        return fallback;
    };
    let Some(dir) = config
        .get("storage")
        .and_then(|v| v.get("dir"))
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|v| !v.is_empty())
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

fn user_agents_dir(home: &Path) -> PathBuf {
    storage_root(home).join("agents")
}

fn workspace_agents_dir(workspace: &str) -> PathBuf {
    Path::new(workspace).join(".zcode/agents")
}

fn state_path(home: &Path) -> PathBuf {
    storage_root(home).join("v2/agents-state.json")
}

fn read_state(home: &Path) -> J {
    let mut state = fs::read_to_string(state_path(home))
        .ok()
        .and_then(|raw| serde_json::from_str::<J>(&raw).ok())
        .filter(J::is_object)
        .unwrap_or_else(|| json!({}));
    let map = state.as_object_mut().expect("object checked above");
    map.entry("builtInModelSelectionOverrides")
        .or_insert_with(|| json!({}));
    map.entry("pluginAgentModelSelectionOverrides")
        .or_insert_with(|| json!({}));
    map.entry("disabledAgentIds").or_insert_with(|| json!([]));
    state
}

fn write_state(home: &Path, state: &J) -> Result<(), String> {
    let path = state_path(home);
    let parent = path
        .parent()
        .ok_or_else(|| format!("invalid state path {}", path.display()))?;
    fs::create_dir_all(parent).map_err(|e| format!("create {}: {e}", parent.display()))?;
    let body = serde_json::to_string_pretty(state).map_err(|e| e.to_string())?;
    let tmp = path.with_extension("json.tmp");
    fs::write(&tmp, body).map_err(|e| format!("write {}: {e}", tmp.display()))?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let _ = fs::set_permissions(&tmp, fs::Permissions::from_mode(0o600));
    }
    fs::rename(&tmp, &path).map_err(|e| format!("replace {}: {e}", path.display()))
}

fn disabled_ids(state: &J) -> BTreeSet<String> {
    state
        .get("disabledAgentIds")
        .and_then(|v| v.as_array())
        .map(|items| {
            items
                .iter()
                .filter_map(|v| v.as_str())
                .map(str::trim)
                .filter(|v| !v.is_empty())
                .map(String::from)
                .collect()
        })
        .unwrap_or_default()
}

fn set_disabled_ids(state: &mut J, ids: &BTreeSet<String>) {
    if let Some(map) = state.as_object_mut() {
        map.insert(
            "disabledAgentIds".into(),
            json!(ids.iter().collect::<Vec<_>>()),
        );
    }
}

fn agent_id(name: &str, scope: &str) -> String {
    let source = if scope == "built-in" {
        "built-in"
    } else {
        "user"
    };
    format!("{source}:{scope}:{}", name.trim().to_lowercase())
}

fn builtin_agents(overrides: &J) -> Vec<J> {
    let models = overrides.as_object();
    let mut agents = Vec::new();
    for (name, description, color, tools, inject) in [
        (
            "general-purpose",
            "General-purpose agent for researching complex questions, searching for code, and executing multi-step tasks.",
            "blue",
            vec!["*"],
            true,
        ),
        (
            "Explore",
            "Read-only search agent for broad fan-out searches.",
            "cyan",
            vec!["Bash", "Glob", "Grep", "Read", "WebFetch", "WebSearch", "TodoWrite"],
            false,
        ),
    ] {
        let mut agent = json!({
            "id": agent_id(name, "built-in"),
            "name": name,
            "description": description,
            "color": color,
            "injectAgentsMd": inject,
            "systemPrompt": "",
            "tools": tools,
            "path": format!("built-in:{name}"),
            "scope": "built-in",
            "source": "built-in",
            "enabled": true,
            "readOnly": true,
        });
        if let Some(selection) = models.and_then(|m| m.get(name)).cloned() {
            agent["modelSelection"] = selection.clone();
            agent["modelSelectionOverride"] = selection;
        }
        agents.push(agent);
    }
    agents
}

fn scalar_string(value: Option<&J>) -> Option<String> {
    value
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|v| !v.is_empty())
        .map(String::from)
}

fn enum_value(value: Option<&J>, allowed: &[&str]) -> Option<String> {
    scalar_string(value).filter(|v| allowed.contains(&v.as_str()))
}

fn optional_bool(value: Option<&J>) -> Option<bool> {
    match value {
        Some(J::Bool(v)) => Some(*v),
        Some(J::String(v)) => match v.to_lowercase().as_str() {
            "true" => Some(true),
            "false" => Some(false),
            _ => None,
        },
        _ => None,
    }
}

fn positive_integer(value: Option<&J>) -> Option<u64> {
    match value {
        Some(J::Number(n)) => n.as_u64().filter(|v| *v > 0),
        Some(J::String(s)) => s.parse::<u64>().ok().filter(|v| *v > 0),
        _ => None,
    }
}

fn string_list(value: Option<&J>) -> Option<Vec<String>> {
    match value {
        Some(J::Array(items)) => {
            let out: Vec<String> = items
                .iter()
                .filter_map(|v| v.as_str())
                .map(str::trim)
                .filter(|v| !v.is_empty())
                .map(String::from)
                .collect();
            (!out.is_empty()).then_some(out)
        }
        Some(J::String(raw)) => {
            let out: Vec<String> = raw
                .split([' ', ',', '\n', '\t'])
                .map(str::trim)
                .filter(|v| !v.is_empty())
                .map(String::from)
                .collect();
            (!out.is_empty()).then_some(out)
        }
        _ => None,
    }
}

fn tool_list(value: Option<&J>) -> Option<Vec<String>> {
    match value {
        Some(J::Array(_)) => string_list(value),
        Some(J::String(raw)) => {
            let mut out = Vec::new();
            let mut current = String::new();
            let mut depth = 0i32;
            for ch in raw.chars() {
                match ch {
                    '(' => {
                        depth += 1;
                        current.push(ch);
                    }
                    ')' => {
                        depth -= 1;
                        current.push(ch);
                    }
                    ',' if depth == 0 => {
                        let item = current.trim();
                        if !item.is_empty() {
                            out.push(item.to_string());
                        }
                        current.clear();
                    }
                    _ => current.push(ch),
                }
            }
            let item = current.trim();
            if !item.is_empty() {
                out.push(item.to_string());
            }
            (!out.is_empty()).then_some(out)
        }
        _ => None,
    }
}

/// `model: provider/model` or the percent-encoded `custom:` form used by the official UI.
fn parse_model_selection(frontmatter: &Map<String, J>) -> Option<J> {
    let raw = frontmatter.get("model").and_then(|v| v.as_str())?.trim();
    if raw.is_empty() || matches!(raw, "inherit" | "main" | "sonnet" | "opus" | "haiku") {
        return None;
    }
    let (provider, model) = if let Some(body) = raw.strip_prefix("custom:") {
        let (provider, model) = body.split_once(':')?;
        (percent_decode(provider)?, percent_decode(model)?)
    } else {
        let (provider, model) = raw.split_once('/')?;
        (provider.to_string(), model.to_string())
    };
    if provider.trim().is_empty() || model.trim().is_empty() {
        return None;
    }
    let mut selection = json!({"providerId": provider.trim(), "modelId": model.trim()});
    if let Some(level) = scalar_string(frontmatter.get("thoughtLevel")) {
        selection["options"] = json!({"reasoningLevel": level});
    }
    Some(selection)
}

fn percent_decode(raw: &str) -> Option<String> {
    let bytes = raw.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%' && i + 2 < bytes.len() {
            let hex = std::str::from_utf8(&bytes[i + 1..i + 3]).ok()?;
            out.push(u8::from_str_radix(hex, 16).ok()?);
            i += 3;
        } else {
            out.push(bytes[i]);
            i += 1;
        }
    }
    String::from_utf8(out).ok()
}

fn percent_encode(raw: &str) -> String {
    let mut out = String::new();
    for byte in raw.as_bytes() {
        match byte {
            b'A'..=b'Z' | b'a'..=b'z' | b'0'..=b'9' | b'-' | b'_' | b'.' | b'~' => {
                out.push(*byte as char)
            }
            _ => out.push_str(&format!("%{byte:02X}")),
        }
    }
    out
}

fn format_model(selection: &J) -> Option<String> {
    let provider = selection.get("providerId")?.as_str()?;
    let model = selection.get("modelId")?.as_str()?;
    if provider.starts_with("custom:") || provider.contains('/') || model.contains('$') {
        Some(format!(
            "custom:{}:{}",
            percent_encode(provider),
            percent_encode(model)
        ))
    } else {
        Some(format!("{provider}/{model}"))
    }
}

fn normalize_selection(selection: &J) -> Option<J> {
    let provider = selection.get("providerId")?.as_str()?.trim();
    let model = selection.get("modelId")?.as_str()?.trim();
    if provider.is_empty() || model.is_empty() {
        return None;
    }
    let mut out = json!({"providerId": provider, "modelId": model});
    if let Some(level) = selection
        .get("options")
        .and_then(|v| v.get("reasoningLevel"))
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|v| !v.is_empty())
    {
        out["options"] = json!({"reasoningLevel": level});
    }
    Some(out)
}

fn split_frontmatter(content: &str) -> (Option<&str>, &str) {
    if !content.starts_with("---") {
        return (None, content);
    }
    let Some(rest) = content[3..].strip_prefix('\n') else {
        return (None, content);
    };
    let mut search = 0;
    while let Some(relative) = rest[search..].find("\n---") {
        let index = search + relative;
        let after = &rest[index + 4..];
        if after.is_empty() || after.starts_with('\n') {
            let body = after.strip_prefix('\n').unwrap_or(after);
            return (Some(&rest[..index]), body);
        }
        search = index + 4;
    }
    (None, content)
}

fn parse_frontmatter(frontmatter: &str) -> Map<String, J> {
    let mut values = Map::new();
    let mut pending_list: Option<String> = None;
    for raw_line in frontmatter.lines() {
        let line = raw_line.trim_end();
        if line.trim().is_empty() || line.trim_start().starts_with('#') {
            continue;
        }
        if let Some(item) = line
            .trim_start()
            .strip_prefix("- ")
            .filter(|_| pending_list.is_some())
        {
            let key = pending_list.clone().unwrap_or_default();
            let list = values.entry(key).or_insert_with(|| json!([]));
            if let Some(items) = list.as_array_mut() {
                items.push(parse_scalar(item));
            }
            continue;
        }
        pending_list = None;
        let Some((key, raw_value)) = line.split_once(':') else {
            continue;
        };
        let key = key.trim();
        if key.is_empty() || !key.chars().next().is_some_and(|c| c.is_ascii_alphabetic()) {
            continue;
        }
        let raw_value = raw_value.trim();
        if raw_value.is_empty() {
            values.insert(key.to_string(), json!([]));
            pending_list = Some(key.to_string());
        } else {
            values.insert(key.to_string(), parse_scalar(raw_value));
        }
    }
    values
}

fn parse_scalar(raw: &str) -> J {
    let value = strip_inline_comment(raw.trim());
    if value == "true" {
        return J::Bool(true);
    }
    if value == "false" {
        return J::Bool(false);
    }
    if !value.is_empty() && value.chars().all(|c| c.is_ascii_digit()) {
        if let Ok(n) = value.parse::<u64>() {
            return json!(n);
        }
    }
    if let Some(inner) = value.strip_prefix('[').and_then(|v| v.strip_suffix(']')) {
        if let Ok(parsed) = serde_json::from_str::<J>(&format!("[{inner}]")) {
            return parsed;
        }
        return json!(split_top_level(inner)
            .into_iter()
            .map(|item| unquote(strip_inline_comment(item.trim()).as_str()))
            .collect::<Vec<_>>());
    }
    if let Some(inner) = value.strip_prefix('{').and_then(|v| v.strip_suffix('}')) {
        if let Ok(parsed) = serde_json::from_str::<J>(&format!("{{{inner}}}")) {
            return parsed;
        }
    }
    json!(unquote(&value))
}

fn unquote(value: &str) -> String {
    let bytes = value.as_bytes();
    if bytes.len() >= 2
        && ((bytes[0] == b'"' && bytes[bytes.len() - 1] == b'"')
            || (bytes[0] == b'\'' && bytes[bytes.len() - 1] == b'\''))
    {
        return value[1..value.len() - 1].to_string();
    }
    value.to_string()
}

fn strip_inline_comment(value: &str) -> String {
    let mut quote: Option<char> = None;
    let mut previous = '\0';
    for (index, ch) in value.char_indices() {
        if (ch == '"' || ch == '\'') && previous != '\\' {
            quote = if quote == Some(ch) {
                None
            } else {
                quote.or(Some(ch))
            };
        }
        if quote.is_none() && ch == '#' && previous.is_whitespace() {
            return value[..index].trim_end().to_string();
        }
        previous = ch;
    }
    value.to_string()
}

fn split_top_level(value: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut current = String::new();
    let mut quote: Option<char> = None;
    let mut depth = 0i32;
    for ch in value.chars() {
        match ch {
            '"' | '\'' if quote.is_none() => {
                quote = Some(ch);
                current.push(ch);
            }
            c if quote == Some(c) => {
                quote = None;
                current.push(ch);
            }
            '[' | '(' | '{' if quote.is_none() => {
                depth += 1;
                current.push(ch);
            }
            ']' | ')' | '}' if quote.is_none() => {
                depth -= 1;
                current.push(ch);
            }
            ',' if quote.is_none() && depth == 0 => {
                out.push(std::mem::take(&mut current));
            }
            _ => current.push(ch),
        }
    }
    out.push(current);
    out
}

struct ParsedAgent {
    agent: J,
    diagnostic: Option<J>,
}

/// Parse one profile file. Mirrors `parseSubagentMarkdown`: missing name/description becomes a
/// diagnostic instead of a hard error, so one bad file never hides the rest.
fn parse_agent(content: &str, path: &Path, scope: &str) -> ParsedAgent {
    let normalized = content.replace("\r\n", "\n");
    let normalized = normalized.strip_prefix('\u{feff}').unwrap_or(&normalized);
    let (frontmatter, body) = split_frontmatter(normalized);
    let Some(frontmatter) = frontmatter else {
        return ParsedAgent {
            agent: J::Null,
            diagnostic: Some(diagnostic(
                "agent_missing_frontmatter",
                &format!(
                    "Agent Markdown must include frontmatter: {}",
                    path.display()
                ),
                path,
            )),
        };
    };
    let frontmatter = parse_frontmatter(frontmatter);
    let Some(name) = scalar_string(frontmatter.get("name")) else {
        return ParsedAgent {
            agent: J::Null,
            diagnostic: Some(diagnostic(
                "agent_missing_required_frontmatter",
                &format!("Agent frontmatter must include name: {}", path.display()),
                path,
            )),
        };
    };
    let Some(description) = scalar_string(frontmatter.get("description")) else {
        return ParsedAgent {
            agent: J::Null,
            diagnostic: Some(diagnostic(
                "agent_missing_required_frontmatter",
                &format!(
                    "Agent frontmatter must include description: {}",
                    path.display()
                ),
                path,
            )),
        };
    };
    let description = description.replace("\\n", "\n");
    let source = if scope == "built-in" {
        "built-in"
    } else {
        "user"
    };
    let mut agent = json!({
        "id": agent_id(&name, scope),
        "name": name,
        "description": description,
        "systemPrompt": body.trim(),
        "path": path.display().to_string(),
        "scope": scope,
        "source": source,
        "enabled": true,
        "readOnly": scope == "built-in",
    });
    if let Some(color) = enum_value(frontmatter.get("color"), &COLORS) {
        agent["color"] = json!(color);
    }
    if let Some(selection) = parse_model_selection(&frontmatter) {
        agent["modelSelection"] = selection;
    }
    if let Some(tools) = tool_list(frontmatter.get("tools")) {
        agent["tools"] = json!(tools);
    }
    if let Some(tools) = tool_list(frontmatter.get("disallowedTools")) {
        agent["disallowedTools"] = json!(tools);
    }
    if let Some(skills) = string_list(frontmatter.get("skills")) {
        agent["skills"] = json!(skills);
    }
    if let Some(mode) = enum_value(frontmatter.get("permissionMode"), &PERMISSION_MODES) {
        agent["permissionMode"] = json!(mode);
    }
    if let Some(turns) = positive_integer(frontmatter.get("maxTurns")) {
        agent["maxTurns"] = json!(turns);
    }
    if let Some(background) = optional_bool(frontmatter.get("background")) {
        agent["background"] = json!(background);
    }
    if let Some(inject) = optional_bool(frontmatter.get("injectAgentsMd")) {
        agent["injectAgentsMd"] = json!(inject);
    }
    if let Some(servers) = frontmatter.get("mcpServers").and_then(|v| v.as_array()) {
        agent["mcpServers"] = json!(servers);
    }
    ParsedAgent {
        agent,
        diagnostic: None,
    }
}

fn diagnostic(code: &str, message: &str, path: &Path) -> J {
    json!({"code": code, "message": message, "path": path.display().to_string()})
}

fn discover(root: &Path, scope: &str, workspace: Option<&str>, diagnostics: &mut Vec<J>) -> Vec<J> {
    let Ok(entries) = fs::read_dir(root) else {
        return Vec::new();
    };
    let mut paths: Vec<PathBuf> = entries
        .flatten()
        .map(|entry| entry.path())
        .filter(|path| {
            path.is_file()
                && path
                    .extension()
                    .and_then(|v| v.to_str())
                    .is_some_and(|ext| {
                        ext.eq_ignore_ascii_case("md") || ext.eq_ignore_ascii_case("markdown")
                    })
        })
        .collect();
    paths.sort_by(|a, b| a.file_name().cmp(&b.file_name()));
    let mut agents = Vec::new();
    for path in paths {
        let Ok(content) = fs::read_to_string(&path) else {
            diagnostics.push(diagnostic(
                "agent_read_failed",
                &format!("Failed to read agent Markdown: {}", path.display()),
                &path,
            ));
            continue;
        };
        let parsed = parse_agent(&content, &path, scope);
        if let Some(note) = parsed.diagnostic {
            diagnostics.push(note);
            continue;
        }
        let mut agent = parsed.agent;
        if scope == "workspace" {
            if let Some(workspace) = workspace {
                agent["projectPath"] = json!(workspace);
            }
        }
        agents.push(agent);
    }
    agents.sort_by(|a, b| {
        let left = a.get("name").and_then(|v| v.as_str()).unwrap_or("");
        let right = b.get("name").and_then(|v| v.as_str()).unwrap_or("");
        left.to_lowercase().cmp(&right.to_lowercase())
    });
    agents
}

fn apply_precedence(agents: Vec<J>) -> Vec<J> {
    let mut out: Vec<J> = Vec::new();
    for agent in agents {
        let name = agent.get("name").and_then(|v| v.as_str()).unwrap_or("");
        if let Some(index) = out.iter().position(|existing| {
            existing.get("name").and_then(|v| v.as_str()).unwrap_or("") == name
        }) {
            out[index] = agent;
        } else {
            out.push(agent);
        }
    }
    out
}

fn attach_enabled(agents: &mut [J], state: &J) {
    let disabled = disabled_ids(state);
    for agent in agents {
        if agent.get("scope").and_then(|v| v.as_str()) == Some("user") {
            let id = agent.get("id").and_then(|v| v.as_str()).unwrap_or("");
            agent["enabled"] = json!(!disabled.contains(id));
        }
    }
}

const OFFICIAL_MARKETPLACE: &str = "zcode-plugins-official";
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

#[derive(Default)]
struct PluginConfig {
    enabled: std::collections::BTreeMap<String, bool>,
    suppressed: Vec<String>,
}

fn read_plugin_config(home: &Path) -> PluginConfig {
    let mut config = PluginConfig::default();
    let Ok(raw) = fs::read_to_string(home.join(".zcode/cli/config.json")) else {
        return config;
    };
    let Ok(parsed) = serde_json::from_str::<J>(&raw) else {
        return config;
    };
    let Some(plugins) = parsed.get("plugins") else {
        return config;
    };
    if let Some(enabled) = plugins.get("enabledPlugins").and_then(|v| v.as_object()) {
        for (id, value) in enabled {
            if let Some(value) = value.as_bool() {
                config.enabled.insert(id.clone(), value);
            }
        }
    }
    if let Some(items) = plugins.get("suppressedBuiltins").and_then(|v| v.as_array()) {
        config.suppressed = items
            .iter()
            .filter_map(|v| v.as_str())
            .map(String::from)
            .collect();
    }
    config
}

fn cli_storage_root(home: &Path) -> PathBuf {
    let root = storage_root(home);
    if root.file_name().and_then(|v| v.to_str()) == Some("cli") {
        root
    } else {
        root.join("cli")
    }
}

fn read_manifest_name(root: &Path) -> Option<String> {
    for relative in [
        ".zcode-plugin/plugin.json",
        ".claude-plugin/plugin.json",
        ".codex-plugin/plugin.json",
    ] {
        if let Ok(raw) = fs::read_to_string(root.join(relative)) {
            if let Ok(parsed) = serde_json::from_str::<J>(&raw) {
                if let Some(name) = parsed.get("name").and_then(|v| v.as_str()) {
                    return Some(name.to_string());
                }
            }
        }
    }
    None
}

/// Installed plugin records, filtered by the CLI enable list. Official built-in plugins live in
/// the marketplace cache instead of `installed_plugins.json`, so both sources are merged.
fn enabled_plugin_records(home: &Path, config: &PluginConfig) -> Vec<J> {
    let plugins_root = cli_storage_root(home).join("plugins");
    let mut records: Vec<J> = Vec::new();
    if let Ok(raw) = fs::read_to_string(plugins_root.join("installed_plugins.json")) {
        if let Ok(parsed) = serde_json::from_str::<J>(&raw) {
            if let Some(items) = parsed.get("plugins").and_then(|v| v.as_array()) {
                records.extend(items.iter().filter_map(|item| {
                    let id = item.get("id")?.as_str()?;
                    let install_path = item.get("installPath")?.as_str()?;
                    let name = item.get("name")?.as_str()?;
                    if config.enabled.get(id) != Some(&true)
                        || (id.ends_with(&format!("@{OFFICIAL_MARKETPLACE}"))
                            && config.suppressed.iter().any(|s| s == id))
                    {
                        return None;
                    }
                    Some(json!({
                        "id": id,
                        "installPath": install_path,
                        "name": name,
                        "scope": item.get("scope").cloned().unwrap_or(json!("user")),
                        "projectPath": item.get("projectPath").cloned().unwrap_or(J::Null),
                    }))
                }));
            }
        }
    }
    let seen: Vec<String> = records
        .iter()
        .filter_map(|r| r.get("id").and_then(|v| v.as_str()).map(String::from))
        .collect();
    let cache = plugins_root.join("cache").join(OFFICIAL_MARKETPLACE);
    if let Ok(entries) = fs::read_dir(&cache) {
        for entry in entries.flatten() {
            if !entry.path().is_dir() {
                continue;
            }
            let name = entry.file_name().to_string_lossy().to_string();
            let id = format!("{name}@{OFFICIAL_MARKETPLACE}");
            if seen.contains(&id) || config.suppressed.contains(&id) {
                continue;
            }
            let enabled = config
                .enabled
                .get(&id)
                .copied()
                .unwrap_or_else(|| DEFAULT_ENABLED_OFFICIAL_PLUGINS.contains(&id.as_str()));
            if !enabled {
                continue;
            }
            let mut versions: Vec<PathBuf> = fs::read_dir(entry.path())
                .map(|items| {
                    items
                        .flatten()
                        .map(|item| item.path())
                        .filter(|path| {
                            path.is_dir()
                                && !path.file_name().and_then(|v| v.to_str()).is_some_and(|v| {
                                    v.contains(".backup")
                                        || v.contains(".seed-lock")
                                        || v.contains(".tmp-")
                                })
                        })
                        .collect()
                })
                .unwrap_or_default();
            versions.sort_by(|a, b| b.file_name().cmp(&a.file_name()));
            for version in versions {
                if read_manifest_name(&version).as_deref() == Some(name.as_str()) {
                    records.push(json!({
                        "id": id,
                        "installPath": version.display().to_string(),
                        "name": name,
                        "scope": "user",
                        "projectPath": J::Null,
                    }));
                    break;
                }
            }
        }
    }
    records
}

fn manifest_agent_roots(root: &Path) -> Vec<PathBuf> {
    let mut roots: Vec<PathBuf> = vec![root.join("agents")];
    let mut seen: Vec<PathBuf> = vec![root.join("agents")];
    for relative in [
        ".zcode-plugin/plugin.json",
        ".claude-plugin/plugin.json",
        ".codex-plugin/plugin.json",
    ] {
        let Ok(raw) = fs::read_to_string(root.join(relative)) else {
            continue;
        };
        let Ok(parsed) = serde_json::from_str::<J>(&raw) else {
            continue;
        };
        let Some(agents) = parsed.get("agents") else {
            continue;
        };
        let values: Vec<&str> = match agents {
            J::String(value) => vec![value.as_str()],
            J::Array(items) => items.iter().filter_map(|v| v.as_str()).collect(),
            _ => Vec::new(),
        };
        for value in values {
            let relative = value.trim_start_matches("./");
            if relative.is_empty()
                || Path::new(relative).is_absolute()
                || Path::new(relative)
                    .components()
                    .any(|c| matches!(c, std::path::Component::ParentDir))
            {
                continue;
            }
            let path = root.join(relative);
            if seen.contains(&path) {
                continue;
            }
            seen.push(path.clone());
            roots.push(path);
        }
        break;
    }
    roots
}

fn collect_markdown_recursive(root: &Path, depth: usize, out: &mut Vec<PathBuf>) {
    if depth > 8 || out.len() > 5_000 {
        return;
    }
    let Ok(entries) = fs::read_dir(root) else {
        return;
    };
    for entry in entries.flatten() {
        let path = entry.path();
        if path.is_dir() && !path.is_symlink() {
            collect_markdown_recursive(&path, depth + 1, out);
        } else if path.is_file()
            && path
                .extension()
                .and_then(|v| v.to_str())
                .is_some_and(|ext| {
                    ext.eq_ignore_ascii_case("md") || ext.eq_ignore_ascii_case("markdown")
                })
        {
            out.push(path);
        }
    }
}

struct PluginDiscovery {
    profiles: Vec<J>,
    runtime: Vec<J>,
}

fn discover_plugin_agents(
    home: &Path,
    state: &J,
    reserved: &[String],
    diagnostics: &mut Vec<J>,
) -> PluginDiscovery {
    let config = read_plugin_config(home);
    let records = enabled_plugin_records(home, &config);
    let overrides = state
        .get("pluginAgentModelSelectionOverrides")
        .and_then(|v| v.as_object());
    let mut parsed: Vec<(J, String, String)> = Vec::new();
    for record in records {
        let plugin_id = record
            .get("id")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        let plugin_name = record
            .get("name")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        let install_path = record
            .get("installPath")
            .and_then(|v| v.as_str())
            .unwrap_or("");
        let scope = if record.get("scope").and_then(|v| v.as_str()) == Some("workspace") {
            "workspace"
        } else {
            "user"
        };
        let root = Path::new(install_path);
        let mut paths = Vec::new();
        for agent_root in manifest_agent_roots(root) {
            collect_markdown_recursive(&agent_root, 0, &mut paths);
        }
        paths.sort_by(|a, b| a.file_name().cmp(&b.file_name()));
        for path in paths {
            let Ok(content) = fs::read_to_string(&path) else {
                diagnostics.push(diagnostic(
                    "agent_read_failed",
                    &format!("Failed to read plugin agent Markdown: {}", path.display()),
                    &path,
                ));
                continue;
            };
            let parsed_agent = parse_agent(&content, &path, scope);
            if let Some(note) = parsed_agent.diagnostic {
                diagnostics.push(note);
                continue;
            }
            let bare = parsed_agent
                .agent
                .get("name")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .to_string();
            let id = format!("plugin:{plugin_id}:{}", bare.to_lowercase());
            let mut agent = parsed_agent.agent;
            agent["id"] = json!(id);
            agent["name"] = json!(format!("{plugin_name}:{bare}"));
            agent["readOnly"] = json!(true);
            agent["source"] = json!("plugin");
            agent["pluginId"] = json!(plugin_id);
            agent["pluginName"] = json!(plugin_name);
            if scope == "workspace" {
                if let Some(workspace) = record.get("projectPath").and_then(|v| v.as_str()) {
                    agent["projectPath"] = json!(workspace);
                }
            }
            if let Some(selection) = agent.get("modelSelection").cloned() {
                agent["defaultModelSelection"] = selection;
            }
            if let Some(selection) = overrides.and_then(|m| m.get(&id)).cloned() {
                agent["modelSelection"] = selection.clone();
                agent["modelSelectionOverride"] = selection;
            }
            parsed.push((agent, bare, plugin_name.clone()));
        }
    }

    let mut reserved: Vec<String> = reserved.to_vec();
    reserved.extend(BUILTIN_NAMES.iter().map(|v| v.to_string()));
    let mut profiles: Vec<J> = parsed.iter().map(|(agent, _, _)| agent.clone()).collect();
    profiles.sort_by(|a, b| {
        a.get("name")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .cmp(b.get("name").and_then(|v| v.as_str()).unwrap_or(""))
    });
    let mut runtime = profiles.clone();
    for (agent, bare, plugin_name) in &parsed {
        let count = parsed.iter().filter(|(_, name, _)| name == bare).count();
        if count == 1 && !reserved.contains(bare) {
            let mut alias = agent.clone();
            let base_id = agent.get("id").and_then(|v| v.as_str()).unwrap_or("");
            alias["id"] = json!(format!("{base_id}:alias:{}", bare.to_lowercase()));
            alias["name"] = json!(bare);
            runtime.push(alias);
        } else if count > 1 {
            diagnostics.push(diagnostic(
                "agent_ambiguous_name",
                &format!("Plugin agent bare name is ambiguous; use {plugin_name}:{bare}"),
                Path::new(agent.get("path").and_then(|v| v.as_str()).unwrap_or("")),
            ));
        } else if reserved.contains(bare) {
            diagnostics.push(diagnostic(
                "agent_ambiguous_name",
                &format!("Plugin agent bare name conflicts with an existing profile; use {plugin_name}:{bare}"),
                Path::new(agent.get("path").and_then(|v| v.as_str()).unwrap_or("")),
            ));
        }
    }
    runtime.sort_by(|a, b| {
        a.get("name")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .cmp(b.get("name").and_then(|v| v.as_str()).unwrap_or(""))
    });
    PluginDiscovery { profiles, runtime }
}

fn list(home: &Path, workspace: &str, params: &J) -> Result<J, String> {
    let mode = params
        .get("mode")
        .and_then(|v| v.as_str())
        .unwrap_or("allRuntimeScopes");
    let state = read_state(home);
    let mut diagnostics = Vec::new();
    let overrides = state
        .get("builtInModelSelectionOverrides")
        .cloned()
        .unwrap_or_else(|| json!({}));
    let mut agents = builtin_agents(&overrides);
    let user_agents = discover(&user_agents_dir(home), "user", None, &mut diagnostics);
    let mut workspace_agents = Vec::new();
    if mode != "settingsUserOnly" && !workspace.trim().is_empty() {
        workspace_agents = discover(
            &workspace_agents_dir(workspace),
            "workspace",
            Some(workspace),
            &mut diagnostics,
        );
    }
    let mut reserved: Vec<String> = user_agents
        .iter()
        .chain(workspace_agents.iter())
        .filter_map(|agent| agent.get("name").and_then(|v| v.as_str()).map(String::from))
        .collect();
    reserved.extend(BUILTIN_NAMES.iter().map(|v| v.to_string()));
    agents.extend(user_agents);
    agents.extend(workspace_agents);
    let plugin = discover_plugin_agents(home, &state, &reserved, &mut diagnostics);
    agents.extend(plugin.runtime);
    let mut agents = apply_precedence(agents);
    attach_enabled(&mut agents, &state);
    let mut plugin_agents = plugin.profiles;
    attach_enabled(&mut plugin_agents, &state);
    let user_agents: Vec<J> = agents
        .iter()
        .filter(|agent| agent.get("source").and_then(|v| v.as_str()) == Some("user"))
        .cloned()
        .collect();
    Ok(json!({
        "agents": agents,
        "userAgents": user_agents,
        "pluginAgents": plugin_agents,
        "capability": {"userScopeAvailable": true},
        "diagnostics": diagnostics,
    }))
}

fn set_enabled(home: &Path, params: &J) -> Result<(), String> {
    let id = params
        .get("agentId")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|v| !v.is_empty())
        .ok_or("agentId is required")?;
    let enabled = params
        .get("enabled")
        .and_then(|v| v.as_bool())
        .ok_or("enabled is required")?;
    let mut state = read_state(home);
    let mut ids = disabled_ids(&state);
    if enabled {
        ids.remove(id);
    } else {
        ids.insert(id.to_string());
    }
    set_disabled_ids(&mut state, &ids);
    write_state(home, &state)
}

fn set_built_in_override(home: &Path, params: &J) -> Result<(), String> {
    let name = params
        .get("agentName")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .ok_or("agentName is required")?;
    if !BUILTIN_NAMES.contains(&name) {
        return Err(format!("unknown built-in agent: {name}"));
    }
    let mut state = read_state(home);
    let mut overrides = state
        .get("builtInModelSelectionOverrides")
        .and_then(|v| v.as_object())
        .cloned()
        .unwrap_or_default();
    match params.get("modelSelection").filter(|v| !v.is_null()) {
        Some(selection) => {
            let normalized = normalize_selection(selection).ok_or("invalid modelSelection")?;
            overrides.insert(name.to_string(), normalized);
        }
        None => {
            overrides.remove(name);
        }
    }
    state["builtInModelSelectionOverrides"] = J::Object(overrides);
    write_state(home, &state)
}

fn set_plugin_override(home: &Path, params: &J) -> Result<(), String> {
    let id = params
        .get("agentId")
        .and_then(|v| v.as_str())
        .ok_or("agentId is required")?;
    if !id.starts_with("plugin:") || id.trim() != id {
        return Err("invalid plugin subagent id".into());
    }
    let mut state = read_state(home);
    let mut overrides = state
        .get("pluginAgentModelSelectionOverrides")
        .and_then(|v| v.as_object())
        .cloned()
        .unwrap_or_default();
    match params.get("modelSelection").filter(|v| !v.is_null()) {
        Some(selection) => {
            let normalized = normalize_selection(selection).ok_or("invalid modelSelection")?;
            overrides.insert(id.to_string(), normalized);
        }
        None => {
            overrides.remove(id);
        }
    }
    state["pluginAgentModelSelectionOverrides"] = J::Object(overrides);
    write_state(home, &state)
}

fn validate_config(config: &J) -> Result<(String, String, String), String> {
    let name = config
        .get("name")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .unwrap_or("");
    if !(3..=50).contains(&name.len()) {
        return Err("Name must be between 3 and 50 characters".into());
    }
    if !name.chars().all(|c| c.is_ascii_alphanumeric() || c == '-') {
        return Err("Name can only contain letters, numbers, and hyphens".into());
    }
    if BUILTIN_NAMES.contains(&name) {
        return Err(format!(
            "Agent name \"{name}\" is reserved by a built-in agent"
        ));
    }
    let description = config
        .get("description")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .unwrap_or("");
    if description.is_empty() {
        return Err("Description is required".into());
    }
    let prompt = config
        .get("systemPrompt")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .unwrap_or("");
    if prompt.is_empty() {
        return Err("System prompt is required".into());
    }
    Ok((
        name.to_string(),
        description.to_string(),
        prompt.to_string(),
    ))
}

fn yaml_safe(value: &str) -> bool {
    !value.is_empty()
        && value.trim() == value
        && !value.eq_ignore_ascii_case("false")
        && !value.eq_ignore_ascii_case("true")
        && !value.eq_ignore_ascii_case("null")
        && value != "~"
        && value
            .chars()
            .next()
            .is_some_and(|c| !"-?:,[]{}#&*!|>'\"%@`".contains(c))
        && !value.contains(": ")
        && !value.contains(" #")
        && !value.chars().all(|c| c.is_ascii_digit())
        && value.parse::<f64>().is_err()
}

fn yaml_scalar(value: &str) -> String {
    if yaml_safe(value) {
        value.to_string()
    } else {
        format!("\"{}\"", escape_yaml(value))
    }
}

fn escape_yaml(value: &str) -> String {
    value
        .replace('\\', "\\\\")
        .replace('"', "\\\"")
        .replace('\n', "\\n")
        .replace('\r', "\\r")
}

fn serialize(config: &J) -> String {
    let name = config.get("name").and_then(|v| v.as_str()).unwrap_or("");
    let description = config
        .get("description")
        .and_then(|v| v.as_str())
        .unwrap_or("");
    let prompt = config
        .get("systemPrompt")
        .and_then(|v| v.as_str())
        .unwrap_or("");
    let mut lines = vec![
        format!("name: \"{}\"", escape_yaml(name)),
        format!("description: \"{}\"", escape_yaml(description)),
    ];
    if let Some(color) = config.get("color").and_then(|v| v.as_str()) {
        lines.push(format!("color: {}", yaml_scalar(color)));
    }
    if let Some(selection) = config.get("modelSelection").filter(|v| !v.is_null()) {
        if let Some(model) = format_model(selection) {
            lines.push(format!("model: {}", yaml_scalar(&model)));
        }
        if let Some(level) = selection
            .get("options")
            .and_then(|v| v.get("reasoningLevel"))
            .and_then(|v| v.as_str())
            .map(str::trim)
            .filter(|v| !v.trim().is_empty())
        {
            lines.push(format!("thoughtLevel: {}", yaml_scalar(level)));
        }
    }
    for key in ["tools", "disallowedTools", "skills"] {
        let Some(items) = config.get(key).and_then(|v| v.as_array()) else {
            continue;
        };
        let items: Vec<&str> = items.iter().filter_map(|v| v.as_str()).collect();
        if items.is_empty() {
            continue;
        }
        lines.push(format!("{key}:"));
        for item in items {
            lines.push(format!("  - {}", yaml_scalar(item)));
        }
    }
    if let Some(mode) = config.get("permissionMode").and_then(|v| v.as_str()) {
        lines.push(format!("permissionMode: {}", yaml_scalar(mode)));
    }
    if let Some(turns) = config.get("maxTurns").and_then(|v| v.as_u64()) {
        lines.push(format!("maxTurns: {turns}"));
    }
    for key in ["background", "injectAgentsMd"] {
        if let Some(value) = config.get(key).and_then(|v| v.as_bool()) {
            lines.push(format!("{key}: {value}"));
        }
    }
    if let Some(servers) = config.get("mcpServers").and_then(|v| v.as_array()) {
        if !servers.is_empty() {
            // JSON is a YAML subset; this keeps structured entries intact on re-save.
            lines.push(format!("mcpServers: {}", J::Array(servers.clone())));
        }
    }
    let body = prompt.trim();
    let body = if body.is_empty() {
        "\n".to_string()
    } else {
        format!("\n{body}\n")
    };
    format!("---\n{}\n---\n{body}", lines.join("\n"))
}

fn scope_dir(home: &Path, workspace: &str, scope: &str) -> Result<PathBuf, String> {
    match scope {
        "workspace" => {
            if workspace.trim().is_empty() {
                return Err("Workspace path is required for workspace subagents".into());
            }
            Ok(workspace_agents_dir(workspace))
        }
        _ => Ok(user_agents_dir(home)),
    }
}

fn scope_param(params: &J) -> &str {
    params
        .get("scope")
        .and_then(|v| v.as_str())
        .unwrap_or("user")
}

fn create_agent(home: &Path, workspace: &str, params: &J) -> Result<J, String> {
    let config = params.get("config").ok_or("config is required")?;
    let (name, _, _) = validate_config(config)?;
    let scope = scope_param(params);
    let dir = scope_dir(home, workspace, scope)?;
    fs::create_dir_all(&dir).map_err(|e| format!("create {}: {e}", dir.display()))?;
    let path = dir.join(format!("{}.md", name.to_lowercase()));
    if path.exists() {
        return Err(format!(
            "Agent file \"{}\" already exists",
            path.file_name().and_then(|v| v.to_str()).unwrap_or("")
        ));
    }
    let content = serialize(config);
    let parsed = parse_agent(&content, &path, scope);
    if let Some(note) = parsed.diagnostic {
        return Err(note
            .get("message")
            .and_then(|v| v.as_str())
            .unwrap_or("failed to serialize agent")
            .to_string());
    }
    let mut file = fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&path)
        .map_err(|e| format!("create {}: {e}", path.display()))?;
    use std::io::Write;
    file.write_all(content.as_bytes())
        .map_err(|e| format!("write {}: {e}", path.display()))?;
    let mut agent = parsed.agent;
    if scope == "workspace" {
        agent["projectPath"] = json!(workspace);
    }
    Ok(json!({"agent": agent}))
}

fn update_agent(home: &Path, workspace: &str, params: &J) -> Result<J, String> {
    let config = params.get("config").ok_or("config is required")?;
    let (name, _, _) = validate_config(config)?;
    let scope = scope_param(params);
    let dir = scope_dir(home, workspace, scope)?;
    fs::create_dir_all(&dir).map_err(|e| format!("create {}: {e}", dir.display()))?;
    let path = dir.join(format!("{}.md", name.to_lowercase()));
    let old_path = params
        .get("oldFilePath")
        .and_then(|v| v.as_str())
        .map(PathBuf::from);
    if let Some(old) = &old_path {
        if old != &path && path.exists() {
            return Err(format!(
                "Agent file \"{}\" already exists",
                path.file_name().and_then(|v| v.to_str()).unwrap_or("")
            ));
        }
    }
    let content = serialize(config);
    let parsed = parse_agent(&content, &path, scope);
    if let Some(note) = parsed.diagnostic {
        return Err(note
            .get("message")
            .and_then(|v| v.as_str())
            .unwrap_or("failed to serialize agent")
            .to_string());
    }
    fs::write(&path, content).map_err(|e| format!("write {}: {e}", path.display()))?;
    let new_id = parsed
        .agent
        .get("id")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    let previous_id = params.get("agentId").and_then(|v| v.as_str()).unwrap_or("");
    if !previous_id.is_empty() && previous_id != new_id {
        let mut state = read_state(home);
        let mut ids = disabled_ids(&state);
        if ids.remove(previous_id) {
            ids.insert(new_id);
            set_disabled_ids(&mut state, &ids);
            write_state(home, &state)?;
        }
    }
    if let Some(old) = old_path {
        if old != path && managed_agent_file(home, workspace, &old) {
            let _ = fs::remove_file(&old);
        }
    }
    let mut agent = parsed.agent;
    if scope == "workspace" {
        agent["projectPath"] = json!(workspace);
    }
    Ok(json!({"agent": agent}))
}

fn managed_agent_file(home: &Path, workspace: &str, path: &Path) -> bool {
    let lexical = if path.is_absolute() {
        path.to_path_buf()
    } else {
        std::env::current_dir()
            .map(|cwd| cwd.join(path))
            .unwrap_or_else(|_| path.to_path_buf())
    };
    let resolved = match fs::canonicalize(&lexical) {
        Ok(path) => path,
        Err(_) => {
            // Deleted/missing files still need a lexical containment check (idempotent delete).
            let Some(parent) = lexical.parent() else {
                return false;
            };
            let Ok(parent) = fs::canonicalize(parent) else {
                return false;
            };
            match lexical.file_name() {
                Some(name) => parent.join(name),
                None => return false,
            }
        }
    };
    let mut roots = vec![user_agents_dir(home)];
    if !workspace.trim().is_empty() {
        roots.push(workspace_agents_dir(workspace));
    }
    roots
        .iter()
        .filter_map(|root| fs::canonicalize(root).ok())
        .any(|root| resolved.starts_with(root))
}

fn delete_agent(home: &Path, workspace: &str, params: &J) -> Result<(), String> {
    let file = params
        .get("filePath")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|v| !v.is_empty())
        .ok_or("filePath is required")?;
    let path = PathBuf::from(file);
    if !managed_agent_file(home, workspace, &path) {
        return Err("refusing to delete a file outside the subagent directories".into());
    }
    if path.is_file() {
        fs::remove_file(&path).map_err(|e| format!("delete {}: {e}", path.display()))?;
    }
    if let Some(id) = params
        .get("agentId")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|v| !v.is_empty())
    {
        let mut state = read_state(home);
        let mut ids = disabled_ids(&state);
        if ids.remove(id) {
            set_disabled_ids(&mut state, &ids);
            write_state(home, &state)?;
        }
    }
    Ok(())
}

/// Dispatch a `subagents` service call. `workspace` is the connection's workspace and is used
/// when the renderer omits `workspacePath` (workspace-scoped calls always pass it).
pub fn dispatch(home: &Path, workspace: &str, method: &str, params: &J) -> Result<J, String> {
    let workspace = params
        .get("workspacePath")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|v| !v.is_empty())
        .unwrap_or(workspace);
    match method {
        "list" => list(home, workspace, params),
        "setEnabled" => set_enabled(home, params).map(|_| J::Null),
        "setBuiltInModelOverride" => set_built_in_override(home, params).map(|_| J::Null),
        "setPluginAgentModelOverride" => set_plugin_override(home, params).map(|_| J::Null),
        "getPrimaryUserAgentsDirectory" => {
            let dir = user_agents_dir(home);
            fs::create_dir_all(&dir).map_err(|e| format!("create {}: {e}", dir.display()))?;
            Ok(json!({"path": dir.display().to_string()}))
        }
        "createAgent" => create_agent(home, workspace, params),
        "updateAgent" => update_agent(home, workspace, params),
        "deleteAgent" => delete_agent(home, workspace, params).map(|_| J::Null),
        _ => Ok(J::Null),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(tag: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "zcode-subagents-{tag}-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn config(name: &str) -> J {
        json!({
            "name": name,
            "description": "test agent",
            "systemPrompt": "You are a test agent.",
            "tools": ["Read", "Grep"],
            "color": "blue",
            "maxTurns": 5,
        })
    }

    #[test]
    fn create_list_toggle_and_delete_round_trip() {
        let home = temp_dir("roundtrip");
        let workspace = home.join("ws");
        fs::create_dir_all(&workspace).unwrap();
        let params = json!({"config": config("review-bot"), "scope": "user"});
        let created = create_agent(&home, workspace.to_str().unwrap(), &params).unwrap();
        assert_eq!(created["agent"]["name"], "review-bot");
        assert_eq!(created["agent"]["id"], "user:user:review-bot");
        assert_eq!(created["agent"]["modelSelection"], J::Null);

        let listed = list(&home, workspace.to_str().unwrap(), &json!({})).unwrap();
        let names: Vec<&str> = listed["agents"]
            .as_array()
            .unwrap()
            .iter()
            .map(|a| a["name"].as_str().unwrap())
            .collect();
        assert!(names.contains(&"review-bot"));
        assert!(names.contains(&"general-purpose"));
        assert_eq!(listed["capability"]["userScopeAvailable"], true);

        let id = "user:user:review-bot";
        set_enabled(&home, &json!({"agentId": id, "enabled": false})).unwrap();
        let listed = list(&home, workspace.to_str().unwrap(), &json!({})).unwrap();
        let agent = listed["agents"]
            .as_array()
            .unwrap()
            .iter()
            .find(|a| a["id"] == id)
            .unwrap();
        assert_eq!(agent["enabled"], false);

        let path = created["agent"]["path"].as_str().unwrap();
        delete_agent(
            &home,
            workspace.to_str().unwrap(),
            &json!({"filePath": path, "agentId": id}),
        )
        .unwrap();
        assert!(!Path::new(path).exists());
        let state = read_state(&home);
        assert!(disabled_ids(&state).is_empty());
    }

    #[test]
    fn workspace_scope_shadows_user_profile() {
        let home = temp_dir("precedence");
        let workspace = home.join("ws");
        fs::create_dir_all(workspace.join(".zcode/agents")).unwrap();
        fs::write(
            workspace.join(".zcode/agents/review-bot.md"),
            "---\nname: review-bot\ndescription: workspace copy\n---\nws prompt\n",
        )
        .unwrap();
        fs::create_dir_all(user_agents_dir(&home)).unwrap();
        fs::write(
            user_agents_dir(&home).join("review-bot.md"),
            "---\nname: review-bot\ndescription: user copy\n---\nuser prompt\n",
        )
        .unwrap();
        let listed = list(&home, workspace.to_str().unwrap(), &json!({})).unwrap();
        let agents = listed["agents"].as_array().unwrap();
        let copies: Vec<&J> = agents
            .iter()
            .filter(|a| a["name"] == "review-bot")
            .collect();
        assert_eq!(copies.len(), 1);
        assert_eq!(copies[0]["scope"], "workspace");
        assert_eq!(copies[0]["description"], "workspace copy");
    }

    #[test]
    fn parses_model_selection_and_unknown_fields_survive_state_edits() {
        let home = temp_dir("model");
        fs::create_dir_all(user_agents_dir(&home)).unwrap();
        fs::write(
            user_agents_dir(&home).join("planner.md"),
            "---\nname: planner\ndescription: plans\nmodel: glm/glm-4.6\nthoughtLevel: high\ntools: [Read, Grep]\n---\nbody\n",
        )
        .unwrap();
        let listed = list(&home, "", &json!({})).unwrap();
        let agent = listed["agents"]
            .as_array()
            .unwrap()
            .iter()
            .find(|a| a["name"] == "planner")
            .unwrap();
        assert_eq!(agent["modelSelection"]["providerId"], "glm");
        assert_eq!(agent["modelSelection"]["modelId"], "glm-4.6");
        assert_eq!(agent["modelSelection"]["options"]["reasoningLevel"], "high");
        assert_eq!(agent["tools"], json!(["Read", "Grep"]));

        fs::create_dir_all(home.join(".zcode/v2")).unwrap();
        fs::write(
            state_path(&home),
            r#"{"disabledAgentIds":[],"unknownKey":true}"#,
        )
        .unwrap();
        set_enabled(
            &home,
            &json!({"agentId": "built-in:built-in:explore", "enabled": false}),
        )
        .unwrap();
        let state = read_state(&home);
        assert_eq!(state["unknownKey"], true);
        assert_eq!(
            state["disabledAgentIds"],
            json!(["built-in:built-in:explore"])
        );
    }

    #[test]
    fn plugin_agents_are_discovered_and_prefixed() {
        let home = temp_dir("plugin");
        let plugin_dir = home.join(".zcode/cli/plugins/acme/1.2.0");
        fs::create_dir_all(plugin_dir.join("agents")).unwrap();
        fs::create_dir_all(plugin_dir.join(".zcode-plugin")).unwrap();
        fs::write(
            plugin_dir.join(".zcode-plugin/plugin.json"),
            r#"{"name":"acme","agents":["agents"]}"#,
        )
        .unwrap();
        fs::write(
            plugin_dir.join("agents/reviewer.md"),
            "---\nname: reviewer\ndescription: reviews code\n---\nReview carefully.\n",
        )
        .unwrap();
        fs::create_dir_all(home.join(".zcode/cli/plugins/cache/zcode-plugins-official")).unwrap();
        fs::write(
            home.join(".zcode/cli/plugins/installed_plugins.json"),
            serde_json::json!({
                "plugins": [{
                    "id": "acme@market",
                    "installPath": plugin_dir.display().to_string(),
                    "name": "acme",
                }]
            })
            .to_string(),
        )
        .unwrap();
        fs::write(
            home.join(".zcode/cli/config.json"),
            r#"{"plugins":{"enabledPlugins":{"acme@market":true}}}"#,
        )
        .unwrap();

        let listed = list(&home, "", &json!({"mode": "settingsUserOnly"})).unwrap();
        let plugin_agents = listed["pluginAgents"].as_array().unwrap();
        assert_eq!(plugin_agents.len(), 1);
        assert_eq!(plugin_agents[0]["name"], "acme:reviewer");
        assert_eq!(plugin_agents[0]["source"], "plugin");
        assert_eq!(plugin_agents[0]["id"], "plugin:acme@market:reviewer");
        assert_eq!(plugin_agents[0]["readOnly"], true);
        let names: Vec<&str> = listed["agents"]
            .as_array()
            .unwrap()
            .iter()
            .map(|a| a["name"].as_str().unwrap())
            .collect();
        assert!(names.contains(&"acme:reviewer"));
        assert!(names.contains(&"reviewer"), "runtime alias: {names:?}");
    }

    #[test]
    fn create_rejects_bad_names_and_missing_files() {
        let home = temp_dir("validate");
        let err = create_agent(
            &home,
            "",
            &json!({"config": {"name": "bad name!", "description": "d", "systemPrompt": "p"}}),
        )
        .unwrap_err();
        assert!(err.contains("letters, numbers"));
        let err = create_agent(
            &home,
            "",
            &json!({"config": {"name": "Explore", "description": "d", "systemPrompt": "p"}}),
        )
        .unwrap_err();
        assert!(err.contains("reserved"));
        let outside = home.join("outside.md");
        fs::write(&outside, "x").unwrap();
        let err =
            delete_agent(&home, "", &json!({"filePath": outside.to_str().unwrap()})).unwrap_err();
        assert!(err.contains("outside"));
    }
}

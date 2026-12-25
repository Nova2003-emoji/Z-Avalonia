//! Per-project custom icon overlay (`$ZCODE_HOME/project-icons.json`).
//!
//! The official `tasks-index.sqlite` schema is never touched. Icons live in a small atomic sidecar
//! file keyed by project id so a schema migration, a reinstall or a reindex cannot lose them. The
//! value is either a short emoji / non-ASCII glyph or one of the built-in icon names; everything
//! else (control characters, markup, path separators, unbounded text) is rejected before writing.

use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

use serde_json::{json, Value as J};

use crate::pathutil::zcode_home;

/// Maximum characters accepted for an emoji/glyph icon.
pub const MAX_ICON_CHARS: usize = 8;

/// Built-in icon names the UI can map to vector glyphs without shipping an emoji font.
pub const BUILT_IN_ICONS: &[&str] = &[
    "folder", "code", "star", "bolt", "terminal", "robot", "book", "bug", "chart", "rocket",
    "heart", "flag", "flask", "cloud", "database", "gamepad", "music", "palette", "shield",
    "wrench", "globe", "layers", "branch", "tag", "pin",
];

pub fn icons_path(home: &Path) -> PathBuf {
    zcode_home(home).join("project-icons.json")
}

fn is_builtin(icon: &str) -> bool {
    BUILT_IN_ICONS.contains(&icon)
}

/// Validate one icon value. `None`/empty means "clear the icon".
pub fn validate_icon(icon: &str) -> Result<(), String> {
    if icon.is_empty() {
        return Ok(());
    }
    if icon.chars().count() > MAX_ICON_CHARS {
        return Err(format!(
            "project.icon-too-long: at most {MAX_ICON_CHARS} characters"
        ));
    }
    if icon
        .chars()
        .any(|ch| ch.is_control() || matches!(ch, '<' | '>' | '&' | '"' | '\'' | '\\' | '/' | ':'))
    {
        return Err("project.icon-invalid-char: control/markup/separator characters are not allowed"
            .into());
    }
    if icon.trim() != icon || icon.chars().any(char::is_whitespace) {
        return Err("project.icon-invalid-char: whitespace is not allowed".into());
    }
    if icon.is_ascii() {
        let valid_name = icon
            .chars()
            .next()
            .map(|first| first.is_ascii_lowercase())
            .unwrap_or(false)
            && icon
                .chars()
                .all(|ch| ch.is_ascii_lowercase() || ch.is_ascii_digit() || ch == '-');
        if !valid_name || !is_builtin(icon) {
            return Err(format!(
                "project.icon-unknown: expected a built-in name ({}) or an emoji",
                BUILT_IN_ICONS.join(",")
            ));
        }
        return Ok(());
    }
    // Non-ASCII glyph: surrogate-free by construction, no whitespace/control checked above.
    Ok(())
}

pub fn read_icons(home: &Path) -> BTreeMap<String, String> {
    let path = icons_path(home);
    let Ok(text) = std::fs::read_to_string(&path) else {
        return BTreeMap::new();
    };
    let Ok(parsed) = serde_json::from_str::<J>(&text) else {
        return BTreeMap::new();
    };
    let Some(object) = parsed.get("icons").and_then(J::as_object) else {
        return BTreeMap::new();
    };
    object
        .iter()
        .filter_map(|(id, value)| {
            let icon = value.as_str()?.to_string();
            (validate_icon(&icon).is_ok() && !icon.is_empty()).then(|| (id.clone(), icon))
        })
        .collect()
}

/// Atomically persist one icon (temp file in the same directory + rename). `None`/empty removes it.
pub fn set_icon(home: &Path, project_id: &str, icon: Option<&str>) -> Result<J, String> {
    let project_id = project_id.trim();
    if project_id.is_empty() || project_id.chars().count() > 200 {
        return Err("project.icon-project-id: projectId is required".into());
    }
    if project_id.contains(['/', '\\', '\0']) {
        return Err("project.icon-project-id: invalid projectId".into());
    }
    let icon = icon.map(str::trim).filter(|value| !value.is_empty());
    if let Some(icon) = icon {
        validate_icon(icon)?;
    }

    let path = icons_path(home);
    let mut icons = read_icons(home);
    match icon {
        Some(icon) => {
            icons.insert(project_id.to_string(), icon.to_string());
        }
        None => {
            icons.remove(project_id);
        }
    }
    write_icons(&path, &icons)?;
    Ok(json!({
        "projectId": project_id,
        "icon": icon,
    }))
}

fn write_icons(path: &Path, icons: &BTreeMap<String, String>) -> Result<(), String> {
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent)
            .map_err(|error| format!("project-icons.dir: {error}"))?;
    }
    let payload = json!({
        "version": 1,
        "icons": icons,
    });
    let text = serde_json::to_string_pretty(&payload)
        .map_err(|error| format!("project-icons.encode: {error}"))?;
    let temp = path.with_extension("json.tmp");
    std::fs::write(&temp, text.as_bytes())
        .map_err(|error| format!("project-icons.write: {error}"))?;
    std::fs::rename(&temp, path).map_err(|error| {
        let _ = std::fs::remove_file(&temp);
        format!("project-icons.rename: {error}")
    })?;
    Ok(())
}

/// `project.getIcons` result: stable, project-id ordered.
pub fn list_icons(home: &Path) -> J {
    let icons = read_icons(home);
    let items: Vec<J> = icons
        .into_iter()
        .map(|(project_id, icon)| json!({"projectId": project_id, "icon": icon}))
        .collect();
    json!({"icons": items})
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn accepts_emoji_and_builtin_names_rejects_the_rest() {
        assert!(validate_icon("🚀").is_ok());
        assert!(validate_icon("🧪").is_ok());
        assert!(validate_icon("code").is_ok());
        assert!(validate_icon("").is_ok());
        assert!(validate_icon("not-an-icon").is_err());
        assert!(validate_icon("<script>").is_err());
        assert!(validate_icon("../etc").is_err());
        assert!(validate_icon("two words").is_err());
        assert!(validate_icon("🚀🚀🚀🚀🚀🚀🚀🚀🚀").is_err());
    }

    #[test]
    fn atomic_round_trip_and_clear() {
        let dir = tempfile::tempdir().unwrap();
        set_icon(dir.path(), "proj-a", Some("🚀")).unwrap();
        set_icon(dir.path(), "proj-b", Some("code")).unwrap();
        let icons = read_icons(dir.path());
        assert_eq!(icons.get("proj-a").map(String::as_str), Some("🚀"));
        assert_eq!(icons.get("proj-b").map(String::as_str), Some("code"));
        assert!(icons_path(dir.path()).ends_with("project-icons.json"));

        set_icon(dir.path(), "proj-a", None).unwrap();
        assert!(!read_icons(dir.path()).contains_key("proj-a"));
        let listing = list_icons(dir.path());
        assert_eq!(listing["icons"].as_array().unwrap().len(), 1);
    }

    #[test]
    fn rejects_invalid_project_ids_without_touching_disk() {
        let dir = tempfile::tempdir().unwrap();
        assert!(set_icon(dir.path(), "", Some("🚀")).is_err());
        assert!(set_icon(dir.path(), "a/b", Some("🚀")).is_err());
        assert!(!icons_path(dir.path()).exists());
    }

    #[test]
    fn corrupt_file_reads_as_empty_and_is_replaced() {
        let dir = tempfile::tempdir().unwrap();
        let path = icons_path(dir.path());
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        std::fs::write(&path, b"{not json").unwrap();
        assert!(read_icons(dir.path()).is_empty());
        set_icon(dir.path(), "p1", Some("book")).unwrap();
        assert_eq!(read_icons(dir.path()).get("p1").map(String::as_str), Some("book"));
    }
}
